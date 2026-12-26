using CLOOPS.NATS.Locking;

namespace CLOOPS.NATS;

/// <content>KV stores and distributed locks.</content>
public partial class CloopsNatsClient
{
    /// <inheritdoc />
    public async Task SetupKVStoresAsync(CancellationToken ct = default)
    {
        var locksStoreContext = await KvContext.GetStoreAsync("locks", ct).ConfigureAwait(false);
        Locker = new KvDistributedLock(locksStoreContext);
    }

    /// <summary>
    /// Tries to acquire lock for given key
    /// </summary>
    /// <param name="key">key to get lock on</param>
    /// <param name="timeout">Keep trying until</param>
    /// <param name="ownerId">who are you. defaults to assembly plus host</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns>Lock handle if lock is acquired, null otherewise</returns>
    /// <exception cref="InvalidOperationException">If setup is incorrect</exception>
    public async Task<DistributedLockHandle?> AcquireDistributedLockAsync(string key, TimeSpan? timeout = null, string? ownerId = null, CancellationToken ct = default)
    {
        if (Locker == null)
        {
            await SetupKVStoresAsync(ct).ConfigureAwait(false);
        }

        if (Locker == null)
        {
            // something went wrong while setting up the locker
            throw new InvalidOperationException("Locker KV store is not set. Please make sure you have called `SetupKVStoresAsync` in your lifecycle");
        }

        return await Locker.TryAcquireAsync(key, timeout, ownerId, ct).ConfigureAwait(false);
    }
}
