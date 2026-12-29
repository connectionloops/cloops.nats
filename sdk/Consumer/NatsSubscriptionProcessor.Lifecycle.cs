using CLOOPS.NATS;
using Microsoft.Extensions.Logging;

/// <content>Runs the subscription and worker loops until shutdown.</content>
internal partial class NatsSubscriptionProcessor
{
    // Extra time after the drain period for acks to reach the server and cancelled handlers to return.
    private static readonly TimeSpan AckGrace = TimeSpan.FromSeconds(3);

    private volatile bool isSubscribed;

    /// <summary>True from the moment the server knows this subscription or consumer until it ends.</summary>
    internal bool IsSubscribed
    {
        get => isSubscribed && !stopping.IsCancellationRequested;
        private set => isSubscribed = value;
    }

    private CancellationToken stopping;
    private CancellationToken ackToken;

    /// <summary>
    /// Subscribes and processes messages until <paramref name="ct"/> is cancelled, then drains.
    /// </summary>
    /// <param name="ct">Signals shutdown.</param>
    /// <remarks>
    /// Shutdown stops the subscription first. Running handlers and buffered core messages then have
    /// <see cref="DrainTimeout"/> to finish before their token is cancelled. JetStream messages that were
    /// not started are nak'd so another instance gets them straight away. Without a connection, or with a
    /// handler that ignores its token, this gives up <see cref="AckGrace"/> after the drain period.
    /// </remarks>
    internal async Task Setup(CancellationToken ct)
    {
        if (plans.Count == 0)
            BuildInvocationPlans();
        subjectMatcher = new NatsSubjectMatcher(Subjects);
        stopping = ct;
        metricsService?.TrackConsumer(
            consumerId,
            inFlight: () => Volatile.Read(ref runningHandlers),
            pending: IsDurable ? () => Volatile.Read(ref pendingMessages) : null);

        using var handlerCts = new CancellationTokenSource();
        using var ackCts = new CancellationTokenSource();
        ackToken = ackCts.Token;
        using var onStop = ct.Register(() =>
        {
            handlerCts.CancelAfter(DrainTimeout);
            ackCts.CancelAfter(DrainTimeout + AckGrace);
        });

        var processing = ProcessQueueAsync(handlerCts.Token);
        try
        {
            await Listen(ct, handlerCts.Token).WaitAsync(ackToken).ConfigureAwait(false);
            if (!ct.IsCancellationRequested)
                logger.LogError("Subscription for consumer id {consumerId} ended although no shutdown was requested, for example because the client was disposed. It receives no more messages", consumerId);
        }
        catch (Exception ex) when (ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Subscription for consumer id {consumerId} ended during shutdown", consumerId);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Subscription processor for consumer id {consumerId} faulted", consumerId);
            Environment.FailFast("CLOOPS NATS Subscription Failed. See the log messages");
        }
        finally
        {
            IsSubscribed = false;
        }

        queue.Complete();
        await processing.ConfigureAwait(false);
        heartbeat?.Dispose();
        logger.LogInformation("Worker for consumer id {consumerId} stopped", consumerId);
    }

    /// <summary>
    /// Starts queued work items, at most <see cref="MaxDOP"/> at a time, and hands back or drops what is
    /// left at shutdown. Returns once every started handler has finished or been given up on.
    /// </summary>
    private async Task ProcessQueueAsync(CancellationToken handlerToken)
    {
        logger.LogInformation("Setting up worker for consumer id {consumerId} with DOP: {DOP}", consumerId, MaxDOP);

        // JetStream messages can be handed back, so none is started after shutdown begins. Core ones cannot.
        var startToken = IsDurable ? stopping : handlerToken;
        try
        {
            while (await queue.Reader.WaitToReadAsync(startToken).ConfigureAwait(false))
            {
                await _concurrencyLimiter.WaitAsync(startToken).ConfigureAwait(false);
                if (queue.Reader.TryRead(out var workItem))
                    _ = ProcessWorkItemAsync(workItem, handlerToken);
                else
                    _concurrencyLimiter.Release();
            }
        }
        catch (OperationCanceledException) when (IsDurable)
        {
            // Needs no worker: once stopping, a queued work item only naks its message.
            while (await queue.Reader.WaitToReadAsync(CancellationToken.None).ConfigureAwait(false))
            {
                while (queue.Reader.TryRead(out var workItem))
                    await workItem.Fn(handlerToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            queue.Complete();
            logger.LogWarning("Drain period ended for consumer id {consumerId}; {Count} queued messages were not started", consumerId, queue.Reader.Count);
        }

        if (await HandlersFinishedAsync(handlerToken).ConfigureAwait(false))
            return;

        logger.LogWarning("Drain period of {DrainTimeout} ended for consumer id {consumerId}; cancelled {Count} running handlers", DrainTimeout, consumerId, Volatile.Read(ref runningHandlers));
        if (!await HandlersFinishedAsync(ackToken).ConfigureAwait(false))
            logger.LogError("Gave up on {Count} handlers of consumer id {consumerId} that did not stop when cancelled or could not send their ack", Volatile.Read(ref runningHandlers), consumerId);
    }

    /// <summary>Waits for every handler to finish; false when <paramref name="token"/> is cancelled first.</summary>
    private async Task<bool> HandlersFinishedAsync(CancellationToken token)
    {
        // Holding every slot means no handler is running.
        var held = 0;
        try
        {
            for (; held < MaxDOP; held++)
                await _concurrencyLimiter.WaitAsync(token).ConfigureAwait(false);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        finally
        {
            if (held > 0)
                _concurrencyLimiter.Release(held);
        }
    }
}
