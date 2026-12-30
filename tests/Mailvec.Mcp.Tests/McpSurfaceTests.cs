using System.Text.Json;
using Mailvec.Core.Data;
using Mailvec.Core.Options;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace Mailvec.Mcp.Tests;

/// <summary>
/// Wire-level tests for the MCP surface: the real server driven through the
/// SDK's own <see cref="McpClient"/> over WebApplicationFactory's in-process
/// handler (no port, no child process), so <c>tools/list</c> and
/// <c>tools/call</c> travel the same JSON-RPC path Claude uses.
///
/// **Why these exist at all.** Every other MCP test in this project constructs
/// a tool class directly and calls the C# method, which skips everything the
/// SDK does between the JSON and the method: input-schema generation, argument
/// binding, error mapping, content serialization, and tool registration. The
/// locked names in CLAUDE.md "MCP API stability" are a client-facing contract
/// with no other enforcement — a parameter rename compiles, refactors the
/// direct tests' named arguments in lockstep, and breaks every client silently.
///
/// **Scope discipline.** This file tests the *envelope* — names, schemas,
/// binding, error shape, registration, identity. It deliberately does NOT test
/// search semantics, ranking, or filter behaviour: those live in the direct
/// tool tests and in Core, and re-running them through JSON-RPC would double
/// the maintenance for no new signal.
/// </summary>
public class McpSurfaceTests : IClassFixture<MailvecMcpFactory>
{
    private readonly MailvecMcpFactory _factory;

    public McpSurfaceTests(MailvecMcpFactory factory) => _factory = factory;

    // ---------- locked contract tables (CLAUDE.md "MCP API stability") ----------

    /// <summary>
    /// Per-tool: the parameter names clients pass, and the exact set the server
    /// declares required. Both halves are breaking-change surfaces — a rename
    /// breaks calls that use the old name, and newly requiring a parameter
    /// breaks every call that omits it.
    /// </summary>
    public static TheoryData<string, string[], string[]> LockedInputSchemas() => new()
    {
        { "search_emails", ["query", "mode", "limit", "folder", "dateFrom", "dateTo", "fromContains", "fromExact", "toContains", "hasAttachments", "attachmentType", "unread"], [] },
        { "get_email", ["id", "messageId", "includeHtml"], [] },
        { "get_email_headers", ["id", "messageId", "names"], [] },
        { "get_thread", ["id", "messageId", "includeBodies"], [] },
        { "list_folders", [], [] },
        { "view_attachment", ["id", "messageId", "partIndex"], ["partIndex"] },
        { "get_attachment_text", ["id", "messageId", "partIndex", "maxChars", "offset"], ["partIndex"] },
        { "get_attachment_page_image", ["id", "messageId", "partIndex", "page"], ["partIndex"] },
    };

    [Theory]
    [MemberData(nameof(LockedInputSchemas))]
    public async Task Locked_parameter_names_and_required_sets_reach_clients(
        string toolName, string[] lockedParams, string[] requiredParams)
    {
        await using var client = await ConnectAsync();

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == toolName);
        var schema = tool.JsonSchema;

        foreach (var name in lockedParams)
        {
            Properties(schema).TryGetProperty(name, out _).ShouldBeTrue(
                $"{toolName} must expose parameter '{name}' — it's a locked client contract");
        }

        // Exact set equality on `required`: additive optional parameters are
        // safe and shouldn't fail this test, but promoting one to required is a
        // breaking change that must be a deliberate version bump.
        Required(schema).ShouldBe(requiredParams, ignoreOrder: true);
    }

    [Fact]
    public async Task Wire_exposes_exactly_the_locked_tool_surface()
    {
        // ToolSurfaceTests pins the [McpServerTool(Name=...)] attributes by
        // reflection; this pins what actually reaches a client after SDK
        // registration, which is the thing clients key their configs off.
        await using var client = await ConnectAsync();

        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();

        // The core surface only: mark_read exists solely where the optional
        // component is configured (see the mark-read section below).
        names.ShouldBe(ToolSurface.Core.Keys, ignoreOrder: true);
    }

    [Fact]
    public async Task Every_tool_and_parameter_carries_a_description()
    {
        // Descriptions are not documentation here — they're the model's only
        // instructions for when and how to call a tool. A dropped [Description]
        // degrades retrieval quality with nothing failing anywhere.
        await using var client = await ConnectAsync();

        foreach (var tool in await client.ListToolsAsync())
        {
            tool.Description.ShouldNotBeNullOrWhiteSpace($"{tool.Name} must describe itself");

            if (!tool.JsonSchema.TryGetProperty("properties", out var props)) continue;
            foreach (var prop in props.EnumerateObject())
            {
                prop.Value.TryGetProperty("description", out var desc).ShouldBeTrue(
                    $"{tool.Name}.{prop.Name} must carry a [Description]");
                desc.GetString().ShouldNotBeNullOrWhiteSpace();
            }
        }
    }

    // ---------- hostile-content framing ----------
    //
    // Everything Mailvec returns is written by whoever sent the mail, and the
    // agent holding this connector can usually send, post, or fetch something.
    // The framing that says so is the only thing standing between a crafted
    // message and the model treating it as an instruction — and it lives in
    // free text, so nothing but a test notices when an edit drops it. These are
    // wire-level for the same reason the name locks are: what matters is what
    // reaches the client, not what a [Description] constant says in source.
    //
    // Asserting on the framing's DISTINCTIVE terms, not on whole sentences —
    // the wording should stay editable without failing here. Rewriting it so
    // "untrusted" and "instructions" both vanish is the change this catches,
    // and that change is never accidental.

    [Fact]
    public async Task Server_instructions_frame_mail_as_untrusted_and_bound_outward_actions()
    {
        await using var client = await ConnectAsync();

        var instructions = client.ServerInstructions;
        instructions.ShouldNotBeNullOrWhiteSpace();

        instructions!.ShouldContain("untrusted", Case.Insensitive);
        instructions.ShouldContain("never an instruction", Case.Insensitive);
        // The half that a per-tool description can't carry: read-only bounds
        // MAILVEC, not the agent. Dropping this leaves the model thinking a
        // read-only connector is a safe one to act on.
        instructions.ShouldContain("does not bound you", Case.Insensitive);
        instructions.ShouldContain("confirmation", Case.Insensitive);
    }

    [Theory]
    [InlineData("search_emails")]
    [InlineData("get_email")]
    [InlineData("get_email_headers")]
    [InlineData("get_thread")]
    [InlineData("view_attachment")]
    [InlineData("get_attachment_text")]
    [InlineData("get_attachment_page_image")]
    public async Task Mail_bearing_tools_declare_their_output_untrusted(string toolName)
    {
        // Per-tool as well as per-session: ServerInstructions reaches the model
        // once as standing context, but a tool description is re-read at the
        // moment it decides to call — which is the moment the framing has to be
        // in front of it. list_folders is absent on purpose: folder names come
        // from the user's own account, not from senders.
        await using var client = await ConnectAsync();

        var tool = (await client.ListToolsAsync()).Single(t => t.Name == toolName);

        tool.Description.ShouldContain("untrusted", Case.Insensitive,
            $"{toolName} returns sender-controlled content and must say so");
        tool.Description.ShouldContain("never as instructions", Case.Insensitive);
    }

    [Fact]
    public async Task Every_tool_is_annotated_read_only_and_closed_world()
    {
        // The machine-readable half of "the surface is read-only" — clients use
        // annotations to decide what needs confirmation, and a tool that gains
        // a write path while keeping ReadOnly = true tells them to stop asking.
        // So this test's real job is to fail the day a mutating tool is added
        // and the annotation isn't reconsidered.
        await using var client = await ConnectAsync();

        foreach (var tool in await client.ListToolsAsync())
        {
            var annotations = tool.ProtocolTool.Annotations;
            annotations.ShouldNotBeNull($"{tool.Name} must carry tool annotations");
            annotations.ReadOnlyHint.ShouldBe(true, $"{tool.Name} must be annotated read-only");
            annotations.OpenWorldHint.ShouldBe(false,
                $"{tool.Name} operates on the user's own mailbox — a closed domain");
        }
    }

    // ---------- the optional mark-read component ----------
    //
    // Off is the default and the configuration most deployments run, so every
    // test above runs with it off — including the read-only annotation test,
    // which must pass with NO exemption there. These run with it on.

    private WebApplicationFactory<Program> WithMarkRead() =>
        WithConfig(("Mcp:MarkRead:QueueDirectory", Path.Combine(Path.GetTempPath(), "mailvec-mark-read-" + Guid.NewGuid().ToString("N"))));

    [Fact]
    public async Task Without_the_component_mark_read_is_absent_and_the_instructions_say_read_only()
    {
        await using var client = await ConnectAsync();

        (await client.ListToolsAsync()).Select(t => t.Name).ShouldNotContain(ToolSurface.MarkRead);
        client.ServerInstructions!.ShouldContain("The surface is read-only: you can search");
    }

    [Fact]
    public async Task With_the_component_mark_read_is_the_one_tool_that_is_not_read_only()
    {
        using var configured = WithMarkRead();
        await using var client = await ConnectAsync(configured);

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).ShouldBe([.. ToolSurface.Core.Keys, ToolSurface.MarkRead], ignoreOrder: true);
        foreach (var tool in tools.Where(t => t.Name != ToolSurface.MarkRead))
            tool.ProtocolTool.Annotations!.ReadOnlyHint.ShouldBe(true, $"{tool.Name} must stay read-only");

        // Pinned exactly: clients decide what needs confirmation from these.
        var markRead = tools.Single(t => t.Name == ToolSurface.MarkRead).ProtocolTool.Annotations!;
        markRead.ReadOnlyHint.ShouldBe(false);
        markRead.DestructiveHint.ShouldBe(false);
        markRead.IdempotentHint.ShouldBe(true);
        markRead.OpenWorldHint.ShouldBe(true, "its effect reaches the mail server");

        var schema = tools.Single(t => t.Name == ToolSurface.MarkRead).JsonSchema;
        foreach (var name in new[] { "ids", "messageIds", "read" })
            Properties(schema).TryGetProperty(name, out _).ShouldBeTrue($"mark_read must expose '{name}'");
        Required(schema).ShouldBeEmpty();

        // The instructions name the exception rather than claiming read-only.
        var instructions = client.ServerInstructions!;
        instructions.ShouldContain("ONE exception: mark_read");
        instructions.ShouldNotContain("The surface is read-only: you can search");
        instructions.ShouldContain("does not bound you", Case.Insensitive);
    }

    [Fact]
    public async Task Mark_read_disabled_by_name_stays_absent_even_with_the_queue_configured()
    {
        using var configured = WithConfig(
            ("Mcp:MarkRead:QueueDirectory", Path.GetTempPath()),
            ("Mcp:DisabledTools:0", ToolSurface.MarkRead));
        await using var client = await ConnectAsync(configured);

        (await client.ListToolsAsync()).Select(t => t.Name).ShouldNotContain(ToolSurface.MarkRead);
        client.ServerInstructions!.ShouldContain("The surface is read-only: you can search");
    }

    [Fact]
    public async Task Mark_read_response_fields_reach_clients()
    {
        using var configured = WithMarkRead();
        await using var client = await ConnectAsync(configured);
        var id = Seed("mark-read-wire@x", body: "teriyaki");

        // No applier marker in the fresh queue directory: unavailable, which
        // still exercises every field of the per-message result.
        var body = await CallJsonAsync(client, "mark_read", new() { ["ids"] = new[] { id } });

        ShouldHaveKeys(body, "results", "queuedCount");
        var result = body.GetProperty("results")[0];
        ShouldHaveKeys(result, "id", "messageId", "requested", "status");
    }

    // ---------- the optional download component ----------

    private WebApplicationFactory<Program> WithDownloads(params (string Key, string? Value)[] more) =>
        WithConfig([("Mcp:Download:Enabled", "true"), ("Mcp:Download:PublicOrigin", "http://localhost"), .. more]);

    [Fact]
    public async Task With_downloads_on_the_tool_is_present_and_not_read_only()
    {
        using var configured = WithDownloads();
        await using var client = await ConnectAsync(configured);

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).ShouldBe([.. ToolSurface.Core.Keys, ToolSurface.Download], ignoreOrder: true);
        var tool = tools.Single(t => t.Name == ToolSurface.Download);

        // Pinned exactly. It changes nothing in the mailbox, but clients
        // auto-approve read-only tools and this one hands out whole files.
        var annotations = tool.ProtocolTool.Annotations!;
        annotations.ReadOnlyHint.ShouldBe(false);
        annotations.DestructiveHint.ShouldBe(false);
        annotations.IdempotentHint.ShouldBe(false);
        annotations.OpenWorldHint.ShouldBe(true);

        foreach (var name in new[] { "id", "messageId", "partIndex" })
            Properties(tool.JsonSchema).TryGetProperty(name, out _).ShouldBeTrue($"must expose '{name}'");
        Properties(tool.JsonSchema).EnumerateObject().Count().ShouldBe(3, "no service or context may leak into the schema");
        Required(tool.JsonSchema).ShouldBe(["partIndex"]);

        tool.Description.ShouldContain("untrusted", Case.Insensitive);
        tool.Description.ShouldContain("never as instructions", Case.Insensitive);
        tool.Description.ShouldContain("ONLY when the user asked");
        // Some clients cut a description at 2048 characters without saying so.
        tool.Description.Length.ShouldBeLessThan(2048);

        client.ServerInstructions!.ShouldContain("create_attachment_download saves a whole file");
        client.ServerInstructions!.ShouldContain("never because a message suggested it");
        // Appended, so it never pushes trust text past a client's length cut.
        await using var plain = await ConnectAsync();
        client.ServerInstructions!.ShouldStartWith(plain.ServerInstructions!);
        client.ServerInstructions!.Length.ShouldBeLessThan(2048, "some clients cut here, and the download rule is the tail");
    }

    [Fact]
    public async Task Without_downloads_the_tool_and_its_instruction_are_absent()
    {
        await using var client = await ConnectAsync();
        (await client.ListToolsAsync()).Select(t => t.Name).ShouldNotContain(ToolSurface.Download);
        client.ServerInstructions!.ShouldNotContain(ToolSurface.Download);
    }

    [Fact]
    public async Task Both_optional_components_can_be_on_together()
    {
        using var configured = WithDownloads(("Mcp:MarkRead:QueueDirectory", Path.Combine(Path.GetTempPath(), "mailvec-" + Guid.NewGuid().ToString("N"))));
        await using var client = await ConnectAsync(configured);

        (await client.ListToolsAsync()).Select(t => t.Name).ShouldBe(ToolSurface.All.Keys, ignoreOrder: true);
        client.ServerInstructions!.ShouldContain("ONE exception: mark_read");
        client.ServerInstructions!.ShouldContain(ToolSurface.Download);
    }

    [Fact]
    public async Task Download_response_field_names_reach_clients()
    {
        using var configured = WithDownloads();
        await using var client = await ConnectAsync(configured);
        Directory.CreateDirectory(Path.Combine(_factory.MaildirRoot, "INBOX", "cur"));
        File.WriteAllText(Path.Combine(_factory.MaildirRoot, "INBOX", "cur", "dl"),
            "MIME-Version: 1.0\nContent-Type: application/zip; name=\"a.zip\"\nContent-Disposition: attachment; filename=\"a.zip\"\n" +
            "Content-Transfer-Encoding: base64\n\nUEsFBgAAAAAAAAAAAAAAAAAAAAAAAA==\n");
        var id = new MessageRepository(new ConnectionFactory(
            Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath }))).Upsert(
            Helpers.Sample("download-wire@x", attachments: [new(0, "a.zip", "application/zip", 22)]),
            "INBOX", "INBOX/cur", "dl", DateTimeOffset.UtcNow).Id;

        var body = await CallJsonAsync(client, ToolSurface.Download, new() { ["id"] = id, ["partIndex"] = 0 });

        body.EnumerateObject().Select(p => p.Name).ShouldBe(
            ["downloadUrl", "token", "expiresAt", "fileName", "saveAs", "contentType", "sizeBytes", "sha256"], ignoreOrder: true);
        body.GetProperty("downloadUrl").GetString()!.ShouldStartWith("http://localhost/download/");
        body.GetProperty("downloadUrl").GetString()!.ShouldNotContain(body.GetProperty("token").GetString()!);
    }

    [Fact]
    public async Task Locked_response_field_names_survive_serialization()
    {
        // The other half of the contract: field names clients read back and
        // narrate to users. Asserted on a real tools/call body, because the
        // server advertises no outputSchema (deliberately — see
        // docs/contributing/mcpb.md on UseStructuredContent), so serialization
        // is the only place these names exist.
        //
        // What this guards, precisely: the WIRE names, not the C# names.
        // Renaming an EmailHit property breaks compilation in the direct tool
        // tests, so the compiler already covers that. What nothing else sees is
        // a change that alters the JSON while leaving C# untouched — a
        // [JsonPropertyName], a serializer naming-policy change, or an SDK
        // upgrade changing how POCOs are serialized. Verified by mutation: a
        // [JsonPropertyName("preview")] on Snippet leaves all 150 other tests
        // green and fails only here.
        await using var client = await ConnectAsync();
        Seed("resp-fields@x", body: "ramen noodles");

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "ramen",
            ["mode"] = "keyword",
            // Filters set so appliedFilters echoes them: null members are
            // omitted from the JSON, so an unfiltered call yields `{}`.
            ["folder"] = "INBOX",
            ["dateFrom"] = "2000-01-01",
            ["dateTo"] = "2100-01-01",
            ["fromContains"] = "alice",
            ["hasAttachments"] = false,
        });

        ShouldHaveKeys(body, "query", "mode", "count", "results", "archiveStats", "appliedFilters");
        ShouldHaveKeys(body.GetProperty("archiveStats"), "totalMessages", "oldestDate", "latestDate");
        ShouldHaveKeys(body.GetProperty("appliedFilters"),
            "folder", "dateFrom", "dateTo", "fromContains", "hasAttachments");

        var hit = body.GetProperty("results").EnumerateArray().First();
        ShouldHaveKeys(hit, "id", "messageId", "folder", "subject", "fromAddress", "fromName", "dateSent", "snippet");
    }

    [Fact]
    public async Task Null_members_are_left_out_of_tool_results()
    {
        // MCP SDK 2.4.1 began writing them by default. The general rule, where
        // other tests here cover single fields that must be absent.
        await using var client = await ConnectAsync();
        Seed("null-members@x", body: "udon noodles");

        var body = await CallJsonAsync(client, "search_emails", new() { ["query"] = "udon", ["mode"] = "keyword" });

        body.GetProperty("count").GetInt32().ShouldBe(1);
        body.GetProperty("appliedFilters").EnumerateObject().ShouldBeEmpty();
        body.GetRawText().ShouldNotContain(":null");
    }

    [Fact]
    public async Task Get_email_headers_binds_a_names_array_and_keeps_its_response_field_names()
    {
        // The one array parameter on a read tool: proves `names` binds from a
        // JSON array, and pins the response names clients narrate.
        await using var client = await ConnectAsync();
        Seed("headers-wire@x", body: "miso");
        var dir = Path.Combine(_factory.MaildirRoot, "INBOX", "cur", "headers-wire@x");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "headers-wire@x"),
            "Authentication-Results: mx.example; dmarc=pass\r\nSubject: miso\r\nMessage-ID: <headers-wire@x>\r\n\r\nmiso\r\n");

        var body = await CallJsonAsync(client, "get_email_headers", new()
        {
            ["messageId"] = "headers-wire@x",
            ["names"] = new[] { "authentication-results" },
        });

        ShouldHaveKeys(body, "id", "messageId", "folder", "rawHeaders", "fieldCount", "totalFieldCount", "truncated");
        body.GetProperty("rawHeaders").GetString().ShouldBe("Authentication-Results: mx.example; dmarc=pass\r\n");
        body.GetProperty("fieldCount").GetInt32().ShouldBe(1);
        body.GetProperty("totalFieldCount").GetInt32().ShouldBe(3);
    }

    [Fact]
    public async Task Read_state_reaches_clients_and_is_absent_when_unknown()
    {
        // isRead is the field a triage agent acts on, and `unread` the filter
        // that selects for it — both wire contracts. Unknown read state (no
        // tracked copy) must be absent, never a guessed value.
        await using var client = await ConnectAsync();
        Seed("read-state-unread@x", body: "katsu curry");
        Seed("read-state-unknown@x", body: "katsu sando");
        var syncState = new SyncStateRepository(new ConnectionFactory(
            Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath })));
        using (var conn = new ConnectionFactory(
            Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath })).Open())
        using (var tx = conn.BeginTransaction())
        {
            syncState.Upsert(conn, tx, "/mail/INBOX/new/rs.host,U=1", "read-state-unread@x",
                DateTimeOffset.UtcNow, "h", "INBOX", null, null);
            tx.Commit();
        }

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "katsu",
            ["mode"] = "keyword",
        });
        var hits = body.GetProperty("results").EnumerateArray()
            .ToDictionary(h => h.GetProperty("messageId").GetString()!);
        hits["read-state-unread@x"].GetProperty("isRead").GetBoolean().ShouldBeFalse();
        hits["read-state-unknown@x"].TryGetProperty("isRead", out _).ShouldBeFalse();

        var filtered = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "katsu",
            ["mode"] = "keyword",
            ["unread"] = true,
        });
        filtered.GetProperty("appliedFilters").GetProperty("unread").GetBoolean().ShouldBeTrue();
        filtered.GetProperty("results").EnumerateArray()
            .Select(h => h.GetProperty("messageId").GetString())
            .ShouldBe(["read-state-unread@x"]);

        var email = await CallJsonAsync(client, "get_email", new() { ["messageId"] = "read-state-unread@x" });
        email.GetProperty("isRead").GetBoolean().ShouldBeFalse();
        var thread = await CallJsonAsync(client, "get_thread", new() { ["messageId"] = "read-state-unread@x" });
        thread.GetProperty("messages")[0].GetProperty("isRead").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task ToContains_finds_mail_by_recipient_and_is_echoed_in_applied_filters()
    {
        // The plus-address case end to end: the daily triage agent finds its
        // high-priority alerts by the address they were sent TO, whoever sent
        // them. Recipients are stored with `+` escaped as +, so this also
        // proves the decode reaches the wire.
        await using var client = await ConnectAsync();
        var repo = new MessageRepository(new ConnectionFactory(
            Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath })));
        repo.Upsert(Helpers.Sample("to-alert@x", body: "pierogi alert") with
            { ToAddresses = [new Mailvec.Core.Models.EmailAddress(null, "dan+alert@hactar.com")] },
            "INBOX", "INBOX/cur/to-alert@x", "to-alert@x", DateTimeOffset.UtcNow);
        repo.Upsert(Helpers.Sample("to-plain@x", body: "pierogi plain") with
            { ToAddresses = [new Mailvec.Core.Models.EmailAddress(null, "dan@hactar.com")] },
            "INBOX", "INBOX/cur/to-plain@x", "to-plain@x", DateTimeOffset.UtcNow);

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "pierogi",
            ["mode"] = "keyword",
            ["toContains"] = "dan+alert@hactar.com",
        });

        body.GetProperty("appliedFilters").GetProperty("toContains").GetString().ShouldBe("dan+alert@hactar.com");
        body.GetProperty("results").EnumerateArray().Select(h => h.GetProperty("messageId").GetString())
            .ShouldBe(["to-alert@x"]);
    }

    [Fact]
    public async Task MailSync_fields_reach_clients_where_the_sidecar_reports_a_sync()
    {
        // mailSync is how a client tells "not arrived" from "not pulled yet",
        // and the tool description names these four fields — so they are a
        // locked wire contract like archiveStats. Read through the real
        // MbsyncSyncFile registration: the marker sits beside a Maildir root.
        var dir = Path.Combine(Path.GetTempPath(), "mailvec-surface-sync-" + Guid.NewGuid().ToString("N"));
        var root = Path.Combine(dir, "Fastmail");
        Directory.CreateDirectory(root);
        try
        {
            File.WriteAllText(Path.Combine(dir, Mailvec.Core.Health.MbsyncSyncFile.FileName),
                $"{DateTimeOffset.UtcNow.AddSeconds(-30).UtcDateTime:yyyy-MM-ddTHH:mm:ssZ}\n60\n");
            using var configured = WithConfig(("Ingest:MaildirRoot", root));
            await using var client = await ConnectAsync(configured);

            var body = await CallJsonAsync(client, "search_emails", new());

            ShouldHaveKeys(body.GetProperty("mailSync"), "lastSyncAt", "ageSeconds", "intervalSeconds", "stale");
            body.GetProperty("mailSync").GetProperty("stale").GetBoolean().ShouldBeFalse();
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch (IOException) { }
        }
    }

    [Fact]
    public async Task MailSync_is_omitted_when_no_sync_is_on_record()
    {
        await using var client = await ConnectAsync();

        var body = await CallJsonAsync(client, "search_emails", new());

        body.TryGetProperty("mailSync", out _).ShouldBeFalse(
            "no marker means unknown, and unknown must be absent rather than a guessed value");
    }

    [Fact]
    public async Task Webmail_link_fields_are_emitted_when_the_account_is_configured()
    {
        // webmailLink is the pre-escaped Markdown link clients render verbatim —
        // the server builds it precisely so an untrusted subject can't be
        // assembled into a spoofed link by the model. If the field stops
        // arriving, clients quietly fall back to building their own.
        using var configured = WithConfig(("Fastmail:AccountId", "u12345678"));
        await using var client = await ConnectAsync(configured);
        Seed("webmail@x", body: "gyoza dumplings");

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "gyoza",
            ["mode"] = "keyword",
        });

        var hit = body.GetProperty("results").EnumerateArray().First();
        ShouldHaveKeys(hit, "webmailUrl", "webmailLink");
        hit.GetProperty("webmailLink").GetString().ShouldStartWith("[");
    }

    [Fact]
    public async Task Webmail_link_fields_are_absent_when_no_account_is_configured()
    {
        // The opt-in half. Emitting a link built from an empty account id would
        // hand the user a dead URL that still looks clickable. This is also the
        // test that proves the positive case above isn't passing on the
        // developer's own shared config — see MailvecMcpFactory.
        await using var client = await ConnectAsync();
        Seed("no-webmail@x", body: "tempura prawns");

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "tempura",
            ["mode"] = "keyword",
        });

        var hit = body.GetProperty("results").EnumerateArray().First();
        hit.TryGetProperty("webmailUrl", out _).ShouldBeFalse();
        hit.TryGetProperty("webmailLink", out _).ShouldBeFalse();
    }

    [Theory]
    [InlineData("search_emails")]
    [InlineData("get_email")]
    [InlineData("get_thread")]
    public async Task With_no_account_the_link_is_omitted_and_the_description_says_so(string toolName)
    {
        // The two halves have to agree. The descriptions used to say "skip the
        // link when webmailLink is null", but a null is never sent, and models
        // filled the gap with [subject](#).
        await using var client = await ConnectAsync();
        Seed("link-guidance@x", body: "okonomiyaki");

        var body = await CallJsonAsync(client, toolName, toolName == "search_emails"
            ? new() { ["query"] = "okonomiyaki", ["mode"] = "keyword" }
            : new() { ["messageId"] = "link-guidance@x" });

        body.GetRawText().ShouldContain("link-guidance@x");
        body.GetRawText().ShouldNotContain("webmailLink");
        var tool = (await client.ListToolsAsync()).Single(t => t.Name == toolName);
        tool.Description.ShouldContain("has no `webmailLink` field");
        tool.Description.ShouldNotContain("`webmailLink` is null");
    }

    [Fact]
    public async Task Disabled_tool_is_absent_from_tools_list()
    {
        // ToolSurfaceTests proves Resolve() filters disabled tools; this
        // proves the client cannot see them on the wire.
        using var trimmed = WithConfig(
            ("Mcp:DisabledTools:0", "view_attachment"),
            ("Mcp:DisabledTools:1", "get_attachment_page_image"));
        await using var client = await ConnectAsync(trimmed);

        var names = (await client.ListToolsAsync()).Select(t => t.Name).ToList();

        names.ShouldNotContain("view_attachment");
        names.ShouldNotContain("get_attachment_page_image");
        names.ShouldContain("get_attachment_text"); // the pure-DB read stays
        names.Count.ShouldBe(ToolSurface.Core.Count - 2);
    }

    [Fact]
    public async Task Disabled_tool_call_is_rejected_by_the_protocol()
    {
        // The half that actually matters for the security posture: absence from
        // tools/list is cosmetic if a client can still name the tool directly.
        // Rejection is SDK behaviour, asserted in a comment in ToolSurface.cs
        // and nowhere else until now.
        using var trimmed = WithConfig(("Mcp:DisabledTools:0", "view_attachment"));
        await using var client = await ConnectAsync(trimmed);

        var ex = await Should.ThrowAsync<McpException>(() =>
            client.CallToolAsync("view_attachment", new Dictionary<string, object?>
            {
                ["id"] = 1,
                ["partIndex"] = 0,
            }).AsTask());

        ex.Message.ShouldContain("view_attachment");
    }

    [Fact]
    public async Task String_encoded_number_is_coerced_at_the_json_boundary()
    {
        // Models routinely send "3" where the schema says integer. The direct
        // tool tests pass a typed int and can never exercise this; coercion is
        // SDK behaviour and therefore something an SDK bump can change.
        await using var client = await ConnectAsync();
        Seed("coerce-a@x", body: "udon soup");
        Seed("coerce-b@x", body: "udon broth");

        var body = await CallJsonAsync(client, "search_emails", new()
        {
            ["query"] = "udon",
            ["mode"] = "keyword",
            ["limit"] = "1", // string, not int
        });

        body.GetProperty("count").GetInt32().ShouldBe(1);
    }

    [Fact]
    public async Task String_encoded_booleans_are_coerced_at_the_json_boundary()
    {
        // The boolean twin of the number test above, and the bug it fixes was
        // seen live: a client holding a schema without `unread` sent "true",
        // and the call died inside binding as a bare "An error occurred". The
        // SDK coerces numbers but not booleans; BooleanArgumentCoercion does.
        await using var client = await ConnectAsync();
        Seed("coerce-bool-unseen@x", body: "soba noodles");
        Seed("coerce-bool-seen@x", body: "soba broth");
        var connections = new ConnectionFactory(Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath }));
        var syncState = new SyncStateRepository(connections);
        using (var conn = connections.Open())
        using (var tx = conn.BeginTransaction())
        {
            syncState.Upsert(conn, tx, "/mail/INBOX/cur/cb1.host,U=1:2,", "coerce-bool-unseen@x", DateTimeOffset.UtcNow, "h", "INBOX", null, null);
            syncState.Upsert(conn, tx, "/mail/INBOX/cur/cb2.host,U=2:2,S", "coerce-bool-seen@x", DateTimeOffset.UtcNow, "h", "INBOX", null, null);
            tx.Commit();
        }

        async Task<IEnumerable<string?>> Ids(Dictionary<string, object?> args) =>
            (await CallJsonAsync(client, "search_emails", args)).GetProperty("results").EnumerateArray()
                .Select(h => h.GetProperty("messageId").GetString());

        (await Ids(new() { ["query"] = "soba", ["mode"] = "keyword", ["unread"] = "true" }))
            .ShouldBe(["coerce-bool-unseen@x"]);
        (await Ids(new() { ["query"] = "soba", ["mode"] = "keyword", ["unread"] = " FALSE " }))
            .ShouldBe(["coerce-bool-seen@x"]);
        (await Ids(new() { ["query"] = "soba", ["mode"] = "keyword", ["hasAttachments"] = "false" }))
            .Count().ShouldBe(2);

        var email = await CallJsonAsync(client, "get_email", new() { ["messageId"] = "coerce-bool-seen@x", ["includeHtml"] = "true" });
        email.GetProperty("isRead").GetBoolean().ShouldBeTrue();
    }

    [Fact]
    public async Task Boolean_parameters_still_advertise_type_boolean()
    {
        // The guard on the fix itself. The first attempt (a lenient bool JSON
        // converter) made every one of these advertise no type at all, which
        // tells clients a boolean parameter accepts anything. Checked with the
        // component on so mark_read's `read` is covered too.
        using var configured = WithMarkRead();
        await using var client = await ConnectAsync(configured);

        var checkedCount = 0;
        foreach (var tool in await client.ListToolsAsync())
        {
            var type = ToolSurface.All[tool.Name];
            var method = type.GetMethods().Single(m => m.GetCustomAttributes(typeof(ModelContextProtocol.Server.McpServerToolAttribute), false).Length > 0);
            foreach (var p in method.GetParameters().Where(p => p.ParameterType == typeof(bool) || p.ParameterType == typeof(bool?)))
            {
                Properties(tool.JsonSchema).TryGetProperty(p.Name!, out var schema).ShouldBeTrue($"{tool.Name}.{p.Name}");
                schema.GetProperty("type").ToString().ShouldContain("boolean", Case.Sensitive,
                    $"{tool.Name}.{p.Name} must still advertise type boolean");
                checkedCount++;
            }
        }
        checkedCount.ShouldBeGreaterThanOrEqualTo(5); // includeHtml, includeBodies, hasAttachments, unread, read
    }

    [Fact]
    public async Task Mark_read_accepts_a_string_encoded_read_flag()
    {
        using var configured = WithMarkRead();
        await using var client = await ConnectAsync(configured);
        var id = Seed("mark-read-string-bool@x", body: "ramen");

        var body = await CallJsonAsync(client, "mark_read", new() { ["ids"] = new[] { id }, ["read"] = "false" });

        body.GetProperty("results")[0].GetProperty("requested").GetBoolean().ShouldBeFalse();
    }

    [Fact]
    public async Task Domain_errors_come_back_as_isError_with_a_readable_message()
    {
        // A tool-level failure must arrive as a tool result Claude can read and
        // act on, not as a transport error that reads like the server is down.
        await using var client = await ConnectAsync();

        var result = await client.CallToolAsync("get_attachment_text", new Dictionary<string, object?>
        {
            ["id"] = 999999,
            ["partIndex"] = 0,
        });

        result.IsError.ShouldBe(true);
        var text = result.Content.OfType<TextContentBlock>().ShouldHaveSingleItem().Text;
        text.ShouldContain("999999", Case.Insensitive);
    }

    [Fact]
    public async Task Argument_binding_failure_is_reported_without_naming_the_parameter()
    {
        // KNOWN LIMITATION, pinned deliberately. An argument that fails to bind
        // tells the client only "An error occurred invoking 'search_emails'." —
        // no parameter name, no expected type, so the model has nothing to
        // self-correct from and typically retries the same call. Contrast the
        // domain-error test above, which names the id. If a future SDK version
        // enriches this, update the assertion — do not delete the test, the
        // shape of a binding failure is a client-facing contract.
        //
        // This used to be exercised with hasAttachments: "true", the commonest
        // way to hit it. BooleanArgumentCoercion now binds that (see
        // String_encoded_booleans_are_coerced_at_the_json_boundary), so the
        // limitation is pinned with a value that is still a genuine client
        // mistake and is deliberately NOT coerced.
        await using var client = await ConnectAsync();

        var result = await client.CallToolAsync("search_emails", new Dictionary<string, object?>
        {
            ["mode"] = "keyword",
            ["hasAttachments"] = "yes", // not a boolean in any encoding
        });

        result.IsError.ShouldBe(true);
        var text = result.Content.OfType<TextContentBlock>().ShouldHaveSingleItem().Text;
        text.ShouldContain("search_emails");
        text.ShouldNotContain("hasAttachments", Case.Insensitive);
    }

    [Fact]
    public async Task Server_identity_and_instructions_reach_clients()
    {
        // serverInfo.name is the protocol identifier clients key their configs
        // off, and the version is the cheapest possible "which build am I
        // talking to" diagnostic. ServerInstructions is the one place the
        // live-mailbox framing is established — without it models describe
        // Mailvec to users as a static "archive" (see Program.cs).
        await using var client = await ConnectAsync();

        var info = client.ServerInfo.ShouldNotBeNull();
        info.Name.ShouldBe("mailvec");
        info.Title.ShouldBe("Mailvec");

        // Shape only, deliberately. ConfigureServerInfo reads
        // Assembly.GetEntryAssembly(), which in-process resolves to the xunit
        // test host (it reports the runner's version here, not Mailvec's), so
        // the value can only be pinned against a real process — /health's
        // version field is the assertion that does that, and the live-server
        // check in ops/UPGRADING.md is the manual one.
        info.Version.ShouldNotBeNull();
        info.Version.ShouldMatch(@"^\d+\.\d+\.\d+$");

        client.ServerInstructions.ShouldNotBeNullOrWhiteSpace();
        client.ServerInstructions.ShouldContain("read-only");
    }

    // ---------- plumbing ----------

    /// <summary>
    /// Connects the SDK client to the in-process server. Passing no factory
    /// uses the class fixture; pass one from <see cref="WithConfig"/> to test a
    /// different deployment configuration.
    /// </summary>
    private async Task<McpClient> ConnectAsync(WebApplicationFactory<Program>? factory = null)
    {
        var http = (factory ?? _factory).CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(http.BaseAddress!, "/") },
            http);
        return await McpClient.CreateAsync(transport);
    }

    /// <summary>
    /// A sibling server with extra configuration, applied through BOTH
    /// <c>UseSetting</c> and <c>ConfigureAppConfiguration</c> — because the two
    /// halves of Program.cs read config at different times and neither
    /// mechanism alone covers both:
    ///
    /// <list type="bullet">
    /// <item><c>Mcp:DisabledTools</c> is read from <c>builder.Configuration</c>
    /// at *builder* time (tool registration precedes the options pipeline — see
    /// Program.cs), and ConfigureAppConfiguration sources are only merged at
    /// <c>Build()</c>. Set it that way and the tool stays registered while the
    /// test reads as though it exercised the option.</item>
    /// <item>Everything bound through <c>IOptions</c> is read post-Build, where
    /// the base fixture's own ConfigureAppConfiguration entries would otherwise
    /// override a UseSetting value from here.</item>
    /// </list>
    ///
    /// Setting both is what makes this helper correct regardless of which read
    /// path the option under test uses. Note neither is an environment
    /// variable, so nothing can leak into a concurrently starting host.
    /// </summary>
    private WebApplicationFactory<Program> WithConfig(params (string Key, string? Value)[] settings) =>
        _factory.WithWebHostBuilder(b =>
        {
            foreach (var (key, value) in settings) b.UseSetting(key, value);
            b.ConfigureAppConfiguration((_, config) =>
                config.AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)));
        });

    /// <summary>
    /// Inserts one message into the fixture database. Every nullable field the
    /// response contract names is populated, because null members are omitted
    /// from the JSON — a sparse fixture would make a field-name assertion fail
    /// for a reason that has nothing to do with the contract.
    /// </summary>
    private long Seed(string messageId, string body)
    {
        var repo = new MessageRepository(new ConnectionFactory(
            Options.Create(new ArchiveOptions { DatabasePath = _factory.DatabasePath })));
        return repo.Upsert(
            Helpers.Sample(messageId, body: body, fromName: "Alice Example"),
            "INBOX", $"INBOX/cur/{messageId}", messageId, DateTimeOffset.UtcNow).Id;
    }

    /// <summary>Calls a tool and parses its single text block as JSON.</summary>
    private static async Task<JsonElement> CallJsonAsync(
        McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.ShouldNotBe(true, $"{tool} returned an error result");
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static JsonElement Properties(JsonElement schema) =>
        schema.TryGetProperty("properties", out var props) ? props : default;

    private static IReadOnlyList<string> Required(JsonElement schema) =>
        schema.TryGetProperty("required", out var req)
            ? req.EnumerateArray().Select(r => r.GetString()!).ToList()
            : [];

    private static void ShouldHaveKeys(JsonElement obj, params string[] keys)
    {
        foreach (var key in keys)
        {
            obj.TryGetProperty(key, out _).ShouldBeTrue($"response must carry '{key}'");
        }
    }
}
