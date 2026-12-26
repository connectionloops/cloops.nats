using CLOOPS.NATS.Locking;
using NATS.Client.Core;
using NATS.Client.KeyValueStore;
using Xunit;

namespace cloops.nats.sdk.Tests;

public class LockContentionTests : LockTestBase
{
    private const int Contenders = 32;

    [JetStreamFact]
    public async Task Race_HasOneWinner_AndTheRestGetNull()
    {
        // A free lock is a key that never existed, or one with a delete or purge marker.
        Func<Task>[] free = [() => Task.CompletedTask, () => Store.DeleteAsync(Key).AsTask(), () => Store.PurgeAsync(Key).AsTask()];
        foreach (var prepare in free)
        {
            await prepare();
            var handles = await Task.WhenAll(Enumerable.Range(0, Contenders).Select(_ => Locker().TryAcquireAsync(Key)));

            var winner = Assert.Single(handles, h => h is not null);
            await winner!.DisposeAsync();
        }
    }

    [JetStreamFact]
    public async Task ExpiredLock_IsStolenByOneContender()
    {
        await Store.PutAsync(Key, new LockDoc("crashed", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()));

        var handles = await Task.WhenAll(Enumerable.Range(0, Contenders).Select(_ => Locker().TryAcquireAsync(Key)));

        await Assert.Single(handles, h => h is not null)!.DisposeAsync();
    }

    [JetStreamFact]
    public async Task PatientContenders_AllWin_OneAtATime()
    {
        int inside = 0, overlaps = 0;

        await Task.WhenAll(Enumerable.Range(0, 10).Select(async _ =>
        {
            await using var handle = Assert.IsType<DistributedLockHandle>(await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(30)));
            if (Interlocked.Increment(ref inside) != 1) Interlocked.Increment(ref overlaps);
            await Task.Delay(20);
            Interlocked.Decrement(ref inside);
        }));

        Assert.Equal(0, overlaps);
    }

    [JetStreamFact]
    public async Task MissingBucket_Throws()
    {
        await using var client = Connect(Url);
        var doomed = await client.KvContext.CreateStoreAsync($"{Bucket}_gone");
        await client.KvContext.DeleteStoreAsync($"{Bucket}_gone");

        await Assert.ThrowsAnyAsync<NatsException>(() => new KvDistributedLock(doomed, Short).TryAcquireAsync(Key));
    }

    [JetStreamFact(Timeout = 10_000)]
    public async Task UnreachableServer_Throws()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var store = await client.KvContext.GetStoreAsync(Bucket);
        proxy.Stop();
        while (client.Connection.ConnectionState == NatsConnectionState.Open) await Task.Delay(10);

        await Assert.ThrowsAsync<TimeoutException>(() => new KvDistributedLock(store, Short).TryAcquireAsync(Key));
    }

    [JetStreamFact]
    public async Task InvalidKey_Throws() =>
        await Assert.ThrowsAsync<NatsKVException>(() => Locker().TryAcquireAsync("not:valid"));
}
