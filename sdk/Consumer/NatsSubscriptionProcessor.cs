using System.Reflection;
using CLOOPS.NATS;
using CLOOPS.NATS.Attributes;
using CLOOPS.NATS.Meta;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

/// <summary>
/// Sets up one subscription and processes its messages.
/// </summary>
internal partial class NatsSubscriptionProcessor
{
    // Effective queue group and consumer id
    private readonly string consumerId;
    private readonly NatsSubscriptionQueue queue;
    private readonly CloopsNatsClient client;
    private readonly IServiceProvider sp;
    private readonly ILogger<NatsSubscriptionProcessor> logger;

    private readonly SemaphoreSlim _concurrencyLimiter;
    private readonly Dictionary<string, NatsConsumerAttribute> nca;
    private readonly Dictionary<string, MethodInfo> handler;
    private readonly Dictionary<string, Type> handlerClassType;

    private readonly Dictionary<string, object> handlerClassInstance;

    private readonly List<string> Subjects;
    private readonly int MaxDOP = 128;

    /// <summary>
    /// Capacity of the in-memory work queue between the subscription and the workers.
    /// Defaults to 2 x <see cref="MaxDOP"/>; override with <c>NATS_SUBSCRIPTION_QUEUE_SIZE</c>.
    /// </summary>
    internal int QueueCapacity { get; }

    /// <summary>
    /// When true (the default), JetStream ack / nak / terminate calls that the handler did not
    /// configure explicitly are sent with <c>DoubleAck</c>, i.e. they wait for the server to confirm
    /// it recorded the ack. Disable with <c>NATS_CONSUMER_DOUBLE_ACK=false</c>.
    /// </summary>
    internal bool DoubleAckByDefault { get; }

    /// <summary>
    /// How long running handlers may finish after shutdown starts before their token is cancelled.
    /// Override with <c>NATS_DRAIN_TIMEOUT_SECONDS</c>. The default leaves the .NET host, which stops
    /// waiting after 30s, time to flush acks.
    /// </summary>
    internal TimeSpan DrainTimeout { get; }

    private readonly bool IsDurable = false;

    private Dictionary<string, Type> PayloadTypeCache = new();

    // Per-subject compiled invocation plans, built once during Setup.
    private readonly Dictionary<string, NatsConsumerInvocationPlan> plans = new();

    private NatsSubjectMatcher? subjectMatcher;

    private readonly INatsMetricsService? metricsService;

    private readonly IReadOnlyList<INatsConsumerInterceptor> consumerInterceptors;

    private readonly IReadOnlyList<INatsConsumerExceptionHandler> consumerExceptionHandlers;

    /// <summary>
    /// Initializes a new instance of <see cref="NatsSubscriptionProcessor"/> responsible for
    /// invoking a discovered NATS consumer handler method when messages arrive.
    /// </summary>
    /// <param name="_sp">The application <see cref="IServiceProvider"/> used to resolve the handler class instance.</param>
    /// <param name="_client">The configured <see cref="CloopsNatsClient"/> for interacting with NATS.</param>
    /// <param name="_consumerId">The consumer id to use for this subscription</param>
    /// <param name="_IsDurable">Is this a durable consumer</param>
    /// <remarks>
    /// The handler method is expected to accept exactly two parameters: a typed message wrapper and a <see cref="CancellationToken"/>.
    /// If the handler returns a <see cref="Task"/>, it is awaited; otherwise it is treated as synchronous.
    /// Exceptions thrown by handlers are routed to registered <see cref="INatsConsumerExceptionHandler"/> instances
    /// (if any) so they can return a <see cref="NatsAck"/> instead of faulting the work item.
    /// </remarks>
    internal NatsSubscriptionProcessor(
        IServiceProvider _sp,
        CloopsNatsClient _client,
        string _consumerId,
        bool _IsDurable = false)
    {
        handler = new();
        nca = new();
        handlerClassType = new();
        handlerClassInstance = new();
        Subjects = new();

        client = _client;
        sp = _sp;
        logger = sp.GetRequiredService<ILogger<NatsSubscriptionProcessor>>();
        IsDurable = _IsDurable;
        metricsService = sp.GetService<INatsMetricsService>();
        consumerInterceptors = sp.GetServices<INatsConsumerInterceptor>().ToArray();
        consumerExceptionHandlers = sp.GetServices<INatsConsumerExceptionHandler>().ToArray();

        MaxDOP = int.TryParse(Environment.GetEnvironmentVariable("NATS_CONSUMER_MAX_DOP"), out int _maxDop) ? _maxDop : 128;

        // The queue only exists to keep the workers fed between batch reads, so it is sized relative
        // to the worker pool rather than as a large absolute number. A deep queue silently adds
        // delivery-to-ack latency (depth x avg handler time / MaxDOP) and once that exceeds the
        // consumer's AckWait the server redelivers messages that are still waiting in memory.
        QueueCapacity = int.TryParse(Environment.GetEnvironmentVariable("NATS_SUBSCRIPTION_QUEUE_SIZE"), out int queueSize) ? queueSize : MaxDOP * 2;
        queue = new NatsSubscriptionQueue(QueueCapacity);
        _concurrencyLimiter = new SemaphoreSlim(MaxDOP, MaxDOP);
        consumerId = _consumerId;

        // Double-ack by default: without it, awaiting an ack only means it reached the client's send
        // buffer, so a crash or dropped connection right after a handler completes loses the ack and
        // the message is processed again after AckWait. DoubleAck asks the server to confirm it
        // recorded the ack, at the cost of one round trip per message (paid inside the parallel
        // worker pool). A handler that sets AckOpts.DoubleAck itself always wins.
        DoubleAckByDefault = !bool.TryParse(Environment.GetEnvironmentVariable("NATS_CONSUMER_DOUBLE_ACK"), out bool doubleAck) || doubleAck;

        DrainTimeout = TimeSpan.FromSeconds(
            int.TryParse(Environment.GetEnvironmentVariable("NATS_DRAIN_TIMEOUT_SECONDS"), out int drainSeconds) && drainSeconds >= 0 ? drainSeconds : 20);
    }

    /// <summary>
    /// The consumer id this processor subscribes with.
    /// </summary>
    internal string RegisteredConsumerId => consumerId;

    /// <summary>When the <c>MapConsumers</c> call began, a <c>Stopwatch</c> timestamp. Its steps share one time limit.</summary>
    internal long StartedAt { get; set; } = System.Diagnostics.Stopwatch.GetTimestamp();

    /// <summary>
    /// Subjects bound to this processor, in registration order.
    /// </summary>
    internal IReadOnlyList<string> RegisteredSubjects => Subjects;

    /// <summary>
    /// Handler method bound to each subject.
    /// </summary>
    internal IReadOnlyDictionary<string, MethodInfo> RegisteredHandlers => handler;

    public void AddSubject(string subject, NatsConsumerAttribute _nca, Type _handlerClassType, MethodInfo _handler)
    {
        nca.Add(subject, _nca);
        handler.Add(subject, _handler);
        handlerClassType.Add(subject, _handlerClassType);
        var hcInstance = sp.GetRequiredService(_handlerClassType);
        handlerClassInstance.Add(subject, hcInstance);
        Subjects.Add(subject);
    }

    /// <summary>
    /// Validates every bound handler signature and compiles its invoker.
    /// </summary>
    /// <remarks>
    /// Split out of <see cref="Setup"/> so the binding can be validated and exercised without opening a
    /// NATS subscription. Throws for any handler that does not match the consumer contract.
    /// </remarks>
    internal void BuildInvocationPlans()
    {
        // validation
        foreach (string subject in Subjects)
        {
            // populates cache and performs validations.
            var payloadType = GetPayloadType(subject);

            // Compile the handler invoker once, after the signature has been validated.
            plans[subject] = new NatsConsumerInvocationPlan(
                subject,
                payloadType,
                handlerClassType[subject],
                handler[subject],
                handlerClassInstance[subject])
            {
                Retry = NatsRetryPolicy.From(nca[subject]),
                HeartbeatFor = NatsRetryPolicy.HeartbeatFrom(nca[subject]),
                DeadLetter = NatsRetryPolicy.DeadLetterFrom(nca[subject]),
            };
        }
    }

    /// <summary>
    /// The compiled invocation plan bound to a subject. Call <see cref="BuildInvocationPlans"/> first.
    /// </summary>
    internal NatsConsumerInvocationPlan GetInvocationPlan(string subject) => plans[subject];

    /// <summary>
    /// Validates the handler signature and extracts T from NatsMsg&lt;T&gt;.
    /// </summary>
    private Type GetPayloadType(string subject)
    {
        PayloadTypeCache.TryGetValue(subject, out var retval);
        if (retval is not null) return retval;

        handler.TryGetValue(subject, out var _handler);
        if (_handler is null)
        {
            throw new InvalidOperationException($"Can't find handler for subject {subject}");
        }
        var payloadType = NatsConsumerHandlerSignature.GetPayloadType(_handler);

        PayloadTypeCache[subject] = payloadType;
        return payloadType;
    }
}
