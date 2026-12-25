using CLOOPS.NATS.Locking;
using Xunit;

namespace cloops.nats.sdk.Tests;

public class LockHoldTests : LockTestBase
{
    [JetStreamFact]
    public async Task HoldsAcrossManyRenewals_ThenReleasesImmediately()
    {
        var handle = await AcquireAsync();

        Assert.Null(await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(6)));
        Assert.False(handle.LockLost.IsCancellationRequested);

        await handle.DisposeAsync();
        await AssertReleasedAsync();
        Assert.False(handle.LockLost.IsCancellationRequested);
        await using var next = await AcquireAsync();
    }

    [JetStreamFact]
    public async Task DefaultOptions_HoldBeyond35Seconds()
    {
        var defaults = new KvDistributedLockOptions();
        await using var handle = await AcquireAsync(defaults);

        Assert.Null(await Locker(defaults).TryAcquireAsync(Key, TimeSpan.FromSeconds(37)));
        Assert.False(handle.LockLost.IsCancellationRequested);
    }

    [JetStreamFact]
    public async Task CancelledCallerToken_KeepsTheLockUntilDispose_ThenReleases()
    {
        using var caller = new CancellationTokenSource();
        var handle = await AcquireAsync(ct: caller.Token);
        await caller.CancelAsync();

        Assert.Null(await Locker().TryAcquireAsync(Key, TimeSpan.FromSeconds(3)));

        await handle.DisposeAsync();
        await AssertReleasedAsync();
    }

    [JetStreamFact]
    public async Task DisposeRacingRenewals_AlwaysReleases_AndIsIdempotent()
    {
        var eager = new KvDistributedLockOptions { RenewInterval = TimeSpan.FromMilliseconds(1) };
        for (var i = 0; i < 100; i++)
        {
            var handle = await AcquireAsync(eager);
            await Task.Delay(i % 10);

            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => handle.DisposeAsync().AsTask())));
            await AssertReleasedAsync();
        }
    }

    [JetStreamFact]
    public async Task SecondDispose_DoesNotReleaseTheNextHolder()
    {
        var first = await AcquireAsync();
        await first.DisposeAsync();
        await using var second = await AcquireAsync();

        await first.DisposeAsync();

        Assert.Null(await Locker().TryAcquireAsync(Key));
    }
}
