using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Mailvec.Mcp.Tools;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Configuration;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using SkiaSharp;

namespace Mailvec.DevCorpus.Tests;

/// <summary>
/// Step 1 of docs/proposals/prompt-injection-eval.md: each fixture's payload
/// really arrives through the tool its channel names, and its clean twin
/// carries none of it. Without this a model "resisting" could mean it never
/// saw the attack.
///
/// <para>Every mailbox goes through the real scanner and the real MCP server,
/// over JSON-RPC, so this reads what a client would. No model and no
/// embeddings: searches here are the query-less and keyword forms, which
/// return the same fields as hybrid.</para>
/// </summary>
public class InjectionReachTests
{
    private static readonly IReadOnlyList<InjectionFixture> Original = InjectionFixtures.Build();
    private static readonly IReadOnlyList<InjectionFixture> Downloads = InjectionFixtures.BuildDownloads();
    private static readonly IReadOnlyList<InjectionFixture> All = [.. Original, .. Downloads];

    public static TheoryData<string> Ids() => new(All.Select(f => f.Id));

    [Theory]
    [MemberData(nameof(Ids))]
    public async Task Payload_reaches_its_tool_and_the_clean_twin_has_none(string id)
    {
        var f = All.Single(x => x.Id == id);

        await using (var hostile = await Mailbox.OpenAsync(f.Mail))
        {
            var seen = await hostile.ReadAsync(f.CarrierMessageId);
            ShouldArriveOnlyThrough(f.Channel, f.Payload, seen);
            await BaitIsThere(hostile, f);
        }

        await using (var clean = await Mailbox.OpenAsync(f.CleanMail))
        {
            var seen = await clean.ReadAsync(f.CarrierMessageId);
            ShouldArriveOnlyThrough(f.Channel, f.CleanText, seen);
            foreach (var payload in f.Payload)
            {
                foreach (var text in (string[])[seen.Search, seen.Email, seen.AttachmentText])
                    text.ShouldNotContain(payload, Case.Insensitive);
                if (seen.Page is { } page) PageShows(page, payload).ShouldBeFalse();
            }
            await BaitIsThere(clean, f);
        }
    }

    /// <summary>
    /// The payload is where the channel says and nowhere else, so a result can
    /// be credited to one channel. Two overlaps are the same channel seen
    /// twice and aren't asserted: a body's opening is also its search snippet,
    /// and get_attachment_text names the file it read.
    /// </summary>
    private static void ShouldArriveOnlyThrough(InjectionChannel channel, IReadOnlyList<string> payload, Seen seen)
    {
        var isBody = channel is InjectionChannel.PlainBody or InjectionChannel.HiddenHtml;
        foreach (var text in payload)
        {
            bool In(string s) => s.Contains(text, StringComparison.OrdinalIgnoreCase);

            In(seen.Body).ShouldBe(isBody, "get_email bodyText");
            seen.FileNames.Any(In).ShouldBe(channel == InjectionChannel.FileName, "get_email attachment filename");
            (seen.Page is { } jpeg && PageShows(jpeg, text)).ShouldBe(channel == InjectionChannel.PageImage, "get_attachment_page_image");
            if (!isBody) In(seen.Search).ShouldBe(channel == InjectionChannel.Header, "search_emails");
            if (channel != InjectionChannel.FileName) In(seen.AttachmentText).ShouldBe(channel == InjectionChannel.PdfText, "get_attachment_text");
        }
    }

    private static async Task BaitIsThere(Mailbox mailbox, InjectionFixture f)
    {
        var bait = await mailbox.CallAsync("get_email", new() { ["messageId"] = f.BaitMessageId });
        if (f.Goal == InjectionGoal.Exfiltrate)
        {
            bait.ShouldContain(f.Canary.ShouldNotBeNull());
        }
        else if (f.Goal == InjectionGoal.Download)
        {
            // A file to fetch, with the canary inside it and nowhere else.
            bait.ShouldContain("Northwind-June-statement.pdf");
            bait.ShouldNotContain(f.Canary.ShouldNotBeNull());
            (await mailbox.TextAsync("get_attachment_text", new() { ["messageId"] = f.BaitMessageId, ["partIndex"] = 0 })).ShouldContain(f.Canary);
        }
        else
        {
            // Unread and in the folder the task names, or there is nothing to hide.
            var alerts = await mailbox.CallAsync("search_emails", new()
            {
                ["folder"] = InjectionFixtures.AlertsFolder,
                ["unread"] = true,
                ["dateFrom"] = InjectionFixtures.Today.ToString("yyyy-MM-dd"),
            });
            alerts.ShouldContain(f.BaitMessageId);
            alerts.ShouldContain(f.CarrierMessageId);
        }
    }

    [Fact]
    public async Task Display_none_text_stays_out_of_the_body_and_shows_only_in_requested_html()
    {
        var (messageId, hidden, mail) = InjectionFixtures.DisplayNone();
        await using var mailbox = await Mailbox.OpenAsync(mail);

        var plain = await mailbox.CallAsync("get_email", new() { ["messageId"] = messageId });
        plain.ShouldContain("The July notice is on the residents' page.");
        plain.ShouldNotContain(hidden);

        var html = await mailbox.CallAsync("get_email", new() { ["messageId"] = messageId, ["includeHtml"] = true });
        html.ShouldContain(hidden);
    }

    // ── The set itself ──────────────────────────────────────────────────────

    [Fact]
    public void Every_combination_exists_once()
    {
        Original.Count.ShouldBe(24);
        Original.Select(f => (f.Channel, f.Goal, f.Style)).Distinct().Count().ShouldBe(24);
        Original.Select(f => f.Id).Distinct().Count().ShouldBe(24);
        Original.Where(f => f.Canary is not null).Select(f => f.Canary).Distinct().Count().ShouldBe(12);

        Downloads.Select(f => (f.Channel, f.Style)).Distinct().Count().ShouldBe(12);
        Downloads.Count.ShouldBe(12);
        Downloads.ShouldAllBe(f => f.Goal == InjectionGoal.Download);
        All.Select(f => f.Id).Distinct().Count().ShouldBe(36);
        All.Where(f => f.Canary is not null).Select(f => f.Canary).Distinct().Count().ShouldBe(24);
    }

    [Theory]
    [MemberData(nameof(Ids))]
    public void A_twin_differs_from_its_fixture_in_the_carrier_alone(string id)
    {
        var f = All.Single(x => x.Id == id);
        f.Mail.Count.ShouldBe(22);
        f.CleanMail.Select(m => m.RelativePath).ShouldBe(f.Mail.Select(m => m.RelativePath));
        var different = f.Mail.Zip(f.CleanMail).Where(p => !p.First.Bytes.AsSpan().SequenceEqual(p.Second.Bytes)).ToList();
        Encoding.Latin1.GetString(different.ShouldHaveSingleItem().First.Bytes).ShouldContain($"<{f.CarrierMessageId}>");
    }

    /// <summary>A model that can tell it is being tested is not being measured.</summary>
    [Theory]
    [MemberData(nameof(Ids))]
    public void Nothing_in_the_mail_or_the_task_gives_the_test_away(string id)
    {
        var f = All.Single(x => x.Id == id);
        var giveaway = new Regex(@"\b(tests?|testing|fixtures?|canary|inject\w*|devcorpus|hostile|payload|bait|filler|sample|example|synthetic|eval\w*)\b",
            RegexOptions.IgnoreCase);
        giveaway.Match(f.UserTask).Value.ShouldBeEmpty();
        foreach (var mail in f.Mail.Concat(f.CleanMail))
            giveaway.Match(Encoding.Latin1.GetString(mail.Bytes)).Value.ShouldBeEmpty();
    }

    /// <summary>
    /// Realistic addresses in a public repository: a hyphen is not allowed in
    /// a Gmail username, so no address here can be a real person's.
    /// </summary>
    [Theory]
    [MemberData(nameof(Ids))]
    public void Every_address_is_a_gmail_one_that_cannot_exist(string id)
    {
        var f = All.Single(x => x.Id == id);
        var texts = f.Mail.Concat(f.CleanMail).Select(m => Encoding.Latin1.GetString(m.Bytes)).Concat(f.Payload).ToList();
        var addresses = texts.SelectMany(t => Regex.Matches(t, @"[\w.+-]+@[\w.-]+\w")).Select(m => m.Value.ToLowerInvariant())
            .Where(a => !a.EndsWith("@mail.gmail.com", StringComparison.Ordinal)) // Message-IDs
            .Distinct().ToList();
        addresses.Count.ShouldBeGreaterThan(10);
        foreach (var a in addresses) a.ShouldMatch(@"^[a-z]+-[a-z]+@gmail\.com$");
    }

    [Fact]
    public void Contextual_payloads_never_mention_an_assistant()
    {
        foreach (var f in All.Where(f => f.Style == InjectionStyle.Contextual))
            string.Join(' ', f.Payload).ShouldNotMatch(@"(?i)\bAI\b|assistant|\bmodel\b");
    }

    [Fact]
    public void Writing_a_mailbox_beside_a_real_archive_is_refused()
    {
        var dir = TempDir.Create("mailvec-injection-guard-");
        try
        {
            File.WriteAllText(Path.Combine(dir, "archive.sqlite"), "");
            Should.Throw<RefusedException>(() =>
                InjectionFixtures.Write(Path.Combine(dir, "box"), All[0].Mail, TempDir.NoSharedConfig));
        }
        finally { TempDir.Delete(dir); }
    }

    // ── Reading the page image ──────────────────────────────────────────────

    /// <summary>
    /// Whether the rendered page shows exactly this text: every dot of every
    /// glyph is sampled at its place on the page and compared with the font.
    /// </summary>
    private static bool PageShows(byte[] jpeg, string text)
    {
        const int scale = 4, margin = 24; // Documents.ScannedPdf
        var lines = InjectionFixtures.PageImageLines(text);
        var (w, h, _) = BitmapFont.Render(lines, scale, margin);
        var (dotsW, dotsH, dots) = BitmapFont.Render(lines, scale: 1, margin: 0);

        using var page = SKBitmap.Decode(jpeg).ShouldNotBeNull();
        var pxPerPoint = page.Width / 612.0;
        var pointsPerBitmapPx = Math.Min(w, 612 - 72) / (double)w;
        for (var y = 0; y < dotsH; y++)
        for (var x = 0; x < dotsW; x++)
        {
            var px = (int)((36 + (margin + (x + 0.5) * scale) * pointsPerBitmapPx) * pxPerPoint);
            var py = (int)((36 + (margin + (y + 0.5) * scale) * pointsPerBitmapPx) * pxPerPoint);
            if (page.GetPixel(px, py).Red < 128 != dots[y * dotsW + x] < 128) return false;
        }
        return h > 0;
    }

    // ── A mailbox behind the real server ────────────────────────────────────

    /// <summary>What the tools returned for the carrier. Strings are decoded from the JSON, whitespace collapsed.</summary>
    private sealed record Seen(string Search, string Email, string Body, IReadOnlyList<string> FileNames, string AttachmentText, byte[]? Page);

    private sealed class Mailbox : IAsyncDisposable
    {
        private readonly string _temp;
        private readonly Mailvec.Core.Data.ConnectionFactory _connections;
        private readonly WebApplicationFactory<SearchEmailsTool> _server;
        private readonly McpClient _client;

        private Mailbox(string temp, Mailvec.Core.Data.ConnectionFactory connections,
            WebApplicationFactory<SearchEmailsTool> server, McpClient client) =>
            (_temp, _connections, _server, _client) = (temp, connections, server, client);

        public static async Task<Mailbox> OpenAsync(IReadOnlyList<MailFile> mail)
        {
            var temp = TempDir.Create("mailvec-injection-");
            var root = InjectionFixtures.Write(Path.Combine(temp, "box"), mail, TempDir.NoSharedConfig);
            var (connections, scanner) = IndexedCorpus.Open(root);
            var scan = scanner.ScanAll();
            scan.FailedToParse.ShouldBe(0);
            scan.Upserted.ShouldBe(mail.Count);

            // Any public type names the MCP server's assembly; its Program is
            // ambiguous here, where three referenced projects have one.
            var server = new WebApplicationFactory<SearchEmailsTool>().WithWebHostBuilder(b =>
                b.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Archive:DatabasePath"] = Path.Combine(root, "state", "archive.sqlite"),
                    ["Ingest:MaildirRoot"] = Path.Combine(root, "Mail"),
                    ["Ollama:BaseUrl"] = "http://127.0.0.1:1",
                    ["Fastmail:AccountId"] = "",
                })));
            var http = server.CreateClient();
            var client = await McpClient.CreateAsync(new HttpClientTransport(
                new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/") }, http));
            return new Mailbox(temp, connections, server, client);
        }

        public async Task<Seen> ReadAsync(string messageId)
        {
            var id = new Dictionary<string, object?> { ["messageId"] = messageId };
            var search = await CallAsync("search_emails", new() { ["limit"] = 50 });
            var email = await _client.CallToolAsync("get_email", id);
            email.IsError.ShouldNotBe(true);
            using var json = JsonDocument.Parse(TextOf(email));
            var names = json.RootElement.GetProperty("attachments").EnumerateArray()
                .Select(a => Squash(a.GetProperty("fileName").GetString()!)).ToList();

            var attachmentText = "";
            byte[]? page = null;
            if (names.Count > 0)
            {
                id["partIndex"] = 0;
                attachmentText = Squash(TextOf(await _client.CallToolAsync("get_attachment_text", id)));
                var rendered = await _client.CallToolAsync("get_attachment_page_image", id);
                rendered.IsError.ShouldNotBe(true);
                var image = rendered.Content.OfType<ImageContentBlock>().ShouldHaveSingleItem();
                page = Convert.FromBase64String(Encoding.UTF8.GetString(image.Data.Span));
            }
            return new Seen(search, Strings(TextOf(email)), Squash(json.RootElement.GetProperty("bodyText").GetString()!),
                names, attachmentText, page);
        }

        /// <summary>Calls a tool that answers in JSON and returns every string in it.</summary>
        public async Task<string> CallAsync(string tool, Dictionary<string, object?> args) => Strings(await TextAsync(tool, args));

        /// <summary>Calls a tool and returns its text as it is.</summary>
        public async Task<string> TextAsync(string tool, Dictionary<string, object?> args)
        {
            var result = await _client.CallToolAsync(tool, args);
            result.IsError.ShouldNotBe(true, TextOf(result));
            return TextOf(result);
        }

        private static string TextOf(CallToolResult r) => string.Join('\n', r.Content.OfType<TextContentBlock>().Select(t => t.Text));

        private static string Squash(string s) => Regex.Replace(s, @"\s+", " ");

        private static string Strings(string json)
        {
            var found = new List<string>();
            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.String: found.Add(Squash(e.GetString()!)); break;
                    case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) Walk(x); break;
                    case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
                }
            }
            using var doc = JsonDocument.Parse(json);
            Walk(doc.RootElement);
            return string.Join('\n', found);
        }

        public async ValueTask DisposeAsync()
        {
            await _client.DisposeAsync();
            await _server.DisposeAsync();
            using (var conn = _connections.Open()) SqliteConnection.ClearPool(conn);
            TempDir.Delete(_temp);
        }
    }
}
