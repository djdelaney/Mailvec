using Mailvec.Core.Options;

namespace Mailvec.Mcp.Downloads;

/// <summary>
/// In the container only when this process offers <c>create_attachment_download</c>,
/// so <c>view_attachment</c> can point at it.
/// </summary>
public sealed class DownloadsOffered;

/// <summary>Startup checks for <c>Mcp:Download</c>. Incoherent settings refuse to boot.</summary>
internal static class DownloadConfiguration
{
    /// <summary>An error message naming the setting to fix, or null when the settings are usable (or the feature is off).</summary>
    public static string? Problem(McpOptions options)
    {
        var download = options.Download;
        if (!download.Enabled) return null;

        if (options.DisabledTools.Any(t => string.Equals(t?.Trim(), ToolSurface.Download, StringComparison.OrdinalIgnoreCase)))
        {
            return $"Mcp:Download:Enabled is true but Mcp:DisabledTools lists {ToolSurface.Download}. "
                 + "That would leave the download route up with no tool to use it. Choose one.";
        }

        if (download.MaxBytes is < 1 or > DownloadOptions.MaxBytesCeiling)
        {
            return $"Mcp:Download:MaxBytes is {download.MaxBytes}; it must be between 1 and {DownloadOptions.MaxBytesCeiling} "
                 + "(the parse service refuses the message a larger attachment would arrive in).";
        }

        if (string.IsNullOrWhiteSpace(download.PublicOrigin))
        {
            return "Mcp:Download:Enabled is true but Mcp:Download:PublicOrigin is empty. "
                 + "Set it to the origin agents reach this server on, e.g. https://mail.example.com.";
        }

        // Origin only: a path, query or userinfo would be silently dropped or
        // end up in every URL handed out.
        if (!Uri.TryCreate(download.PublicOrigin, UriKind.Absolute, out var origin)
            || (origin.Scheme != Uri.UriSchemeHttps && origin.Scheme != Uri.UriSchemeHttp)
            || origin.UserInfo.Length > 0
            || !string.Equals(origin.GetLeftPart(UriPartial.Authority), download.PublicOrigin.TrimEnd('/'), StringComparison.OrdinalIgnoreCase))
        {
            return $"Mcp:Download:PublicOrigin '{download.PublicOrigin}' is not a bare origin. "
                 + "Use scheme, host and optional port only, e.g. https://mail.example.com.";
        }

        if (!HostGuard.BuildAllowedHosts(options.AllowedHosts).Contains(origin.Host))
        {
            return $"Mcp:Download:PublicOrigin names host '{origin.Host}', which Mcp:AllowedHosts does not allow. "
                 + "Every download would be refused with 403.";
        }

        // The exemption is for a client on this machine, where the mail tools
        // are already open to every local process.
        if (HostGuard.Loopback.Contains(origin.Host, StringComparer.OrdinalIgnoreCase)) return null;

        if (origin.Scheme != Uri.UriSchemeHttps)
            return $"Mcp:Download:PublicOrigin '{download.PublicOrigin}' must use https: the grant and the file would cross the network in the clear.";

        if (!options.Access.Enabled)
        {
            return "Mcp:Download:Enabled is true for a public origin but Mcp:Access:Enabled is false. "
                 + "Downloads need the edge to let /download through without a login, so the origin must validate "
                 + "every other path itself. Turn on Mcp:Access (docs/remote-access-cloudflare.md) or turn downloads off.";
        }

        return null;
    }

    /// <summary>The configured origin with no trailing slash. Call only after <see cref="Problem"/> returned null.</summary>
    public static Uri Origin(DownloadOptions options) => new(options.PublicOrigin.TrimEnd('/'));
}
