using CLOOPS.NATS;
using CLOOPS.NATS.Locking;
using cloops.nats.sdk.Tests.Outages;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests;

/// <summary>An outage during an acquisition is ridden out, or reported as what it is.</summary>
public class LockOutageTests : LockTestBase
{
    [JetStreamFact]
    public async Task ShortOutage_IsRiddenOut_WithinTheTimeout()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var store = await client.KvContext.GetStoreAsync(Bucket);
        proxy.Stop();
        while (client.Connection.ConnectionState == NatsConnectionState.Open) await Task.Delay(10);

        var acquiring = new KvDistributedLock(store, Short).TryAcquireAsync(Key, TimeSpan.FromSeconds(15));
        await Task.Delay(1500); // longer than one try
        proxy.Start();

        await using var handle = Assert.IsType<DistributedLockHandle>(await acquiring);
        Assert.False(await IsLostWithinAsync(handle, TimeSpan.FromSeconds(3))); // the failed tries' cleanup leaves it alone
    }

    [JetStreamFact]
    public async Task LostReply_IsRiddenOut_AndNeverTakenForSomeoneElsesLock()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        var store = await client.KvContext.GetStoreAsync(Bucket);
        var writes = FaultyWriteStore.Wrap(store, WriteFault.LostReply, faults: 1);

        await using var handle = Assert.IsType<DistributedLockHandle>(await new KvDistributedLock(writes, Short).TryAcquireAsync(Key, TimeSpan.FromSeconds(10)));

        Assert.False(await IsLostWithinAsync(handle, TimeSpan.FromSeconds(3)));
    }

    [JetStreamFact]
    public async Task HeldLock_IsStillNull()
    {
        await using var holder = await AcquireAsync();

        Assert.Null(await Locker().TryAcquireAsync(Key));
    }

    [JetStreamFact(Timeout = 30_000)]
    public async Task FirstLock_WithoutAConnection_ThrowsInsteadOfWaitingForever()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url);
        await client.ConnectAsync();
        proxy.Stop();
        while (client.Connection.ConnectionState == NatsConnectionState.Open) await Task.Delay(10);

        await Assert.ThrowsAsync<TimeoutException>(() => client.AcquireDistributedLockAsync(Key));
    }

    [OwnServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LameDuckAndRestart_AreRiddenOut(bool stopsJetStreamFirst)
    {
        await using var server = new NatsContainer(stopsJetStreamFirst);
        await server.StartAsync();
        await using var client = Connect(server.Url);
        await client.KvContext.CreateStoreAsync("locks");
        await using (Assert.IsType<DistributedLockHandle>(await client.AcquireDistributedLockAsync("warm-up"))) { }

        await server.EnterLameDuckModeAsync();
        if (!stopsJetStreamFirst)
        {
            await Assert.IsType<DistributedLockHandle>(await client.AcquireDistributedLockAsync(Key)).DisposeAsync(); // still served
            await server.WaitForExitAsync();
        }

        await Assert.ThrowsAnyAsync<Exception>(() => client.AcquireDistributedLockAsync(Key)); // not null: nobody holds it
        var acquiring = client.AcquireDistributedLockAsync(Key, TimeSpan.FromSeconds(60));
        await server.WaitForExitAsync();
        await server.StartAsync();

        await Assert.IsType<DistributedLockHandle>(await acquiring).DisposeAsync();
    }
}
