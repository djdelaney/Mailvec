using System.Text;

namespace Mailvec.Mcp.Downloads;

/// <summary>The fixed fetch script, and the file name it is safe to use with it.</summary>
internal static class DownloadRecipe
{
    /// <summary>
    /// Returned as its own text block, because inside the JSON one every quote
    /// would reach the model as \u0022 or \u0027 to undo by hand. No value is filled in: the caller sets four
    /// variables. The token goes to curl on stdin, never its command line. The
    /// file appears at <c>$out</c> only after the hash matches, and an existing
    /// file is refused before the single-use grant is spent. The
    /// proxy and http status codes tell a sandbox that blocks the host from a
    /// refusal by the server; curl's exit code alone does not.
    /// </summary>
    public const string Fetch =
        """
        # First set, in single quotes: url=<downloadUrl> token=<token> sha=<sha256> out=<directory>/<saveAs>
        (
        umask 077
        [ ! -e "$out" ] || { echo "Not fetched: $out already exists. The grant is unused."; exit 1; }
        tmp=$(mktemp "$(dirname "$out")/.mailvec-download.XXXXXX") || exit 1
        trap 'rm -f "$tmp"' EXIT
        status=$(printf 'Authorization: MailvecDownload %s\n' "$token" |
          curl -sS --max-time 150 -H @- -o "$tmp" -w '%{http_connect} %{http_code}' "$url")
        rc=$?
        echo "curl exit=$rc, proxy status and http status: $status"
        case "$status" in
          *' 200') ;;
          *' 404') echo "The grant was refused (used, expired or unknown). Create ONE new grant and retry once."; exit 1 ;;
          '200 000') echo "The proxy allowed the host but no reply came back. The grant may still be unused: run this once more, then tell the user."; exit 1 ;;
          *' 000') echo "Never reached Mailvec, so the grant is unused. This sandbox's network policy probably blocks the host: tell the user to allow it. Do not loop."; exit 1 ;;
          *) echo "Refused before the grant was checked (Cloudflare or a host/network rule). Tell the user. Do not loop."; exit 1 ;;
        esac
        got=$( (sha256sum 2>/dev/null || shasum -a 256) < "$tmp" | cut -d' ' -f1)
        [ "$rc" = 0 ] && [ "$got" = "$sha" ] || { echo "Incomplete or altered transfer, deleted. Create ONE new grant and retry once."; exit 1; }
        mv -n "$tmp" "$out"
        [ ! -e "$tmp" ] || { echo "Verified but not saved: $out appeared meanwhile or cannot be written."; exit 1; }
        echo "Saved and verified: $out"
        )
        """;

    private const int MaxNameChars = 100;

    /// <summary>
    /// A name built only from ASCII letters, digits, <c>.</c>, <c>_</c> and
    /// <c>-</c>, starting with a letter or digit. The sender chose the real
    /// name and an agent will paste this one into a shell command.
    /// </summary>
    public static string SafeName(string fileName, int partIndex)
    {
        // The extension separately, so a name in another script keeps it.
        var dot = fileName.LastIndexOf('.');
        var ext = dot >= 0 ? fileName[(dot + 1)..] : "";
        if (ext.Length is 0 or > 12 || !ext.All(char.IsAsciiLetterOrDigit)) (dot, ext) = (-1, "");
        else ext = "." + ext;

        var stem = Clean(dot >= 0 ? fileName[..dot] : fileName);
        if (stem.Length == 0) stem = $"attachment-{partIndex}";
        if (stem.Length + ext.Length > MaxNameChars) stem = stem[..(MaxNameChars - ext.Length)].TrimEnd('.', '-', '_');
        return stem + ext;
    }

    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            var safe = char.IsAsciiLetterOrDigit(c) || c is '.' or '-' ? c : '_';
            if (safe == '_' && sb.Length > 0 && sb[^1] == '_') continue;
            sb.Append(safe);
        }
        return sb.ToString().Trim('.', '-', '_');
    }
}
