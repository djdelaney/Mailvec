using System.Diagnostics.CodeAnalysis;
using System.Security.Cryptography;
using System.Text;

namespace Mailvec.Mcp.Downloads;

/// <summary>Fixed bounds for attachment downloads. Not configuration: tests are the only other caller.</summary>
internal sealed record DownloadLimits(long MaxBytesPerFile)
{
    public int MaxGrants { get; init; } = 4;

    /// <summary>Two full-size files. Everything reserved, held or being sent counts against it.</summary>
    public long MaxTotalBytes { get; init; } = 2 * MaxBytesPerFile;

    public TimeSpan Lifetime { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How often an expired grant is looked for again when its timer beat the wall clock.</summary>
    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long one send may take; a slow reader would otherwise hold its buffer indefinitely.</summary>
    public TimeSpan SendDeadline { get; init; } = TimeSpan.FromSeconds(120);

    /// <summary>How long a call waits for the one decode slot before saying "busy".</summary>
    public TimeSpan DecodeWait { get; init; } = TimeSpan.FromSeconds(15);
}

/// <summary>What the agent needs to fetch one attachment. <see cref="Token"/> exists here and nowhere else.</summary>
internal sealed record IssuedGrant(string Id, string Token, DateTimeOffset ExpiresAt, string Sha256);

/// <summary>
/// The live download grants: decoded attachment bytes, in memory only, each
/// claimable once with its token until it expires.
///
/// <para>Three rules are silent if broken. <b>Capacity is reserved before
/// anything is decoded</b> (<see cref="TryReserve"/>), at the full per-file
/// ceiling, so concurrent calls cannot each hold a file and only then find the
/// budget full. <b>Bytes count until nothing references them</b>: a claimed
/// grant stays in the budget until its <see cref="Claim"/> is disposed, after
/// the send. <b>The token is never stored</b>, only its hash, and it is never
/// logged.</para>
///
/// <para>A refusal's cause is for the server log. The route answers every one
/// identically.</para>
/// </summary>
internal sealed class DownloadGrantStore(DownloadLimits limits, TimeProvider time)
{
    // Compared against when the id is unknown, so that case does the same work.
    private static readonly byte[] NoHash = new byte[SHA256.HashSizeInBytes];

    // How many finished grant ids to remember, purely so the log can say
    // "already used" or "expired" instead of "unknown".
    private const int MaxFinished = 64;

    private const long CollectThresholdBytes = 4 * 1024 * 1024;

    private readonly Lock _lock = new();
    private readonly Dictionary<string, Grant> _live = new(StringComparer.Ordinal);
    private readonly Queue<(string Id, string Outcome)> _finished = new();
    private int _slots;
    private long _bytes;

    /// <summary>One attachment is decoded at a time; the transient copies are what this bounds.</summary>
    private readonly SemaphoreSlim _decode = new(1, 1);

    public DownloadLimits Limits => limits;

    /// <summary>Bytes reserved, held or being sent.</summary>
    internal long BytesInUse { get { lock (_lock) return _bytes; } }

    internal int SlotsInUse { get { lock (_lock) return _slots; } }

    /// <summary>Take a slot and a full-size byte reservation, or null when either is exhausted.</summary>
    public Reservation? TryReserve()
    {
        lock (_lock)
        {
            // Timers release expired grants; this covers one that has not fired yet.
            RemoveExpired();
            if (_slots >= limits.MaxGrants || _bytes + limits.MaxBytesPerFile > limits.MaxTotalBytes) return null;
            _slots++;
            _bytes += limits.MaxBytesPerFile;
            return new Reservation(this);
        }
    }

    /// <summary>The decode slot, or null when it stayed busy for <see cref="DownloadLimits.DecodeWait"/>.</summary>
    public IDisposable? TryEnterDecode() =>
        _decode.Wait(limits.DecodeWait) ? new DecodeSlot(_decode) : null;

    /// <summary>
    /// Give a large download's buffers back to the system now. A 25 MB file
    /// leaves about 180 MB of dead large-object buffers behind (message, parser
    /// response, decoded copies), and left alone the runtime lets them pile up:
    /// measured 2026-12-30, 14 downloads in a row passed 1.3 GB and were still
    /// climbing, against about 670 MB with this. In the container the excess
    /// evicts the page-cached vectors search depends on (compose.yml's
    /// mem_limit note), so the blocking collection is the cheaper side. Sized by
    /// the message, which is known even when the decode failed. Small ones are
    /// not worth it.
    /// </summary>
    public void CollectAfter(long messageBytes)
    {
        if (messageBytes >= CollectThresholdBytes)
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
    }

    /// <summary>
    /// Spend the grant. Exactly one caller with the right token succeeds; a
    /// wrong token does not spend it, so a prober cannot burn a grant.
    /// </summary>
    public bool TryClaim(string id, string token, [NotNullWhen(true)] out Claim? claim, out string reason)
    {
        claim = null;
        var presented = SHA256.HashData(Encoding.UTF8.GetBytes(token));
        lock (_lock)
        {
            RemoveExpired();
            var grant = _live.GetValueOrDefault(id);
            var matches = CryptographicOperations.FixedTimeEquals(presented, grant?.TokenHash ?? NoHash);
            if (grant is null)
            {
                reason = _finished.FirstOrDefault(f => f.Id == id).Outcome ?? "unknown";
                return false;
            }
            if (!matches)
            {
                reason = "wrong token";
                return false;
            }
            Finish(grant, "already used");
            claim = new Claim(this, grant.Id, grant.Bytes);
            reason = "";
            return true;
        }
    }

    private IssuedGrant Issue(byte[] bytes)
    {
        if (bytes.LongLength > limits.MaxBytesPerFile)
            throw new ArgumentException("More bytes than were reserved.", nameof(bytes));

        var id = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes));
        var expiresAt = time.GetUtcNow() + limits.Lifetime;
        lock (_lock)
        {
            _bytes -= limits.MaxBytesPerFile - bytes.LongLength;
            var grant = new Grant(id, SHA256.HashData(Encoding.UTF8.GetBytes(token)), bytes, expiresAt);
            _live.Add(id, grant);
            // Frees the memory on time even if nobody calls again. Repeating,
            // because timers ignore clock changes and ExpiresAt does not: after
            // a step back a one-shot would find nothing expired and never return.
            grant.Timer = time.CreateTimer(_ => { lock (_lock) RemoveExpired(); }, null, limits.Lifetime, limits.SweepInterval);
        }
        return new IssuedGrant(id, token, expiresAt, sha256);
    }

    private void RemoveExpired()
    {
        var now = time.GetUtcNow();
        foreach (var grant in _live.Values.Where(g => g.ExpiresAt <= now).ToList())
        {
            Finish(grant, "expired");
            Release(grant.Bytes.LongLength);
        }
    }

    private void Finish(Grant grant, string outcome)
    {
        _live.Remove(grant.Id);
        grant.Timer?.Dispose();
        _finished.Enqueue((grant.Id, outcome));
        if (_finished.Count > MaxFinished) _finished.Dequeue();
    }

    private void Release(long bytes)
    {
        lock (_lock)
        {
            _slots--;
            _bytes -= bytes;
        }
    }

    private sealed class Grant(string id, byte[] tokenHash, byte[] bytes, DateTimeOffset expiresAt)
    {
        public string Id { get; } = id;
        public byte[] TokenHash { get; } = tokenHash;
        public byte[] Bytes { get; } = bytes;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public ITimer? Timer { get; set; }
    }

    /// <summary>Capacity held while an attachment is decoded. Disposing without <see cref="Issue"/> gives it back.</summary>
    internal sealed class Reservation(DownloadGrantStore store) : IDisposable
    {
        private bool _done;

        public IssuedGrant Issue(byte[] bytes)
        {
            ObjectDisposedException.ThrowIf(_done, this);
            var issued = store.Issue(bytes);
            _done = true;
            return issued;
        }

        public void Dispose()
        {
            if (_done) return;
            _done = true;
            store.Release(store.Limits.MaxBytesPerFile);
        }
    }

    /// <summary>A spent grant's bytes, for one send. The budget is released on dispose, so dispose after the last write.</summary>
    internal sealed class Claim(DownloadGrantStore store, string id, byte[] bytes) : IDisposable
    {
        private readonly long _length = bytes.LongLength;
        private byte[]? _bytes = bytes;

        public string GrantId { get; } = id;
        public ReadOnlyMemory<byte> Bytes => _bytes ?? throw new ObjectDisposedException(nameof(Claim));

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _bytes, null) is null) return;
            store.Release(_length);
        }
    }

    private sealed class DecodeSlot(SemaphoreSlim gate) : IDisposable
    {
        private int _released;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) == 0) gate.Release();
        }
    }
}
