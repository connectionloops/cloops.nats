using System.Diagnostics;
using CLOOPS.NATS.Meta;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerTracingTests : ConsumerTestBase
{
    private readonly ActivitySource source = new("cloops.tests." + Guid.NewGuid());
    private readonly TaskCompletionSource<Activity?> seen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private ActivityListener Listen()
    {
        var listener = new ActivityListener
        {
            ShouldListenTo = s => s.Name == NatsTelemetry.SourceName || s == source,
            Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        };
        ActivitySource.AddActivityListener(listener);
        return listener;
    }

    private Task<NatsAck> Capture()
    {
        seen.TrySetResult(Activity.Current);
        return Task.FromResult(new NatsAck(true));
    }

    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Handler_RunsInsideThePublishersTrace(bool durable)
    {
        using var listener = Listen();
        if (durable)
            await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        Start((_, _) => Capture(), durable ? Durable : Core);
        if (!durable)
        {
            await UntilAsync(() => Task.FromResult(Logs.Entries.Any(e => e.Message.StartsWith("Subscribed to"))));
            await Client.PingAsync();
        }

        ActivityTraceId traceId;
        using (var publish = source.StartActivity("publisher")!)
        {
            traceId = publish.TraceId;
            await Client.PublishAsync(Subject, new Payload(1));
        }

        var handler = await seen.Task.WaitAsync(Timeout);
        Assert.NotNull(handler);
        Assert.Equal($"{Subject} process", handler.OperationName);
        Assert.Equal(NatsTelemetry.SourceName, handler.Source.Name);
        Assert.Equal(traceId, handler.TraceId);
    }
}
