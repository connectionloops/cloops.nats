using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;

/// <content>JetStream messages: handler dispatch, retries and acks.</content>
internal partial class NatsSubscriptionProcessor
{
    private long pendingMessages;
    private NatsAckHeartbeat? heartbeat;

    /// <summary>
    /// Runs the interceptors and returns the handler invocation, or <c>null</c> when they rejected the message.
    /// </summary>
    /// <param name="rawMsg">The message as delivered.</param>
    /// <param name="subject">The subject it was first published on, which differs for a replay.</param>
    /// <param name="plan">The handler to invoke.</param>
    /// <param name="ct">Cancelled when the drain period is over.</param>
    private async ValueTask<WorkItem?> PrepareAsync(INatsJSMsg<byte[]> rawMsg, string subject, NatsConsumerInvocationPlan plan, CancellationToken ct)
    {
        var jetStream = NatsConsumerJetStreamMetadata.From(rawMsg);
        if (jetStream is { } metadata)
            Volatile.Write(ref pendingMessages, (long)metadata.NumPending);

        var headers = ReferenceEquals(subject, rawMsg.Subject) ? rawMsg.Headers : NatsDeadLetterHeaders.Restore(rawMsg.Headers!);
        object msgObject;
        try
        {
            rawMsg.EnsureSuccess(); // the handler must not take a payload that was not read for an empty one
            msgObject = BaseNatsUtil.CreateTypedMsgWrapper(rawMsg, plan.PayloadType, subject, headers);
        }
        catch (Exception ex)
        {
            var forLog = new NatsUnreadableMessageException(ex);
            if (plan.DeadLetter is null)
                throw forLog;
            return DeadLetterItem(rawMsg, plan, NatsDeadLetterCause.From(ex) with { Exception = forLog }); // redelivery does not make it readable
        }

        var interception = await ExecuteConsumerInterceptorsAsync(plan, msgObject, rawMsg.Data, jetStream, ct).ConfigureAwait(false);
        if (!interception.result.ShouldContinue)
        {
            // Optional Reply is ignored here: JetStream rejects only affect delivery.
            LogRejectedMessage(plan.MatchedSubject, interception.result);
            if (plan.DeadLetter is not null && (!interception.result.ShouldRetryDelivery || IsLastDelivery(plan, jetStream)))
                return DeadLetterItem(rawMsg, plan, new("InterceptorReject", interception.result.Reason));

            await (interception.result.ShouldRetryDelivery ? NakAsync(rawMsg, plan, null) : TerminateAsync(rawMsg, plan, null)).ConfigureAwait(false);
            return null;
        }

        return new WorkItem(plan.MatchedSubject, token => HandleAsync(rawMsg, plan, interception.message, jetStream, token));
    }

    private async Task<(string status, bool isRetryable)> HandleAsync(
        INatsJSMsg<byte[]> rawMsg,
        NatsConsumerInvocationPlan plan,
        object msgObject,
        NatsConsumerJetStreamMetadata? jetStream,
        CancellationToken token)
    {
        if (stopping.IsCancellationRequested && !fetchesPerWorker)
        {
            await ReleaseAsync(rawMsg).ConfigureAwait(false);
            return (WorkItemExecutionStatus.NOT_STARTED, true);
        }

        using var activity = rawMsg.StartActivity(plan.ActivityName);
        NatsAck? ack;
        Exception? error = null;
        try
        {
            using var beat = plan.HeartbeatFor > TimeSpan.Zero ? heartbeat?.Track(rawMsg, plan.HeartbeatFor) : null;
            ack = await InvokeAsync(activity, plan, msgObject, rawMsg.Data, jetStream, token).ConfigureAwait(false);
        }
        catch (Exception ex) when ((plan.Retry is not null && !token.IsCancellationRequested) || IsLastDelivery(plan, jetStream))
        {
            error = ex;
            ack = IsLastDelivery(plan, jetStream) ? NatsRetryPolicy.Terminate : ApplyRetryPolicy(plan.Retry!, plan, jetStream, null, ex);
            if (ack is null)
                throw;
        }

        var returned = ack;
        if (ack is { IsAcknowledged: false, ShouldRetryDelivery: true } && IsLastDelivery(plan, jetStream))
            ack = NatsRetryPolicy.Terminate;

        // A delay chosen by the handler, and any ack from an exception handler, is final.
        else if (plan.Retry is not null
            && ack is { IsAcknowledged: false, ShouldRetryDelivery: true, IsExceptionMapped: false, Opts: null or { NakDelay: null } })
        {
            ack = ApplyRetryPolicy(plan.Retry, plan, jetStream, ack, null);
        }

        switch (ack)
        {
            // Acks outlive the handler token: work that finished during shutdown must still be recorded.
            case { IsAcknowledged: true }:
                await rawMsg.AckAsync(EffectiveAckOpts(ack.Opts), ackToken).ConfigureAwait(false);

                // An exception handler may ack a failure; still report it, so error rates stay accurate.
                return (ack.IsExceptionMapped ? WorkItemExecutionStatus.FAIL : WorkItemExecutionStatus.SUCCESS, false);
            case { ShouldRetryDelivery: true }:
                await NakAsync(rawMsg, plan, ack.Opts).ConfigureAwait(false);
                return (WorkItemExecutionStatus.FAIL, true);
            default:
                // Null: validation failed and no exception handler claimed it. The invoker logged it,
                // and redelivering a payload that cannot become valid only burns the consumer.
                error ??= returned?.MappedException;
                var cause = error is not null
                    ? NatsDeadLetterCause.From(error)
                    : new(returned?.ShouldRetryDelivery == true ? "HandlerNak" : "HandlerTerminate", returned?.Opts?.TerminateReason);
                var ended = await EndAsync(rawMsg, plan, ack?.Opts, cause).ConfigureAwait(false);
                return (WorkItemExecutionStatus.FAIL, !ended);
        }
    }

    /// <summary>Applies the retry policy to a failed attempt and logs the outcome.</summary>
    private NatsAck? ApplyRetryPolicy(NatsRetryPolicy retry, NatsConsumerInvocationPlan plan, NatsConsumerJetStreamMetadata? jetStream, NatsAck? nak, Exception? ex)
    {
        var attempt = jetStream?.NumDelivered ?? 1;
        var ack = retry.Next(nak, attempt);
        if (ack is { ShouldRetryDelivery: false })
        {
            if (plan.DeadLetter is not null)
                return ack; // logged with its dead letter

            logger.LogError(ex, "Terminating message {StreamSequence} of stream {Stream} on subject {Subject} after {Attempts} attempts (consumer id {consumerId})",
                jetStream?.StreamSequence, jetStream?.Stream, plan.MatchedSubject, attempt, consumerId);
        }
        else if (ex is not null && ack is not null)
        {
            logger.LogWarning(ex, "Handler {Fn} failed on subject {Subject}, attempt {Attempt}; retrying in {Delay}",
                plan.HandlerName, plan.MatchedSubject, attempt, ack.Opts?.NakDelay);
        }

        return ack;
    }

    private ValueTask NakAsync(INatsJSMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, AckOpts? opts)
    {
        metricsService?.RecordRetry(consumerId, plan.HandlerName);
        return rawMsg.NakAsync(EffectiveAckOpts(opts), ackToken);
    }

    private ValueTask TerminateAsync(INatsJSMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, AckOpts? opts)
    {
        metricsService?.RecordTermination(consumerId, plan.HandlerName);
        return rawMsg.AckTerminateAsync(EffectiveAckOpts(opts), ackToken);
    }

    /// <summary>
    /// Hands back a message that was not started before shutdown. Best effort: if the nak is lost, the
    /// server redelivers after <c>AckWait</c>.
    /// </summary>
    private async ValueTask ReleaseAsync(INatsJSMsg<byte[]> rawMsg)
    {
        try
        {
            await rawMsg.NakAsync(new AckOpts { DoubleAck = false }, ackToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not hand back a message on {Subject} during shutdown", rawMsg.Subject);
        }
    }

    /// <summary>
    /// Applies the double-ack default unless the handler decided <see cref="AckOpts.DoubleAck"/> itself.
    /// </summary>
    internal AckOpts? EffectiveAckOpts(AckOpts? opts)
        => opts?.DoubleAck is not null || !DoubleAckByDefault ? opts : (opts ?? default) with { DoubleAck = true };
}
