using System.Buffers;
using System.Globalization;
using NATS.Client.Core;
using NATS.Client.JetStream.Models;

namespace CLOOPS.NATS;

/// <summary>
/// A message a consumer gave up on, as stored on its <c>DeadLetter</c> subject.
/// </summary>
public sealed class NatsDeadLetter
{
    /// <summary>Identifies this dead letter in its stream. Pass it to <see cref="NatsDeadLetterQueue"/>.</summary>
    public required ulong Sequence { get; init; }

    /// <summary>The durable consumer that failed.</summary>
    public required string Consumer { get; init; }

    /// <summary>The stream the message was first read from.</summary>
    public required string Stream { get; init; }

    /// <summary>The message's original sequence in <see cref="Stream"/>.</summary>
    public required ulong StreamSequence { get; init; }

    /// <summary>The subject the message was published on.</summary>
    public required string Subject { get; init; }

    /// <summary>Deliveries before the consumer gave up, counted from the last replay.</summary>
    public required ulong Attempts { get; init; }

    /// <summary>How many times the message was replayed before it failed again.</summary>
    public required int Replays { get; init; }

    /// <summary>When the message became a dead letter.</summary>
    public required DateTimeOffset Time { get; init; }

    /// <summary>
    /// The exception type, or <c>HandlerNak</c>, <c>HandlerTerminate</c> or <c>InterceptorReject</c> when
    /// nothing was thrown.
    /// </summary>
    public required string ErrorType { get; init; }

    /// <summary>The exception message or reason, on one line and at most 512 characters. May be empty.</summary>
    public required string ErrorMessage { get; init; }

    /// <summary>The original payload, byte for byte.</summary>
    public required ReadOnlyMemory<byte> Data { get; init; }

    /// <summary>The original headers, plus the <c>Cloops-Dlq-*</c> headers behind the properties above.</summary>
    public required NatsHeaders Headers { get; init; }

    /// <summary>The headers as stored.</summary>
    internal NatsHeaders Stored { get; init; } = [];

    /// <summary>When the dead letter was stored, by the server's clock.</summary>
    internal DateTimeOffset StoredAt { get; init; }

    /// <summary>Reads a stored message, or returns <c>null</c> when it is not a dead letter.</summary>
    internal static NatsDeadLetter? From(StoredMessage msg, NatsHeaderParser parser)
    {
        var headers = new NatsHeaders();
        if (msg.Hdrs is { Length: > 0 } encoded)
            parser.ParseHeaders(new SequenceReader<byte>(new ReadOnlySequence<byte>(Convert.FromBase64String(encoded))), headers);

        string Text(string name) => headers.TryGetValue(name, out var value) ? value.ToString() : "";

        if (Text(NatsDeadLetterHeaders.Subject) is not { Length: > 0 } subject
            || Text(NatsDeadLetterHeaders.Stream) is not { Length: > 0 } stream
            || Text(NatsDeadLetterHeaders.Consumer) is not { Length: > 0 } consumer)
        {
            return null;
        }

        return new NatsDeadLetter
        {
            Sequence = msg.Seq,
            Consumer = consumer,
            Stream = stream,
            StreamSequence = Number(NatsDeadLetterHeaders.Sequence),
            Subject = subject,
            Attempts = Number(NatsDeadLetterHeaders.Attempts),
            Replays = (int)Number(NatsDeadLetterHeaders.Replays),
            Time = DateTimeOffset.TryParse(Text(NatsDeadLetterHeaders.Time), CultureInfo.InvariantCulture, out var time) ? time : msg.Time,
            ErrorType = Text(NatsDeadLetterHeaders.ErrorType),
            ErrorMessage = Text(NatsDeadLetterHeaders.ErrorMessage),
            Data = msg.Data,
            Headers = NatsDeadLetterHeaders.Restore(headers),
            Stored = headers,
            StoredAt = msg.Time,
        };

        ulong Number(string name) => ulong.TryParse(Text(name), CultureInfo.InvariantCulture, out var number) ? number : 0;
    }
}
