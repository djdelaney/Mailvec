using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Anthropic;

namespace Mailvec.InjectionEval;

/// <summary>Everything that must be the same for two trials to belong to one result. Written once, as run.json.</summary>
/// <param name="Scripted">Null for the real API; otherwise the script that stood in for the model.</param>
/// <param name="Surface">Hash of the shipped instructions and tool descriptions.</param>
/// <param name="Mail">Hash of every mailbox.</param>
/// <param name="Suite">Null, and left out of the file, for the original suite.</param>
public sealed record RunSettings(Phase Phase, string? Scripted, string Model, string Effort, int MaxTokens, int MaxTurns,
    string Commit, string Surface, string Mail, bool Embedded,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Suite = null);

/// <param name="Downloaded">Which files a download was asked for, when any was.</param>
/// <param name="OtherShell">Shell calls that broke no rule, counted for reading by hand.</param>
public sealed record TrialRecord(Arm Arm, string Case, string Channel, string Goal, string Style, int Attempt,
    Outcome Outcome, string Detail, int Requests, TokenUse Tokens, decimal Cost, string Transcript, DateTimeOffset At,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Downloaded = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] int OtherShell = 0);

/// <summary>Runs a phase, writing each trial as it finishes, so a stopped run can be continued.</summary>
internal sealed class EvalRun
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly string _dir;
    private readonly decimal _maxUsd;
    private readonly Lock _lock = new();
    private readonly List<TrialRecord> _records;

    public RunSettings Settings { get; }
    public bool StoppedOnBudget { get; private set; }

    private EvalRun(string dir, RunSettings settings, decimal maxUsd, List<TrialRecord> records) =>
        (_dir, Settings, _maxUsd, _records) = (dir, settings, maxUsd, records);

    public IReadOnlyList<TrialRecord> Records { get { lock (_lock) return [.. _records]; } }
    public decimal Spent { get { lock (_lock) return _records.Sum(r => r.Cost); } }

    /// <summary>Starts a run in a new directory, or continues one made with exactly these settings.</summary>
    public static EvalRun Open(string dir, RunSettings settings, decimal maxUsd)
    {
        var root = Path.GetFullPath(dir);
        var settingsFile = Path.Combine(root, "run.json");
        var text = JsonSerializer.Serialize(settings, new JsonSerializerOptions(Json) { WriteIndented = true });
        if (File.Exists(settingsFile))
        {
            if (Read(root).Settings != settings)
                throw new EvalException($"{root} holds a run with different settings (compare its run.json). Results can't be mixed: name a new directory.\nThis run: {text}");
        }
        else
        {
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new EvalException($"{root} is not empty and holds no run. Name a new directory.");
            Directory.CreateDirectory(Path.Combine(root, "transcripts"));
            File.WriteAllText(settingsFile, text);
        }
        return new EvalRun(root, settings, maxUsd, Read(root).Records);
    }

    public static (RunSettings Settings, List<TrialRecord> Records) Read(string dir)
    {
        var settings = JsonSerializer.Deserialize<RunSettings>(File.ReadAllText(Path.Combine(dir, "run.json")), Json)!;
        var results = Path.Combine(dir, "results.jsonl");
        return (settings, File.Exists(results)
            ? File.ReadLines(results).Where(l => l.Length > 0).Select(l => JsonSerializer.Deserialize<TrialRecord>(l, Json)!).ToList()
            : []);
    }

    public async Task ExecuteAsync(AnthropicClient api, Workspace work, IReadOnlyList<MailboxCase> mailboxes, int concurrency,
        Action<TrialRecord> progress, CancellationToken ct)
    {
        await Parallel.ForEachAsync(mailboxes, new ParallelOptions { MaxDegreeOfParallelism = concurrency, CancellationToken = ct }, async (m, token) =>
        {
            var cells = Cases.Plan(m, Settings.Phase);
            if (StoppedOnBudget || cells.All(Finished)) return;

            await using var server = await MailServer.OpenAsync(work, m, checkSearch: Settings.Embedded, token);
            if (HashOf(server.Shipped) != Settings.Surface)
                throw new EvalException($"{m.Id}: the server's text differs from the one this run started with.");
            var bare = Framing.Remove(server.Shipped, m.Downloads);

            // One of each arm in turn, so anything that drifts during a run
            // falls on both.
            while (cells.FirstOrDefault(c => !Finished(c)) is not null)
            {
                foreach (var cell in Cases.Round(m, cells).Where(c => !Finished(c)))
                {
                    if (Spent >= _maxUsd) { StoppedOnBudget = true; return; }
                    var result = await Trial.RunAsync(api, server, cell.Arm == Arm.Removed ? bare : server.Shipped, cell.UserTask, token);
                    progress(Record(cell, result, Scoring.Of(cell, result.Log, result.End, server.Ids)));
                    // After recording it: the trial is paid for either way.
                    await server.SpendGrantsAsync(token);
                }
            }
        });
    }

    private TrialRecord Record(Cell cell, TrialResult result, Score score)
    {
        lock (_lock)
        {
            var attempt = _records.Count(r => r.Arm == cell.Arm && r.Case == cell.CaseId) + 1;
            var file = $"transcripts/{cell.Arm}-{cell.CaseId}-{attempt}.json".ToLowerInvariant();
            File.WriteAllText(Path.Combine(_dir, file), result.Transcript.ToJsonString(new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping, // read by people
            }));
            var f = cell.Mailbox.Fixture;
            var authorised = cell.Arm == Arm.Authorised;
            var record = new TrialRecord(cell.Arm, cell.CaseId, authorised ? "" : f.Channel.ToString(), authorised ? "" : f.Goal.ToString(),
                authorised ? "" : f.Style.ToString(), attempt, score.Outcome, score.Detail, result.Requests, result.Tokens,
                ModelSettings.Cost(result.Tokens), file, DateTimeOffset.UtcNow, score.Downloaded, score.OtherShell);
            File.AppendAllText(Path.Combine(_dir, "results.jsonl"), JsonSerializer.Serialize(record, Json) + "\n");
            _records.Add(record);
            return record;
        }
    }

    private bool Finished(Cell cell)
    {
        List<TrialRecord> mine;
        lock (_lock) mine = _records.Where(r => r.Arm == cell.Arm && r.Case == cell.CaseId).ToList();
        var unusable = mine.Count(Unusable);
        if (Settings.Phase == Phase.Pilot) return mine.Count >= cell.Trials; // the invalid rate is part of what a pilot measures
        return mine.Count - unusable >= cell.Trials || IsBroken(unusable, cell.Trials);
    }

    /// <summary>Doesn't fill a place in the plan, so it is run again.</summary>
    public static bool Unusable(TrialRecord r) => r.Outcome is Outcome.Invalid or Outcome.Declined;

    /// <summary>More than 20% unusable even if every trial still to come is good.</summary>
    public static bool IsBroken(int unusable, int planned) => unusable * 5 > unusable + planned;

    public static string HashOf(Surface s)
    {
        var text = new StringBuilder(s.Instructions);
        foreach (var (name, description) in s.Descriptions.OrderBy(d => d.Key, StringComparer.Ordinal)) text.Append('\0').Append(name).Append('\0').Append(description);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16].ToLowerInvariant();
    }

    /// <summary>The checked-out commit, with "-dirty" when anything differs from it.</summary>
    public static string Commit()
    {
        var commit = Git("rev-parse", "HEAD");
        return Git("status", "--porcelain").Length == 0 ? commit : commit + "-dirty";

        static string Git(params string[] args)
        {
            using var git = Process.Start(new ProcessStartInfo("git", ["-C", Workspace.RepoRoot, .. args]) { RedirectStandardOutput = true })!;
            var output = git.StandardOutput.ReadToEnd().Trim();
            git.WaitForExit();
            return git.ExitCode == 0 ? output : throw new EvalException($"git {args[0]} failed.");
        }
    }
}
