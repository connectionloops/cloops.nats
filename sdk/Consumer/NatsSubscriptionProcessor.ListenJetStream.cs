using CLOOPS.NATS;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;

/// <content>Reads JetStream messages, either ahead of the workers or one per free worker.</content>
internal partial class NatsSubscriptionProcessor
{
    // Below the 30s expiry of a pull request, so NATS.Net never renews one of ours: a renewal asks for
    // the full batch again, whatever part of it was already delivered.
    private static readonly TimeSpan PullLifetime = TimeSpan.FromSeconds(25);

    /// <summary>
    /// True when a message must not be delivered before a worker can start it: waiting in memory would
    /// outlast <c>AckWait</c> without a heartbeat, and being handed back would use up an attempt.
    /// </summary>
    private bool fetchesPerWorker;

    private async Task ListenJetStreamAsync(CancellationToken ct, CancellationToken handlerToken)
    {
        fetchesPerWorker = plans.Values.Any(plan => plan.HeartbeatFor > TimeSpan.Zero || plan.DeadLetter is not null || plan.Retry is { LimitsAttempts: true });

        var consumer = await client.RetryAtStartupAsync($"Consumer id {consumerId}", GetJsConsumerAsync, StartedAt, logger, ct).ConfigureAwait(false);
        IsSubscribed = true;
        await (fetchesPerWorker ? FetchAsync(consumer, ct, handlerToken) : ConsumeAsync(consumer, ct, handlerToken)).ConfigureAwait(false);
    }

    /// <summary>Reads ahead of the workers, for throughput.</summary>
    private async Task ConsumeAsync(INatsJSConsumer consumer, CancellationToken ct, CancellationToken handlerToken)
    {
        // Drain so that messages already delivered to this client reach us and can be handed back.
        var opts = client.JsContext.Opts.DefaultConsumeOpts with { DrainOnCancel = true };

        await foreach (var m in consumer.ConsumeAsync<byte[]>(opts: opts, cancellationToken: ct).ConfigureAwait(false))
        {
            if (ct.IsCancellationRequested)
                await ReleaseAsync(m).ConfigureAwait(false);
            else if (await TryPrepareAsync(m, handlerToken).ConfigureAwait(false) is { } workItem)
                await queue.QueueBackgroundWorkItem(workItem).ConfigureAwait(false);
        }
    }

    /// <summary>Asks the server for exactly as many messages as there are free workers.</summary>
    private async Task FetchAsync(INatsJSConsumer consumer, CancellationToken ct, CancellationToken handlerToken)
    {
        while (true)
        {
            await _concurrencyLimiter.WaitAsync(ct).ConfigureAwait(false);
            var free = 1;
            while (_concurrencyLimiter.Wait(0, CancellationToken.None))
                free++;

            if (!await PullAsync(consumer, free, ct, handlerToken).ConfigureAwait(false))
                await CheckConsumerAsync(consumer, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Pulls and starts up to <paramref name="free"/> messages. The caller holds that many worker slots,
    /// and this method frees the unused ones.
    /// </summary>
    /// <returns>False when no message arrived.</returns>
    /// <remarks>
    /// Uses <c>ConsumeAsync</c> because, unlike <c>FetchAsync</c>, it can drain: however the pull ends, every
    /// message that reached this client is still read. <c>FetchAsync</c> also repeats its request when it
    /// reconnects and drops what arrives beyond the batch.
    /// </remarks>
    private async Task<bool> PullAsync(INatsJSConsumer consumer, int free, CancellationToken ct, CancellationToken handlerToken)
    {
        using var pull = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pull.CancelAfter(PullLifetime);
        var opts = new NatsJSConsumeOpts
        {
            MaxMsgs = free,
            ThresholdMsgs = 0,
            DrainOnCancel = true,
            NotificationHandler = (_, _) => EndPull().AsTask(),
        };

        // The server may have lost the request with the connection, so start over with a new one.
        AsyncEventHandler<NatsEventArgs> onDisconnected = (_, _) => EndPull();
        client.Connection.ConnectionDisconnected += onDisconnected;

        var slots = free;
        var received = 0;
        try
        {
            await foreach (var m in consumer.ConsumeAsync<byte[]>(opts: opts, cancellationToken: pull.Token).ConfigureAwait(false))
            {
                received++;
                if (slots == 0)
                {
                    // An interrupted pull can deliver more than was asked for. Late is better than never.
                    await _concurrencyLimiter.WaitAsync(handlerToken).ConfigureAwait(false);
                    slots++;
                }

                if (await TryPrepareAsync(m, handlerToken).ConfigureAwait(false) is { } workItem)
                {
                    // Task.Run: a handler that blocks must not delay the rest of the batch.
                    slots--;
                    _ = Task.Run(() => ProcessWorkItemAsync(workItem, handlerToken), CancellationToken.None);
                }

                if (received >= free && !pull.IsCancellationRequested)
                    break;
            }
        }
        catch (OperationCanceledException) when (pull.IsCancellationRequested)
        {
            // Ended before the request was sent.
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not (NatsJSException or NatsConnectionFailedException))
        {
            logger.LogWarning(ex, "Pull for consumer id {consumerId} failed; retrying", consumerId);
        }
        finally
        {
            client.Connection.ConnectionDisconnected -= onDisconnected;
            if (slots > 0)
                _concurrencyLimiter.Release(slots);
        }

        return received > 0;

        ValueTask EndPull()
        {
            try
            {
                pull.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The pull ended at the same moment.
            }

            return default;
        }
    }

    /// <summary>
    /// After an empty pull, tells an idle consumer from a deleted one, which must fail loudly.
    /// </summary>
    private async Task CheckConsumerAsync(INatsJSConsumer consumer, CancellationToken ct)
    {
        try
        {
            await consumer.RefreshAsync(ct).ConfigureAwait(false);
            Volatile.Write(ref pendingMessages, (long)consumer.Info.NumPending);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is not NatsJSApiException { Error.Code: 404 })
        {
            logger.LogWarning(ex, "Could not reach consumer id {consumerId}; retrying", consumerId);
        }

        await Task.Delay(100, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Finds the handler for a message and prepares its invocation; <c>null</c> when there is nothing to run.
    /// </summary>
    private async ValueTask<WorkItem?> TryPrepareAsync(INatsJSMsg<byte[]> m, CancellationToken handlerToken)
    {
        if (IsReplayForAnother(m))
        {
            try
            {
                await m.AckAsync(EffectiveAckOpts(null), ackToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Must not end the subscription. It is redelivered, and acked then.
                logger.LogWarning(ex, "Could not ack a replay on {Subject} that is for another consumer than {consumerId}", m.Subject, consumerId);
            }

            return null;
        }

        // A replayed dead letter is handled as the message it was.
        var original = m.Subject.StartsWith(replayPrefix!, StringComparison.Ordinal) ? m.Headers?[NatsDeadLetterHeaders.Subject].ToString() : m.Subject;
        var subject = subjectMatcher?.Match(original);
        if (subject is null)
        {
            // Leave the message unacked so JetStream redelivers it and the stream's own
            // MaxDeliver / DLQ policy takes over. Terminating here would silently discard
            // messages whenever the consumer's filter subjects drift ahead of the handlers.
            logger.LogError(
                "Can't match {Subject} to a subscribed subject for consumer id {consumerId}. Your consumer is subscribed to more subjects than you have handlers. Leaving the message unacked for redelivery.",
                m.Subject, consumerId);
            return null;
        }

        var plan = plans[subject];
        try
        {
            return await PrepareAsync(m, original!, plan, handlerToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // An interceptor threw: a failed attempt like any other.
            if (plan.DeadLetter is not null && AttemptsUsedUp(plan, NatsConsumerJetStreamMetadata.From(m)))
                return DeadLetterItem(m, plan, NatsDeadLetterCause.From(ex));

            LogSkipped(ex, m.Subject, plan, m.Data, NatsConsumerJetStreamMetadata.From(m));
            return null;
        }
    }
}
