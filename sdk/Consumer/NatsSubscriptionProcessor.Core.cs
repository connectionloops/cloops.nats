using CLOOPS.NATS;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;

/// <content>Core NATS messages: handler dispatch and replies.</content>
internal partial class NatsSubscriptionProcessor
{
    /// <summary>
    /// Runs the interceptors, then queues the handler invocation. Core NATS has no acks; the handler's
    /// <c>NatsAck</c> only carries an optional reply.
    /// </summary>
    private async ValueTask EnqueueHandlerInvocationAsync(NatsMsg<byte[]> rawMsg, NatsConsumerInvocationPlan plan, CancellationToken ct)
    {
        object msgObject;
        try
        {
            msgObject = BaseNatsUtil.CreateTypedMsgWrapper(rawMsg, plan.PayloadType);
        }
        catch (Exception ex)
        {
            throw new NatsUnreadableMessageException(ex);
        }

        var interception = await ExecuteConsumerInterceptorsAsync(plan, msgObject, rawMsg.Data, jetStream: null, ct).ConfigureAwait(false);
        if (!interception.result.ShouldContinue)
        {
            await RejectCoreMessageAsync(rawMsg, plan.MatchedSubject, interception.result).ConfigureAwait(false);
            return;
        }

        await queue.QueueBackgroundWorkItem(new WorkItem(
            plan.MatchedSubject,
            token => HandleAsync(rawMsg, plan, interception.message, token))).ConfigureAwait(false);
    }

    private async Task<(string status, bool isRetryable)> HandleAsync(
        NatsMsg<byte[]> rawMsg,
        NatsConsumerInvocationPlan plan,
        object msgObject,
        CancellationToken token)
    {
        using var activity = rawMsg.StartActivity(plan.ActivityName);
        var ack = await InvokeAsync(activity, plan, msgObject, rawMsg.Data, jetStream: null, token).ConfigureAwait(false);
        if (ack is null)
        {
            // Validation failed and no exception handler claimed it. The message is dropped and a
            // requester times out. The invoker already logged the failure.
            return (WorkItemExecutionStatus.FAIL, false);
        }

        // Like acks, replies outlive the handler token so work finished during shutdown is answered.
        if (ack.Reply != null && rawMsg.ReplyTo != null)
            await rawMsg.ReplyAsync(ack.Reply, cancellationToken: ackToken).ConfigureAwait(false);

        return (ack.IsExceptionMapped ? WorkItemExecutionStatus.FAIL : WorkItemExecutionStatus.SUCCESS, false);
    }

    /// <summary>
    /// Rejects a Core NATS message, sending the interceptor's reply when there is someone to receive it.
    /// </summary>
    private async Task RejectCoreMessageAsync(NatsMsg<byte[]> rawMsg, string subject, NatsConsumerInterceptorResult result)
    {
        LogRejectedMessage(subject, result);
        if (result.Reply is null)
            return;

        if (rawMsg.ReplyTo is null)
        {
            logger.LogWarning(
                "NATS consumer interceptor rejected subject {Subject} with a reply payload, but the inbound message has no ReplyTo. Reply was not sent.",
                subject);
            return;
        }

        await rawMsg.ReplyAsync(result.Reply, cancellationToken: ackToken).ConfigureAwait(false);
    }
}
