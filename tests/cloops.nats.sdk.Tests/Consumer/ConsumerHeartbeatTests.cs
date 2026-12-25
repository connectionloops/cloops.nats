using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerHeartbeatTests : ConsumerTestBase
{
    private static readonly TimeSpan AckWait = TimeSpan.FromSeconds(1);

    private int deliveries;

    private static NatsDynamicConsumer WithHeartbeat(string subject, string limit)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { HeartbeatFor = limit };

    [JetStreamFact]
    public async Task HandlerSlowerThanAckWait_IsNotRedelivered()
    {
        await CreateConsumerAsync(AckWait);
        await PublishAsync();

        Start(
            async (_, ct) =>
            {
                Interlocked.Increment(ref deliveries);
                await Task.Delay(AckWait * 3.5, ct);
                return new NatsAck(true);
            },
            subject => WithHeartbeat(subject, "1m"));
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 1);

        Assert.Equal(1, deliveries);
    }

    [JetStreamFact]
    public async Task BacklogLargerThanTheWorkers_IsHandledOnceEach()
    {
        const int total = 300; // three rounds for the 128 workers, each longer than AckWait
        await CreateConsumerAsync(AckWait);
        await PublishAsync(total);

        Start(
            async (_, ct) =>
            {
                Interlocked.Increment(ref deliveries);
                await Task.Delay(AckWait * 2, ct);
                return new NatsAck(true);
            },
            subject => WithHeartbeat(subject, "1m"));
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == total);

        Assert.Equal(total, deliveries);
    }

    [JetStreamFact]
    public async Task HungHandler_IsRedeliveredOnceTheLimitHasPassed()
    {
        await CreateConsumerAsync(AckWait);
        await PublishAsync();

        var hung = new TaskCompletionSource();
        Start(
            async (_, _) =>
            {
                if (Interlocked.Increment(ref deliveries) == 1)
                    await hung.Task;
                return new NatsAck(true);
            },
            subject => WithHeartbeat(subject, "2s"));

        await Task.Delay(1800);
        Assert.Equal(1, deliveries);
        await UntilAsync(() => Task.FromResult(deliveries == 2));
        Assert.Contains(Logs.Entries, e => e.Message.Contains("no longer extending"));
        hung.SetResult();
    }
}
