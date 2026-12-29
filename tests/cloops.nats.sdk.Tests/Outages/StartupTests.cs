using System.Diagnostics;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.Outages;

public class StartupTests : ConsumerTestBase
{
    private static string Url => Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!;

    private CloopsNatsClient Connect(string url, TimeSpan startupRetry, bool? ignoreAuthErrorAbort = null) => new(url, "startup", creds: null, new CloopsNatsClientOptions
    {
        StartupRetry = startupRetry,
        IgnoreAuthErrorAbort = ignoreAuthErrorAbort,
        LoggerFactory = Logs,
        Configure = opts => opts with { ReconnectWaitMin = TimeSpan.FromMilliseconds(50), ReconnectWaitMax = TimeSpan.FromMilliseconds(200) },
    });

    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StartedDuringAnOutage_ConsumesOnceTheServerIsBack(bool durable)
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await using var client = Connect(proxy.Url, Timeout);
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Assert.False(client.GetReadiness().IsReady);

        Start(
            (_, _) =>
            {
                handled.TrySetResult();
                return Task.FromResult(new NatsAck(true));
            },
            durable ? Durable : Core,
            client: client);
        await Task.Delay(1000);
        Assert.False(Running.IsCompleted);
        Assert.False(client.GetReadiness().IsReady);

        proxy.Start();
        await UntilAsync(() => Task.FromResult(client.GetReadiness().IsReady));
        await client.PingAsync();
        await PublishAsync();
        await handled.Task.WaitAsync(Timeout);

        await StopAsync();
        Assert.False(client.GetReadiness().IsReady);
    }

    [JetStreamFact]
    public async Task ConsumerStart_IsRetried_WhileJetStreamDoesNotAnswer()
    {
        using var proxy = new NatsProxy(Url);
        await using var client = Connect(proxy.Url, TimeSpan.FromSeconds(30));
        await client.ConnectAsync();
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        proxy.DropReplies();

        Start((_, _) => Task.FromResult(new NatsAck(true)), client: client);
        await UntilAsync(() => Task.FromResult(Logs.Entries.Any(e => e.Message.StartsWith($"Consumer id {ConsumerId} is not available yet"))));
        Assert.Equal([ConsumerId], client.GetReadiness().ConsumersNotRunning);
        proxy.Stop();
        proxy.Start();

        await UntilAsync(() => Task.FromResult(client.GetReadiness().IsReady));
        await StopAsync();
    }

    [JetStreamFact]
    public async Task NoServer_ThrowsAfterTheLimit_WhatItWouldHaveThrownAtOnce()
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await using var client = Connect(proxy.Url, TimeSpan.FromSeconds(1));

        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<NatsException>(() => client.ConnectAsync().AsTask());

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.9, 3);
        Assert.Single(Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith("The connection to NATS is not available yet"));
    }

    /// <summary>Clients as existing applications build them, without any new option.</summary>
    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ByDefault_StartsOnceTheServerIsUp(bool connectFirst)
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await PublishAsync();
        await using var client = new CloopsNatsClient(url: proxy.Url, name: "app", creds: null);
        var handled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var connecting = connectFirst ? client.ConnectAsync().AsTask() : Task.CompletedTask;
        _ = Task.Run(async () =>
        {
            await Task.Delay(1500);
            proxy.Start();
        });

        await connecting;
        Start(
            (_, _) =>
            {
                handled.TrySetResult();
                return Task.FromResult(new NatsAck(true));
            },
            client: client);

        await handled.Task.WaitAsync(Timeout);
        if (!connectFirst)
        {
            // The client has no logger here, so the application's is used.
            Assert.Single(Logs.Entries, e => e.Level == LogLevel.Warning && e.Message.StartsWith($"Consumer id {ConsumerId} is not available yet"));
            Assert.Single(Logs.Entries, e => e.Level == LogLevel.Information && e.Message.StartsWith($"Consumer id {ConsumerId} is available after"));
        }

        await StopAsync();
    }

    [Fact]
    public void ByDefault_TheLimitIsTwoMinutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(2), CloopsNatsClientOptions.Default.StartupRetry);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CloopsNatsClient("nats://127.0.0.1:1", "x", null, new CloopsNatsClientOptions { StartupRetry = TimeSpan.FromSeconds(-5) }));
    }

    [OwnServerFact]
    public async Task ByDefault_LockBucket_IsAwaited_AndAMissingOneFailsAtOnce()
    {
        await using var server = new NatsContainer();
        await server.StartAsync();
        await using var admin = new CloopsNatsClient(server.Url, "admin", null);
        await admin.ConnectAsync();
        var stopwatch = Stopwatch.StartNew();
        await Assert.ThrowsAsync<NatsJSApiException>(() => admin.SetupKVStoresAsync());
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 3);
        await admin.KvContext.CreateStoreAsync("locks");

        server.Stop();
        await using var client = new CloopsNatsClient(server.Url, "app", null);
        var opening = client.SetupKVStoresAsync();
        await Task.Delay(1000);
        Assert.False(opening.IsCompleted);
        await server.StartAsync();
        await opening.WaitAsync(Timeout);

        await using var held = await client.AcquireDistributedLockAsync("k");
        Assert.NotNull(held);
    }

    [JetStreamFact]
    public async Task DisposingTheClient_EndsTheWait()
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        var client = new CloopsNatsClient(proxy.Url, "app", null);
        var connecting = client.ConnectAsync().AsTask();
        await Task.Delay(1500);
        var stopwatch = Stopwatch.StartNew();

        await client.DisposeAsync();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => connecting.WaitAsync(Timeout));
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 1);
    }

    [Fact]
    public void TlsTimeout_IsTransient_OtherTlsFailuresAreNot()
    {
        static bool IsTransient(string message)
            => TransientNatsErrors.IsTransient(new NatsException("can not start to connect nats server: x", new NatsException(message)), NatsOpts.Default);

        Assert.True(IsTransient("TLS authentication timed out"));
        Assert.False(IsTransient("TLS authentication failed"));
    }

    /// <summary>A source may wait for something else than NATS, for as long as its own limit allows.</summary>
    [JetStreamFact]
    public async Task SlowDynamicConsumerSource_IsNotEndedByTheLimit_AndLeavesTheConsumersTheirTime()
    {
        await using var client = Connect(Url, TimeSpan.FromSeconds(1));
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        var source = new Source(async ct =>
        {
            await Task.Delay(2000, ct);
            return [Durable(Subject)];
        });

        Start((_, _) => Task.FromResult(new NatsAck(true)), _ => Core($"cloops-it.{Guid.NewGuid():N}"), services => services.AddSingleton<INatsDynamicConsumerSource>(source), client);
        await UntilAsync(() => Task.FromResult(Running.IsCompleted || client.GetReadiness().IsReady));

        await StopAsync();
        Assert.Equal(1, source.Calls);
    }

    [JetStreamFact]
    public async Task SlowDynamicConsumerSource_ThatFails_ReportsItsOwnError()
    {
        await using var client = Connect(Url, TimeSpan.FromSeconds(1));
        var source = new Source(async ct =>
        {
            await Task.Delay(1500, ct);
            throw new TaskCanceledException("the source's own HTTP timeout");
        });
        await using var services = new ServiceCollection().AddSingleton<INatsDynamicConsumerSource>(source).BuildServiceProvider();

        var error = await Assert.ThrowsAsync<TaskCanceledException>(() => client.MapConsumers(services, default, ["__no_assembly_matches_this__"]).WaitAsync(Timeout));

        Assert.Equal("the source's own HTTP timeout", error.Message);
    }

    private sealed class Source(Func<CancellationToken, Task<IReadOnlyCollection<NatsDynamicConsumer>>> get) : INatsDynamicConsumerSource
    {
        public int Calls { get; private set; }

        public ValueTask<IReadOnlyCollection<NatsDynamicConsumer>> GetConsumersAsync(CancellationToken ct = default)
        {
            Calls++;
            return new(get(ct));
        }
    }

    [JetStreamFact]
    public async Task RetryOnInitialConnect_StillWaitsWithoutALimit()
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await using var client = new CloopsNatsClient(proxy.Url, "app", null, new CloopsNatsClientOptions
        {
            StartupRetry = TimeSpan.FromMilliseconds(300),
            Configure = opts => opts with { RetryOnInitialConnect = true, ReconnectWaitMin = TimeSpan.FromMilliseconds(50), ReconnectWaitMax = TimeSpan.FromMilliseconds(200) },
        });

        var connecting = client.ConnectAsync().AsTask();
        await Task.Delay(1500);
        Assert.False(connecting.IsCompleted);
        proxy.Start();

        await connecting.WaitAsync(Timeout);
        await client.PingAsync();
    }

    [JetStreamFact]
    public async Task NoServer_WithZero_ThrowsAtOnce()
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await using var client = Connect(proxy.Url, startupRetry: TimeSpan.Zero);

        await Assert.ThrowsAsync<NatsException>(() => client.ConnectAsync().AsTask());
    }

    [JetStreamFact]
    public async Task Waiting_CanBeCancelled()
    {
        using var proxy = new NatsProxy(Url);
        proxy.Stop();
        await using var client = Connect(proxy.Url, System.Threading.Timeout.InfiniteTimeSpan);
        using var caller = new CancellationTokenSource(500);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ConnectAsync(caller.Token).AsTask().WaitAsync(Timeout));
    }

    [JetStreamFact]
    public async Task InvalidConsumer_FailsAtOnce_EvenNextToAHealthyOne()
    {
        await CreateConsumerAsync(ackWait: TimeSpan.FromMinutes(1));
        await using var services = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(Logs)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .AddSingleton(new TestHandler((_, _) => Task.FromResult(new NatsAck(true))))
            .BuildServiceProvider();
        var invalid = new NatsDynamicConsumer("cloops-it.other", typeof(TestHandler), TestHandler.Method, "other") { RetryBackoff = "soon" };

        await Assert.ThrowsAsync<InvalidOperationException>(() => Client
            .MapConsumers(services, default, ["__no_assembly_matches_this__"], true, [Durable(Subject), invalid]).WaitAsync(Timeout));

        Assert.False(Client.GetReadiness().ConsumersRunning);
        Assert.DoesNotContain(Logs.Entries, e => e.Message.StartsWith("Subscribed to"));
    }

    [JetStreamFact]
    public async Task NoConsumers_IsReadyOnceMapped()
    {
        await using var services = new ServiceCollection().BuildServiceProvider();
        Assert.False(Client.GetReadiness().IsReady);

        await Client.MapConsumers(services, default, ["__no_assembly_matches_this__"]);

        Assert.True(Client.GetReadiness().IsReady);
    }

    [OwnServerFact]
    public async Task RejectedCredentials_AtStartup_FailAtOnce_OrAreRetriedWithTheOption()
    {
        await using var server = new NatsContainer();
        server.RequirePassword("new");
        await server.StartAsync(WithPassword(server, "new"));
        await using var strict = Connect(WithPassword(server, "old"), Timeout);
        await using var patient = Connect(WithPassword(server, "old"), Timeout, ignoreAuthErrorAbort: true);

        var stopwatch = Stopwatch.StartNew();
        var error = await Assert.ThrowsAsync<NatsException>(() => strict.ConnectAsync().AsTask());
        Assert.True(Assert.IsType<NatsServerException>(error.InnerException).IsAuthError);
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 3);

        var connecting = patient.ConnectAsync().AsTask();
        await Task.Delay(1500);
        Assert.False(connecting.IsCompleted);
        server.Stop();
        server.RequirePassword("old");
        await server.StartAsync(WithPassword(server, "old"));
        await connecting.WaitAsync(Timeout);
    }

    [OwnServerFact]
    public async Task RejectedCredentials_WhileRunning_EndTheClient_UnlessIgnored()
    {
        await using var server = new NatsContainer();
        server.RequirePassword("right");
        var url = WithPassword(server, "right");
        await server.StartAsync(url);
        await using var before = Connect(url, startupRetry: TimeSpan.Zero);
        await using var recovering = Connect(url, startupRetry: TimeSpan.Zero, ignoreAuthErrorAbort: true);
        await before.ConnectAsync();
        await recovering.ConnectAsync();

        server.Stop();
        server.RequirePassword("wrong");
        await server.StartAsync(WithPassword(server, "wrong"));
        await UntilAsync(() => Task.FromResult(before.Connection.ConnectionState == NatsConnectionState.Failed));
        await Task.Delay(1000); // several rejections for the other client
        server.Stop();
        server.RequirePassword("right");
        await server.StartAsync(url);

        await recovering.PingAsync().AsTask().WaitAsync(Timeout);
        Assert.Equal(NatsConnectionState.Open, recovering.Connection.ConnectionState);
        Assert.Equal(NatsConnectionState.Failed, before.Connection.ConnectionState);
        Assert.False(before.GetReadiness().IsReady);
    }

    [OwnServerTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Consumers_SurviveLameDuckAndRestart(bool perWorker)
    {
        await using var server = new NatsContainer();
        await server.StartAsync();
        await using var client = Connect(server.Url, startupRetry: TimeSpan.Zero);
        await client.JsContext.CreateStreamAsync(new StreamConfig("S", [Subject]));
        await client.JsContext.CreateOrUpdateConsumerAsync("S", new ConsumerConfig(ConsumerId) { AckWait = TimeSpan.FromSeconds(5), AckPolicy = ConsumerConfigAckPolicy.Explicit });
        var handled = new System.Collections.Concurrent.ConcurrentDictionary<int, int>();
        Start(
            (msg, _) =>
            {
                handled.AddOrUpdate(msg.Data!.Value, 1, (_, n) => n + 1);
                return Task.FromResult(new NatsAck(true));
            },
            subject => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId) { HeartbeatFor = perWorker ? "1m" : "" },
            client: client);
        await UntilAsync(() => Task.FromResult(client.GetReadiness().IsReady));
        await client.JsContext.PublishAsync(Subject, new Payload(1));
        await UntilAsync(() => Task.FromResult(handled.ContainsKey(1)));

        await server.EnterLameDuckModeAsync();
        await server.WaitForExitAsync();
        Assert.False(client.GetReadiness().IsReady);
        await server.StartAsync();
        await client.JsContext.PublishAsync(Subject, new Payload(2));

        // Consumers that read ahead notice a lost pull request only after two missed heartbeats, 30 seconds.
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(45);
        while (!handled.ContainsKey(2))
        {
            Assert.True(DateTime.UtcNow < deadline, "Not consumed after the restart.");
            await Task.Delay(100);
        }

        Assert.True(client.GetReadiness().IsReady);
        await StopAsync();
    }

    private static string WithPassword(NatsContainer server, string password) => $"nats://app:{password}@127.0.0.1:{server.Port}";
}
