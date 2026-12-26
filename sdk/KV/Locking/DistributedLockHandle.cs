namespace CLOOPS.NATS.Locking;

/// <summary>
/// A held distributed lock. It is renewed in the background until disposed, which releases it.
/// </summary>
public sealed class DistributedLockHandle : IAsyncDisposable
{
    private readonly LockLease _lease;
    private readonly TimeSpan _renewInterval;
    private readonly Task _renewing;
    private readonly Lazy<Task> _released;

    // Never disposed, so a late timer, renewal or caller cannot hit ObjectDisposedException. Neither holds
    // anything that needs disposing once the timer behind _lost is switched off.
    private readonly CancellationTokenSource _lost = new();
    private readonly CancellationTokenSource _stop;

    internal DistributedLockHandle(LockLease lease, TimeSpan renewInterval)
    {
        _lease = lease;
        _renewInterval = renewInterval;
        _released = new Lazy<Task>(StopAndReleaseAsync);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(_lost.Token);
        _lost.CancelAfter(lease.Remaining);
        _renewing = RenewLoopAsync(_stop.Token);
    }

    /// <summary>
    /// Cancelled when the lock was taken by someone else, or could not be renewed in time to guarantee that it
    /// was not. Link the protected work to it. Releasing the lock does not cancel it.
    /// Callbacks registered on it must not throw: an exception on the timer thread ends the process.
    /// </summary>
    public CancellationToken LockLost => _lost.Token;

    private async Task RenewLoopAsync(CancellationToken ct)
    {
        while (true)
        {
            await Task.Delay(_renewInterval, ct).ConfigureAwait(false);
            if (!await _lease.RenewAsync(ct).ConfigureAwait(false))
            {
                _ = _lost.CancelAsync(); // not awaited: a callback may be waiting for DisposeAsync
                return;
            }

            _lost.CancelAfter(_lease.Remaining);
        }
    }

    /// <summary>
    /// Stops renewing and releases the lock. Safe to call more than once. Never throws: if NATS cannot be
    /// reached within 2 seconds, the lock expires by itself at the end of its lease.
    /// </summary>
    public ValueTask DisposeAsync() => new(_released.Value);

    private async Task StopAndReleaseAsync()
    {
        _stop.Cancel();
        await _renewing.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        _lost.CancelAfter(Timeout.InfiniteTimeSpan);

        using var timeout = new CancellationTokenSource(KvDistributedLockOptions.ReleaseTimeout);
        await _lease.ReleaseAsync(timeout.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
    }
}
