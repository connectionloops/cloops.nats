using System.Collections.Concurrent;
using CLOOPS.NATS;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;
using Xunit;

namespace cloops.nats.sdk.Tests.Consumer;

/// <summary>Runs SDK consumers against the real server named by <c>NATS_TEST_URL</c>.</summary>
public abstract class ConsumerTestBase : IAsyncLifetime
{
    protected const string ConsumerId = "it-consumer";
    protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// Consumers read process-wide environment variables when they are created, and test classes run in parallel:
    /// without this, a consumer could start with a value that another test has set for its own.
    /// </summary>
    internal static readonly object EnvironmentLock = new();

    private readonly CancellationTokenSource stop = new();
    private ServiceProvider? services;

    protected string Stream { get; } = $"CLOOPS_IT_{Guid.NewGuid():N}";

    protected string Subject { get; } = $"cloops-it.{Guid.NewGuid():N}";

    protected CloopsNatsClient Client { get; private set; } = null!;

    protected RecordingLogger Logs { get; } = new();

    /// <summary>The <c>MapConsumers</c> call; completes when shutdown has drained.</summary>
    protected Task Running { get; private set; } = Task.CompletedTask;

    public virtual async Task InitializeAsync()
    {
        if (Environment.GetEnvironmentVariable(JetStreamFactAttribute.UrlVariable) is not { Length: > 0 } url)
            return;

        Client = new CloopsNatsClient(url, "cloops.nats.sdk.Tests.Consumer", creds: null);
        await Client.ConnectAsync();
    }

    public virtual async Task DisposeAsync()
    {
        if (Client is null)
            return;

        await StopAsync();
        try
        {
            await Client.JsContext.DeleteStreamAsync(Stream);
        }
        catch (NatsJSApiException)
        {
            // Core tests create no stream.
        }

        await Client.DisposeAsync();
        services?.Dispose();
        stop.Dispose();
    }

    protected async Task CreateConsumerAsync(TimeSpan ackWait, int maxDeliver = -1)
    {
        await Client.JsContext.CreateStreamAsync(new StreamConfig(Stream, [Subject]));
        await Client.JsContext.CreateOrUpdateConsumerAsync(
            Stream,
            new ConsumerConfig(ConsumerId) { AckWait = ackWait, MaxDeliver = maxDeliver, AckPolicy = ConsumerConfigAckPolicy.Explicit });
    }

    protected async Task PublishAsync(int count = 1)
    {
        for (var i = 1; i <= count; i++)
            (await Client.JsContext.PublishAsync(Subject, new Payload(i))).EnsureSuccess();
    }

    protected void Start(
        Func<NatsMsg<Payload>, CancellationToken, Task<NatsAck>> handle,
        Func<string, NatsDynamicConsumer>? consumer = null,
        Action<IServiceCollection>? configure = null,
        CloopsNatsClient? client = null)
    {
        var collection = new ServiceCollection()
            .AddSingleton<ILoggerFactory>(Logs)
            .AddSingleton(typeof(ILogger<>), typeof(Logger<>))
            .AddSingleton(new TestHandler(handle));
        configure?.Invoke(collection);
        services = collection.BuildServiceProvider();
        lock (EnvironmentLock)
            Running = (client ?? Client).MapConsumers(services, stop.Token, ["__no_assembly_matches_this__"], true, [(consumer ?? (s => Durable(s)))(Subject)]);
    }

    /// <summary>Starts a consumer that reads <paramref name="variable"/> as <paramref name="value"/>.</summary>
    protected static void StartWith(string variable, string value, Action start)
    {
        lock (EnvironmentLock)
        {
            var previous = Environment.GetEnvironmentVariable(variable);
            Environment.SetEnvironmentVariable(variable, value);
            start();
            Environment.SetEnvironmentVariable(variable, previous);
        }
    }

    protected Task StopAsync()
    {
        stop.Cancel();
        return Running.WaitAsync(Timeout);
    }

    protected void SignalStop() => stop.Cancel();

    protected async Task<ConsumerInfo> InfoAsync()
        => (await Client.JsContext.GetConsumerAsync(Stream, ConsumerId)).Info;

    protected static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var deadline = DateTime.UtcNow + Timeout;
        while (!await condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Condition not met in time.");
            await Task.Delay(50);
        }
    }

    protected static NatsDynamicConsumer Durable(string subject)
        => new(subject, typeof(TestHandler), TestHandler.Method, ConsumerId);

    protected static NatsDynamicConsumer Core(string subject)
        => new(subject, typeof(TestHandler), TestHandler.Method);

    public record Payload(int Value);

    public sealed class TestHandler(Func<NatsMsg<Payload>, CancellationToken, Task<NatsAck>> handle)
    {
        internal static readonly System.Reflection.MethodInfo Method = typeof(TestHandler).GetMethod(nameof(Handle))!;

        public Task<NatsAck> Handle(NatsMsg<Payload> msg, CancellationToken ct = default) => handle(msg, ct);
    }

    public sealed class RecordingLogger : ILoggerFactory, ILogger
    {
        public ConcurrentQueue<(LogLevel Level, string Message)> Entries { get; } = new();

        /// <summary>The exceptions that were logged.</summary>
        public ConcurrentQueue<Exception> Errors { get; } = new();

        /// <summary>Everything a log would contain, with the full exceptions.</summary>
        public string Text => string.Join('\n', Entries.Select(e => e.Message).Concat(Errors.Select(e => e.ToString())));

        public ILogger CreateLogger(string categoryName) => this;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (exception is not null)
                Errors.Enqueue(exception);
            Entries.Enqueue((logLevel, formatter(state, exception)));
        }

        public void AddProvider(ILoggerProvider provider) { }

        public void Dispose() { }
    }
}
