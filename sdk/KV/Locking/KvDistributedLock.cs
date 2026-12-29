using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using NATS.Client.KeyValueStore;

namespace CLOOPS.NATS.Locking;

/// <summary>
/// Represents the locker to enable distributed locking functionality
/// </summary>
internal sealed class KvDistributedLock(INatsKVStore kv, KvDistributedLockOptions? options = null)
{
    private readonly KvDistributedLockOptions _opt = options ?? new KvDistributedLockOptions();

    /// <summary>
    /// Tries to take the lock until the timeout. Losing a race is contention and is retried, and so is a failure
    /// that a short outage explains. When the last try ended in such a failure, it is thrown, because nobody
    /// knows then whether the lock is taken. Any other failure throws at once.
    /// </summary>
    /// <returns>The handle, or null when someone else kept the lock or the timeout is zero or less.</returns>
    internal async Task<DistributedLockHandle?> TryAcquireAsync(string key, TimeSpan? timeout = null, string? ownerId = null, CancellationToken ct = default)
    {
        var startedAt = Stopwatch.GetTimestamp();
        var limit = timeout ?? _opt.DefaultAcquireTimeout;
        var abandoned = new HashSet<string>();
        Exception? failure = null;

        while (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(startedAt) < limit)
        {
            // A failed try is released in the background by its lease id, so the next one needs its own.
            var lease = new LockLease(kv, key, ownerId ?? _opt.OwnerId, _opt);
            try
            {
                var (taken, holder) = await TryTakeAsync(lease, key, ct).ConfigureAwait(false);
                if (taken)
                    return new DistributedLockHandle(lease, _opt.RenewInterval);

                // After a failure, only a holder that is not one of our own tries proves that the lock is taken: a
                // lost race may have been against the cleanup of such a try.
                if (abandoned.Count == 0 || (holder is not null && !abandoned.Contains(holder)))
                    failure = null;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && TransientNatsErrors.IsTransient(ex, kv.JetStreamContext.Connection.Opts))
            {
                if (failure is null)
                    Logger.LogWarning(ex, "NATS did not answer while acquiring lock {Key}; trying until {Timeout} have passed", key, limit);
                failure = ex;
                abandoned.Add(lease.Id);
            }

            await _opt.PauseAsync(ct).ConfigureAwait(false);
        }

        if (failure is not null && !ct.IsCancellationRequested)
            ExceptionDispatchInfo.Throw(failure);
        return null;
    }

    private ILogger Logger => kv.JetStreamContext.Connection.Opts.LoggerFactory.CreateLogger<CloopsNatsClient>();

    /// <returns>Whether the lock was taken; if not, the lease id of its holder, or null when a race was lost.</returns>
    private async Task<(bool Taken, string? Holder)> TryTakeAsync(LockLease lease, string key, CancellationToken ct)
    {
        // Without a limit, NATS.Net waits for a lost connection to come back, however long that takes.
        using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
        attempt.CancelAfter(_opt.AttemptTimeout);
        try
        {
            var (revision, doc) = await kv.ReadLockAsync(key, attempt.Token).ConfigureAwait(false);
            var isFree = doc is null || DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() >= doc.Value.expiresAtUnixMs;
            return isFree ? (await lease.TryTakeAsync(revision, attempt.Token).ConfigureAwait(false), null) : (false, doc!.Value.leaseId ?? "");
        }
        catch (OperationCanceledException e) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException($"NATS did not answer within {_opt.AttemptTimeout} while acquiring lock '{key}'.", e);
        }
    }
}
