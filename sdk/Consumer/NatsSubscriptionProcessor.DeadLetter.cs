using CLOOPS.NATS;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;

/// <content>Stores a message on its dead-letter subject before giving up on it.</content>
internal partial class NatsSubscriptionProcessor
{
    /// <summary>
    /// Longest time a worker waits for a dead letter to be stored, and then the pause before the next try.
    /// </summary>
    private static readonly TimeSpan DeadLetterTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Redelivery delay when a dead letter could not be stored and the consumer has no backoff.</summary>
    private static readonly TimeSpan DeadLetterRetryDelay = TimeSpan.FromSeconds(30);

    private INatsJSConsumer? durable;
    private string? replayPrefix;

    /// <summary>
    /// True when the server's own <c>MaxDeliver</c> is reached, so a nak would silently drop a message that
    /// should become a dead letter.
    /// </summary>
    private bool IsLastDelivery(NatsConsumerInvocationPlan plan, NatsConsumerJetStreamMetadata? jetStream)
        => plan.DeadLetter is not null
            && durable?.Info.Config.MaxDeliver is > 0 and var maxDeliver
            && jetStream?.NumDelivered >= (ulong)maxDeliver;

    private bool AttemptsUsedUp(NatsConsumerInvocationPlan plan, NatsConsumerJetStreamMetadata? jetStream)
        => IsLastDelivery(plan, jetStream) || (plan.Retry is { LimitsAttempts: true } retry && jetStream?.NumDelivered >= retry.MaxAttempts);

    /// <summary>
    /// True for a replay that this consumer receives, for want of a filter, although another one failed.
    /// </summary>
    private bool IsReplayForAnother(INatsJSMsg<byte[]> msg)
        => msg.Subject.StartsWith("replay.", StringComparison.Ordinal)
            && msg.Metadata is { } delivery
            && msg.Headers is { } headers
            && headers.TryGetValue(NatsDeadLetterHeaders.Consumer, out var failed)
            && failed != consumerId
            && msg.Subject.StartsWith(NatsDeadLetterHeaders.ReplayPrefix(delivery.Stream, failed.ToString()), StringComparison.Ordinal);

    /// <summary>
    /// A work item that ends a message whose handler will not run. It runs on a worker because the
    /// subscription loop must not wait for a publish.
    /// </summary>
    private WorkItem DeadLetterItem(INatsJSMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, NatsDeadLetterCause cause)
        => new(plan.MatchedSubject, async _ =>
        {
            await EndAsync(rawMsg, plan, null, cause).ConfigureAwait(false);
            return (WorkItemExecutionStatus.NOT_STARTED, false);
        });

    /// <summary>
    /// Terminates a message for good, after storing its dead letter when the consumer has one.
    /// </summary>
    /// <returns>False when the dead letter could not be stored, so the message will be redelivered instead.</returns>
    private async Task<bool> EndAsync(INatsJSMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, AckOpts? opts, NatsDeadLetterCause cause)
    {
        if (plan.DeadLetter is { } subject && !await TryDeadLetterAsync(rawMsg, plan, subject, cause).ConfigureAwait(false))
        {
            // Never sooner than the next try: a short backoff would only run the handler for nothing.
            var delay = plan.Retry?.LastDelay ?? DeadLetterRetryDelay;
            await NakAsync(rawMsg, plan, new AckOpts { NakDelay = delay > DeadLetterTimeout ? delay : DeadLetterTimeout }).ConfigureAwait(false);
            return false;
        }

        await TerminateAsync(rawMsg, plan, opts).ConfigureAwait(false);
        return true;
    }

    /// <summary>
    /// True while storing is paused after it failed. When the pause ends, one message tries again and the rest
    /// keep waiting, so that a broken dead-letter subject never holds more than one worker.
    /// </summary>
    private static bool StoringIsPaused(NatsConsumerInvocationPlan plan)
    {
        var until = Volatile.Read(ref plan.StoreAgainAt);
        var now = Environment.TickCount64;
        return until != 0 && (now < until || Interlocked.CompareExchange(ref plan.StoreAgainAt, now + (long)DeadLetterTimeout.TotalMilliseconds, until) != until);
    }

    private async Task<bool> TryDeadLetterAsync(INatsJSMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, string subject, NatsDeadLetterCause cause)
    {
        var delivery = rawMsg.Metadata;
        var isLast = IsLastDelivery(plan, NatsConsumerJetStreamMetadata.From(rawMsg));
        if (!isLast && StoringIsPaused(plan))
        {
            logger.LogWarning("Did not try to store message {StreamSequence} of stream {Stream} on dead-letter subject {DeadLetter}, because that just failed (consumer id {consumerId}). It will be redelivered", delivery?.Sequence.Stream, delivery?.Stream, subject, consumerId);
            return false;
        }

        try
        {
            rawMsg.EnsureSuccess(); // with unreadable headers, Data is empty although the stream has it
            if (delivery is null)
                throw new InvalidOperationException("The message has no JetStream metadata.");

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ackToken);
            timeout.CancelAfter(DeadLetterTimeout);

            // The handler may have used up most of AckWait.
            await rawMsg.AckProgressAsync(new AckOpts { DoubleAck = false }, timeout.Token).ConfigureAwait(false);
            var ack = await client.SingleAttemptJsContext.PublishAsync(
                subject,
                rawMsg.Data,
                NatsRawSerializer<byte[]>.Default,
                new NatsJSPubOpts { MsgId = NatsDeadLetterHeaders.DeadLetterId(delivery.Value) },
                NatsDeadLetterHeaders.ForDeadLetter(rawMsg, delivery.Value, cause),
                timeout.Token).ConfigureAwait(false);
            NatsDeadLetterQueue.EnsureStored(ack);
            Volatile.Write(ref plan.StoreAgainAt, 0);
        }
        catch (Exception ex)
        {
            // Pause only when nothing answered, which holds a worker. These concern one message or failed fast.
            var pause = ex is not (NatsPayloadTooLargeException or NatsHeaderParseException or NatsJSApiException);
            Volatile.Write(ref plan.StoreAgainAt, pause ? Environment.TickCount64 + (long)DeadLetterTimeout.TotalMilliseconds : 0);

            logger.LogCritical(ex is NatsHeaderParseException or NatsDeserializeException ? new NatsUnreadableMessageException(ex) : ex,
                "Could not store message {StreamSequence} of stream {Stream} on dead-letter subject {DeadLetter} (consumer id {consumerId}, cause {ErrorType}: {ErrorMessage}). It was not terminated and stays in its stream; {Next}",
                delivery?.Sequence.Stream, delivery?.Stream, subject, consumerId, cause.Type, cause.LogMessage,
                isLast ? "the consumer's MaxDeliver is reached, so it will NOT be redelivered" : "it will be redelivered");
            return false;
        }

        metricsService?.RecordDeadLetters(consumerId, plan.HandlerName, 1);
        logger.LogError(cause.Exception,
            "Dead-lettered message {StreamSequence} of stream {Stream} on subject {Subject} to {DeadLetter} after {Attempts} attempts (consumer id {consumerId}, cause {ErrorType}: {ErrorMessage})",
            delivery.Value.Sequence.Stream, delivery.Value.Stream, plan.MatchedSubject, subject, delivery.Value.NumDelivered, consumerId, cause.Type, cause.LogMessage);
        return true;
    }

    /// <summary>
    /// Reports a dead-letter setup that cannot work as intended. It never stops the consumer: a message whose
    /// dead letter cannot be stored is kept, and works as soon as the setup is fixed.
    /// </summary>
    private async Task CheckDeadLettersAsync(long maxDeliver, CancellationToken ct)
    {
        foreach (var plan in plans.Values.Where(plan => plan.DeadLetter is not null))
        {
            metricsService?.RecordDeadLetters(consumerId, plan.HandlerName, 0);
            var maxAttempts = plan.Retry?.MaxAttempts ?? 0;
            if (maxDeliver <= 0 && maxAttempts == 0)
                logger.LogWarning("Consumer id {consumerId} has a DeadLetter but no MaxAttempts or MaxDeliver: a handler that keeps failing on {Subject} is retried forever", consumerId, plan.MatchedSubject);
            else if (maxDeliver > 0 && (maxAttempts == 0 || (ulong)maxDeliver <= maxAttempts))
                logger.LogWarning("Consumer id {consumerId} has MaxDeliver {MaxDeliver}, which leaves no delivery to retry storing a dead letter. Set MaxAttempts, and MaxDeliver to -1 or well above it", consumerId, maxDeliver);

            try
            {
                await GetMatchingFirstStreamNameAsync(client.JsContext, plan.DeadLetter!, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "Found no stream for dead-letter subject {DeadLetter} of consumer id {consumerId}. Until one captures it, messages that should be dead-lettered are kept and redelivered", plan.DeadLetter, consumerId);
            }
        }
    }
}
