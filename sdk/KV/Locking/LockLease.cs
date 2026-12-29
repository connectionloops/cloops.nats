using System.Diagnostics;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;

namespace CLOOPS.NATS.Locking;

/// <summary>
/// One acquisition of a lock key. Every write is a compare-and-set on the latest revision, so it can only
/// succeed while nobody else has written the key. Not thread safe: use one operation at a time.
/// </summary>
internal sealed class LockLease(INatsKVStore kv, string key, string ownerId, KvDistributedLockOptions options)
{
    private readonly string _id = Guid.NewGuid().ToString("N");

    /// <summary>Unique to this acquisition; stored with the lock.</summary>
    internal string Id => _id;

    private ulong _revision;
    private long _writtenAt;

    /// <summary>
    /// Time left in which nobody else may take the lock, by this process's monotonic clock. It ends 10% before
    /// the stored expiry, which gives the holder time to stop and absorbs small clock differences.
    /// </summary>
    internal TimeSpan Remaining
    {
        get
        {
            var left = options.LeaseDuration * 0.9 - Stopwatch.GetElapsedTime(_writtenAt);
            return left > TimeSpan.Zero ? left : TimeSpan.Zero;
        }
    }

    /// <summary>Takes the key if its latest revision is still <paramref name="revision"/>; 0 means it has none.</summary>
    /// <returns>False when another client wrote the key first.</returns>
    internal async Task<bool> TryTakeAsync(ulong revision, CancellationToken ct)
    {
        _revision = revision;
        try
        {
            return await WriteAsync(ct).ConfigureAwait(false) switch
            {
                null => true,
                NatsKVWrongLastRevisionException => false,
                var error => throw error,
            };
        }
        catch
        {
            _ = AbandonAsync(); // in the background, so the caller's cancellation is not delayed
            throw;
        }
    }

    /// <summary>
    /// Best-effort release after a failed take whose write may still have reached the server, or may yet do so.
    /// Never throws, and deletes only a document with our lease id.
    /// </summary>
    private async Task AbandonAsync()
    {
        using var timeout = new CancellationTokenSource(KvDistributedLockOptions.ReleaseTimeout);
        while (!timeout.IsCancellationRequested)
        {
            try
            {
                var (revision, doc) = await kv.ReadLockAsync(key, timeout.Token).ConfigureAwait(false);
                if (doc?.leaseId == _id)
                {
                    _revision = revision;
                    await ReleaseAsync(timeout.Token).ConfigureAwait(false);
                    return;
                }

                if (revision > _revision) return; // someone else wrote first, so our write can no longer succeed
            }
            catch (Exception)
            {
                // Transient, or out of time: the lease expires by itself.
            }

            await Task.Delay(options.AcquireRetryBaseDelay, timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    /// <summary>Extends the lease, retrying until <paramref name="ct"/> is cancelled.</summary>
    /// <returns>False when the lock is no longer ours.</returns>
    internal Task<bool> RenewAsync(CancellationToken ct) => RetryWhileOursAsync(WriteAsync, ct);

    /// <summary>Deletes the key if it is still ours, retrying until <paramref name="ct"/> is cancelled.</summary>
    internal Task ReleaseAsync(CancellationToken ct) => RetryWhileOursAsync(DeleteAsync, ct);

    private async Task<Exception?> WriteAsync(CancellationToken ct)
    {
        // Taken before the wall clock and the request, so Remaining never outlives the stored expiry.
        var startedAt = Stopwatch.GetTimestamp();
        var doc = new LockDoc(ownerId, DateTimeOffset.UtcNow.Add(options.LeaseDuration).ToUnixTimeMilliseconds(), _id);
        var written = await kv.TryUpdateAsync(key, doc, _revision, cancellationToken: ct).ConfigureAwait(false);
        if (!written.Success) return written.Error;

        (_revision, _writtenAt) = (written.Value, startedAt);
        return null;
    }

    private async Task<Exception?> DeleteAsync(CancellationToken ct)
    {
        var deleted = await kv.TryDeleteAsync(key, new NatsKVDeleteOpts { Revision = _revision }, ct).ConfigureAwait(false);
        return deleted.Success ? null : deleted.Error;
    }

    private async Task<bool> RetryWhileOursAsync(Func<CancellationToken, Task<Exception?>> write, CancellationToken ct)
    {
        while (true)
        {
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(options.AttemptTimeout);
            try
            {
                var error = await write(attempt.Token).ConfigureAwait(false);
                if (error is null) return true;

                // Either someone took the lock, or an earlier write of ours was applied and its reply was lost.
                if (error is NatsKVWrongLastRevisionException && !await RefreshRevisionAsync(attempt.Token).ConfigureAwait(false))
                    return false;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Transient (timeout, disconnect): the outcome is unknown, so try again.
            }

            await Task.Delay(options.AcquireRetryBaseDelay, ct).ConfigureAwait(false);
        }
    }

    /// <summary>Adopts the key's latest revision if we wrote it.</summary>
    /// <returns>False when the lock is no longer ours.</returns>
    private async Task<bool> RefreshRevisionAsync(CancellationToken ct)
    {
        var (revision, doc) = await kv.ReadLockAsync(key, ct).ConfigureAwait(false);
        if (revision < _revision) return true; // a replica that is behind; ask again
        if (doc?.leaseId != _id) return false;

        _revision = revision;
        return true;
    }
}
