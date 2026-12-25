using NATS.Client.KeyValueStore;

namespace CLOOPS.NATS.Locking;

internal static class LockStoreExtensions
{
    /// <summary>
    /// Reads the latest revision of a lock key. The document is null when nobody holds the lock: the key was
    /// deleted (the revision is that of the delete marker) or never existed (revision 0).
    /// </summary>
    internal static async Task<(ulong Revision, LockDoc? Doc)> ReadLockAsync(this INatsKVStore kv, string key, CancellationToken ct)
    {
        var entry = await kv.TryGetEntryAsync<LockDoc>(key, cancellationToken: ct).ConfigureAwait(false);
        if (entry.Success) return (entry.Value.Revision, entry.Value.Value);

        return entry.Error switch
        {
            NatsKVKeyDeletedException deleted => (deleted.Revision, null),
            NatsKVKeyNotFoundException => (0, null),
            var error => throw error,
        };
    }
}
