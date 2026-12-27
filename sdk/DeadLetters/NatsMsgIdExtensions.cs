using NATS.Client.Core;

namespace CLOOPS.NATS;

/// <summary>Identifies messages across redeliveries and replays.</summary>
public static class NatsMsgIdExtensions
{
    /// <summary>
    /// Returns an id that stays the same when a message is redelivered or replayed from a dead-letter
    /// queue: its <c>Nats-Msg-Id</c>, else <c>stream:sequence:timestamp</c> of the original message.
    /// Returns <c>null</c> for a core message without a <c>Nats-Msg-Id</c>.
    /// </summary>
    /// <typeparam name="T">The payload type.</typeparam>
    /// <param name="msg">The message given to the handler.</param>
    public static string? GetStableId<T>(this NatsMsg<T> msg)
    {
        if (Header(NatsDeadLetterHeaders.MsgId) is { Length: > 0 } id)
            return id;

        if (Header(NatsDeadLetterHeaders.Stream) is { Length: > 0 } stream && Header(NatsDeadLetterHeaders.Sequence) is { Length: > 0 } sequence
            && Header(NatsDeadLetterHeaders.Timestamp) is { Length: > 0 } timestamp)
        {
            return $"{stream}:{sequence}:{timestamp}";
        }

        // $JS.ACK.[<domain>.<account>.]<stream>.<consumer>.<delivered>.<stream sequence>.<consumer sequence>.<timestamp in ns>.<...>
        return msg.ReplyTo?.Split('.') switch
        {
            ["$JS", "ACK", _, _, var name, _, _, var seq, _, var time, _, ..] => Id(name, seq, time),
            ["$JS", "ACK", var name, _, _, var seq, _, var time, _] => Id(name, seq, time),
            _ => null,
        };

        // The time tells messages apart when a stream was recreated and its sequence started again.
        static string? Id(string stream, string sequence, string time)
            => long.TryParse(time, out var nanoseconds) ? $"{stream}:{sequence}:{nanoseconds / 1_000_000}" : null;

        string? Header(string name) => msg.Headers is { } headers && headers.TryGetValue(name, out var value) ? value.ToString() : null;
    }
}
