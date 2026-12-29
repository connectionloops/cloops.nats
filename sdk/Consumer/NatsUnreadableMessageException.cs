using System.Text.Json;

namespace CLOOPS.NATS;

/// <summary>
/// Stands in the log for the exception of a message that could not be read. The texts of such exceptions can repeat
/// the message, for example a JSON path with a dictionary key, or the value a converter refused.
/// </summary>
internal sealed class NatsUnreadableMessageException(Exception error) : Exception(Describe(error))
{
    /// <summary>Where the original exception was thrown.</summary>
    public override string? StackTrace => error.StackTrace;

    private static string Describe(Exception error)
    {
        var causes = new List<string>();
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            causes.Add(cause is JsonException { LineNumber: { } line, BytePositionInLine: { } position }
                ? $"{cause.GetType().FullName} at line {line}, byte {position} (both from 0)"
                : cause.GetType().FullName ?? cause.GetType().Name);
        }

        return $"{string.Join(", caused by ", causes)}. The original text is left out, because it can contain parts of the message.";
    }
}
