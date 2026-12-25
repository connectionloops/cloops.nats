using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerMetricsTests : ConsumerTestBase
{
    [JetStreamFact]
    public async Task ReportsLagInFlightRetriesAndTerminations()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = 0;
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync(3);

        // Only this service's instruments: other tests run in parallel and share the meter name.
        var metrics = new NatsMetricsService();
        var meter = metrics.natsSubMsgProcessMs.Meter;
        var last = new ConcurrentDictionary<string, long>();
        using var listener = new MeterListener { InstrumentPublished = (i, l) => { if (i.Meter == meter) l.EnableMeasurementEvents(i); } };
        listener.SetMeasurementEventCallback<int>((i, value, _, _) => last[i.Name] = value);
        listener.SetMeasurementEventCallback<long>((i, value, tags, _) =>
        {
            var name = i.Name;
            Assert.Contains(new("consumer", ConsumerId), tags.ToArray());
            last.AddOrUpdate(name, value, (_, sum) => i is Counter<long> ? sum + value : value);
        });
        listener.Start();

        Start(
            async (_, ct) =>
            {
                Interlocked.Increment(ref running);
                await finish.Task.WaitAsync(ct);
                return new NatsAck(false);
            },
            subject => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { MaxAttempts = 2 },
            services => services.AddSingleton<INatsMetricsService>(metrics));

        await UntilAsync(() => Task.FromResult(running == 3));
        listener.RecordObservableInstruments();
        Assert.Equal(3, last["nats_consumer_in_flight"]);
        Assert.Equal(0, last["nats_consumer_pending"]);

        finish.SetResult();
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 3);
        listener.RecordObservableInstruments();
        Assert.Equal(3, last["nats_consumer_retries"]);
        Assert.Equal(3, last["nats_consumer_terminations"]);
        Assert.Equal(0, last["nats_consumer_in_flight"]);
    }
}
