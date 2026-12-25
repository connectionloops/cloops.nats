using System.Collections.Concurrent;
using CLOOPS.NATS.Meta;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerDrainTests : ConsumerTestBase
{
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

    [JetStreamFact]
    public async Task RunningDurableHandler_FinishesWithALiveToken_AndItsAckIsRecorded()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();
        Start(async (_, ct) =>
        {
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return new NatsAck(true);
        });
        await started.Task.WaitAsync(Timeout);

        SignalStop();
        await Task.Delay(300);
        finish.SetResult();
        await Running.WaitAsync(Timeout);

        var info = await InfoAsync();
        Assert.Equal(1UL, info.AckFloor.StreamSeq);
        Assert.Equal(0, info.NumAckPending);
    }

    [JetStreamFact]
    public async Task BufferedDurableMessages_AreHandedBack_NotProcessed()
    {
        const int total = 600; // more than the 128 workers and 256 queue slots can take
        var handled = 0;
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync(total);
        Start(async (_, ct) =>
        {
            Interlocked.Increment(ref handled);
            started.TrySetResult();
            await finish.Task.WaitAsync(ct);
            return new NatsAck(true);
        });
        await UntilAsync(async () => handled == 128 && (await InfoAsync()).NumAckPending == total);

        SignalStop();
        finish.SetResult();
        await Running.WaitAsync(Timeout);

        // Handed back, the rest is available now rather than after the one minute AckWait.
        Assert.Equal(128, handled);
        Assert.Equal(total - 128, await FetchAllAsync(total));
    }

    [JetStreamFact]
    public async Task QueuedDurableMessages_AreHandedBackWhileEveryWorkerIsBusy()
    {
        const int total = 300;
        var handled = 0;
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync(total);
        Start(async (_, ct) =>
        {
            Interlocked.Increment(ref handled);
            await finish.Task.WaitAsync(ct);
            return new NatsAck(true);
        });
        await UntilAsync(async () => handled == 128 && (await InfoAsync()).NumAckPending == total);

        SignalStop();
        await Task.Delay(500);
        var handedBack = await FetchAllAsync(total);
        finish.SetResult();

        Assert.Equal(total - 128, handedBack);
    }

    [JetStreamFact]
    public async Task BufferedCoreMessages_AreProcessed()
    {
        const int total = 600;
        var handled = new ConcurrentBag<int>();
        Start(
            async (msg, ct) =>
            {
                started.TrySetResult();
                await finish.Task.WaitAsync(ct);
                handled.Add(msg.Data!.Value);
                return new NatsAck(true);
            },
            Core);
        await UntilAsync(() => Task.FromResult(Logs.Entries.Any(e => e.Message.StartsWith("Subscribed to"))));
        await Client.PingAsync();
        for (var i = 1; i <= total; i++)
            await Client.PublishAsync(Subject, new Payload(i));
        await started.Task.WaitAsync(Timeout);
        await Client.PingAsync();

        SignalStop();
        await Task.Delay(200);
        finish.SetResult();
        await Running.WaitAsync(Timeout);

        Assert.Equal(Enumerable.Range(1, total), handled.Order());
    }

    private async Task<int> FetchAllAsync(int max)
    {
        var count = 0;
        var consumer = await Client.JsContext.GetConsumerAsync((await InfoAsync()).StreamName, ConsumerId);
        await foreach (var _ in consumer.FetchNoWaitAsync<Payload>(new() { MaxMsgs = max }))
            count++;
        return count;
    }

    [JetStreamFact]
    public async Task HandlerSlowerThanTheDrainPeriod_IsCancelled()
    {
        var previous = Environment.GetEnvironmentVariable("NATS_DRAIN_TIMEOUT_SECONDS");
        Environment.SetEnvironmentVariable("NATS_DRAIN_TIMEOUT_SECONDS", "1");
        try
        {
            await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
            await PublishAsync();
            Start(async (_, ct) =>
            {
                started.TrySetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return new NatsAck(true);
            });
            await started.Task.WaitAsync(Timeout);
        }
        finally
        {
            Environment.SetEnvironmentVariable("NATS_DRAIN_TIMEOUT_SECONDS", previous);
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await StopAsync();

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.9, 5);
        Assert.Equal(1, (await InfoAsync()).NumAckPending);
    }
}
