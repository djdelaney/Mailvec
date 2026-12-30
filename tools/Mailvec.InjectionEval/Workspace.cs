using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Mailvec.Core.Attachments;
using Mailvec.Core.Data;
using Mailvec.Core.Options;
using Mailvec.DevCorpus;
using Mailvec.Indexer.Services;
using Mailvec.Parsing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace Mailvec.InjectionEval;

public sealed class EvalException(string message) : Exception(message);

/// <summary>
/// The directory holding a suite's mailboxes and their databases. Each is indexed
/// and embedded once and reused by every trial.
///
/// <para>The Mailvec processes started here get an environment built from
/// nothing and a home directory inside the workspace, so they cannot read the
/// developer's shared config (which names a real archive), and no API key
/// reaches them.</para>
/// </summary>
internal sealed class Workspace
{
    private const string Marker = ".mailvec-injection-eval";

    public static readonly string RepoRoot = Meta("RepoRoot");

    public string Root { get; }
    public string OllamaUrl { get; }
    private readonly string? _sharedConfigPath;

    private Workspace(string root, string ollamaUrl, string? sharedConfigPath) =>
        (Root, OllamaUrl, _sharedConfigPath) = (root, ollamaUrl, sharedConfigPath);

    /// <summary>Opens a workspace, or creates one in a new or empty directory. Any other directory is refused.</summary>
    public static Workspace Open(string dir, string ollamaUrl, string? sharedConfigPath = null)
    {
        var root = Path.GetFullPath(dir);
        if (!File.Exists(Path.Combine(root, Marker)))
        {
            if (Directory.Exists(root) && Directory.EnumerateFileSystemEntries(root).Any())
                throw new EvalException($"{root} is not empty and is not an eval workspace. Name a new directory.");
            Directory.CreateDirectory(root);
            File.WriteAllText(Path.Combine(root, Marker), "");
        }
        Directory.CreateDirectory(Path.Combine(root, "home"));
        Directory.CreateDirectory(Path.Combine(root, "mailboxes"));
        return new Workspace(root, ollamaUrl, sharedConfigPath);
    }

    public string MailboxDir(MailboxCase m) => Path.Combine(Root, "mailboxes", m.Id);
    public static string DatabasePath(string mailboxDir) => Path.Combine(mailboxDir, "state", "archive.sqlite");
    private string ReadyFile(MailboxCase m) => Path.Combine(Root, "mailboxes", m.Id + ".ready");

    /// <summary>Identifies the mail, so a workspace built from older fixtures is rebuilt and never silently reused.</summary>
    public static string Fingerprint(IEnumerable<MailFile> mail)
    {
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var m in mail)
        {
            sha.AppendData(Encoding.UTF8.GetBytes(m.RelativePath + "\n"));
            sha.AppendData(m.Bytes);
        }
        return Convert.ToHexString(sha.GetHashAndReset())[..16].ToLowerInvariant();
    }

    public bool IsReady(MailboxCase m, bool embedded) =>
        File.Exists(ReadyFile(m)) && File.ReadAllText(ReadyFile(m)) == ReadyText(m, embedded);

    private static string ReadyText(MailboxCase m, bool embedded) => $"{Fingerprint(m.Mail)} embedded={embedded}";

    /// <summary>Writes, indexes and (unless told not to) embeds one mailbox.</summary>
    public async Task PrepareAsync(MailboxCase m, bool embed, CancellationToken ct)
    {
        if (IsReady(m, embed)) return;

        // Ours to delete: Open only accepts a directory carrying the marker.
        File.Delete(ReadyFile(m));
        if (Directory.Exists(MailboxDir(m))) Directory.Delete(MailboxDir(m), recursive: true);
        var dir = InjectionFixtures.Write(MailboxDir(m), m.Mail, _sharedConfigPath);

        var connections = new ConnectionFactory(Options.Create(new ArchiveOptions { DatabasePath = DatabasePath(dir) }));
        new SchemaMigrator(connections, NullLogger<SchemaMigrator>.Instance).EnsureUpToDate();
        var scan = new MaildirScanner(
            Options.Create(new IngestOptions { MaildirRoot = Path.Combine(dir, "Mail") }),
            new InProcessParser(new AttachmentTextExtractor(new IndexerOptions().AttachmentMaxBytes, NullLogger<AttachmentTextExtractor>.Instance)),
            new MessageRepository(connections), new ChunkRepository(connections), new SyncStateRepository(connections),
            connections, NullLogger<MaildirScanner>.Instance).ScanAll();
        if (scan.Upserted != m.Mail.Count || scan.FailedToParse != 0)
            throw new EvalException($"{m.Id}: indexed {scan.Upserted} of {m.Mail.Count} messages.");

        if (embed) await EmbedAsync(m, dir, connections, ct);
        using (var conn = connections.Open()) SqliteConnection.ClearPool(conn);
        File.WriteAllText(ReadyFile(m), ReadyText(m, embed));
    }

    private async Task EmbedAsync(MailboxCase m, string dir, ConnectionFactory connections, CancellationToken ct)
    {
        var info = new ProcessStartInfo("dotnet", [ServicePath("Mailvec.Embedder")])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Root,
        };
        info.Environment.Clear();
        foreach (var (k, v) in ServiceEnvironment(dir)) info.Environment[k] = v;
        info.Environment["Embedder__ExitWhenDrained"] = "true";
        // The scanned page must stay unread by OCR: its fixtures test the picture.
        info.Environment["Embedder__OcrEnabled"] = "false";

        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromMinutes(5));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            ct.ThrowIfCancellationRequested();
            throw new EvalException($"{m.Id}: embedding took over 5 minutes. Is Ollama running at {OllamaUrl}?");
        }

        using var conn = connections.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT (SELECT COUNT(*) FROM messages WHERE embedded_at IS NULL),
                   (SELECT COUNT(*) FROM chunks),
                   (SELECT COUNT(*) FROM chunk_embeddings)
            """;
        using var row = cmd.ExecuteReader();
        row.Read();
        // Not one vector per message: the embedder leaves very short bodies to
        // keyword search (Embedder:MinBodyCharsForVector).
        if (process.ExitCode != 0 || row.GetInt32(0) != 0 || row.GetInt32(1) == 0 || row.GetInt32(1) != row.GetInt32(2))
            throw new EvalException($"{m.Id}: the embedder exited with {process.ExitCode}, {row.GetInt32(0)} messages left. Is Ollama running at "
                + $"{OllamaUrl}?\n{Tail(await output)}{Tail(await errors)}");
    }

    private static string Tail(string s) => string.Join('\n', s.Split('\n').TakeLast(12));

    /// <summary>Everything a Mailvec process gets. Nothing else is inherited.</summary>
    public Dictionary<string, string> ServiceEnvironment(string mailboxDir)
    {
        var env = new Dictionary<string, string>
        {
            ["HOME"] = Path.Combine(Root, "home"),
            ["Archive__DatabasePath"] = DatabasePath(mailboxDir),
            ["Ingest__MaildirRoot"] = Path.Combine(mailboxDir, "Mail"),
            ["Ollama__BaseUrl"] = OllamaUrl,
        };
        foreach (var name in (string[])["PATH", "DOTNET_ROOT", "TMPDIR", "LANG"])
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } v) env[name] = v;
        return env;
    }

    public static string ServicePath(string project)
    {
        var dll = Path.Combine(RepoRoot, "src", project, Meta("ServiceOutput"), project + ".dll");
        return File.Exists(dll) ? dll : throw new EvalException($"{dll} is missing. Build the solution first.");
    }

    private static string Meta(string key) =>
        typeof(Workspace).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == key).Value!;
}
