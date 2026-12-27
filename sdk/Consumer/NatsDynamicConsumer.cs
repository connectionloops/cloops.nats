using System.Reflection;
using CLOOPS.NATS.Attributes;

namespace CLOOPS.NATS;

/// <summary>
/// Describes a NATS consumer that is discovered at runtime instead of being declared with
/// <see cref="NatsConsumerAttribute"/>.
/// </summary>
/// <remarks>
/// <para>
/// Use this when the set of consumers is not known at compile time - for example when a service
/// attaches to a set of JetStream durable consumers ("lanes") that are created and re-sharded in
/// the control plane. The same handler method can be bound to many subjects / consumer ids by
/// creating one <see cref="NatsDynamicConsumer"/> per binding, which is not expressible with
/// <see cref="NatsConsumerAttribute"/> (it is not <c>AllowMultiple</c>).
/// </para>
/// <para>
/// The handler contract is identical to the attribute based one and is validated eagerly here:
/// <c>Task&lt;NatsAck&gt; Handler(NatsMsg&lt;T&gt; msg, CancellationToken ct = default)</c>.
/// </para>
/// <para>
/// <see cref="HandlerType"/> must be resolvable from the application's service provider; it is
/// resolved with <c>GetRequiredService</c> when the consumer is registered, exactly like an
/// attribute decorated handler class.
/// </para>
/// <example>
/// <code>
/// var consumer = new NatsDynamicConsumer(
///     subject: "cbb.lane.7.>",
///     handlerType: typeof(LaneConsumer),
///     handlerMethod: typeof(LaneConsumer).GetMethod(nameof(LaneConsumer.Handle))!,
///     consumerId: "cbb-lane-7");
/// </code>
/// </example>
/// </remarks>
public sealed class NatsDynamicConsumer
{
    /// <summary>
    /// The subject (or subject filter) this consumer listens to. Wildcards (<c>*</c> and <c>&gt;</c>) are supported.
    /// </summary>
    public string Subject { get; }

    /// <summary>
    /// Durable JetStream consumer id, or <c>null</c> for a core NATS subscription.
    /// Mirrors <see cref="NatsConsumerAttribute"/>: supplying a consumer id makes the consumer durable.
    /// The consumer must already exist - the SDK attaches to it, it never creates it.
    /// </summary>
    public string? ConsumerId { get; }

    /// <summary>
    /// NATS queue group name. Core subscriptions only - durable consumers distribute work through the
    /// JetStream consumer itself, so supplying one alongside a consumer id is rejected rather than ignored.
    /// Supports the same placeholders as <see cref="NatsConsumerAttribute.QueueGroupName"/>.
    /// </summary>
    public string QueueGroupName { get; }

    /// <summary>
    /// The class declaring the handler. Resolved from DI when the consumer is registered.
    /// </summary>
    public Type HandlerType { get; }

    /// <summary>
    /// The handler method to invoke for messages on <see cref="Subject"/>.
    /// </summary>
    public MethodInfo HandlerMethod { get; }

    /// <summary>
    /// The payload type <c>T</c> extracted from the handler's <c>NatsMsg&lt;T&gt;</c> parameter.
    /// </summary>
    public Type PayloadType { get; }

    /// <summary>
    /// True when <see cref="ConsumerId"/> was supplied, i.e. this is a durable JetStream consumer.
    /// </summary>
    public bool IsDurable => ConsumerId is not null;

    /// <inheritdoc cref="NatsConsumerAttribute.MaxAttempts"/>
    public int MaxAttempts { get; init; }

    /// <inheritdoc cref="NatsConsumerAttribute.RetryBackoff"/>
    public string RetryBackoff { get; init; } = "";

    /// <inheritdoc cref="NatsConsumerAttribute.HeartbeatFor"/>
    public string HeartbeatFor { get; init; } = "";

    /// <inheritdoc cref="NatsConsumerAttribute.DeadLetter"/>
    public string DeadLetter { get; init; } = "";

    /// <summary>
    /// The equivalent consumer attribute. Registration goes through exactly the same code path
    /// as attribute discovered consumers.
    /// </summary>
    internal NatsConsumerAttribute Attribute => new(Subject, ConsumerId, QueueGroupName)
    {
        MaxAttempts = MaxAttempts,
        RetryBackoff = RetryBackoff,
        HeartbeatFor = HeartbeatFor,
        DeadLetter = DeadLetter,
    };

    /// <summary>
    /// Creates a runtime consumer registration.
    /// </summary>
    /// <param name="subject">Subject or subject filter to bind. Wildcards are supported.</param>
    /// <param name="handlerType">Class declaring <paramref name="handlerMethod"/>. Must be resolvable from DI.</param>
    /// <param name="handlerMethod">Handler method. Must be <c>Task&lt;NatsAck&gt; M(NatsMsg&lt;T&gt;, CancellationToken)</c>.</param>
    /// <param name="consumerId">Durable JetStream consumer id. Omit for a core NATS subscription.</param>
    /// <param name="queueGroupName">Queue group name. Core subscriptions only; must be empty when <paramref name="consumerId"/> is supplied.</param>
    /// <exception cref="ArgumentNullException">A required argument is null.</exception>
    /// <exception cref="ArgumentException">The subject / consumer id is blank, a queue group was supplied for a durable consumer, or the method does not belong to <paramref name="handlerType"/>.</exception>
    /// <exception cref="InvalidOperationException">The handler signature does not match the consumer contract.</exception>
    public NatsDynamicConsumer(
        string subject,
        Type handlerType,
        MethodInfo handlerMethod,
        string? consumerId = null,
        string queueGroupName = "")
    {
        ArgumentNullException.ThrowIfNull(handlerType);
        ArgumentNullException.ThrowIfNull(handlerMethod);

        if (string.IsNullOrWhiteSpace(subject))
        {
            throw new ArgumentException("Dynamic consumer subject must not be null or blank.", nameof(subject));
        }

        if (consumerId is not null && string.IsNullOrWhiteSpace(consumerId))
        {
            throw new ArgumentException("Dynamic consumer id must not be blank. Pass null for a core NATS subscription.", nameof(consumerId));
        }

        // NatsConsumerAttribute drops the queue group on the durable branch, and the processor only reads it
        // on the core subscription path - so for a durable it is doubly dead. Refuse it instead of accepting
        // a value that will never be honoured.
        if (consumerId is not null && !string.IsNullOrEmpty(queueGroupName))
        {
            throw new ArgumentException(
                $"Queue group '{queueGroupName}' cannot be used with durable consumer id '{consumerId}'. Queue groups apply to core NATS subscriptions only; a durable consumer distributes work through the JetStream consumer itself.",
                nameof(queueGroupName));
        }

        var declaringType = handlerMethod.DeclaringType;
        if (declaringType is null || !declaringType.IsAssignableFrom(handlerType))
        {
            throw new ArgumentException(
                $"Handler method {handlerMethod.Name} is declared on {declaringType?.FullName ?? "<unknown>"} which is not assignable from handler type {handlerType.FullName}.",
                nameof(handlerMethod));
        }

        if (handlerMethod.IsGenericMethodDefinition)
        {
            throw new ArgumentException(
                $"Handler method {handlerMethod.Name} is an open generic method definition and cannot be used as a NATS consumer.",
                nameof(handlerMethod));
        }

        // Fail loudly, at registration time, on a bad handler signature.
        PayloadType = NatsConsumerHandlerSignature.GetPayloadType(handlerMethod);

        Subject = subject;
        ConsumerId = consumerId;
        HandlerType = handlerType;
        HandlerMethod = handlerMethod;
        QueueGroupName = queueGroupName ?? "";
    }
}
