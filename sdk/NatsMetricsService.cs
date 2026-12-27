using System.Collections.Concurrent;
using System.Diagnostics.Metrics;

namespace CLOOPS.NATS;

/// <summary>
/// Service for recording NATS-related metrics using System.Diagnostics.Metrics.
/// Provides functionality to track message processing times and other NATS operation metrics.
/// </summary>
public interface INatsMetricsService
{
    /// <summary>
    /// Gets the histogram metric for tracking NATS subscription message processing time.
    /// Time taken to process a nats subscription message.
    /// Labels: fn (function name), status (success/fail), retryable (true/false)
    /// Histogram automatically tracks counts, so we can get message counts by filtering on labels.
    /// This automatically creates three metrics:
    /// nats_sub_msg_process_milliseconds_count,
    /// nats_sub_msg_process_milliseconds_sum,
    /// nats_sub_msg_process_milliseconds_bucket for quantile
    /// </summary>
    Histogram<double> natsSubMsgProcessMs { get; }

    /// <summary>
    /// Records the duration (in milliseconds) for processing a NATS subscription message.
    /// </summary>
    /// <param name="duration">The duration in milliseconds that the message processing took.</param>
    /// <param name="fn">The function name that processed the message.</param>
    /// <param name="status">Execution status</param>
    /// <param name="retryable">Whether the message processing failure is retryable.</param>
    void RecordNatsSubMsgProcessMs(double duration, string fn, string status, bool retryable);

    /// <summary>
    /// Registers the live values behind the <c>nats_consumer_in_flight</c> and <c>nats_consumer_pending</c> gauges.
    /// </summary>
    /// <param name="consumer">The consumer id.</param>
    /// <param name="inFlight">Handlers currently running.</param>
    /// <param name="pending">Messages not yet delivered to the consumer, or <c>null</c> for core subscriptions.</param>
    void TrackConsumer(string consumer, Func<int> inFlight, Func<long>? pending) { }

    /// <summary>Counts a JetStream message that will be redelivered after a failed or rejected attempt.</summary>
    /// <param name="consumer">The consumer id.</param>
    /// <param name="fn">The handler function name.</param>
    void RecordRetry(string consumer, string fn) { }

    /// <summary>Counts a JetStream message that was terminated, so it will not be redelivered.</summary>
    /// <param name="consumer">The consumer id.</param>
    /// <param name="fn">The handler function name.</param>
    void RecordTermination(string consumer, string fn) { }

    /// <summary>
    /// Counts messages stored on their consumer's dead-letter subject. Called once with 0 at startup, so that
    /// the series exists and an alert notices its first increase.
    /// </summary>
    /// <param name="consumer">The consumer id.</param>
    /// <param name="fn">The handler function name.</param>
    /// <param name="count">How many to add.</param>
    void RecordDeadLetters(string consumer, string fn, int count) { }
}

/// <inheritdoc cref="INatsMetricsService"/>
public class NatsMetricsService : INatsMetricsService
{
    private readonly Meter _meter;
    private readonly ConcurrentDictionary<string, (Func<int> InFlight, Func<long>? Pending)> _consumers = new();
    private readonly Counter<long> _retries;
    private readonly Counter<long> _terminations;
    private readonly Counter<long> _deadLetters;

    // best practice is to use milliseconds as duration units
    // common metrics (will be moved to SDK later)

    /// <inheritdoc/>
    public Histogram<double> natsSubMsgProcessMs { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="NatsMetricsService"/> class.
    /// Creates a new meter named "NatsMetrics" and initializes the subscription message processing histogram.
    /// </summary>
    public NatsMetricsService()
    {
        _meter = new Meter("NatsMetrics");

        natsSubMsgProcessMs = _meter.CreateHistogram<double>(
            "nats_sub_msg_process",
            "ms",
            "Time taken to process a nats subscription message. Labels: fn, status, retryable"
        );

        _retries = _meter.CreateCounter<long>("nats_consumer_retries", "{message}", "JetStream messages to be redelivered after a failed attempt. Labels: consumer, fn");
        _terminations = _meter.CreateCounter<long>("nats_consumer_terminations", "{message}", "JetStream messages terminated without success. Labels: consumer, fn");
        _deadLetters = _meter.CreateCounter<long>("nats_consumer_dead_letters", "{message}", "JetStream messages stored on a dead-letter subject. Labels: consumer, fn");
        _meter.CreateObservableGauge("nats_consumer_in_flight", ObserveInFlight, "{message}", "Handlers currently running. Labels: consumer");
        _meter.CreateObservableGauge("nats_consumer_pending", ObservePending, "{message}", "Messages waiting in the stream, as of the last message received. Labels: consumer");
    }

    /// <inheritdoc/>
    public void RecordNatsSubMsgProcessMs(double duration, string fn, string status, bool retryable)
    {
        natsSubMsgProcessMs.Record(
            duration,
            new("fn", fn),
            new("status", status),
            new("retryable", retryable ? "true" : "false"));
    }

    /// <inheritdoc/>
    public void TrackConsumer(string consumer, Func<int> inFlight, Func<long>? pending) => _consumers[consumer] = (inFlight, pending);

    /// <inheritdoc/>
    public void RecordRetry(string consumer, string fn) => _retries.Add(1, new("consumer", consumer), new("fn", fn));

    /// <inheritdoc/>
    public void RecordTermination(string consumer, string fn) => _terminations.Add(1, new("consumer", consumer), new("fn", fn));

    /// <inheritdoc/>
    public void RecordDeadLetters(string consumer, string fn, int count) => _deadLetters.Add(count, new("consumer", consumer), new("fn", fn));

    private IEnumerable<Measurement<int>> ObserveInFlight()
    {
        foreach (var (consumer, values) in _consumers)
            yield return new(values.InFlight(), new KeyValuePair<string, object?>("consumer", consumer));
    }

    private IEnumerable<Measurement<long>> ObservePending()
    {
        foreach (var (consumer, values) in _consumers)
        {
            if (values.Pending is { } pending)
                yield return new(pending(), new KeyValuePair<string, object?>("consumer", consumer));
        }
    }
}
