namespace Mailvec.Core.Options;

public sealed class McpOptions
{
    public const string SectionName = "Mcp";

    public string BindAddress { get; set; } = "127.0.0.1";
    public int Port { get; set; } = 3333;

    /// <summary>
    /// Extra Host-header hostnames accepted by the DNS-rebinding guard, on top
    /// of the always-allowed loopback names (localhost / 127.0.0.1 / ::1).
    /// Leave empty for the loopback-only deployment; when fronting the server
    /// with a real hostname (a Cloudflare tunnel / container ingress), add that
    /// hostname here so its requests aren't rejected. See HostGuard.
    /// </summary>
    public string[] AllowedHosts { get; set; } = [];

    /// <summary>
    /// CIDR networks this server refuses to serve at all (403 before any
    /// route). The container deployment lists the compose <c>parse</c>
    /// network: mcp joins it to call the parse service, Docker networks are
    /// symmetric, and the parse service is the process that eats
    /// attacker-chosen bytes — without this, a compromise there could call
    /// the mail tools. Loopback is never denied. A malformed entry is fatal
    /// at startup. See <c>NetworkGuard</c>.
    /// </summary>
    public string[] DeniedNetworks { get; set; } = [];

    /// <summary>
    /// Tool names to remove from this deployment's MCP surface — absent from
    /// tools/list and rejected on tools/call. Names must match the locked
    /// tool-name contract exactly; an unknown name fails startup (a typo
    /// would otherwise silently leave the tool it meant to disable exposed).
    /// Empty (the default) keeps the full surface.
    ///
    /// <para>This is a <b>conditional</b> hardening control, not a requirement
    /// of internet exposure. The live tunnel deployment runs with it empty:
    /// compose.yml stages <c>view_attachment</c> and
    /// <c>get_attachment_page_image</c> as commented-out entries and leaves them
    /// off, because the embedder's OCR pass already feeds the same native
    /// parsers (PDFium/SkiaSharp) unattended for every scanned attachment that
    /// arrives by mail — so the trim would close the smaller, attended half of
    /// an exposure that stays open either way. docs/security.md "What's
    /// accepted" records that decision and the conditions that reverse it (a
    /// published host port, a non-owner-equivalent caller clearing Access, the
    /// tunnel no longer 404-ing the unauthenticated surfaces, or a mutating tool
    /// landing). Uncomment those entries if any of them come true.</para>
    /// </summary>
    public string[] DisabledTools { get; set; } = [];

    /// <summary>
    /// The optional <c>mark_read</c> component. Off (empty
    /// <see cref="MarkReadOptions.QueueDirectory"/>) by default, and off means
    /// the tool is not registered at all. See <see cref="MarkReadOptions"/>.
    /// </summary>
    public MarkReadOptions MarkRead { get; set; } = new();

    /// <summary>
    /// The optional attachment-download component. Off by default, and off
    /// means neither the tool nor the route exists. See <see cref="DownloadOptions"/>.
    /// </summary>
    public DownloadOptions Download { get; set; } = new();

    /// <summary>
    /// Cloudflare Access assertion validation at the origin. Off by default —
    /// see <see cref="AccessOptions"/> for why that's the right default rather
    /// than a gap.
    /// </summary>
    public AccessOptions Access { get; set; } = new();

    /// <summary>
    /// Serve <c>/health</c> only to callers on the loopback interface; everyone
    /// else gets a 404. Default true, and it costs nothing because **every
    /// documented consumer is already loopback**: the compose healthcheck curls
    /// <c>127.0.0.1:3333/health</c> from inside the mcp container,
    /// <c>mailvec doctor</c>'s probe rewrites a <c>0.0.0.0</c> bind to
    /// <c>127.0.0.1</c> (<c>DoctorCommand.HealthProbeUrl</c>). Nothing off-box
    /// has ever needed this body.
    ///
    /// <para>What it's for: <c>/health</c> is the detailed sibling of
    /// <c>/up</c> and discloses the archive's filesystem path, corpus counts,
    /// embedding model identity, and — the one that matters — the internal
    /// Ollama LAN address. <c>/up</c> exists precisely so that an external
    /// monitor never needs any of that, so forwarding <c>/health</c> off-box
    /// hands out the disclosure <c>/up</c> was built to avoid.</para>
    ///
    /// <para>404 rather than 403: a refusal confirms the endpoint is there, and
    /// there is no caller who benefits from learning that.</para>
    ///
    /// <para>This is the load-bearing barrier, in the same
    /// server-side-authoritative sense as <see cref="DisabledTools"/>: it holds
    /// regardless of what the tunnel's ingress rules say. The matching
    /// <c>health</c> 404 rule at the tunnel is defense in depth. Set false only
    /// if something genuinely off-box needs the detailed body — and prefer
    /// pointing it at <c>/up</c> instead.</para>
    /// </summary>
    public bool RestrictHealthToLoopback { get; set; } = true;

    public int SearchDefaultLimit { get; set; } = 20;
    public int SearchMaxLimit { get; set; } = 100;

    /// <summary>
    /// Maximum messages <c>get_thread</c> returns in one response. Every other
    /// mail-bearing tool is bounded by something the caller passes — search by
    /// <see cref="SearchMaxLimit"/>, attachment text by its <c>maxChars</c>
    /// window — but a thread's size is chosen by whoever replied to it, not by
    /// the caller, so without a cap the response size is an input from the
    /// senders. Mailing lists and long CC chains are the realistic shape.
    /// Truncation is chronological-prefix (oldest kept) and always reported:
    /// the response carries <c>truncated</c> plus a <c>totalCount</c> that
    /// exceeds <c>count</c>, so the model can say so rather than silently
    /// summarising half a thread.
    /// </summary>
    public int ThreadMaxMessages { get; set; } = 100;

    /// <summary>
    /// Aggregate cap, in characters, on the body text <c>get_thread</c> returns
    /// when <c>includeBodies=true</c> — the message cap alone doesn't bound the
    /// response, since 100 messages carrying a 2 MB quoted-history tail each is
    /// still unbounded in bytes. Spent oldest-first; once exhausted, later
    /// entries get a truncated (possibly empty) body with <c>bodyTruncated</c>
    /// set, and the thread's <c>truncated</c> flag is raised. ~200k chars is
    /// roughly 50k tokens — already the outer edge of what one tool result
    /// should carry, and get_email reaches any individual body in full.
    /// </summary>
    public int ThreadMaxBodyChars { get; set; } = 200_000;

    /// <summary>
    /// Ceiling on get_email's <c>bodyText</c> (and <c>bodyHtml</c>, separately).
    /// Deliberately far above <see cref="ThreadMaxBodyChars"/>: get_email is how
    /// a truncated thread entry is read in full, so this is not a budget but a
    /// bound — 1M chars is past any real message, while the body was otherwise
    /// limited only by the parse service's 64 MB response ceiling (a crafted
    /// message could put tens of MB into one tool result). Over it, the text is
    /// cut and <c>bodyTruncated</c> is set, with <c>bodyTextChars</c> giving the
    /// full length.
    /// </summary>
    public int EmailMaxBodyChars { get; set; } = 1_000_000;

    /// <summary>
    /// Concurrent MCP requests (tool calls) this server will run at once, with
    /// <see cref="ToolCallQueueLimit"/> more waiting; anything beyond gets 503.
    /// Tool handlers are synchronous and not cancellable — a parser-backed call
    /// (<c>get_attachment_page_image</c> on a pathological PDF) can hold a
    /// thread for the parse service's full 90 s budget — so without a bound a
    /// prompt-injected loop of such calls could pin every pool thread and stall
    /// search for the owner. Applied after authentication, so an
    /// unauthenticated caller never occupies a slot. A single-owner mailbox
    /// runs a handful of calls at a time; 8 + 32 queued is far above that.
    /// </summary>
    public int MaxConcurrentToolCalls { get; set; } = 8;

    /// <summary>See <see cref="MaxConcurrentToolCalls"/>.</summary>
    public int ToolCallQueueLimit { get; set; } = 32;

    /// <summary>
    /// When true, the MCP server emits one INFO log line per tool invocation showing
    /// the arguments and a small result summary. Useful for capturing real Claude
    /// usage patterns to iterate on tool result quality. Off by default.
    /// </summary>
    public bool LogToolCalls { get; set; }

    /// <summary>
    /// Where <c>AttachmentExtractor.Extract</c> would save an attachment file.
    /// Nothing calls it today: no MCP tool and no CLI command writes
    /// attachments to disk, so this setting is currently unused. The default is inside ~/Downloads so the user can find
    /// files in Finder / their browser's Downloads list. Avoid ~/Library/Caches
    /// (hidden from users) and ~/Documents (TCC-blocked from Claude Desktop's
    /// spawned processes).
    /// </summary>
    public string AttachmentDownloadDir { get; set; } = "~/Downloads/mailvec";

    /// <summary>
    /// For text-ish content types under this many bytes, view_attachment also
    /// returns the decoded UTF-8 text inline as a separate text content block.
    /// Convenience for CSV / JSON / logs so Claude can read them in one round
    /// trip without invoking a filesystem MCP. 0 disables the extra text block.
    /// </summary>
    public int AttachmentInlineTextMaxBytes { get; set; } = 256 * 1024;

    /// <summary>
    /// Ceiling on the decoded size of an attachment the MCP tools will pull out
    /// of the Maildir (view_attachment, get_attachment_page_image). Over it,
    /// the tool says so and points at another route rather than decoding.
    /// </summary>
    /// <remarks>
    /// This bounds an agent-triggered read on a long-lived server, which is a
    /// different thing from a user clicking Save: the caller here can't see the
    /// size before asking, so the ceiling is the only thing standing between a
    /// mistaken partIndex and several full-size copies of a large attachment in
    /// the MCP process. The cost isn't only RSS — the container runs on ~1.2 GB
    /// of chunk vectors living in page cache under a 3 GB cgroup limit, so a
    /// large transient allocation evicts the vectors and search degrades from
    /// ~0.3 s to ~2-3 s and stays there (see compose.yml's mem_limit note).
    ///
    /// 25 MB matches Indexer:AttachmentMaxBytes, so an attachment whose text
    /// Mailvec declined to extract for size is also one it won't inline —
    /// two limits that disagree would be a confusing pair to explain to a user.
    /// </remarks>
    public long AttachmentInlineMaxBytes { get; set; } = 25 * 1024 * 1024;
}
