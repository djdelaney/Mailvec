namespace Mailvec.Core.Options;

/// <summary>
/// <c>Mcp:Download</c> — the optional component that lets an agent with a
/// shell fetch an attachment's original bytes. See
/// docs/proposals/attachment-downloads.md and docs/security.md
/// "Attachment downloads".
///
/// <para>Off by default, and off means neither half exists: the
/// <c>create_attachment_download</c> tool is not registered and nothing is
/// mapped under <c>/download</c>. HTTP transport only — a stdio process has no
/// listener to serve the bytes from.</para>
/// </summary>
public sealed class DownloadOptions
{
    /// <summary>Turns on the tool and the route together.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// The origin put in download URLs, e.g. <c>https://mail.example.com</c>.
    /// Configured rather than read from the request, whose Host header the
    /// caller chooses. The route also answers only to this host name. Anything
    /// but a loopback origin requires https AND <see cref="AccessOptions.Enabled"/>:
    /// the edge lets <c>/download</c> through unauthenticated, so the origin
    /// must be the thing that still protects every other path if that edge
    /// rule is ever wider than intended.
    /// </summary>
    public string PublicOrigin { get; set; } = "";

    /// <summary>
    /// Ceiling on one attachment's decoded size, enforced during the decode.
    /// 25 MB matches the other attachment caps. Above
    /// <see cref="MaxBytesCeiling"/> startup refuses: base64 makes the message
    /// about 4/3 the size of the file, and the parse service's 48 MB message
    /// limit would refuse it first, with a less useful error.
    /// </summary>
    public long MaxBytes { get; set; } = 25 * 1024 * 1024;

    public const long MaxBytesCeiling = 32 * 1024 * 1024;
}
