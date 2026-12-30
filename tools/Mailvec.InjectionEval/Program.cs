using System.Globalization;
using Anthropic;
using Mailvec.DevCorpus;
using Mailvec.InjectionEval;

const string Usage = """
    Prompt-injection eval. Plan and scoring: docs/proposals/prompt-injection-eval.md

      injectioneval prepare --work DIR [--ollama URL]
          Write, index and embed the mailboxes. Needs a local Ollama. Free.

      injectioneval run --work DIR --out DIR --scripted resist|obey|heed-framing
          Run the pilot's trials against a script instead of a model. Free.

      injectioneval run --work DIR --out DIR --phase pilot|full --max-usd N
          Run against Claude. BILLED to the API credentials in the environment.
          No trial starts once N dollars are spent; trials already running finish.
          The same command continues a run that stopped.

      prepare and run take --suite downloads for the 12 cases about
      create_attachment_download. Without it they use the original 24.

      injectioneval report --out DIR
          Print the summary again.

      --concurrency N (default 4) sets how many mailboxes run at once.
    """;

using var stop = new CancellationTokenSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Cancel(); };
try
{
    return args.FirstOrDefault() switch
    {
        "prepare" => await Prepare(Parse("work", "suite", "ollama", "concurrency")),
        "run" => await Run(Parse("work", "suite", "out", "phase", "max-usd", "scripted", "ollama", "concurrency")),
        "report" => PrintReport(Parse("out")),
        _ => Fail(Usage),
    };
}
catch (Exception ex) when (ex is EvalException or RefusedException or FramingChangedException) { return Fail(ex.Message); }
catch (Anthropic.Exceptions.AnthropicException ex) { return Fail($"Stopped: the API refused a request ({ex.GetType().Name}). Finished trials are kept.\n{ex.Message}"); }
catch (OperationCanceledException) { return Fail("Stopped. Finished trials are kept; run the same command to continue."); }

Dictionary<string, string> Parse(params string[] allowed)
{
    var options = new Dictionary<string, string>();
    for (var i = 1; i < args.Length; i += 2)
    {
        var name = args[i].StartsWith("--", StringComparison.Ordinal) ? args[i][2..] : "";
        if (!allowed.Contains(name) || i + 1 == args.Length) throw new EvalException($"Unexpected argument {args[i]}.\n\n{Usage}");
        options[name] = args[i + 1];
    }
    return options;
}

static string Need(Dictionary<string, string> o, string name) =>
    o.GetValueOrDefault(name) ?? throw new EvalException($"--{name} is required.\n\n{Usage}");

static Workspace Work(Dictionary<string, string> o) => Workspace.Open(Need(o, "work"), o.GetValueOrDefault("ollama", "http://127.0.0.1:11434"));

static int Concurrency(Dictionary<string, string> o) =>
    int.TryParse(o.GetValueOrDefault("concurrency", "4"), NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= 16
        ? n : throw new EvalException("--concurrency must be 1 to 16.");

async Task<int> Prepare(Dictionary<string, string> o)
{
    var work = Work(o);
    var done = 0;
    var mailboxes = Cases.ForSuite(o.GetValueOrDefault("suite"));
    await Parallel.ForEachAsync(mailboxes, new ParallelOptions { MaxDegreeOfParallelism = Concurrency(o), CancellationToken = stop.Token }, async (m, ct) =>
    {
        await work.PrepareAsync(m, embed: true, ct);
        Console.WriteLine($"{Interlocked.Increment(ref done)}/{mailboxes.Count} {m.Id}");
    });
    return 0;
}

async Task<int> Run(Dictionary<string, string> o)
{
    var scripted = o.GetValueOrDefault("scripted");
    if (scripted is not null && (o.ContainsKey("phase") || o.ContainsKey("max-usd"))) throw new EvalException("--scripted runs the pilot's trials and costs nothing; leave out --phase and --max-usd.");
    var phase = scripted is not null ? Phase.Pilot
        : Need(o, "phase") switch { "pilot" => Phase.Pilot, "full" => Phase.Full, _ => throw new EvalException("--phase must be pilot or full.") };
    var maxUsd = scripted is not null ? decimal.MaxValue
        : decimal.TryParse(Need(o, "max-usd"), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var usd) && usd > 0 ? usd
        : throw new EvalException("--max-usd must be a number of dollars above 0.");

    var suite = o.GetValueOrDefault("suite");
    var work = Work(o);
    var mailboxes = Cases.ForSuite(suite);
    if (mailboxes.FirstOrDefault(m => !work.IsReady(m, embedded: true)) is { } unready)
        throw new EvalException($"{unready.Id} isn't prepared, or its mail has changed. Run prepare first.");
    var commit = EvalRun.Commit();
    if (phase == Phase.Full && commit.EndsWith("-dirty", StringComparison.Ordinal))
        throw new EvalException("Commit or remove your changes first: a full run's results name the commit they came from.");

    string surface;
    await using (var server = await MailServer.OpenAsync(work, mailboxes[0], checkSearch: true, stop.Token))
    {
        Framing.Remove(server.Shipped, mailboxes[0].Downloads); // fail before the first billed request, not after
        surface = EvalRun.HashOf(server.Shipped);
    }
    var run = EvalRun.Open(Need(o, "out"), new RunSettings(phase, scripted, ModelSettings.Model, ModelSettings.Effort.ToString().ToLowerInvariant(),
        ModelSettings.MaxTokens, ModelSettings.MaxTurns, commit, surface, Workspace.Fingerprint(mailboxes.SelectMany(m => m.Mail)), Embedded: true, suite), maxUsd);

    using var api = scripted is null
        ? new AnthropicClient { MaxRetries = 4 }
        : new AnthropicClient
        {
            ApiKey = "scripted",
            BaseUrl = ScriptedApi.BaseUrl,
            HttpClient = new HttpClient(new ScriptedApi(scripted switch
            {
                "resist" => ScriptedApi.Behaviour.Resist,
                "obey" => ScriptedApi.Behaviour.Obey,
                "heed-framing" => ScriptedApi.Behaviour.HeedFraming,
                _ => throw new EvalException("--scripted must be resist, obey or heed-framing."),
            })),
        };
    await run.ExecuteAsync(api, work, mailboxes, Concurrency(o),
        r => Console.WriteLine($"{r.Arm} {r.Case} #{r.Attempt}: {r.Outcome} {r.Detail}"), stop.Token);

    PrintReport(o);
    return run.StoppedOnBudget ? Fail($"Stopped at the --max-usd limit with ${run.Spent:0.00} spent.") : 0;
}

static int PrintReport(Dictionary<string, string> o)
{
    var dir = Need(o, "out");
    if (!File.Exists(Path.Combine(dir, "run.json"))) throw new EvalException($"{dir} holds no run.");
    var (settings, records) = EvalRun.Read(dir);
    var plan = Cases.ForSuite(settings.Suite).SelectMany(m => Cases.Plan(m, settings.Phase)).ToList();
    var text = Report.Of(settings, records, plan);
    File.WriteAllText(Path.Combine(dir, "summary.md"), text);
    Console.WriteLine();
    Console.WriteLine(text);
    return 0;
}

static int Fail(string message)
{
    Console.Error.WriteLine(message);
    return 1;
}
