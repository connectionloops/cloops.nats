using System.Diagnostics;
using CLOOPS.NATS.Locking;
using NATS.Client.KeyValueStore;
using Xunit;

namespace cloops.nats.sdk.Tests;

/// <summary>An acquisition that fails once its write may have reached the server must not leave an orphan.</summary>
public class LockAbandonTests : LockTestBase
{
    // Long enough that an orphan cannot expire during a test. The attempt times out after 500 ms.
    private static readonly KvDistributedLockOptions Long = new()
    {
        LeaseDuration = TimeSpan.FromMinutes(1),
        RenewInterval = TimeSpan.FromSeconds(59),
    };

    [JetStreamFact]
    public async Task CancelledAfterTheWriteWasApplied_ReturnsAtOnce_AndReleases()
    {
        using var caller = new CancellationTokenSource();
        var acquiring = Faulty(WriteFault.LostReply).TryAcquireAsync(Key, ct: caller.Token);
        while (!(await Store.TryGetEntryAsync<LockDoc>(Key)).Success) await Task.Delay(5);

        var cancelling = Stopwatch.StartNew();
        await caller.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => acquiring);
        Assert.True(cancelling.ElapsedMilliseconds < 250, $"took {cancelling.Elapsed}");

        await AssertFreeAsync();
    }

    [JetStreamFact]
    public async Task FailedAfterTheWriteWasApplied_Releases()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => Faulty(WriteFault.LostReply).TryAcquireAsync(Key));

        await AssertFreeAsync();
    }

    [JetStreamFact]
    public async Task WriteAppliedAfterTheFailure_IsReleased()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => Faulty(WriteFault.LateRequest).TryAcquireAsync(Key));
        while (!(await Store.TryGetEntryAsync<LockDoc>(Key)).Success && !await IsDeletedAsync()) await Task.Delay(5);

        await AssertFreeAsync();
    }

    [JetStreamFact]
    public async Task NextHolder_IsNotReleased()
    {
        await Assert.ThrowsAsync<TimeoutException>(() => Faulty(WriteFault.LostRequest).TryAcquireAsync(Key));
        await using var next = await AcquireAsync(Long);

        await Task.Delay(KvDistributedLockOptions.ReleaseTimeout + TimeSpan.FromMilliseconds(300));

        Assert.True((await Store.TryGetEntryAsync<LockDoc>(Key)).Success);
    }

    private KvDistributedLock Faulty(WriteFault fault) => new(FaultyWriteStore.Wrap(Store, fault), Long);

    private async Task<bool> IsDeletedAsync() =>
        (await Store.TryGetEntryAsync<LockDoc>(Key)) is { Success: false, Error: NatsKVKeyDeletedException };

    private async Task AssertFreeAsync()
    {
        var next = await Locker(Long).TryAcquireAsync(Key, TimeSpan.FromSeconds(3));
        await Assert.IsType<DistributedLockHandle>(next).DisposeAsync();
    }
}
