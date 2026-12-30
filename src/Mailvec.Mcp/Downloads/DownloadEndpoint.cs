using System.Buffers;
using System.Diagnostics;
using Mailvec.Core.Options;
using Microsoft.Extensions.Options;

namespace Mailvec.Mcp.Downloads;

/// <summary>
/// <c>GET /download/{grantId}</c>: hands over one granted attachment, once.
///
/// <para><b>Requests arrive here unauthenticated by Cloudflare Access</b> (a
/// path-scoped Bypass application, because a shell has no Access session), so
/// the grant token is the whole check. Three rules follow. This one handler
/// owns EVERYTHING under the prefix, any method and any remainder; never map
/// another route there. It serves only bytes already held by
/// <see cref="DownloadGrantStore"/>: no file, database or parser is reachable
/// from it, so a flaw here exposes the live grants and not the mailbox. And
/// every refusal is the same empty 404, with the cause in the log only.</para>
/// </summary>
internal sealed partial class DownloadEndpoint(
    DownloadGrantStore store, IOptions<McpOptions> options, TimeProvider time, ILogger<DownloadEndpoint> logger)
{
    public const string Prefix = "/download";

    /// <summary>
    /// The Authorization scheme. A header, not a query parameter: URLs reach
    /// edge, tunnel and proxy logs.
    /// </summary>
    public const string Scheme = "MailvecDownload";

    private const int SecretLength = 64; // 32 random bytes, lower-case hex
    private const int ChunkBytes = 64 * 1024;
    private const int MaxRefusalLinesPerMinute = 20;

    private readonly string _host = DownloadConfiguration.Origin(options.Value.Download).Host;
    private readonly Lock _refusalLock = new();
    private DateTimeOffset _refusalWindow;
    private int _refusals;

    public static void Map(IEndpointRouteBuilder app)
    {
        var endpoint = app.ServiceProvider.GetRequiredService<DownloadEndpoint>();
        app.Map(Prefix + "/{**rest}", endpoint.HandleAsync);
    }

    private async Task HandleAsync(HttpContext context)
    {
        // On refusals too: it is how the operator's probe tells this 404 from
        // one sent by the tunnel (docs/remote-access-cloudflare.md).
        context.Response.Headers.CacheControl = "no-store, no-transform";
        context.Response.Headers.XContentTypeOptions = "nosniff";

        if (Refusal(context, out var claim) is { } reason)
        {
            LogRefusal(reason);
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        using (claim)
        {
            await SendAsync(context, claim!).ConfigureAwait(false);
        }
    }

    private string? Refusal(HttpContext context, out DownloadGrantStore.Claim? claim)
    {
        claim = null;
        var request = context.Request;
        if (!HttpMethods.IsGet(request.Method)) return "method";
        // Only the host the edge rule was written for. Another allowlisted name
        // reaching this route is a path nobody reviewed.
        if (!string.Equals(request.Host.Host, _host, StringComparison.OrdinalIgnoreCase)) return "host";

        var id = request.RouteValues["rest"] as string;
        if (!IsSecret(id)) return "malformed path";

        var authorization = request.Headers.Authorization;
        if (authorization.Count != 1) return "no token";
        var value = authorization[0]!;
        if (value.Length != Scheme.Length + 1 + SecretLength
            || !value.StartsWith(Scheme + " ", StringComparison.OrdinalIgnoreCase)
            || value[(Scheme.Length + 1)..] is not { } token || !IsSecret(token))
        {
            return "malformed token";
        }

        return store.TryClaim(id!, token, out claim, out var reason) ? null : reason;
    }

    private static bool IsSecret(string? value) =>
        value is { Length: SecretLength } && value.All(char.IsAsciiHexDigitLower);

    private async Task SendAsync(HttpContext context, DownloadGrantStore.Claim claim)
    {
        var started = Stopwatch.GetTimestamp();
        var bytes = claim.Bytes;
        var response = context.Response;
        response.ContentLength = bytes.Length;
        // Never the attachment's own type or name: both are the sender's
        // choice, and nothing here should be rendered.
        response.ContentType = "application/octet-stream";
        response.Headers.ContentDisposition = "attachment";

        using var deadline = new CancellationTokenSource(store.Limits.SendDeadline, time);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, context.RequestAborted);
        var sent = 0;
        // Chunked through a rented buffer so the server never queues a second
        // full copy, and so nothing downstream keeps a reference to the grant's
        // array once the claim is released.
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            while (sent < bytes.Length)
            {
                var chunk = bytes.Slice(sent, Math.Min(ChunkBytes, bytes.Length - sent));
                chunk.CopyTo(buffer);
                await response.Body.WriteAsync(buffer.AsMemory(0, chunk.Length), stop.Token).ConfigureAwait(false);
                await response.Body.FlushAsync(stop.Token).ConfigureAwait(false);
                sent += chunk.Length;
            }
            LogSent(claim.GrantId, sent, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        }
        catch (Exception ex)
        {
            // Exhaustive: whatever went wrong, the response is already partly
            // written and the only honest ending is to cut it, so curl reports
            // a short transfer. The type only; nothing here should quote text.
            LogIncomplete(claim.GrantId, sent, bytes.Length,
                deadline.IsCancellationRequested ? "deadline" : ex.GetType().Name);
            context.Abort();
        }
        finally
        {
            // Mail content: never hand it to the pool's next renter.
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    /// <summary>
    /// Refusals are caller-triggered and unauthenticated, so the log lines are
    /// capped. The cause is one of a fixed set; the presented id and token are
    /// never logged.
    /// </summary>
    private void LogRefusal(string reason)
    {
        int count;
        lock (_refusalLock)
        {
            var now = time.GetUtcNow();
            if (now - _refusalWindow >= TimeSpan.FromMinutes(1))
            {
                _refusalWindow = now;
                _refusals = 0;
            }
            count = ++_refusals;
        }
        if (count <= MaxRefusalLinesPerMinute) LogRefused(reason);
        else if (count == MaxRefusalLinesPerMinute + 1) LogRefusalsSuppressed();
    }

    [LoggerMessage(LogLevel.Information, "download grant={GrantId} sent bytes={Bytes} elapsedMs={ElapsedMs:F0}")]
    private partial void LogSent(string grantId, int bytes, double elapsedMs);

    [LoggerMessage(LogLevel.Warning, "download grant={GrantId} incomplete sent={Sent} of={Total} cause={Cause}")]
    private partial void LogIncomplete(string grantId, int sent, int total, string cause);

    [LoggerMessage(LogLevel.Warning, "download refused: {Reason}")]
    private partial void LogRefused(string reason);

    [LoggerMessage(LogLevel.Warning, "download refusals: more than 20 in a minute; not logging the rest of this minute")]
    private partial void LogRefusalsSuppressed();
}
