using System.Text.Json;
using System.Text.Json.Serialization;
using Mailvec.Mcp.Tools;
using ModelContextProtocol;

namespace Mailvec.Mcp;

/// <summary>
/// Maps the locked MCP tool names (see CLAUDE.md "MCP API stability") to
/// their implementing classes, and resolves which of them to register given
/// <c>Mcp:DisabledTools</c>. A tool disabled here is absent from tools/list
/// AND tools/call (the SDK rejects calls to unregistered tools), uniformly
/// across whatever OAuth front sits in front.
///
/// <para>The tools this exists for are <c>view_attachment</c> and
/// <c>get_attachment_page_image</c>: both feed attacker-supplied mail bytes to
/// native parsers (PDFium/SkiaSharp). Neither returns a whole raw document —
/// <c>get_attachment_page_image</c> returns one rendered JPEG page, and
/// <c>view_attachment</c> returns an inline image or small decoded text and
/// deliberately never ships arbitrary binary. The native parsing is the reason
/// to be able to drop them, not the payload.</para>
///
/// <para><b>The live tunnel deployment does not drop them</b> — compose.yml
/// stages both as commented-out entries and leaves them off as an accepted
/// risk, since the embedder's OCR pass reaches the same parsers unattended
/// anyway. See <c>McpOptions.DisabledTools</c> and docs/security.md "What's
/// accepted" for the conditions that reverse that call.</para>
/// </summary>
internal static class ToolSurface
{
    /// <summary>
    /// The SDK's options, with null members left out of tool results. That was
    /// the SDK's own default until 2.4.1, which began writing them. Clients and
    /// the tool docs read an absent field as "not set", and a page of search
    /// hits carries many nulls. Both transports must pass this to
    /// <c>WithTools</c>. No converters here: one makes the schema exporter drop
    /// parameter types (see <see cref="BooleanArgumentCoercion"/>).
    /// </summary>
    internal static readonly JsonSerializerOptions SerializerOptions =
        new(McpJsonUtilities.DefaultOptions) { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    // The read-only surface every deployment gets.
    internal static readonly IReadOnlyDictionary<string, Type> Core =
        new Dictionary<string, Type>(StringComparer.OrdinalIgnoreCase)
        {
            ["search_emails"] = typeof(SearchEmailsTool),
            ["get_email"] = typeof(GetEmailTool),
            ["get_email_headers"] = typeof(GetEmailHeadersTool),
            ["get_thread"] = typeof(GetThreadTool),
            ["list_folders"] = typeof(ListFoldersTool),
            ["view_attachment"] = typeof(ViewAttachmentTool),
            ["get_attachment_text"] = typeof(GetAttachmentTextTool),
            ["get_attachment_page_image"] = typeof(GetAttachmentPageImageTool),
        };

    /// <summary>
    /// The one write tool, part of the optional mark-read component
    /// (<c>Mcp:MarkRead:QueueDirectory</c>). Not registered unless the
    /// component is on — a deployment without it keeps a surface that is
    /// read-only in fact, not merely by refusal.
    /// </summary>
    internal const string MarkRead = "mark_read";

    /// <summary>
    /// The optional download tool (<c>Mcp:Download:Enabled</c>, HTTP only).
    /// It changes nothing in the mailbox but hands a whole file to the
    /// caller's shell, so it is outside the core surface and not annotated
    /// read-only.
    /// </summary>
    internal const string Download = "create_attachment_download";

    // Every tool class that exists. Keep in lockstep with the
    // [McpServerTool(Name = ...)] attributes; a test reflects the attributes
    // and fails on drift.
    internal static readonly IReadOnlyDictionary<string, Type> All =
        new Dictionary<string, Type>(Core, StringComparer.OrdinalIgnoreCase)
        {
            [MarkRead] = typeof(MarkReadTool),
            [Download] = typeof(CreateAttachmentDownloadTool),
        };

    /// <summary>
    /// The tool classes to register: the core surface, plus <c>mark_read</c>
    /// only when <paramref name="markReadEnabled"/> and
    /// <c>create_attachment_download</c> only when <paramref name="downloadEnabled"/>,
    /// minus <paramref name="disabledTools"/>.
    /// Throws on a name that isn't a known tool: this option exists for
    /// security posture, and a typo'd entry would silently leave the tool it
    /// meant to disable exposed — fail startup loudly instead (the container
    /// restart policy makes that visible immediately).
    /// </summary>
    internal static IReadOnlyList<Type> Resolve(IEnumerable<string>? disabledTools, bool markReadEnabled = false, bool downloadEnabled = false)
    {
        var disabled = new HashSet<string>(
            (disabledTools ?? []).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n.Trim()),
            StringComparer.OrdinalIgnoreCase);

        var unknown = disabled.Where(n => !All.ContainsKey(n)).ToList();
        if (unknown.Count > 0)
        {
            throw new InvalidOperationException(
                $"Mcp:DisabledTools contains unknown tool name(s): {string.Join(", ", unknown)}. " +
                $"Valid names: {string.Join(", ", All.Keys.OrderBy(k => k, StringComparer.Ordinal))}. " +
                "Refusing to start — a typo here would silently leave the tool it meant to disable exposed.");
        }

        return All
            .Where(kv => !disabled.Contains(kv.Key))
            .Where(kv => markReadEnabled || !string.Equals(kv.Key, MarkRead, StringComparison.OrdinalIgnoreCase))
            .Where(kv => downloadEnabled || !string.Equals(kv.Key, Download, StringComparison.OrdinalIgnoreCase))
            .Select(kv => kv.Value)
            .ToList();
    }
}
