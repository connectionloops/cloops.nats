using System.Buffers;
using System.Diagnostics;
using CLOOPS.NATS;
using cloops.nats.sdk.Tests.Consumer;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.Outages;

public class PublishRetryTests : IAsyncLifetime
{
    private const string Unavailable = """{"error":{"code":503,"err_code":10008,"description":"JetStream system temporarily unavailable"}}""";
    private const string StoreClosed = """{"error":{"code":503,"err_code":10077,"description":"store is closed"}}""";
    private const string InProcess = """{"error":{"code":409,"err_code":10158,"description":"duplicate message id is in process"}}""";
    private const string Duplicate = """{"stream":"S","seq":7,"duplicate":true}""";
    private const string? NoAnswer = null;

    private static readonly NatsJSPubOpts WithId = new() { MsgId = "id-1" };

    private readonly string stream = $"CLOOPS_IT_{Guid.NewGuid():N}";
    private readonly string subject = $"cloops-it.{Guid.NewGuid():N}";
    private CloopsNatsClient client = null!;

    private static string Url => Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable)!;

    private static CloopsNatsClient Connect(int retries, string? url = null, ILoggerFactory? logs = null) => new(url ?? Url, "publisher", creds: null, new CloopsNatsClientOptions
    {
        MaxRetryAttempts = retries,
        RequestTimeout = TimeSpan.FromSeconds(1),
        LoggerFactory = logs,
    });

    /// <summary>Waits until an attempt has failed, so that the pause before the next one has just begun.</summary>
    private static Task FailedOnceAsync(ConsumerTestBase.RecordingLogger logs)
        => UntilAsync(() => Task.FromResult(logs.Entries.Any(entry => entry.Message.StartsWith("JetStream publish on"))));

    public async Task InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(Url)) return;

        client = Connect(retries: 1);
        await client.JsContext.CreateStreamAsync(new StreamConfig(stream, [subject]));
    }

    public async Task DisposeAsync()
    {
        if (client is null) return;

        await client.JsContext.DeleteStreamAsync(stream);
        await client.DisposeAsync();
    }

    /// <summary>Every way existing applications get a context, none of them naming a new option.</summary>
    public static TheoryData<string> ConstructionPaths => ["three arguments", "null options", "options without retry settings", "container", "new context", "new context with options"];

    [JetStreamTheory]
    [MemberData(nameof(ConstructionPaths))]
    public async Task EveryExistingWayToBuildAClient_GetsOneRetry(string path)
    {
        await using var services = new ServiceCollection().AddSingleton<ICloopsNatsClient>(_ => new CloopsNatsClient(url: Url, name: "app", creds: null)).BuildServiceProvider();
        await using var app = path switch
        {
            "null options" => new CloopsNatsClient(Url, "app", null, null),
            "options without retry settings" => new CloopsNatsClient(Url, "app", null, new CloopsNatsClientOptions { RequestTimeout = TimeSpan.FromSeconds(15) }),
            "container" => services.GetRequiredService<ICloopsNatsClient>(),
            _ => new CloopsNatsClient(Url, "app", null),
        };
        var context = path switch
        {
            "new context" => app.CreateJetStreamContext(),
            "new context with options" => app.CreateJetStreamContext(new NatsJSOpts(app.Connection.Opts)),
            _ => app.JsContext,
        };
        await using var server = await FakeStream.StartAsync(client, Unavailable, Unavailable);

        var ack = await context.PublishAsync(server.Subject, "a", opts: WithId);

        Assert.Equal(2, server.Received.Count);
        Assert.Equal(10008, ack.Error!.ErrCode); // the last answer, as a single attempt returns it
    }

    [JetStreamTheory]
    [InlineData("id-1")]
    [InlineData(null)]
    public async Task NoResponders_IsRetried_WithOrWithoutAnId(string? id)
    {
        var name = $"{stream}_LATE";
        using var logs = new ConsumerTestBase.RecordingLogger();
        await using var publisher = Connect(1, logs: logs);
        var publishing = publisher.JsContext.PublishAsync($"{subject}.late", "a", opts: new() { MsgId = id, RetryWaitBetweenAttempts = TimeSpan.FromSeconds(4) }).AsTask();
        await FailedOnceAsync(logs);
        var late = await client.JsContext.CreateStreamAsync(new StreamConfig(name, [$"{subject}.late"]));
        try
        {
            (await publishing).EnsureSuccess();

            var stored = await late.GetAsync(new() { Seq = 1 });
            Assert.Equal(id is not null, stored.Message.Hdrs is not null); // no id is ever made up
        }
        finally
        {
            await client.JsContext.DeleteStreamAsync(name);
        }
    }

    [JetStreamFact]
    public async Task NoStream_FailsWithTheUsualException_AfterTwoAttempts()
    {
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => client.JsContext.PublishAsync("cloops-it.no.stream", "a").AsTask());

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.1, 1);
    }

    [JetStreamFact]
    public async Task LostConfirmation_WithAnId_IsRetried_AndStoredOnce()
    {
        using var proxy = new NatsProxy(Url);
        await using var publisher = Connect(1, proxy.Url);
        await publisher.ConnectAsync();
        proxy.DropReplies();

        var publishing = publisher.JsContext.PublishAsync(subject, "audit", opts: WithId).AsTask();
        await UntilAsync(async () => await CountAsync() == 1);
        proxy.Stop();
        proxy.Start();
        var ack = await publishing.WaitAsync(TimeSpan.FromSeconds(15));

        // The stream answered "duplicate"; it is the copy this call stored, so EnsureSuccess must not throw.
        ack.EnsureSuccess();
        Assert.Equal(1UL, ack.Seq);
        Assert.Equal(1, await CountAsync());

        // A duplicate on the first attempt is someone else's and is reported as before.
        Assert.True((await client.JsContext.PublishAsync(subject, "audit", opts: WithId)).Duplicate);
    }

    [JetStreamFact]
    public async Task NoAnswer_WithoutAnId_IsNotRetried()
    {
        await using var server = await FakeStream.StartAsync(client, NoAnswer);

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => client.JsContext.PublishAsync(server.Subject, "a").AsTask());

        Assert.Single(server.Received);
    }

    [JetStreamFact]
    public async Task NoAnswer_WithAnId_IsSentTwiceAtMost()
    {
        await using var server = await FakeStream.StartAsync(client, NoAnswer, NoAnswer, NoAnswer);

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => client.JsContext.PublishAsync(server.Subject, "a", headers: new() { ["Nats-Msg-Id"] = "mine" }).AsTask());

        Assert.Equal(["mine", "mine"], server.Received.Select(h => h["Nats-Msg-Id"].ToString()));
    }

    /// <summary>Services that copy the incoming headers would pass an id of ours on, and lose all but one of their messages.</summary>
    [JetStreamFact]
    public async Task CopiedHeaders_DoNotMakeDistinctMessagesDuplicates()
    {
        await client.JsContext.PublishAsync(subject, "order", headers: new() { ["x"] = "1" });
        var consumer = await client.JsContext.CreateOrderedConsumerAsync(stream);
        var incoming = await consumer.NextAsync<string>();

        for (var line = 1; line <= 3; line++)
            Assert.False((await client.JsContext.PublishAsync(subject, $"line {line}", headers: incoming!.Headers)).Duplicate);

        Assert.False(incoming!.Headers!.ContainsKey("Nats-Msg-Id"));
        Assert.Equal(4, await CountAsync());
    }

    [JetStreamFact]
    public async Task CallersHeadersAndOptions_AreNotChanged()
    {
        var headers = new NatsHeaders { ["x"] = "1" };
        await using var server = await FakeStream.StartAsync(client, Unavailable);

        await client.JsContext.PublishAsync(server.Subject, "a", opts: WithId, headers: headers);

        Assert.Equal(2, server.Received.Count);
        Assert.All(server.Received, h => Assert.Equal(("1", "id-1"), (h["x"].ToString(), h["Nats-Msg-Id"].ToString())));
        Assert.Equal(["x"], headers.Keys);
    }

    [JetStreamTheory]
    [InlineData("""{"error":{"code":400,"err_code":10060,"description":"expected stream does not match"}}""")]
    [InlineData("""{"error":{"code":503,"err_code":10077,"description":"maximum messages exceeded"}}""")]
    [InlineData("""{"error":{"code":503,"err_code":10023,"description":"insufficient resources"}}""")]
    [InlineData(InProcess)] // on a first attempt someone else is storing it
    public async Task Refusal_IsReturnedAtOnce(string answer)
    {
        await using var server = await FakeStream.StartAsync(client, answer);

        Assert.NotNull((await client.JsContext.PublishAsync(server.Subject, "a", opts: WithId)).Error);

        Assert.Single(server.Received);
    }

    [JetStreamTheory]
    [InlineData(Unavailable)]
    [InlineData(StoreClosed)]
    public async Task PassingServerError_WithoutAnId_IsReturnedAtOnce(string answer)
    {
        await using var server = await FakeStream.StartAsync(client, answer);

        Assert.NotNull((await client.JsContext.PublishAsync(server.Subject, "a")).Error);

        Assert.Single(server.Received);
    }

    [JetStreamTheory]
    [InlineData(NoAnswer, false)]
    [InlineData(StoreClosed, false)] // it may have been written before the store closed
    [InlineData(Unavailable, true)] // refused, so the copy is not ours
    public async Task DuplicateOnARetry_IsOurs_WhenTheFirstAttemptMayBeStored(string? first, bool reported)
    {
        await using var server = await FakeStream.StartAsync(client, first, Duplicate);

        Assert.Equal(reported, (await client.JsContext.PublishAsync(server.Subject, "a", opts: WithId)).Duplicate);
    }

    [JetStreamTheory]
    [InlineData(InProcess)]
    [InlineData("""{"stream":"S","seq":0,"duplicate":true}""")] // clusters before 2.11
    public async Task InProcess_AfterNoAnswer_IsNeitherRefusalNorSuccess(string inProcess)
    {
        await using var ending = await FakeStream.StartAsync(client, NoAnswer, inProcess);
        await using var recovering = await FakeStream.StartAsync(client, NoAnswer, inProcess, Duplicate);
        await using var patient = Connect(retries: 2);

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => client.JsContext.PublishAsync(ending.Subject, "a", opts: WithId).AsTask());
        Assert.Equal((7UL, false), (await patient.JsContext.PublishAsync(recovering.Subject, "a", opts: WithId)) is var ack ? (ack.Seq, ack.Duplicate) : default);
    }

    [JetStreamTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Disconnected_WaitsForTheConnection_LongerThanTheRequestTimeout(bool withId)
    {
        using var proxy = new NatsProxy(Url);
        await using var publisher = Connect(1, proxy.Url);
        await publisher.ConnectAsync();
        proxy.Stop();
        await UntilAsync(() => Task.FromResult(publisher.Connection.ConnectionState != NatsConnectionState.Open));

        var publishing = publisher.JsContext.PublishAsync(subject, "a", opts: withId ? WithId : null).AsTask();
        await Task.Delay(4000);
        Assert.False(publishing.IsCompleted);
        proxy.Start();

        (await publishing.WaitAsync(TimeSpan.FromSeconds(15))).EnsureSuccess();
        Assert.Equal(1, await CountAsync());
    }

    /// <summary>A single attempt fails after RequestTimeout, so its retry must not wait for the connection any longer.</summary>
    [JetStreamTheory]
    [InlineData(NoAnswer)]
    [InlineData(StoreClosed)] // what a server that shuts down answers
    public async Task DisconnectedAfterAnUnknownOutcome_FailsWithinOneMoreTimeout(string? first)
    {
        using var proxy = new NatsProxy(Url);
        using var logs = new ConsumerTestBase.RecordingLogger();
        await using var publisher = Connect(1, proxy.Url, logs);
        await using var server = await FakeStream.StartAsync(client, first);
        await publisher.ConnectAsync();
        var stopwatch = Stopwatch.StartNew();

        var publishing = publisher.JsContext.PublishAsync(server.Subject, "a", opts: WithId with { RetryWaitBetweenAttempts = TimeSpan.FromSeconds(4) }).AsTask();
        await FailedOnceAsync(logs);
        proxy.Stop();

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => publishing.WaitAsync(TimeSpan.FromSeconds(15)));
        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 2, 8); // two timeouts of a second and a pause of up to four
        Assert.Single(server.Received);
    }

    /// <summary>The server only knows <c>Nats-Msg-Id</c>, and stores a second copy with any other spelling.</summary>
    [JetStreamFact]
    public async Task IdHeaderInAnotherCase_IsNoId()
    {
        await using var server = await FakeStream.StartAsync(client, NoAnswer);

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => client.JsContext.PublishAsync(server.Subject, "a", headers: new() { ["nats-msg-id"] = "x" }).AsTask());

        Assert.Single(server.Received);
    }

    [JetStreamTheory]
    [InlineData(false, false)] // while waiting for the answer
    [InlineData(true, false)]
    [InlineData(true, true)] // while waiting for the answer to the retry
    public async Task CancelledByTheCaller_ThrowsAsASingleAttemptDoes(bool withId, bool duringRetry)
    {
        await using var server = await FakeStream.StartAsync(client, duringRetry ? StoreClosed : NoAnswer, NoAnswer);
        using var caller = new CancellationTokenSource();

        var publishing = client.JsContext.PublishAsync(server.Subject, "a", opts: withId ? WithId : null, cancellationToken: caller.Token).AsTask();
        await UntilAsync(() => Task.FromResult(server.Received.Count == (duringRetry ? 2 : 1)));
        await caller.CancelAsync();

        Assert.Equal(caller.Token, (await Assert.ThrowsAsync<TaskCanceledException>(() => publishing)).CancellationToken);
    }

    /// <summary>Writing such a payload returns its memory to the pool, so a second attempt could send anything.</summary>
    [JetStreamTheory]
    [InlineData(0, false, false)] // NATS.Net's own RetryAttempts
    [InlineData(0, true, false)]
    [InlineData(3, false, false)]
    [InlineData(3, true, false)]
    [InlineData(3, false, true)]
    public async Task PooledPayload_IsSentOnce(int retries, bool tryPublish, bool answered)
    {
        await using var publisher = Connect(retries);
        await using var server = await FakeStream.StartAsync(client, Unavailable);
        var target = answered ? server.Subject : $"cloops-nobody.{Guid.NewGuid():N}";
        var payload = new PooledPayload();
        var opts = WithId with { RetryAttempts = 3 };

        if (tryPublish)
            Assert.False((await publisher.JsContext.TryPublishAsync<IMemoryOwner<byte>>(target, payload, NatsRawSerializer<IMemoryOwner<byte>>.Default, opts)).Success);
        else if (answered)
            Assert.Equal(10008, (await publisher.JsContext.PublishAsync<IMemoryOwner<byte>>(target, payload, NatsRawSerializer<IMemoryOwner<byte>>.Default, opts)).Error?.ErrCode);
        else
            await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => publisher.JsContext.PublishAsync<IMemoryOwner<byte>>(target, payload, NatsRawSerializer<IMemoryOwner<byte>>.Default, opts).AsTask());

        Assert.Equal(1, payload.Returned);
    }

    private sealed class PooledPayload : IMemoryOwner<byte>
    {
        public int Returned { get; private set; }

        public Memory<byte> Memory { get; } = new byte[4];

        public void Dispose() => Returned++;
    }

    [JetStreamFact]
    public async Task NothingIsSentAgain_AfterTheRetryWindow()
    {
        using var proxy = new NatsProxy(Url);
        await using var publisher = Connect(1, proxy.Url);
        await using var server = await FakeStream.StartAsync(client, NoAnswer);
        await publisher.ConnectAsync();
        var context = new RetryingJetStreamContext(publisher.Connection, new NatsJSOpts(publisher.Connection.Opts), 1000, window: TimeSpan.FromSeconds(3));

        // The retry finds no connection, and would otherwise be sent whenever it comes back.
        var publishing = ((INatsJSContext)context).PublishAsync(server.Subject, "a", opts: WithId).AsTask();
        await UntilAsync(() => Task.FromResult(server.Received.Count == 1));
        proxy.Stop();

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => publishing.WaitAsync(TimeSpan.FromSeconds(6)));
        proxy.Start();
        await publisher.PingAsync();
        await Task.Delay(300);
        Assert.Single(server.Received);
    }

    [JetStreamFact]
    public async Task ManyAttempts_EndWithTheRetryWindow()
    {
        var context = new RetryingJetStreamContext(client.Connection, new NatsJSOpts(client.Connection.Opts), int.MaxValue, window: TimeSpan.FromSeconds(2));
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => ((INatsJSContext)context).PublishAsync("cloops-it.no.stream", "a").AsTask());

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0.5, 2.5);
    }

    [JetStreamFact]
    public async Task Cancelled_StopsAtOnce()
    {
        using var caller = new CancellationTokenSource(300);
        var stopwatch = Stopwatch.StartNew();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.JsContext.PublishAsync("cloops-it.no.stream", "a", opts: new() { RetryWaitBetweenAttempts = TimeSpan.FromSeconds(10) }, cancellationToken: caller.Token).AsTask());

        Assert.InRange(stopwatch.Elapsed.TotalSeconds, 0, 2);
    }

    [JetStreamFact]
    public async Task ZeroAttempts_TurnsItOff()
    {
        await using var single = Connect(retries: 0);
        await using var server = await FakeStream.StartAsync(client, Unavailable);

        Assert.NotNull((await single.JsContext.PublishAsync(server.Subject, "a", opts: WithId)).Error);

        Assert.Single(server.Received);
    }

    [Fact]
    public void NegativeAttempts_AreRejected()
        => Assert.Throws<ArgumentOutOfRangeException>(() => new CloopsNatsClient("nats://127.0.0.1:1", "x", null, new CloopsNatsClientOptions { MaxRetryAttempts = -1 }));

    [JetStreamFact]
    public async Task OtherWaysToPublish_AreNotRetried()
    {
        await using var trying = await FakeStream.StartAsync(client, Unavailable);
        await using var concurrent = await FakeStream.StartAsync(client, Unavailable);
        await using var core = await FakeStream.StartAsync(client, NoAnswer);

        Assert.NotNull((await client.JsContext.TryPublishAsync(trying.Subject, "a", opts: WithId)).Value.Error);
        await using (var pending = await client.JsContext.PublishConcurrentAsync(concurrent.Subject, "a", opts: WithId))
            Assert.NotNull((await pending.GetResponseAsync()).Error);
        await Assert.ThrowsAsync<NatsNoReplyException>(() => client.RequestAsync<string, string>(core.Subject, "a").AsTask());
        await Assert.ThrowsAsync<NatsNoRespondersException>(() => client.RequestAsync<string, string>("cloops-it.nobody", "a").AsTask());

        Assert.Equal([1, 1, 1], new[] { trying, concurrent, core }.Select(server => server.Received.Count));
    }

    [JetStreamFact]
    public async Task ContextWorksWithCodeThatNeedsTheConcreteType()
    {
        // This factory of NATS.Net casts the context to NatsJSContext.
        var kv = new NATS.Client.KeyValueStore.NatsKVContextFactory().CreateContext(client.JsContext);
        var store = await kv.CreateStoreAsync(stream);
        try
        {
            var revision = await store.CreateAsync("k", "1");
            await store.UpdateAsync("k", "2", revision);
            await Assert.ThrowsAsync<NATS.Client.KeyValueStore.NatsKVWrongLastRevisionException>(() => store.UpdateAsync("k", "3", revision).AsTask());
            Assert.Equal("2", (await store.GetEntryAsync<string>("k")).Value);
        }
        finally
        {
            await kv.DeleteStoreAsync(stream);
        }
    }

    [JetStreamFact]
    public async Task ExpectedSequence_IsStillSent()
    {
        await client.JsContext.PublishAsync(subject, "a");

        Assert.Equal(10071, (await client.JsContext.PublishAsync(subject, "b", opts: new() { ExpectedLastSequence = 9 })).Error!.ErrCode);
        Assert.Equal(10060, (await client.JsContext.PublishAsync(subject, "b", opts: new() { ExpectedStream = "OTHER" })).Error!.ErrCode);
    }

    /// <summary>The retrying context writes the headers for these itself, so a new one in NATS.Net must be added there.</summary>
    [Fact]
    public void EveryPublishOptionOfNatsNet_IsHandled()
        => Assert.Equal(
            ["ExpectedLastMsgId", "ExpectedLastSequence", "ExpectedLastSubjectSequence", "ExpectedLastSubjectSequenceSubject", "ExpectedStream", "MsgId", "RetryAttempts", "RetryWaitBetweenAttempts"],
            typeof(NatsJSPubOpts).GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly).Select(p => p.Name).Order());

    /// <summary>One short retry does not cover the lame duck window; enough attempts do.</summary>
    /// <summary>
    /// A server that stops JetStream first refuses publishes while the clients are connected, which one retry does not
    /// cover. A server that disconnects them first makes a publish wait for the reconnect. Neither loses a confirmed one.
    /// </summary>
    [OwnServerTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LameDuckAndRestart_NeedMoreThanTheDefault_WhenJetStreamStopsFirst(bool stopsJetStreamFirst)
    {
        await using var server = new NatsContainer(stopsJetStreamFirst);
        await server.StartAsync();
        await using var standard = new CloopsNatsClient(server.Url, "standard", creds: null);
        await using var patient = Connect(retries: 50, server.Url);
        await patient.JsContext.CreateStreamAsync(new StreamConfig("S", ["s"]));
        using var stop = new CancellationTokenSource();
        var published = new int[4];
        var publishing = Enumerable.Range(0, published.Length).Select(async worker =>
        {
            while (!stop.IsCancellationRequested)
            {
                (await patient.JsContext.PublishAsync("s", "x", opts: new() { MsgId = $"{worker}-{published[worker]}" })).EnsureSuccess();
                Interlocked.Increment(ref published[worker]);
                await Task.Delay(20);
            }
        }).ToArray();
        await standard.ConnectAsync();
        await AllPublishAsync();

        await server.EnterLameDuckModeAsync();
        var others = 0;
        var waiting = Task.CompletedTask;
        if (stopsJetStreamFirst)
        {
            await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => standard.JsContext.PublishAsync("s", "lost").AsTask());
            await server.WaitForExitAsync();
        }
        else
        {
            (await standard.JsContext.PublishAsync("s", "still served")).EnsureSuccess();
            await server.WaitForExitAsync();
            await UntilAsync(() => Task.FromResult(standard.Connection.ConnectionState != NatsConnectionState.Open));
            waiting = PublishAsync();
            Assert.NotSame(waiting, await Task.WhenAny(waiting, Task.Delay(1000)));
            others = 2;
        }

        await server.StartAsync();
        await waiting.WaitAsync(TimeSpan.FromSeconds(60));
        await AllPublishAsync();
        await stop.CancelAsync();
        await Task.WhenAll(publishing).WaitAsync(TimeSpan.FromSeconds(60));

        Assert.Equal(published.Sum() + others, (await patient.JsContext.GetStreamAsync("S")).Info.State.Messages);

        async Task PublishAsync() => (await standard.JsContext.PublishAsync("s", "waits")).EnsureSuccess();

        // Every worker gets five more confirmations.
        async Task AllPublishAsync()
        {
            var before = published.ToArray();
            await UntilAsync(() => Task.FromResult(Task.WhenAny(publishing).IsCompleted || before.Index().All(worker => Volatile.Read(ref published[worker.Index]) >= worker.Item + 5)), seconds: 60);
            Assert.DoesNotContain(publishing, worker => worker.IsFaulted);
        }
    }

    [OwnServerFact]
    public async Task ReplicatedStream_SlowFollowersAndLeaderChange_StoreOnce()
    {
        await using var cluster = new NatsCluster();
        await cluster.StartAsync();
        await using var admin = new CloopsNatsClient(cluster.Url(1), "admin", null);
        var replicated = await cluster.CreateStreamAsync(admin, "S", "s");
        var leader = int.Parse(replicated.Info.Cluster!.Leader![1..]);
        await using var publisher = Connect(1, cluster.Url(leader));
        await using var patient = Connect(20, cluster.Url(leader));
        await publisher.JsContext.PublishAsync("s", "warm");
        await patient.ConnectAsync();

        // Without a quorum the leader takes the message and cannot confirm. It then answers the retry with "in process".
        cluster.PauseFollowers(leader);
        var recovering = patient.JsContext.PublishAsync("s", "x", opts: new() { MsgId = "recovering" }).AsTask();
        await Assert.ThrowsAsync<NatsJSPublishNoResponseException>(() => publisher.JsContext.PublishAsync("s", "x", opts: new() { MsgId = "ending" }).AsTask());
        cluster.Resume();
        (await recovering.WaitAsync(TimeSpan.FromSeconds(60))).EnsureSuccess();

        // Leader changes while publishing.
        for (var i = 0; i < 60; i++)
        {
            if (i % 20 == 10)
                await admin.Connection.RequestAsync<byte[], byte[]>("$JS.API.STREAM.LEADER.STEPDOWN.S", null);
            (await patient.JsContext.PublishAsync("s", "x", opts: new() { MsgId = $"n-{i}" }).AsTask().WaitAsync(TimeSpan.FromSeconds(60))).EnsureSuccess();
        }

        await UntilAsync(async () => (await admin.JsContext.GetStreamAsync("S")).Info.State.Messages == 63); // warm, two during the pause, 60
    }

    private async Task<long> CountAsync() => (long)(await client.JsContext.GetStreamAsync(stream)).Info.State.Messages;

    private static async Task UntilAsync(Func<Task<bool>> condition, int seconds = 10)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(seconds);
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(20);
        }
    }

    /// <summary>Answers publishes on a subject of its own: first with the given answers (null: none), then with a confirmation.</summary>
    private sealed class FakeStream : IAsyncDisposable
    {
        private readonly CancellationTokenSource stop = new();
        private Task running = Task.CompletedTask;

        public string Subject { get; } = $"cloops-fake.{Guid.NewGuid():N}";

        public List<NatsHeaders> Received { get; } = [];

        public static async Task<FakeStream> StartAsync(CloopsNatsClient client, params string?[] answers)
        {
            var fake = new FakeStream();
            var subscription = await client.Connection.SubscribeCoreAsync<byte[]>(fake.Subject);
            await client.PingAsync();
            fake.running = fake.AnswerAsync(subscription, answers);
            return fake;
        }

        public async ValueTask DisposeAsync()
        {
            await stop.CancelAsync();
            await running;
        }

        private async Task AnswerAsync(INatsSub<byte[]> subscription, string?[] answers)
        {
            await using var _ = subscription;
            try
            {
                await foreach (var msg in subscription.Msgs.ReadAllAsync(stop.Token))
                {
                    var answer = Received.Count < answers.Length ? answers[Received.Count] : """{"stream":"S","seq":1}""";
                    Received.Add(msg.Headers ?? []);
                    if (answer is not null)
                        await msg.ReplyAsync(System.Text.Encoding.UTF8.GetBytes(answer), serializer: NatsRawSerializer<byte[]>.Default);
                }
            }
            catch (OperationCanceledException)
            {
                // Disposed.
            }
        }
    }
}
