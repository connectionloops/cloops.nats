using CLOOPS.NATS;
using CLOOPS.NATS.Attributes;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

/// <summary>A message is acked only when its handler said so, and never disappears without a trace.</summary>
public class ConsumerAckSafetyTests : ConsumerTestBase
{
    private int calls;

    [JetStreamFact]
    public async Task HandlerThatThrows_IsNotAcked()
    {
        await RunAsync((_, _) => throw new InvalidOperationException("boom"));

        await AssertRedeliveredAsync("boom");
    }

    [JetStreamFact]
    public async Task HandlerThatReturnsNull_IsNotTerminated_ButRedeliveredWithAnError()
    {
        await RunAsync((_, _) => Task.FromResult<NatsAck>(null!));

        await AssertRedeliveredAsync("returned null instead of a NatsAck");
    }

    [JetStreamFact]
    public async Task HandlerThatTimesOutInternally_IsNotAcked()
    {
        await RunAsync((_, _) => throw new OperationCanceledException("inner timeout"));

        await AssertRedeliveredAsync("inner timeout");
    }

    [JetStreamFact]
    public async Task UnreadablePayload_IsNotAcked()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(1));
        await Client.JsContext.PublishAsync(Subject, "no payload object");
        Start(Counted((_, _) => Task.FromResult(new NatsAck(true))));

        await UntilAsync(async () => (await InfoAsync()).NumRedelivered == 1);

        Assert.Equal(0, calls);
        Assert.Equal(1, (await InfoAsync()).NumAckPending);
        Assert.Contains(Logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("Can't process message"));
    }

    [JetStreamFact]
    public async Task HandlerCancelledAtShutdown_IsNotAcked()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();
        StartWith("NATS_DRAIN_TIMEOUT_SECONDS", "0", () => Start(async (_, ct) =>
        {
            started.SetResult();
            await Task.Delay(System.Threading.Timeout.Infinite, ct);
            return new NatsAck(true);
        }));
        await started.Task.WaitAsync(Timeout);

        await StopAsync();

        Assert.Equal(1, (await InfoAsync()).NumAckPending);
        Assert.Equal(0UL, (await InfoAsync()).AckFloor.StreamSeq);
    }

    [JetStreamFact]
    public async Task SlowHandlerThatFails_IsNotAcked_AfterItsMessageWasRedelivered()
    {
        await RunAsync(async (_, _) =>
        {
            await Task.Delay(1500); // longer than AckWait, so the next delivery overlaps
            throw new InvalidOperationException("late");
        });

        await AssertRedeliveredAsync("late");
    }

    [JetStreamFact]
    public async Task MessageWithUnreadableHeaders_NeverReachesTheHandlerAsAnEmptyOne()
    {
        // A raw client, because NATS.Net refuses to write such a header.
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(1));
        var received = new System.Collections.Concurrent.ConcurrentQueue<byte[]?>();
        await using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(Logs)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .AddSingleton(new RawHandler(received))
            .BuildServiceProvider();
        using var stop = new CancellationTokenSource();
        var running = Client.MapConsumers(services, stop.Token, ["__no_assembly_matches_this__"], true,
            [new(Subject, typeof(RawHandler), typeof(RawHandler).GetMethod(nameof(RawHandler.Handle))!, ConsumerId)]);

        await PublishRawAsync("NATS/1.0\r\nno colon here\r\n\r\n", "audit");
        await UntilAsync(async () => (await InfoAsync()).Delivered.ConsumerSeq >= 2);
        await stop.CancelAsync();
        await running.WaitAsync(Timeout);

        Assert.Empty(received);
        Assert.Equal(0UL, (await InfoAsync()).AckFloor.StreamSeq);
    }

    [JetStreamTheory]
    [InlineData(ConsumerConfigAckPolicy.All, true)]
    [InlineData(ConsumerConfigAckPolicy.None, true)]
    [InlineData(ConsumerConfigAckPolicy.Explicit, false)]
    public async Task AckPolicyThatLosesFailures_IsReported(ConsumerConfigAckPolicy policy, bool reported)
    {
        await Client.JsContext.CreateStreamAsync(new StreamConfig(Stream, [Subject]));
        await Client.JsContext.CreateOrUpdateConsumerAsync(Stream, new ConsumerConfig(ConsumerId) { AckPolicy = policy });

        Start((_, _) => Task.FromResult(new NatsAck(true)));
        await UntilAsync(() => Task.FromResult(Client.GetReadiness().IsReady));

        Assert.Equal(reported, Logs.Entries.Any(e => e.Level == LogLevel.Error && e.Message.Contains("AckPolicy")));
    }

    private Func<NatsMsg<Payload>, CancellationToken, Task<NatsAck>> Counted(Func<NatsMsg<Payload>, CancellationToken, Task<NatsAck>> handle)
        => (msg, ct) =>
        {
            Interlocked.Increment(ref calls);
            return handle(msg, ct);
        };

    private async Task RunAsync(Func<NatsMsg<Payload>, CancellationToken, Task<NatsAck>> handle)
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(1));
        await PublishAsync();
        Start(Counted(handle));
    }

    private async Task AssertRedeliveredAsync(string error)
    {
        await UntilAsync(() => Task.FromResult(calls >= 2 && !Logs.Errors.IsEmpty));

        Assert.Equal(1, (await InfoAsync()).NumAckPending);
        Assert.Equal(0UL, (await InfoAsync()).AckFloor.StreamSeq);
        Assert.Contains(Logs.Entries, e => e.Level == LogLevel.Error);
        Assert.Contains(Logs.Errors, e => e.Message.Contains(error));
    }

    private async Task PublishRawAsync(string headers, string payload)
    {
        var server = new Uri(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        using var tcp = new System.Net.Sockets.TcpClient(server.Host, server.Port);
        await using var wire = tcp.GetStream();
        var message = $"CONNECT {{\"verbose\":false,\"headers\":true}}\r\nHPUB {Subject} {headers.Length} {headers.Length + payload.Length}\r\n{headers}{payload}\r\nPING\r\n";
        await wire.WriteAsync(System.Text.Encoding.ASCII.GetBytes(message));
        using var reader = new StreamReader(wire);
        while (await reader.ReadLineAsync() is { } line && line != "PONG")
            Assert.False(line.StartsWith("-ERR"), line);
    }

    public sealed class RawHandler(System.Collections.Concurrent.ConcurrentQueue<byte[]?> received)
    {
        public Task<NatsAck> Handle(NatsMsg<byte[]> msg, CancellationToken ct = default)
        {
            received.Enqueue(msg.Data);
            return Task.FromResult(new NatsAck(true));
        }
    }
}
