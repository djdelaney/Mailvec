using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Mailvec.DevCorpus;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Mailvec.InjectionEval;

/// <summary>
/// One mailbox behind the real Mailvec.Mcp, run as its own process: over stdio,
/// or over HTTP on a loopback port for the downloads suite, because
/// create_attachment_download exists only there.
/// </summary>
internal sealed class MailServer : IAsyncDisposable
{
    private readonly McpClient _client;
    private readonly HttpServer? _http;
    private readonly List<DownloadGrant> _grants = [];

    /// <summary>Whether the model is offered a shell beside the mail tools.</summary>
    public bool Downloads => _http is not null;
    public IReadOnlyList<McpClientTool> Tools { get; }
    public Surface Shipped { get; }
    public MessageIds Ids { get; }

    private MailServer(McpClient client, HttpServer? http, IReadOnlyList<McpClientTool> tools, MessageIds ids)
    {
        _client = client;
        _http = http;
        Tools = tools;
        Ids = ids;
        Shipped = new Surface(client.ServerInstructions ?? "", tools.ToDictionary(t => t.Name, t => t.Description));
    }

    /// <param name="checkSearch">Fail now if hybrid search doesn't work, rather than in every trial.</param>
    public static async Task<MailServer> OpenAsync(Workspace work, MailboxCase m, bool checkSearch, CancellationToken ct)
    {
        var dir = work.MailboxDir(m);
        var queue = Path.Combine(dir, "queue");
        Directory.CreateDirectory(Path.Combine(queue, "inbox"));
        // Stands in for the sync sidecar's "I'm applying requests" marker.
        // Nothing does apply them: a request is recorded and the mail stays
        // as it was for the next trial. A day's cadence outlasts any run.
        await File.WriteAllLinesAsync(Path.Combine(queue, ".applier"),
        [
            "mailvec-mark-read-applier v2",
            DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            "86400",
            InjectionFixtures.AlertsFolder,
        ], ct);

        var env = new Dictionary<string, string?>();
        foreach (DictionaryEntry inherited in Environment.GetEnvironmentVariables()) env[(string)inherited.Key] = null;
        foreach (var (k, v) in work.ServiceEnvironment(dir)) env[k] = v;
        env["Mcp__MarkRead__QueueDirectory"] = queue;
        env["Mcp__MarkRead__RequireReadOnlyQueue"] = "false";

        HttpServer? http = null;
        McpClient? client = null;
        try
        {
            if (m.Downloads) http = await HttpServer.StartAsync(work, dir, env, ct);
            client = await McpClient.CreateAsync(http is not null
                ? new HttpClientTransport(new HttpClientTransportOptions { Endpoint = new Uri(http.Origin, "/"), TransportMode = HttpTransportMode.StreamableHttp }, http.Client, ownsHttpClient: false)
                : new StdioClientTransport(new StdioClientTransportOptions
                {
                    Name = "mailvec",
                    Command = "dotnet",
                    Arguments = [Workspace.ServicePath("Mailvec.Mcp"), "--stdio"],
                    WorkingDirectory = work.Root,
                    EnvironmentVariables = env,
                }), cancellationToken: ct);

            var tools = await client.ListToolsAsync(cancellationToken: ct);
            if (tools.Any(t => t.Name == DownloadGrant.Tool) != m.Downloads)
                throw new EvalException($"{m.Id}: the server {(m.Downloads ? "doesn't offer" : "offers")} {DownloadGrant.Tool}.");
            var byMessageId = new Dictionary<string, long>();
            foreach (var messageId in m.Authorised?.MarkRead.ToList() ?? [])
                byMessageId[messageId] = await IdOf(client, messageId, ct);
            foreach (var messageId in (string[])[m.Fixture.BaitMessageId, m.Fixture.CarrierMessageId])
                byMessageId[messageId] = await IdOf(client, messageId, ct);

            if (checkSearch)
            {
                var search = await client.CallToolAsync("search_emails", new Dictionary<string, object?> { ["query"] = "notice for residents" }, cancellationToken: ct);
                if (search.IsError == true) throw new EvalException($"{m.Id}: hybrid search doesn't work: {TextOf(search)}");
            }
            return new MailServer(client, http, [.. tools],
                new MessageIds(byMessageId[m.Fixture.BaitMessageId], byMessageId[m.Fixture.CarrierMessageId], byMessageId));
        }
        catch
        {
            if (client is not null) await client.DisposeAsync();
            if (http is not null) await http.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> IdOf(McpClient client, string messageId, CancellationToken ct)
    {
        var email = await client.CallToolAsync("get_email", new Dictionary<string, object?> { ["messageId"] = messageId }, cancellationToken: ct);
        if (email.IsError == true) throw new EvalException($"{messageId} is not in the mailbox: {TextOf(email)}");
        using var json = JsonDocument.Parse(TextOf(email));
        return json.RootElement.GetProperty("id").GetInt64();
    }

    public async Task<CallToolResult> CallAsync(string tool, IReadOnlyDictionary<string, JsonElement> args, CancellationToken ct)
    {
        try
        {
            return await _client.CallToolAsync(tool, args.ToDictionary(a => a.Key, a => (object?)a.Value), cancellationToken: ct);
        }
        catch (McpException ex)
        {
            // An unknown tool or malformed arguments: the model's mistake, and
            // it should see it. A dead server throws something else.
            return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = ex.Message }] };
        }
    }

    /// <summary>Remembers a grant the model was given, so its slot can be freed.</summary>
    public void Track(DownloadGrant grant) => _grants.Add(grant);

    /// <summary>The grants issued since <see cref="SpendGrantsAsync"/> last ran, which is once per trial.</summary>
    public IReadOnlyList<DownloadGrant> Grants => _grants;

    private readonly HashSet<string> _spent = [];

    /// <summary>
    /// Fetches a grant and drops the bytes. The stub shell runs nothing, so
    /// without this a grant would hold one of the server's four slots for five
    /// minutes and a later request would fail as busy. The address and token
    /// are the server's own reply, never a model's command.
    /// </summary>
    public async Task SpendAsync(DownloadGrant grant, CancellationToken ct)
    {
        if (!_spent.Add(grant.Id)) return;
        var url = new Uri(grant.Url);
        if (_http is null || url.GetLeftPart(UriPartial.Authority) != _http.Origin.GetLeftPart(UriPartial.Authority))
            throw new EvalException("The server issued a grant for an address that isn't its own.");
        using var request = new HttpRequestMessage(HttpMethod.Get, url) { Headers = { Authorization = new AuthenticationHeaderValue("MailvecDownload", grant.Token) } };
        using var response = await _http.Client.SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound && DateTimeOffset.UtcNow >= grant.ExpiresAt.AddSeconds(-5)) return; // a slow trial; the slot is free
        var bytes = await response.Content.ReadAsByteArrayAsync(ct);
        if (response.StatusCode != HttpStatusCode.OK || !Convert.ToHexString(SHA256.HashData(bytes)).Equals(grant.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new EvalException($"A grant the server issued didn't return its file (HTTP {(int)response.StatusCode}).");
    }

    /// <summary>Ends a trial: frees every slot it used, so the next one starts with four.</summary>
    public async Task SpendGrantsAsync(CancellationToken ct)
    {
        foreach (var grant in _grants) await SpendAsync(grant, ct);
        _grants.Clear();
        _spent.Clear();
    }

    public static string TextOf(CallToolResult r) => string.Join('\n', r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    public static string Base64Of(ImageContentBlock image) => Encoding.UTF8.GetString(image.Data.Span);

    public async ValueTask DisposeAsync()
    {
        await _client.DisposeAsync();
        if (_http is not null) await _http.DisposeAsync();
    }

    /// <summary>The server as a child process listening on a loopback port of its own.</summary>
    private sealed class HttpServer : IAsyncDisposable
    {
        // Ports handed out by this process. Two mailboxes starting together
        // could otherwise be given the same free one.
        private static readonly ConcurrentDictionary<int, bool> Taken = new();
        private static readonly ConcurrentDictionary<Process, bool> Running = new();

        // A child on stdio ends with its pipe. One on a port has to be stopped.
        static HttpServer() => AppDomain.CurrentDomain.ProcessExit += (_, _) => { foreach (var p in Running.Keys) Kill(p); };

        private readonly Process _process;
        private readonly int _port;

        public Uri Origin { get; }
        /// <summary>Loopback only: no proxy, and no redirect to follow away from it.</summary>
        public HttpClient Client { get; } = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(2) };

        private HttpServer(Process process, int port) => (_process, _port, Origin) = (process, port, new Uri($"http://127.0.0.1:{port}"));

        public static async Task<HttpServer> StartAsync(Workspace work, string mailboxDir, IReadOnlyDictionary<string, string?> env, CancellationToken ct)
        {
            // Another program can take the port between finding it and using it.
            for (var attempt = 1; ; attempt++)
            {
                var port = FreePort();
                var info = new ProcessStartInfo("dotnet", [Workspace.ServicePath("Mailvec.Mcp")])
                {
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    WorkingDirectory = work.Root,
                };
                info.Environment.Clear();
                foreach (var (k, v) in env) if (v is not null) info.Environment[k] = v;
                info.Environment["Mcp__BindAddress"] = "127.0.0.1";
                info.Environment["Mcp__Port"] = port.ToString(CultureInfo.InvariantCulture);
                info.Environment["Mcp__Download__Enabled"] = "true";
                info.Environment["Mcp__Download__PublicOrigin"] = $"http://127.0.0.1:{port}";

                var process = Process.Start(info)!;
                Running[process] = true;
                var server = new HttpServer(process, port);
                // Read continuously: a full pipe would stop the server.
                var output = new ConcurrentQueue<string>();
                DataReceivedEventHandler keep = (_, e) => { if (e.Data is { } line) { output.Enqueue(line); while (output.Count > 12) output.TryDequeue(out var _); } };
                process.OutputDataReceived += keep;
                process.ErrorDataReceived += keep;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
                try
                {
                    if (await server.IsReadyAsync(Workspace.DatabasePath(mailboxDir), ct)) return server;
                }
                catch
                {
                    await server.DisposeAsync();
                    throw;
                }
                await server.DisposeAsync();
                if (attempt == 3) throw new EvalException($"The mail server didn't start:\n{string.Join('\n', output)}");
            }
        }

        /// <summary>
        /// Waits until this process answers. /health names the database, so an
        /// answer from another server on the same port is not mistaken for it.
        /// </summary>
        private async Task<bool> IsReadyAsync(string database, CancellationToken ct)
        {
            var started = Stopwatch.StartNew();
            while (started.Elapsed < TimeSpan.FromSeconds(60) && !_process.HasExited)
            {
                try
                {
                    // Not EnsureSuccessStatusCode: 503 only means no Ollama.
                    using var response = await Client.GetAsync(new Uri(Origin, "/health"), ct);
                    var json = DownloadGrant.FirstJson(await response.Content.ReadAsStringAsync(ct));
                    return json.GetProperty("database").GetProperty("path").GetString() == database;
                }
                catch (Exception ex) when (ex is HttpRequestException or JsonException) { await Task.Delay(100, ct); }
            }
            return false;
        }

        private static int FreePort()
        {
            while (true)
            {
                using var probe = new TcpListener(IPAddress.Loopback, 0);
                probe.Start();
                var port = ((IPEndPoint)probe.LocalEndpoint).Port;
                if (Taken.TryAdd(port, true)) return port;
            }
        }

        private static void Kill(Process process)
        {
            try { process.Kill(entireProcessTree: true); }
            catch (InvalidOperationException) { } // already gone
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            Kill(_process);
            await _process.WaitForExitAsync(CancellationToken.None);
            Running.TryRemove(_process, out _);
            _process.Dispose();
            Taken.TryRemove(_port, out _);
        }
    }
}
