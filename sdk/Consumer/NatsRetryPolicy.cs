using System.Globalization;
using CLOOPS.NATS.Attributes;
using CLOOPS.NATS.Meta;
using NATS.Client.JetStream;

namespace CLOOPS.NATS;

/// <summary>
/// Decides what happens to a JetStream message whose handler threw or returned a nak without a delay.
/// </summary>
internal sealed class NatsRetryPolicy
{
    private static readonly NatsAck Terminate = new(false, _shouldRetryDelivery: false);

    private readonly ulong maxAttempts;
    private readonly TimeSpan[] backoff;

    private NatsRetryPolicy(ulong maxAttempts, TimeSpan[] backoff)
    {
        this.maxAttempts = maxAttempts;
        this.backoff = backoff;
    }

    /// <summary>True when deliveries are counted against <c>MaxAttempts</c>.</summary>
    internal bool LimitsAttempts => maxAttempts > 0;

    /// <summary>
    /// Reads the policy a consumer declares, or returns <c>null</c> when it declares none.
    /// </summary>
    /// <exception cref="InvalidOperationException">The options are invalid, or set on a core consumer.</exception>
    internal static NatsRetryPolicy? From(NatsConsumerAttribute consumer)
    {
        if (consumer.MaxAttempts == 0 && string.IsNullOrWhiteSpace(consumer.RetryBackoff))
            return null;

        EnsureDurable(consumer);
        if (consumer.MaxAttempts < 0)
            throw new InvalidOperationException($"MaxAttempts must not be negative for subject {consumer.Subject}.");

        var backoff = string.IsNullOrWhiteSpace(consumer.RetryBackoff)
            ? []
            : Array.ConvertAll(consumer.RetryBackoff.Split(','), value => ParseDuration(value, consumer.Subject));
        return new NatsRetryPolicy((ulong)consumer.MaxAttempts, backoff);
    }

    /// <summary>
    /// Reads how long the consumer's handlers are kept alive with heartbeats; zero means not at all.
    /// </summary>
    /// <exception cref="InvalidOperationException">The value is invalid, or set on a core consumer.</exception>
    internal static TimeSpan HeartbeatFrom(NatsConsumerAttribute consumer)
    {
        if (string.IsNullOrWhiteSpace(consumer.HeartbeatFor))
            return TimeSpan.Zero;

        EnsureDurable(consumer);
        return ParseDuration(consumer.HeartbeatFor, consumer.Subject);
    }

    /// <summary>
    /// Returns the ack for a failed attempt.
    /// </summary>
    /// <param name="nak">The handler's nak, or <c>null</c> when it threw.</param>
    /// <param name="attempt">The delivery count, starting at 1.</param>
    /// <returns>A terminate, a delayed nak, or <paramref name="nak"/> unchanged when there is no backoff.</returns>
    internal NatsAck? Next(NatsAck? nak, ulong attempt)
    {
        if (maxAttempts > 0 && attempt >= maxAttempts)
            return Terminate;

        if (backoff.Length == 0)
            return nak;

        var delay = backoff[Math.Min(attempt, (ulong)backoff.Length) - 1];
        return new NatsAck(false, _opts: (nak?.Opts ?? default) with { NakDelay = delay });
    }

    private static void EnsureDurable(NatsConsumerAttribute consumer)
    {
        if (!consumer.IsDurable)
            throw new InvalidOperationException(
                $"MaxAttempts, RetryBackoff and HeartbeatFor need a durable consumer id; subject {consumer.Subject} is a core subscription, which has no redelivery.");
    }

    private static TimeSpan ParseDuration(string text, string subject)
    {
        var value = text.Trim();
        var (unit, suffix) = value switch
        {
            [.., 'm', 's'] => (TimeSpan.FromMilliseconds(1), 2),
            [.., 's'] => (TimeSpan.FromSeconds(1), 1),
            [.., 'm'] => (TimeSpan.FromMinutes(1), 1),
            [.., 'h'] => (TimeSpan.FromHours(1), 1),
            _ => (TimeSpan.Zero, 0),
        };

        if (suffix == 0 || !double.TryParse(value.AsSpan(0, value.Length - suffix), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var amount))
            throw new InvalidOperationException($"Invalid duration '{text}' for subject {subject}. Use a number and a unit (ms, s, m, h), for example 30s.");

        return unit * amount;
    }
}
