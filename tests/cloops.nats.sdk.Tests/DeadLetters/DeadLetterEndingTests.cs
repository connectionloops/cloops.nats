using System.Text;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Primitives;
using NATS.Client.Core;
using NATS.Client.JetStream;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

/// <summary>Every way a message ends must leave exactly one dead letter.</summary>
public class DeadLetterEndingTests : DeadLetterTestBase
{
    private int runs;

    private Task<NatsAck> Run(NatsAck? ack)
    {
        Interlocked.Increment(ref runs);
        return ack is null ? throw new InvalidOperationException("line one\r\nX-Evil: yes") : Task.FromResult(ack);
    }

    private async Task<NatsDeadLetter> EndedAsync()
    {
        var letter = await SingleLetterAsync();
        await SettledAsync();
        Assert.Single(await LettersAsync());
        return letter;
    }

    [JetStreamTheory]
    [InlineData(true, "System.InvalidOperationException")]
    [InlineData(false, "HandlerNak")]
    public async Task AttemptsUsedUp(bool throws, string errorType)
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishAsync();

        Start((_, _) => Run(throws ? null : new NatsAck(false)), s => WithDeadLetter(s, maxAttempts: 3));

        var letter = await EndedAsync();
        Assert.Equal(3, runs);
        Assert.Equal((3UL, errorType), (letter.Attempts, letter.ErrorType));
    }

    [JetStreamTheory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(20)]
    public async Task ServersMaxDeliverReachedFirst(int? nakDelay)
    {
        await CreateStreamsAsync();
        await CreateDurableAsync(maxDeliver: 2);
        await PublishAsync();
        var nak = nakDelay is { } ms ? new NatsAck(false, _opts: ms == 0 ? null : new AckOpts { NakDelay = TimeSpan.FromMilliseconds(ms) }) : null;

        Start((_, _) => Run(nak), s => WithDeadLetter(s, maxAttempts: 5));

        Assert.Equal(2UL, (await EndedAsync()).Attempts);
        Assert.Contains(Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("MaxDeliver 2"));
    }

    [JetStreamFact]
    public async Task HandlerTerminates()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishAsync();

        Start((_, _) => Run(new NatsAck(false, _opts: new AckOpts { TerminateReason = "no such order" }, _shouldRetryDelivery: false)), s => WithDeadLetter(s, 5));

        var letter = await EndedAsync();
        Assert.Equal((1UL, "HandlerTerminate", "no such order"), (letter.Attempts, letter.ErrorType, letter.ErrorMessage));
    }

    [JetStreamFact]
    public async Task ExceptionHandlerTerminates()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishAsync();

        Start((_, _) => Run(null), s => WithDeadLetter(s, 5), services => services.AddNatsConsumerExceptionHandler<TerminateEverything>());

        var letter = await EndedAsync();
        Assert.Equal((1UL, "System.InvalidOperationException"), (letter.Attempts, letter.ErrorType));
    }

    [JetStreamTheory]
    [InlineData(false, 1UL, "InterceptorReject")]
    [InlineData(true, 2UL, "System.TimeoutException")]
    public async Task InterceptorRejectsOrKeepsThrowing(bool throws, ulong attempts, string errorType)
    {
        await CreateStreamsAsync();
        await CreateDurableAsync(ackWait: TimeSpan.FromSeconds(1));
        await PublishAsync();

        Start((_, _) => Run(new NatsAck(true)), s => WithDeadLetter(s, 2), services => services.AddSingleton<INatsConsumerInterceptor>(new Refuse(throws)));

        var letter = await EndedAsync();
        Assert.Equal(0, runs);
        Assert.Equal((attempts, errorType, "not today"), (letter.Attempts, letter.ErrorType, letter.ErrorMessage));
    }

    [JetStreamFact]
    public async Task PayloadCannotBeDeserialized()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishRawAsync("{not json");

        Start((_, _) => Run(new NatsAck(true)), s => WithDeadLetter(s));

        var letter = await EndedAsync();
        Assert.Equal("{not json", Encoding.UTF8.GetString(letter.Data.Span));
        Assert.Equal((1UL, "System.Text.Json.JsonException"), (letter.Attempts, letter.ErrorType));
    }

    [JetStreamFact]
    public async Task UnreadablePayload_IsNotLogged()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishRawAsync("""{"value":"Jane-Doe"}""");

        Start((_, _) => Run(new NatsAck(true)), s => WithDeadLetter(s));

        await EndedAsync();
        await UntilAsync(() => Task.FromResult(Logs.Entries.Any(e => e.Message.StartsWith("Dead-lettered message"))));
        Assert.DoesNotContain("Jane", Logs.Text);
        Assert.Contains("System.Text.Json.JsonException at line 0", Logs.Text);
    }

    [JetStreamFact]
    public async Task PayloadFailsValidation()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishAsync();

        Start(
            (_, _) => Run(null),
            s => new(s, typeof(StrictHandler), StrictHandler.Method, ConsumerId) { DeadLetter = DeadLetter },
            services => services.AddSingleton<StrictHandler>());

        var letter = await EndedAsync();
        Assert.Equal((1UL, "System.ArgumentException", "Value is wrong"), (letter.Attempts, letter.ErrorType, letter.ErrorMessage));
    }

    [JetStreamFact]
    public async Task KeepsPayloadAndHeaders_AndDescribesTheFailureOnOneLine()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();

        // Nats-Rollup would purge the dead-letter stream if it were copied as it is.
        await Client.JsContext.UpdateStreamAsync(new(Stream, [Subject, $"replay.{Stream}.>"]) { AllowRollupHdrs = true });
        await PublishRawAsync("{ \"value\" :  7 }", new NatsHeaders { ["Tenant"] = new(["a", "b"]), ["Nats-Rollup"] = "sub" }, id: "order-7");

        Start((_, _) => Run(null), s => WithDeadLetter(s, 1));

        var letter = await EndedAsync();
        Assert.Equal("{ \"value\" :  7 }", Encoding.UTF8.GetString(letter.Data.Span));
        Assert.Equal(new StringValues(["a", "b"]), letter.Headers["Tenant"]);
        Assert.Equal(("order-7", "sub"), (letter.Headers["Nats-Msg-Id"].ToString(), letter.Headers["Nats-Rollup"].ToString()));
        Assert.Equal((Subject, Stream, 1UL, ConsumerId, 0), (letter.Subject, letter.Stream, letter.StreamSequence, letter.Consumer, letter.Replays));
        Assert.Equal("line one  X-Evil: yes", letter.ErrorMessage);
        Assert.False(letter.Headers.ContainsKey("X-Evil"));
        Assert.InRange(letter.Time, DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddMinutes(1));
    }

    public sealed class TerminateEverything : INatsConsumerExceptionHandler
    {
        public ValueTask<NatsAck?> HandleExceptionAsync(NatsConsumerExceptionContext context, CancellationToken ct = default)
            => ValueTask.FromResult<NatsAck?>(new NatsAck(false, _shouldRetryDelivery: false));
    }

    private sealed class Refuse(bool throws) : INatsConsumerInterceptor
    {
        public ValueTask<NatsConsumerInterceptorResult> InterceptAsync(NatsConsumerInterceptorContext context, CancellationToken ct = default)
            => throws ? throw new TimeoutException("not today") : ValueTask.FromResult(NatsConsumerInterceptorResult.Reject("not today"));
    }
}
