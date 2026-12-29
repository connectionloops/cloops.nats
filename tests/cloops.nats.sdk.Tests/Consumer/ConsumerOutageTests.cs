using System.Diagnostics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

public class ConsumerOutageTests : ConsumerTestBase
{
    private readonly TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource finish = new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static NatsDynamicConsumer WithHeartbeat(string subject)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { HeartbeatFor = "1m" };

    // One second of drain plus the documented five, plus slack.
    private static readonly TimeSpan ShutdownLimit = TimeSpan.FromSeconds(7);

    private static void StartWithShortDrain(Action start) => StartWith("NATS_DRAIN_TIMEOUT_SECONDS", "1", start);

    private static CloopsNatsClient Connect(TcpProxy proxy) => new(proxy.Url, "outage", creds: null);

    [JetStreamTheory]
    [InlineData("prefetch")]
    [InlineData("heartbeat")]
    [InlineData("core")]
    public async Task Disconnected_ShutdownStillEndsInTime(string kind)
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = Connect(proxy);
        await client.ConnectAsync();
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        StartWithShortDrain(() => Start(
            async (_, _) =>
            {
                started.TrySetResult();
                await finish.Task;
                return new NatsAck(true, new Payload(1));
            },
            kind switch { "core" => Core, "heartbeat" => WithHeartbeat, _ => Durable },
            client: client));
        await UntilAsync(async () =>
        {
            await Client.PublishAsync(Subject, new Payload(1), replyTo: "nobody.listens");
            return started.Task.IsCompleted;
        });

        proxy.Cut();
        await UntilAsync(() => Task.FromResult(client.Connection.ConnectionState != NatsConnectionState.Open));
        var stopwatch = Stopwatch.StartNew();
        SignalStop();
        finish.SetResult();
        await Running.WaitAsync(Timeout);

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, ShutdownLimit);
    }

    [JetStreamFact]
    public async Task HandlerThatIgnoresItsToken_DoesNotBlockShutdown()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();
        StartWithShortDrain(() => Start(async (_, _) =>
        {
            started.TrySetResult();
            await finish.Task;
            return new NatsAck(true);
        }));
        await started.Task.WaitAsync(Timeout);

        var stopwatch = Stopwatch.StartNew();
        await StopAsync();
        finish.SetResult();

        Assert.InRange(stopwatch.Elapsed, TimeSpan.Zero, ShutdownLimit);
        Assert.Contains(Logs.Entries, e => e.Message.StartsWith("Gave up on 1 handlers"));
    }

    [JetStreamFact]
    public async Task HeartbeatConsumer_ResumesAfterAnOutage()
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = Connect(proxy);
        await client.ConnectAsync();
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        var handled = 0;
        Start(
            (_, _) =>
            {
                Interlocked.Increment(ref handled);
                return Task.FromResult(new NatsAck(true));
            },
            WithHeartbeat,
            client: client);
        await PublishAsync();
        await UntilAsync(() => Task.FromResult(handled == 1));

        proxy.Cut();
        await Task.Delay(1500);
        proxy.Restore();
        await PublishAsync();

        await UntilAsync(() => Task.FromResult(handled == 2));
        await StopAsync();
    }
}
