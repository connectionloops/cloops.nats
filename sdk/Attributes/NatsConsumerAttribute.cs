namespace CLOOPS.NATS.Attributes;

/// <summary>
/// Attribute to mark a method as a NATS message consumer
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public class NatsConsumerAttribute : Attribute
{
    /// <summary>
    /// The subject you want to listen to
    /// Wildcards (*) and (>) are supported
    /// Read https://docs.nats.io/nats-concepts/subjects#wildcards for more details
    /// </summary>
    public string Subject { get; }

    /// <summary>
    /// Durable Consumer ID for JetStream consumers
    /// Provides consumer persistence across restarts.
    /// Specifying this automatically makes the consumer durable
    /// Make sure consumer id exists
    /// </summary>
    public string ConsumerId { get; }

    /// <summary>
    /// NATS Queue Group Name
    /// Only valid for core subscriptions
    /// Durable subscriptions control it through consumerId
    /// Following placeholders are supported. Placeholders are useful to get unique queue group names for different instances to enable broadcast situation
    /// - `{POD_NAME}` - resolves to `POD_NAME` env var, or `HOSTNAME`, or machine name
    /// - `{HOSTNAME}` - resolves to `HOSTNAME` env var, or machine name
    /// - `{MACHINE_NAME}` - resolves to machine name
    /// - `{ENV:VAR_NAME}` - resolves to any environment variable (e.g., `{ENV:MY_CUSTOM_VAR}`)
    /// </summary>
    public string QueueGroupName { get; init; } = "";

    /// <summary>
    /// Specifies if the consumer is durable or not
    /// </summary>
    public bool IsDurable { get; init; }

    /// <summary>
    /// Durable consumers only. Failed attempts, counted as server deliveries including the first, after
    /// which the message is terminated and logged as an error. 0 (default) means no limit here; the
    /// consumer's own <c>MaxDeliver</c> still applies.
    /// </summary>
    public int MaxAttempts { get; init; }

    /// <summary>
    /// Durable consumers only. Redelivery delay after each failed attempt, for example <c>"1s,5s,30s"</c>
    /// (units <c>ms</c>, <c>s</c>, <c>m</c>, <c>h</c>); the last value repeats. Used when the handler throws,
    /// or returns a nak without its own <c>NakDelay</c>. Empty (default) keeps the server's timing.
    /// </summary>
    public string RetryBackoff { get; init; } = "";

    /// <summary>
    /// Durable consumers only. How long a running handler may hold its message past the consumer's
    /// <c>AckWait</c>, for example <c>"10m"</c>. Until then the SDK tells the server work is in progress;
    /// afterwards the message is redelivered as usual, so a hung handler cannot hold it forever.
    /// Empty (default) sends no heartbeats.
    /// </summary>
    public string HeartbeatFor { get; init; } = "";

    /// <summary>
    /// Durable consumers only. JetStream subject, for example <c>"dlq.billing"</c>, that receives a message,
    /// with the error in its headers, before it is terminated for good. The message is kept and retried
    /// while no stream stores it. Empty (default) means no dead letters. See <c>NatsDeadLetterQueue</c>.
    /// </summary>
    public string DeadLetter { get; init; } = "";

    /// <summary>
    /// Initializes a new instance of NatsConsumerAttribute
    /// </summary>
    /// <param name="_subject">The subject to listen to. This value is assigned to the <see cref="Subject"/> property.</param>
    /// <param name="_consumerId">Durable Consumer ID for JetStream. Required when _durable is true.</param>
    /// <param name="_QueueGroupName">Nats queue group name. only valid for core subscriptions</param>
    public NatsConsumerAttribute(
        string _subject,
        string? _consumerId = null,
        string _QueueGroupName = ""
    )
    {
        Subject = _subject;
        if (_consumerId is null)
        {
            IsDurable = false;
            QueueGroupName = _QueueGroupName;
            // if non durable, then construct a unique consumer id per subject
            ConsumerId = $"{_subject}-{QueueGroupName}";

        }
        else
        {
            IsDurable = true;
            ConsumerId = _consumerId!;
        }
    }
}
