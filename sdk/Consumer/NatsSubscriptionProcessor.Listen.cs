using System.Text;
using System.Threading.Channels;
using CLOOPS.NATS;
using Microsoft.Extensions.Logging;

/// <content>Reads the subscription and queues one work item per message.</content>
internal partial class NatsSubscriptionProcessor
{
    /// <summary>
    /// Queues messages until the subscription ends, which after <paramref name="ct"/> is cancelled means
    /// once the messages already delivered to this client have been read.
    /// </summary>
    /// <param name="ct">Stops the subscription.</param>
    /// <param name="handlerToken">Cancelled when the drain period is over.</param>
    private Task Listen(CancellationToken ct, CancellationToken handlerToken)
        => IsDurable ? ListenJetStreamAsync(ct, handlerToken) : ListenCoreAsync(ct, handlerToken);

    private async Task ListenCoreAsync(CancellationToken ct, CancellationToken handlerToken)
    {
        var plan = plans[Subjects.First()];
        await using var subscription = await GetCoreSubscriptionAsync(ct).ConfigureAwait(false);

        // Draining, unlike cancelling, still hands over messages the server already sent.
        using var onStop = ct.Register(() => _ = subscription.DrainAsync().AsTask());

        await foreach (var m in subscription.Msgs.ReadAllAsync(handlerToken).ConfigureAwait(false))
        {
            try
            {
                await EnqueueHandlerInvocationAsync(m, plan, handlerToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogSkipped(ex, m.Subject, plan, m.Data);
            }
        }
    }

    private void LogSkipped(Exception ex, string subject, NatsConsumerInvocationPlan plan, byte[]? data)
    {
        if (ex is ChannelClosedException)
        {
            logger.LogWarning("Drain period ended before a message on {Subject} could be queued", subject);
            return;
        }

        logger.LogError(ex, "Can't process message {Subject} | {originalSubject} with payload type {PayloadType}. Most likely the message is not of type {PayloadType}. Skipping the message {Message}",
            plan.MatchedSubject, subject, plan.PayloadType.Name, plan.PayloadType.Name, Encoding.UTF8.GetString(data ?? []));
    }
}
