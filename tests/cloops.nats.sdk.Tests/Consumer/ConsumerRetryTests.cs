using System.Collections.Concurrent;
using System.Diagnostics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerRetryTests : ConsumerTestBase
{
    private readonly ConcurrentQueue<long> attempts = new();

    private static NatsDynamicConsumer WithPolicy(string subject)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { MaxAttempts = 3, RetryBackoff = "300ms,900ms" };

    private TimeSpan Gap(int first)
    {
        var times = attempts.ToArray();
        return Stopwatch.GetElapsedTime(times[first], times[first + 1]);
    }

    private NatsAck Fail(NatsAck? ack)
    {
        attempts.Enqueue(Stopwatch.GetTimestamp());
        return ack ?? throw new InvalidOperationException("boom");
    }

    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailingHandler_IsRetriedWithBackoff_ThenTerminated(bool throws)
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();

        Start((_, _) => Task.FromResult(Fail(throws ? null : new NatsAck(false))), WithPolicy);
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 1);
        await Task.Delay(1200);

        Assert.Equal(3, attempts.Count);
        Assert.InRange(Gap(0).TotalMilliseconds, 280, 800);
        Assert.InRange(Gap(1).TotalMilliseconds, 880, 1600);
        Assert.Single(Logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("after 3 attempts"));
    }

    [JetStreamFact]
    public async Task Shutdown_UsesNoAttemptOfMessagesThatNeverStarted()
    {
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync(300);
        Start(
            async (_, ct) =>
            {
                Fail(new NatsAck(true));
                await finish.Task.WaitAsync(ct);
                return new NatsAck(true);
            },
            WithPolicy);
        await UntilAsync(() => Task.FromResult(attempts.Count == 128));
        await Task.Delay(300);

        SignalStop();
        finish.SetResult();
        await Running.WaitAsync(Timeout);

        var info = await InfoAsync();
        Assert.Equal((ulong)attempts.Count, info.Delivered.ConsumerSeq);
        Assert.Equal(300UL - (ulong)attempts.Count, info.NumPending);
        Assert.Equal(0, info.NumAckPending);
    }

    [JetStreamFact]
    public async Task HandlersOwnDelay_WinsOverThePolicy()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();
        var nak = new NatsAck(false, _opts: new AckOpts { NakDelay = TimeSpan.FromMilliseconds(20) });

        Start((_, _) => Task.FromResult(Fail(attempts.Count < 4 ? nak : new NatsAck(true))), WithPolicy);
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 1);

        Assert.Equal(5, attempts.Count);
        Assert.True(Gap(0) < TimeSpan.FromMilliseconds(280));
    }

    [JetStreamFact]
    public async Task ExceptionHandlersAck_WinsOverThePolicy()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();

        Start(
            (_, _) => Task.FromResult(Fail(null)),
            WithPolicy,
            services => services.AddNatsConsumerExceptionHandler<AckEverything>());
        await UntilAsync(async () => (await InfoAsync()).AckFloor.StreamSeq == 1);

        Assert.Single(attempts);
    }

    [JetStreamFact]
    public async Task WithoutPolicy_ThrowingHandlerWaitsForAckWait()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(1.5));
        await PublishAsync();

        Start((_, _) => Task.FromResult(Fail(attempts.IsEmpty ? null : new NatsAck(true))));
        await UntilAsync(() => Task.FromResult(attempts.Count == 2));

        Assert.InRange(Gap(0).TotalMilliseconds, 1300, 3500);
    }

    public sealed class AckEverything : INatsConsumerExceptionHandler
    {
        public ValueTask<NatsAck?> HandleExceptionAsync(NatsConsumerExceptionContext context, CancellationToken ct = default)
            => ValueTask.FromResult<NatsAck?>(new NatsAck(true));
    }
}
