using System.Diagnostics;
using CLOOPS.NATS.Locking;
using Microsoft.Extensions.Logging;

namespace CLOOPS.NATS;

/// <content>KV stores and distributed locks.</content>
public partial class CloopsNatsClient
{
    /// <inheritdoc />
    public Task SetupKVStoresAsync(CancellationToken ct = default)
        => RetryAtStartupAsync(
            "The lock bucket",
            async token =>
            {
                await OpenLockBucketAsync(token).ConfigureAwait(false);
                return true;
            },
            Stopwatch.GetTimestamp(),
            logger: null,
            ct);

    private async Task OpenLockBucketAsync(CancellationToken ct)
        => Locker = new KvDistributedLock(await KvContext.GetStoreAsync("locks", ct).ConfigureAwait(false));

    /// <summary>
    /// Tries to acquire lock for given key
    /// </summary>
    /// <param name="key">key to get lock on</param>
    /// <param name="timeout">Keep trying until</param>
    /// <param name="ownerId">who are you. defaults to assembly plus host</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Lock handle if lock is acquired, null when someone else kept it or <paramref name="timeout"/> is zero or less</returns>
    /// <remarks>
    /// A failure that a short outage explains is retried until the timeout, and then thrown: null never stands
    /// for a fault. With a timeout of zero or less the lock is not tried at all. A try without an answer takes about 5 seconds, so the call can exceed a shorter timeout.
    /// </remarks>
    /// <exception cref="InvalidOperationException">If setup is incorrect</exception>
    public async Task<DistributedLockHandle?> AcquireDistributedLockAsync(string key, TimeSpan? timeout = null, string? ownerId = null, CancellationToken ct = default)
    {
        if (Locker == null)
        {
            timeout = await SetupLockerAsync(timeout, ct).ConfigureAwait(false);
        }

        if (Locker == null)
        {
            // something went wrong while setting up the locker
            throw new InvalidOperationException("Locker KV store is not set. Please make sure you have called `SetupKVStoresAsync` in your lifecycle");
        }

        return await Locker.TryAcquireAsync(key, timeout, ownerId, ct).ConfigureAwait(false);
    }

    /// <summary>Opens the bucket within the caller's timeout, and returns what is left of it.</summary>
    private async Task<TimeSpan?> SetupLockerAsync(TimeSpan? timeout, CancellationToken ct)
    {
        var options = new KvDistributedLockOptions();
        var limit = timeout ?? options.DefaultAcquireTimeout;
        var startedAt = Stopwatch.GetTimestamp();
        for (var retried = false; ; retried = true)
        {
            // Without a limit, NATS.Net waits for a lost connection to come back, however long that takes.
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
            attempt.CancelAfter(options.AttemptTimeout);
            try
            {
                await OpenLockBucketAsync(attempt.Token).ConfigureAwait(false);
                if (!retried)
                    return timeout;

                // At least one try, or the caller would be told that the lock is taken.
                var left = limit - Stopwatch.GetElapsedTime(startedAt);
                return left > options.AcquireRetryBaseDelay ? left : options.AcquireRetryBaseDelay;
            }
            catch (OperationCanceledException ex) when (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(startedAt) >= limit)
            {
                throw new TimeoutException($"NATS did not answer within {options.AttemptTimeout} while opening the lock bucket.", ex);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Stopwatch.GetElapsedTime(startedAt) < limit && TransientNatsErrors.IsTransient(ex, Connection.Opts))
            {
                Connection.Opts.LoggerFactory.CreateLogger<CloopsNatsClient>().LogWarning(ex, "NATS did not answer while opening the lock bucket; trying until {Timeout} have passed", limit);
            }

            await options.PauseAsync(ct).ConfigureAwait(false);
        }
    }
}
