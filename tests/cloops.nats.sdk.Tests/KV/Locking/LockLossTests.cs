using System.Diagnostics;
using CLOOPS.NATS.Locking;
using Xunit;

namespace cloops.nats.sdk.Tests;

public class LockLossTests : LockTestBase
{
    [JetStreamFact]
    public async Task StolenByAnotherHandleWithTheSameOwnerId_SignalsLoss_AndDisposeLeavesTheThiefAlone()
    {
        var handle = await AcquireAsync();
        var thief = new LockDoc(Short.OwnerId, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeMilliseconds(), "thief");
        await Store.PutAsync(Key, thief);

        // The lease has not run out yet, so only the theft can cause this.
        Assert.True(await IsLostWithinAsync(handle, Short.LeaseDuration / 2));

        await handle.DisposeAsync();
        Assert.Equal(thief, (await Store.GetEntryAsync<LockDoc>(Key)).Value);
    }

    [JetStreamFact]
    public async Task DeletedKey_SignalsLoss()
    {
        await using var handle = await AcquireAsync();
        await Store.DeleteAsync(Key);

        Assert.True(await IsLostWithinAsync(handle, Short.LeaseDuration / 2));
    }

    [JetStreamFact]
    public async Task ServerDown_SignalsLossBeforeAnyoneElseCanTakeTheLock_AndDisposeDoesNotThrow()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var handle = await AcquireThroughAsync(client);

        proxy.Stop();
        Assert.True(await IsLostWithinAsync(handle, Short.LeaseDuration * 2));

        var expiresAt = (await Store.GetEntryAsync<LockDoc>(Key)).Value.expiresAtUnixMs;
        Assert.True(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() < expiresAt);

        var disposing = Stopwatch.StartNew();
        await handle.DisposeAsync();
        Assert.True(disposing.Elapsed < TimeSpan.FromSeconds(4), $"took {disposing.Elapsed}");
    }

    [JetStreamFact]
    public async Task ShortOutage_IsRetried_AndTheLockIsKept()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var handle = await AcquireThroughAsync(client);

        for (var i = 0; i < 3; i++)
        {
            proxy.Stop();
            await Task.Delay(600);
            proxy.Start();
            Assert.Null(await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(2.5)));
        }

        Assert.False(handle.LockLost.IsCancellationRequested);
        await handle.DisposeAsync();
        await AssertReleasedAsync();
    }

    [JetStreamFact(Timeout = 30_000)]
    public async Task RenewalAppliedButReplyLost_IsRecognisedAsOurs()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var handle = await AcquireThroughAsync(client);
        var before = (await Store.GetEntryAsync<LockDoc>(Key)).Revision;

        proxy.DropReplies();
        while ((await Store.GetEntryAsync<LockDoc>(Key)).Revision == before) await Task.Delay(20);
        proxy.Stop();
        proxy.Start();

        Assert.Null(await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(4)));
        Assert.False(handle.LockLost.IsCancellationRequested);
        await handle.DisposeAsync();
        await AssertReleasedAsync();
    }

    private async Task<DistributedLockHandle> AcquireThroughAsync(CLOOPS.NATS.CloopsNatsClient client)
    {
        var locker = new KvDistributedLock(await client.KvContext.GetStoreAsync(Bucket), Short);
        return Assert.IsType<DistributedLockHandle>(await locker.TryAcquireAsync(Key));
    }
}
