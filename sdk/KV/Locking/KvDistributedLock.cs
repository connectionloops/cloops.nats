using System.Diagnostics;
using NATS.Client.KeyValueStore;

namespace CLOOPS.NATS.Locking;

/// <summary>
/// Represents the locker to enable distributed locking functionality
/// </summary>
internal sealed class KvDistributedLock(INatsKVStore kv, KvDistributedLockOptions? options = null)
{
    private readonly KvDistributedLockOptions _opt = options ?? new KvDistributedLockOptions();

    /// <summary>
    /// Tries to take the lock until the timeout. Losing a race is contention and is retried; any other failure throws.
    /// </summary>
    /// <returns>The handle, or null when the lock stayed taken.</returns>
    internal async Task<DistributedLockHandle?> TryAcquireAsync(string key, TimeSpan? timeout = null, string? ownerId = null, CancellationToken ct = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var limit = timeout ?? _opt.AcquireRetryMaxDelay * 1.5;
        var lease = new LockLease(kv, key, ownerId ?? _opt.OwnerId, _opt);

        while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(startedAt) < limit)
        {
            if (await TryTakeAsync(lease, key, ct).ConfigureAwait(false))
                return new DistributedLockHandle(lease, _opt.RenewInterval);

            await Task.Delay(Jittered(_opt.AcquireRetryBaseDelay, _opt.AcquireRetryMaxDelay), ct).ConfigureAwait(false);
        }

        return null;
    }

    private async Task<bool> TryTakeAsync(LockLease lease, string key, CancellationToken ct)
    {
        // Without a limit, NATS.Net waits for a lost connection to come back, however long that takes.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(_opt.AttemptTimeout);
        try
        {
            var (revision, doc) = await kv.ReadLockAsync(key, attempt.Token).ConfigureAwait(false);
            var isFree = doc is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= doc.Value.expiresAtUnixMs;
            return isFree && await lease.TryTakeAsync(revision, attempt.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"NATS did not answer within {_opt.AttemptTimeout} while acquiring lock '{key}'.", e);
        }
    }

    private static TimeSpan Jittered(TimeSpan min, TimeSpan max) => min + Random.Shared.NextDouble() * (max - min);
}
