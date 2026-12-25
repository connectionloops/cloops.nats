using System.Collections.Concurrent;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using NATS.Client.Core;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

/// <summary>A consumer that pulls per free worker must run every message after its connection was cut.</summary>
public class ConsumerReconnectTests : ConsumerTestBase
{
    private const int Messages = 60;

    private readonly ConcurrentDictionary<int, int> runs = new();
    private int running;
    private int mostRunning;

    private static NatsDynamicConsumer WithHeartbeat(string subject)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { HeartbeatFor = "1m" };

    [JetStreamTheory]
    [InlineData(1, 1)]
    [InlineData(1, 3)]
    [InlineData(16, 1)]
    [InlineData(16, 3)]
    public async Task CutWhileIdle_EveryMessageRunsOnItsOnlyDelivery(int workers, int cuts)
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = new CloopsNatsClient(proxy.Url, "reconnect", creds: null);
        await client.ConnectAsync();
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1), maxDeliver: 1);
        StartWorkers(workers, client);
        await UntilAsync(async () => (await InfoAsync()).NumWaiting > 0);

        for (var i = 0; i < cuts; i++)
            await CutAsync(proxy, client);
        await PublishAsync(Messages);

        await UntilAsync(() => Task.FromResult(runs.Count == Messages));
        await UntilAsync(async () => (await InfoAsync()).NumAckPending == 0);
        Assert.All(runs.Values, count => Assert.Equal(1, count));
        Assert.InRange(mostRunning, 1, workers);
    }

    [JetStreamTheory]
    [InlineData(1)]
    [InlineData(16)]
    public async Task CutWhileBusy_EveryMessageRuns(int workers)
    {
        using var proxy = new TcpProxy(Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!);
        await using var client = new CloopsNatsClient(proxy.Url, "reconnect", creds: null);
        await client.ConnectAsync();
        // What was on the wire during the cut is lost and has to be delivered again.
        await CreateConsumerAsync(ackWait: TimeSpan.FromSeconds(2));
        await PublishAsync(Messages);
        StartWorkers(workers, client);

        await UntilAsync(() => Task.FromResult(runs.Count >= Messages / 4));
        await CutAsync(proxy, client);

        await UntilAsync(() => Task.FromResult(runs.Count == Messages));
        await UntilAsync(async () => (await InfoAsync()).NumAckPending == 0);
        Assert.InRange(mostRunning, 1, workers);
    }

    private void StartWorkers(int workers, CloopsNatsClient client)
        => StartWith("NATS_CONSUMER_MAX_DOP", workers.ToString(), () => Start(
            async (msg, _) =>
            {
                var now = Interlocked.Increment(ref running);
                lock (runs)
                    mostRunning = Math.Max(mostRunning, now);
                await Task.Delay(20);
                runs.AddOrUpdate(msg.Data!.Value, 1, (_, count) => count + 1);
                Interlocked.Decrement(ref running);
                return new NatsAck(true);
            },
            WithHeartbeat,
            client: client));

    private static async Task CutAsync(TcpProxy proxy, CloopsNatsClient client)
    {
        var lost = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncEventHandler<NatsEventArgs> onLost = (_, _) =>
        {
            lost.TrySetResult();
            return default;
        };
        client.Connection.ConnectionDisconnected += onLost;
        proxy.Cut();
        proxy.Restore();
        await lost.Task.WaitAsync(Timeout);
        client.Connection.ConnectionDisconnected -= onLost;
        await UntilAsync(() => Task.FromResult(client.Connection.ConnectionState == NatsConnectionState.Open));
        await Task.Delay(500);
    }
}
