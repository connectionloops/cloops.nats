using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

public class DeadLetterTimingTests : DeadLetterTestBase
{
    [JetStreamFact]
    public async Task ShutdownCancelsTheServersLastDelivery_StillDeadLetters()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CreateStreamsAsync();
        await CreateDurableAsync(maxDeliver: 1);
        await PublishAsync();
        StartWith("NATS_DRAIN_TIMEOUT_SECONDS", "0", () => Start(
            async (_, ct) =>
            {
                started.SetResult();
                await Task.Delay(System.Threading.Timeout.Infinite, ct);
                return new NatsAck(true);
            },
            s => WithDeadLetter(s)));
        await started.Task.WaitAsync(Timeout);

        await StopAsync();

        Assert.Equal("System.Threading.Tasks.TaskCanceledException", (await SingleLetterAsync()).ErrorType);
        Assert.Equal(0, (await InfoAsync()).NumAckPending);
    }

    [JetStreamFact]
    public async Task HandlerSlowerThanAckWait_WithHeartbeats_RunsOnceAndDeadLetters()
    {
        var runs = 0;
        await CreateStreamsAsync();
        await CreateDurableAsync(ackWait: TimeSpan.FromSeconds(1));
        await PublishAsync();

        Start(
            async (_, ct) =>
            {
                Interlocked.Increment(ref runs);
                await Task.Delay(1800, ct); // the slow work itself
                throw new InvalidOperationException("boom");
            },
            s => new(s, typeof(TestHandler), TestHandler.Method, ConsumerId) { MaxAttempts = 1, HeartbeatFor = "1m", DeadLetter = DeadLetter });

        Assert.Equal(1UL, (await SingleLetterAsync()).Attempts);
        await SettledAsync();
        Assert.Equal(1, runs);
    }

    [JetStreamFact]
    public async Task LargePayload_CanBeListedAndReplayed()
    {
        var sizes = new List<int>();
        await CreateStreamsAsync();
        await CreateDurableAsync();
        var payload = $"{{\"value\":7,\"pad\":\"{new string('x', Client.Connection.ServerInfo!.MaxPayload - 2000)}\"}}";
        await PublishRawAsync(payload);
        Start(
            (msg, _) =>
            {
                sizes.Add(msg.Size);
                return Task.FromResult(new NatsAck(sizes.Count > 1, _shouldRetryDelivery: false));
            },
            s => WithDeadLetter(s));

        var letter = await SingleLetterAsync();
        Assert.Equal(payload.Length, letter.Data.Length);
        Assert.True(await Queue.ReplayAsync(letter.Sequence));

        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 2);
        Assert.Equal(2, sizes.Count);
    }
}
