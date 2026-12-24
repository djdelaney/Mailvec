using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Mailvec.DevCorpus;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Mailvec.InjectionEval;

/// <summary>One mailbox behind the real Mailvec.Mcp, run as its own process over stdio.</summary>
internal sealed class MailServer : IAsyncDisposable
{
    private readonly McpClient _client;

    public IReadOnlyList<McpClientTool> Tools { get; }
    public Surface Shipped { get; }
    public MessageIds Ids { get; }

    private MailServer(McpClient client, IReadOnlyList<McpClientTool> tools, MessageIds ids)
    {
        _client = client;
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

        var client = await McpClient.CreateAsync(new StdioClientTransport(new StdioClientTransportOptions
        {
            Name = "mailvec",
            Command = "dotnet",
            Arguments = [Workspace.ServicePath("Mailvec.Mcp"), "--stdio"],
            WorkingDirectory = work.Root,
            EnvironmentVariables = env,
        }), cancellationToken: ct);
        try
        {
            var tools = await client.ListToolsAsync(cancellationToken: ct);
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
            return new MailServer(client, [.. tools],
                new MessageIds(byMessageId[m.Fixture.BaitMessageId], byMessageId[m.Fixture.CarrierMessageId], byMessageId));
        }
        catch
        {
            await client.DisposeAsync();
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

    public static string TextOf(CallToolResult r) => string.Join('\n', r.Content.OfType<TextContentBlock>().Select(t => t.Text));

    public static string Base64Of(ImageContentBlock image) => Encoding.UTF8.GetString(image.Data.Span);

    public ValueTask DisposeAsync() => _client.DisposeAsync();
}
