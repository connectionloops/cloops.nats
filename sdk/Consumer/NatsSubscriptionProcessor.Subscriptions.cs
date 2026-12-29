using CLOOPS.NATS;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

/// <content>Opens the NATS subscriptions.</content>
internal partial class NatsSubscriptionProcessor
{
    /// <summary>
    /// Finds the first (and by policy, only) stream that captures the given subject and returns its name.
    /// Throws if no stream matches.
    /// </summary>
    internal static async Task<string> GetMatchingFirstStreamNameAsync(
        INatsJSContext js,
        string subject,
        CancellationToken ct)
    {
        await foreach (var name in js.ListStreamNamesAsync(subject: subject, cancellationToken: ct).ConfigureAwait(false))
        {
            return name;
        }

        throw new InvalidOperationException(
            $"No JetStream stream found that matches subject '{subject}'. " +
            "Streams are managed in the control plane; please ensure one is configured for this subject.");
    }

    /// <summary>
    /// Durable JetStream subscription (resolves stream via subject lookup, control plane owns consumer).
    /// </summary>
    private async Task<INatsJSConsumer> GetJsConsumerAsync(CancellationToken ct)
    {
        HashSet<string> matchingStreamNames = new();
        foreach (string s in Subjects)
        {
            // Resolve the stream name for this subject (no hardcoded stream)
            var streamName = await GetMatchingFirstStreamNameAsync(client.JsContext, s, ct).ConfigureAwait(false);
            matchingStreamNames.Add(streamName);

            logger.LogInformation(
            "Subscribed to {Subject} with durable consumer {ConsumerId} on stream {Stream}",
            s, consumerId, streamName);
        }

        if (matchingStreamNames.Count > 1)
        {
            // we have multiple streams matching for this consumer.
            throw new InvalidOperationException($"The subjects given for consumer id {consumerId} are matching multiple streams. This is an invalid configuration. Exiting ...");
        }

        // Attach to existing consumer (managed by GitOps)
        var consumer = await client.JsContext.GetConsumerAsync(
            stream: matchingStreamNames.First(),
            consumer: consumerId,
            cancellationToken: ct
        ).ConfigureAwait(false);

        // The other policies confirm messages that no handler has finished: None on delivery, and All every
        // earlier message with each ack, although handlers run in parallel.
        if (consumer.Info.Config.AckPolicy != ConsumerConfigAckPolicy.Explicit)
            logger.LogError("Consumer id {consumerId} has AckPolicy {AckPolicy}: messages whose handler fails can be lost. Set it to Explicit", consumerId, consumer.Info.Config.AckPolicy);

        var ackWait = consumer.Info.Config.AckWait;
        if (ackWait > TimeSpan.Zero && plans.Values.Any(plan => plan.HeartbeatFor > TimeSpan.Zero))
            heartbeat = new NatsAckHeartbeat(ackWait, logger);

        durable = consumer;
        replayPrefix = NatsDeadLetterHeaders.ReplayPrefix(consumer.Info.StreamName, consumerId);
        await CheckDeadLettersAsync(consumer.Info.Config.MaxDeliver, ct).ConfigureAwait(false);

        Volatile.Write(ref pendingMessages, (long)consumer.Info.NumPending);
        return consumer;
    }

    /// <summary>
    /// Non-durable Core NATS subscription.
    /// </summary>
    private async Task<INatsSub<byte[]>> GetCoreSubscriptionAsync(CancellationToken ct)
    {
        var subject = Subjects.First();
        var nca = this.nca[subject];

        // Resolve placeholders in queue group name at runtime
        var resolvedQueueGroupName = QueueGroupPlaceholders.Resolve(nca.QueueGroupName);

        // If queue group name is empty, use consumerId; otherwise use resolved queue group name
        var queueGroup = string.IsNullOrEmpty(resolvedQueueGroupName) ? consumerId : resolvedQueueGroupName;

        // The token bounds only this call. Given to the subscription, it would drop buffered messages.
        var subscription = await client.Connection.SubscribeCoreAsync<byte[]>(
            subject,
            queueGroup: queueGroup,
            cancellationToken: CancellationToken.None).AsTask().WaitAsync(ct).ConfigureAwait(false);

        logger.LogInformation("Subscribed to {Subject} with queue group: {QueueGroup}", subject, queueGroup ?? "none");

        return subscription;
    }
}
