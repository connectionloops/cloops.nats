using System.Reflection;
using System.Text;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace cloops.nats.sdk.Tests.DeadLetters;

/// <summary>A source stream that allows replays, and a dead-letter stream.</summary>
public abstract class DeadLetterTestBase : ConsumerTestBase
{
    private readonly CancellationTokenSource stopOthers = new();
    private readonly List<Task> others = [];

    protected string DeadLetter { get; } = $"dlq-it.{Guid.NewGuid():N}";

    protected string DeadLetterStream { get; } = $"CLOOPS_IT_DLQ_{Guid.NewGuid():N}";

    protected NatsDeadLetterQueue Queue => new(Client, DeadLetter);

    public override async Task DisposeAsync()
    {
        stopOthers.Cancel();
        await Task.WhenAll(others).WaitAsync(Timeout);
        if (Client is not null)
        {
            try
            {
                await Client.JsContext.DeleteStreamAsync(DeadLetterStream);
            }
            catch (NatsJSApiException)
            {
                // Not every test creates it.
            }
        }

        await base.DisposeAsync();
        stopOthers.Dispose();
    }

    protected async Task CreateStreamsAsync(StreamConfigRetention retention = StreamConfigRetention.Limits, bool deadLetters = true, int perSubject = -1)
    {
        await Client.JsContext.CreateStreamAsync(new StreamConfig(Stream, [Subject, $"replay.{Stream}.>"]) { Retention = retention, MaxMsgsPerSubject = perSubject });
        if (deadLetters)
            await CreateDeadLetterStreamAsync();
    }

    protected Task CreateDeadLetterStreamAsync()
        => Client.JsContext.CreateStreamAsync(new StreamConfig(DeadLetterStream, [DeadLetter])).AsTask();

    protected async Task CreateDurableAsync(string consumerId = ConsumerId, int maxDeliver = -1, TimeSpan? ackWait = null, params string[] filters)
        => await Client.JsContext.CreateOrUpdateConsumerAsync(
            Stream,
            new ConsumerConfig(consumerId)
            {
                AckWait = ackWait ?? TimeSpan.FromMinutes(1),
                MaxDeliver = maxDeliver,
                AckPolicy = ConsumerConfigAckPolicy.Explicit,
                FilterSubjects = filters.Length > 0 ? filters : [Subject, $"replay.{Stream}.{consumerId}.*"],
            });

    protected NatsDynamicConsumer WithDeadLetter(string subject, int maxAttempts = 0)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { MaxAttempts = maxAttempts, RetryBackoff = "50ms", DeadLetter = DeadLetter };

    /// <summary>Starts another service, connected directly to the server.</summary>
    protected void StartOther(NatsDynamicConsumer consumer, Func<NatsAck> handle)
    {
        var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(Logs)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .AddSingleton(new TestHandler((_, _) => Task.FromResult(handle())))
            .BuildServiceProvider();
        others.Add(Client.MapConsumers(
            services, stopOthers.Token, ["__no_assembly_matches_this__"], true,
            [consumer]));
    }

    protected async Task PublishRawAsync(string payload, NatsHeaders? headers = null, string? id = null)
        => (await Client.JsContext.PublishAsync(
            Subject, Encoding.UTF8.GetBytes(payload), NatsRawSerializer<byte[]>.Default, new NatsJSPubOpts { MsgId = id }, headers)).EnsureSuccess();

    protected async Task<List<NatsDeadLetter>> LettersAsync()
    {
        var letters = new List<NatsDeadLetter>();
        await foreach (var letter in Queue.ListAsync())
            letters.Add(letter);
        return letters;
    }

    protected async Task<NatsDeadLetter> SingleLetterAsync()
    {
        await UntilAsync(async () => (await LettersAsync()).Count == 1);
        return (await LettersAsync())[0];
    }

    /// <summary>Waits until the consumer has nothing left to deliver, retry or ack.</summary>
    protected Task SettledAsync()
        => UntilAsync(async () => await InfoAsync() is { NumPending: 0, NumAckPending: 0 } info && info.Delivered.ConsumerSeq > 0);

    /// <summary>A handler whose payload refuses to be valid.</summary>
    public sealed class StrictHandler
    {
        internal static readonly MethodInfo Method = typeof(StrictHandler).GetMethod(nameof(Handle))!;

        public Task<NatsAck> Handle(NatsMsg<Strict> msg, CancellationToken ct = default) => throw new InvalidOperationException("must not run");
    }

    public record Strict(int Value)
    {
        public void Validate() => throw new ArgumentException("Value is wrong");
    }
}
