using System.Collections.Concurrent;
using System.Diagnostics.Metrics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

/// <summary>A message is terminated only once its dead letter is stored.</summary>
public class DeadLetterOutageTests : DeadLetterTestBase
{
    private static readonly NatsAck Terminate = new(false, _shouldRetryDelivery: false);

    private Task NotStoredAsync(int times = 1)
        => UntilAsync(() => Task.FromResult(Logs.Entries.Count(e => e.Level == LogLevel.Critical && e.Message.Contains("Could not store")) >= times));

    [JetStreamFact]
    public async Task NoStreamCapturesTheSubject_MessageIsKeptUntilOneDoes()
    {
        await CreateStreamsAsync(StreamConfigRetention.Workqueue, deadLetters: false);
        await CreateDurableAsync();
        await PublishAsync();

        Start((_, _) => Task.FromResult(Terminate), s => WithDeadLetter(s, 1));
        await NotStoredAsync(times: 2);

        Assert.Contains(Logs.Entries, e => e.Level == LogLevel.Error && e.Message.StartsWith("Found no stream for dead-letter subject"));
        Assert.Equal(1, await StoredAsync());

        await CreateDeadLetterStreamAsync();
        await SingleLetterAsync();
        await UntilAsync(async () => await StoredAsync() == 0);
    }

    [JetStreamFact]
    public async Task LastDeliveryWithoutDeadLetterStream_StaysInTheStream()
    {
        await CreateStreamsAsync(StreamConfigRetention.Workqueue, deadLetters: false);
        await CreateDurableAsync(maxDeliver: 1);
        await PublishAsync();

        Start((_, _) => throw new InvalidOperationException("boom"), s => WithDeadLetter(s, 5));
        await NotStoredAsync();
        await StopAsync();

        Assert.Contains(Logs.Entries, e => e.Message.Contains("it will NOT be redelivered"));
        Assert.Equal(1, await StoredAsync());
    }

    [JetStreamFact]
    public async Task ConnectionCutWhileFailing_DeadLettersOnceItIsBack()
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = new CloopsNatsClient(proxy.Url, "cut", creds: null);
        await CreateStreamsAsync();
        await CreateDurableAsync(ackWait: TimeSpan.FromSeconds(2));
        await PublishAsync();

        Start(
            (_, _) =>
            {
                if (Logs.Entries.All(e => e.Level != LogLevel.Critical))
                    proxy.Cut();
                return Task.FromResult(Terminate);
            },
            s => WithDeadLetter(s),
            client: client);
        await NotStoredAsync();
        Assert.Empty(await LettersAsync());

        proxy.Restore();
        await SingleLetterAsync();
        await SettledAsync();
        await StopAsync();
    }

    [JetStreamFact]
    public async Task CrashBetweenStoreAndTerminate_LeavesOneDeadLetter()
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = new CloopsNatsClient(proxy.Url, "crash", creds: null);
        await CreateStreamsAsync();
        await CreateDurableAsync(ackWait: TimeSpan.FromSeconds(2));
        await PublishAsync();
        var metrics = new CutAfterStoring(proxy);

        // Its connection stays cut, so stopping it takes the whole drain period.
        StartWith("NATS_DRAIN_TIMEOUT_SECONDS", "1", () => Start(
            (_, _) => Task.FromResult(Terminate),
            s => WithDeadLetter(s),
            services => services.AddSingleton<INatsMetricsService>(metrics),
            client));
        await UntilAsync(() => Task.FromResult(metrics.Stored == 1));
        await SingleLetterAsync();
        Assert.Equal(1, (await InfoAsync()).NumAckPending);

        // The first instance never comes back. Another one gets the message after AckWait.
        var redelivered = 0;
        StartOther(WithDeadLetter(Subject), () =>
        {
            Interlocked.Increment(ref redelivered);
            return Terminate;
        });
        await SettledAsync();
        Assert.Equal(1, redelivered);
        Assert.Single(await LettersAsync());
        await StopAsync();
    }

    [JetStreamFact]
    public async Task TooLargeWithTheAddedHeaders_IsKept_AndOtherMessagesGoOn()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        var limit = Client.Connection.ServerInfo!.MaxPayload;
        await PublishRawAsync("\"" + new string('x', limit - 100) + "\"");
        await PublishAsync();

        Start((_, _) => Task.FromResult(new NatsAck(true)), s => WithDeadLetter(s));
        await NotStoredAsync(times: 2);

        await UntilAsync(async () => await InfoAsync() is { NumPending: 0, NumAckPending: 1 });
        Assert.Empty(await LettersAsync());
        Assert.DoesNotContain(Logs.Entries, e => e.Message.StartsWith("Did not try"));
    }

    [JetStreamFact]
    public async Task MessageThatCanNeverBeStored_DoesNotKeepStoringPaused()
    {
        await CreateStreamsAsync(deadLetters: false);
        await CreateDurableAsync();
        await PublishAsync();
        var runs = 0;
        var again = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first store pauses storing. The message comes back after the pause, but lets the other one try first.
        Start(
            async (_, ct) =>
            {
                if (Interlocked.Increment(ref runs) == 2)
                {
                    again.SetResult();
                    await NotStoredAsync(times: 2).WaitAsync(ct);
                }

                return Terminate;
            },
            s => WithDeadLetter(s));
        await NotStoredAsync();
        await CreateDeadLetterStreamAsync();
        await again.Task.WaitAsync(Timeout);
        await PublishRawAsync("\"" + new string('x', Client.Connection.ServerInfo!.MaxPayload - 100) + "\"");

        await SingleLetterAsync();
        Assert.DoesNotContain(Logs.Entries, e => e.Message.StartsWith("Did not try"));
        Assert.Equal(2, runs);
    }

    [JetStreamFact]
    public async Task CountsDeadLettersByConsumer()
    {
        await CreateStreamsAsync();
        await CreateDurableAsync();
        await PublishAsync(2);
        var metrics = new NatsMetricsService();
        var counted = new ConcurrentQueue<(object?, long)>();
        using var listener = new MeterListener { InstrumentPublished = (i, l) => { if (i.Meter == metrics.natsSubMsgProcessMs.Meter && i.Name == "nats_consumer_dead_letters") l.EnableMeasurementEvents(i); } };
        listener.SetMeasurementEventCallback<long>((_, value, tags, _) => counted.Enqueue((tags[0].Value, value)));
        listener.Start();

        Start((_, _) => Task.FromResult(Terminate), s => WithDeadLetter(s), services => services.AddSingleton<INatsMetricsService>(metrics));
        await UntilAsync(async () => (await LettersAsync()).Count == 2);
        await SettledAsync();

        Assert.Equal([(ConsumerId, 0), (ConsumerId, 1), (ConsumerId, 1)], counted);
    }

    private async Task<long> StoredAsync() => (await Client.JsContext.GetStreamAsync(Stream)).Info.State.Messages;
}
