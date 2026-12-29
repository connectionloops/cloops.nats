using System.Diagnostics;
using System.Net.Sockets;
using System.Text;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.DeadLetters;

/// <summary>Storing that fails slowly, and messages the client cannot read.</summary>
public class DeadLetterStoreFailureTests : DeadLetterTestBase
{
    private static readonly NatsAck Terminate = new(false, _shouldRetryDelivery: false);

    private int Logged(LogLevel level, string text) => Logs.Entries.Count(e => e.Level == level && e.Message.Contains(text));

    /// <summary>Someone listens but never answers, so storing times out, as it does without publish permission.</summary>
    private async Task<IAsyncDisposable> NobodyAnswersAsync()
    {
        var silence = await Client.Connection.SubscribeCoreAsync<byte[]>(DeadLetter);
        await Client.PingAsync();
        return silence;
    }

    [JetStreamFact]
    public async Task HealthyMessagesGoOn_WhileStoringTimesOut()
    {
        var healthy = 0;
        await using var silence = await NobodyAnswersAsync();
        await CreateStreamsAsync(deadLetters: false);
        await CreateDurableAsync();
        await PublishAsync(60);

        // Two of three fail: far more than 4 workers can wait for.
        StartWith("NATS_CONSUMER_MAX_DOP", "4", () => Start(
            (msg, _) =>
            {
                if (msg.Data!.Value % 3 != 0)
                    return Task.FromResult(Terminate);
                Interlocked.Increment(ref healthy);
                return Task.FromResult(new NatsAck(true));
            },
            s => WithDeadLetter(s, 1)));

        await UntilAsync(() => Task.FromResult(healthy == 20));
        Assert.InRange(Logged(LogLevel.Critical, "Could not store"), 1, 8);
        Assert.Equal(40, (await InfoAsync()).NumAckPending);
    }

    [JetStreamFact]
    public async Task LastDelivery_IsTriedAlthoughStoringJustFailed()
    {
        await using var silence = await NobodyAnswersAsync();
        await CreateStreamsAsync(StreamConfigRetention.Workqueue, deadLetters: false);
        await CreateDurableAsync(maxDeliver: 1);
        await PublishAsync(2);

        StartWith("NATS_CONSUMER_MAX_DOP", "1", () => Start((_, _) => Task.FromResult(Terminate), s => WithDeadLetter(s, 5)));

        await UntilAsync(() => Task.FromResult(Logged(LogLevel.Critical, "it will NOT be redelivered") == 2));
        Assert.Equal(0, Logged(LogLevel.Warning, "Did not try"));
    }

    [JetStreamFact]
    public async Task UnreadableHeaders_KeepTheMessage_WithoutAHotLoop()
    {
        var runs = 0;
        await CreateStreamsAsync(StreamConfigRetention.Workqueue);
        await CreateDurableAsync();
        await PublishWithBadHeaderAsync();
        var watch = Stopwatch.StartNew();

        // A string handler would otherwise be given an empty text, and ack it.
        Start(
            (_, _) => Task.FromResult(Terminate),
            s => new(s, typeof(TextHandler), TextHandler.Method, ConsumerId) { RetryBackoff = "50ms", DeadLetter = DeadLetter },
            services => services.AddSingleton(new TextHandler(() => runs++)));
        await UntilAsync(() => Task.FromResult(Logged(LogLevel.Critical, "Could not store") == 2));

        Assert.InRange(watch.Elapsed.TotalSeconds, 4.5, 20);
        Assert.Equal(0, runs);
        Assert.DoesNotContain("Jane", Logs.Text);
        Assert.DoesNotContain("My Key", Logs.Text);
        Assert.Contains(typeof(NatsHeaderParseException).FullName!, Logs.Text);
        Assert.Empty(await LettersAsync());
        var stored = await (await Client.JsContext.GetStreamAsync(Stream)).GetAsync(new StreamMsgGetRequest { Seq = 1 });
        Assert.Equal("\"text\"", Encoding.UTF8.GetString(stored.Message.Data.Span));
    }

    /// <summary>Publishes a header name with a space, which NATS.Net refuses to write and to read.</summary>
    private async Task PublishWithBadHeaderAsync()
    {
        const string Headers = "NATS/1.0\r\nMy Key: Jane-Doe\r\n\r\n";
        var url = new Uri(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(url.Host, url.Port);
        await tcp.GetStream().WriteAsync(Encoding.UTF8.GetBytes(
            $"CONNECT {{\"verbose\":false,\"headers\":true}}\r\nHPUB {Subject} {Headers.Length} {Headers.Length + 6}\r\n{Headers}\"text\"\r\nPING\r\n"));
        await UntilAsync(async () => (await Client.JsContext.GetStreamAsync(Stream)).Info.State.Messages == 1);
    }

    public sealed class TextHandler(Action onRun)
    {
        internal static readonly System.Reflection.MethodInfo Method = typeof(TextHandler).GetMethod(nameof(Handle))!;

        public Task<NatsAck> Handle(NatsMsg<string> msg, CancellationToken ct = default)
        {
            onRun();
            return Task.FromResult(new NatsAck(true));
        }
    }
}
