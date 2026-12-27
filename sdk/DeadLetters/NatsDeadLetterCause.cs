namespace CLOOPS.NATS;

/// <summary>Why a message became a dead letter.</summary>
/// <param name="Type">The exception type, or how the handler or interceptor ended the message.</param>
/// <param name="Message">The exception message or reason.</param>
/// <param name="Exception">The exception, for the log only.</param>
internal readonly record struct NatsDeadLetterCause(string Type, string? Message, Exception? Exception = null)
{
    internal static NatsDeadLetterCause From(Exception ex) => new(ex.GetType().FullName ?? ex.GetType().Name, ex.Message, ex);
}
