using System.Globalization;
using NATS.Client.Core;
using NATS.Client.JetStream;

namespace CLOOPS.NATS;

/// <summary>
/// Translates headers between the original message, its dead letter, its replay and the handler.
/// </summary>
/// <remarks>
/// <c>Nats-*</c> headers instruct the server (deduplicate, expire, purge), so they must not act again on
/// another stream. They travel under the <see cref="Kept"/> prefix and are restored for the handler.
/// </remarks>
internal static class NatsDeadLetterHeaders
{
    internal const string Subject = "Cloops-Dlq-Subject";
    internal const string Stream = "Cloops-Dlq-Stream";
    internal const string Sequence = "Cloops-Dlq-Sequence";
    internal const string Consumer = "Cloops-Dlq-Consumer";
    internal const string Timestamp = "Cloops-Dlq-Timestamp";
    internal const string Attempts = "Cloops-Dlq-Attempts";
    internal const string Time = "Cloops-Dlq-Time";
    internal const string ErrorType = "Cloops-Dlq-Error-Type";
    internal const string ErrorMessage = "Cloops-Dlq-Error-Message";
    internal const string Replays = "Cloops-Dlq-Replays";
    internal const string Kept = "Cloops-Dlq-Original-";
    internal const string MsgId = "Nats-Msg-Id";

    private const string ServerPrefix = "Nats-";
    private const int MaxErrorLength = 512;

    /// <summary>
    /// Start of the subjects that carry replays to one consumer. Stream and consumer names contain no dots.
    /// </summary>
    internal static string ReplayPrefix(string stream, string consumer) => $"replay.{stream}.{consumer}.";

    /// <summary>
    /// The subject of one replay. Each has its own, because a stream with <c>MaxMsgsPerSubject</c> deletes older
    /// messages of a subject. The time keeps them apart when the dead-letter stream was recreated.
    /// </summary>
    internal static string ReplaySubject(NatsDeadLetter letter)
        => $"{ReplayPrefix(letter.Stream, letter.Consumer)}{letter.Sequence}-{letter.StoredAt.UtcTicks}";

    /// <summary>
    /// The dead letter's id: the same for every delivery of a message, and different when a stream was
    /// recreated and its sequence started again.
    /// </summary>
    internal static string DeadLetterId(NatsJSMsgMetadata delivery)
        => $"dlq:{delivery.Stream}:{delivery.Consumer}:{delivery.Sequence.Stream}:{delivery.Timestamp.ToUnixTimeMilliseconds()}";

    /// <summary>Headers of the dead letter for a message that ended with <paramref name="cause"/>.</summary>
    internal static NatsHeaders ForDeadLetter(INatsJSMsg<byte[]> msg, NatsJSMsgMetadata delivery, NatsDeadLetterCause cause)
    {
        var isReplay = msg.Subject.StartsWith(ReplayPrefix(delivery.Stream, delivery.Consumer), StringComparison.Ordinal);
        var headers = new NatsHeaders();
        foreach (var (key, value) in msg.Headers ?? [])
        {
            if (!IsForServer(key))
                headers[key] = value;
            else if (!isReplay)
                headers[Kept + key] = value;
        }

        // A replay already carries where the message first came from.
        if (!isReplay)
        {
            headers[Subject] = msg.Subject;
            headers[Stream] = delivery.Stream;
            headers[Sequence] = delivery.Sequence.Stream.ToString(CultureInfo.InvariantCulture);
            headers[Timestamp] = delivery.Timestamp.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
            headers.Remove(Replays);
        }

        headers[Consumer] = delivery.Consumer;
        headers[Attempts] = delivery.NumDelivered.ToString(CultureInfo.InvariantCulture);
        headers[Time] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        headers[ErrorType] = Sanitize(cause.Type);
        headers[ErrorMessage] = Sanitize(cause.Message ?? "");
        return headers;
    }

    /// <summary>Headers of the message that replays a dead letter.</summary>
    internal static NatsHeaders ForReplay(NatsDeadLetter letter)
    {
        var headers = Copy(letter.Stored, key => IsForServer(key) ? null : key);
        headers[Replays] = (letter.Replays + 1).ToString(CultureInfo.InvariantCulture);
        return headers;
    }

    /// <summary>The original headers, plus the <c>Cloops-Dlq-*</c> ones that describe the failure.</summary>
    internal static NatsHeaders Restore(NatsHeaders headers)
        => Copy(headers, key => key.StartsWith(Kept, StringComparison.OrdinalIgnoreCase) ? key[Kept.Length..] : IsForServer(key) ? null : key);

    private static NatsHeaders Copy(NatsHeaders headers, Func<string, string?> rename)
    {
        var copy = new NatsHeaders();
        foreach (var (key, value) in headers)
        {
            if (rename(key) is { } name)
                copy[name] = value;
        }

        return copy;
    }

    private static bool IsForServer(string key) => key.StartsWith(ServerPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Header values are one line, and the error must not push the message over the size limit.</summary>
    private static string Sanitize(string text)
        => string.Create(Math.Min(text.Length, MaxErrorLength), text, static (span, source) =>
        {
            for (var i = 0; i < span.Length; i++)
                span[i] = char.IsControl(source[i]) ? ' ' : source[i];
        });
}
