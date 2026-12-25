using System.Diagnostics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.Logging;

/// <content>Runs one work item and records its outcome.</content>
internal partial class NatsSubscriptionProcessor
{
    private int runningHandlers;

    /// <summary>
    /// Runs a queued work item, records its metrics and frees its concurrency slot. Never throws.
    /// </summary>
    private async Task ProcessWorkItemAsync(WorkItem workItem, CancellationToken handlerToken)
    {
        Interlocked.Increment(ref runningHandlers);
        string fn = plans[workItem.Subject].HandlerName;
        long startedAt = Stopwatch.GetTimestamp();
        string status = WorkItemExecutionStatus.FAIL;
        bool isRetryable = true; // no ack is recorded when the work item throws, so the server redelivers
        try
        {
            (status, isRetryable) = await workItem.Fn(handlerToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Error occurred while executing a background task for subject {Subject}.", workItem.Subject);
            if (IsDurable)
                metricsService?.RecordRetry(consumerId, fn);
        }
        finally
        {
            Interlocked.Decrement(ref runningHandlers);
            _concurrencyLimiter.Release();
            if (!ReferenceEquals(status, WorkItemExecutionStatus.NOT_STARTED))
                metricsService?.RecordNatsSubMsgProcessMs((long)Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds, fn, status, isRetryable);
        }
    }

    /// <summary>
    /// Validates the payload and runs the handler, marking <paramref name="activity"/> as failed when it fails.
    /// </summary>
    private async Task<NatsAck?> InvokeAsync(
        Activity? activity,
        NatsConsumerInvocationPlan plan,
        object msgObject,
        byte[]? rawData,
        NatsConsumerJetStreamMetadata? jetStream,
        CancellationToken token)
    {
        try
        {
            var ack = await NatsConsumerHandlerInvoker.InvokeWithValidationAsync(
                plan, msgObject, rawData, jetStream, consumerExceptionHandlers, logger, token).ConfigureAwait(false);

            if (ack is null || ack.IsExceptionMapped || (jetStream is not null && !ack.IsAcknowledged))
                activity?.SetStatus(ActivityStatusCode.Error, ack?.MappedException?.Message);
            return ack;
        }
        catch (Exception ex)
        {
            activity?.SetStatus(ActivityStatusCode.Error, ex.Message);
            throw;
        }
    }
}
