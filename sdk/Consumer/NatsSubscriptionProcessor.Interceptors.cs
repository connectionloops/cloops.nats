using CLOOPS.NATS;
using Microsoft.Extensions.Logging;

/// <content>Interceptor pipeline shared by JetStream and Core messages.</content>
internal partial class NatsSubscriptionProcessor
{
    /// <summary>
    /// Runs registered consumer interceptors in dependency injection registration order.
    /// </summary>
    private async ValueTask<(NatsConsumerInterceptorResult result, object message)> ExecuteConsumerInterceptorsAsync(
        NatsConsumerInvocationPlan plan,
        object msgObject,
        byte[]? rawData,
        NatsConsumerJetStreamMetadata? jetStream,
        CancellationToken ct)
    {
        if (consumerInterceptors.Count == 0)
            return (NatsConsumerInterceptorResult.Continue(), msgObject);

        var context = new NatsConsumerInterceptorContext(
            plan.MatchedSubject, plan.PayloadType, plan.HandlerType, plan.HandlerMethod, msgObject, rawData, jetStream);
        foreach (var interceptor in consumerInterceptors)
        {
            var result = await interceptor.InterceptAsync(context, ct).ConfigureAwait(false);
            if (result is null)
            {
                throw new InvalidOperationException(
                    $"Consumer interceptor {interceptor.GetType().FullName} returned null for subject {plan.MatchedSubject}.");
            }

            if (!result.ShouldContinue)
                return (result, context.Message);
        }

        return (NatsConsumerInterceptorResult.Continue(), context.Message);
    }

    /// <summary>
    /// Logs a message rejected by a consumer interceptor before handler invocation.
    /// </summary>
    private void LogRejectedMessage(string subject, NatsConsumerInterceptorResult result)
    {
        logger.LogWarning(
            "NATS consumer interceptor rejected message for subject {Subject}. shouldRetryDelivery={ShouldRetryDelivery} hasReply={HasReply} reason={Reason}",
            subject,
            result.ShouldRetryDelivery,
            result.Reply is not null,
            result.Reason ?? "");
    }
}
