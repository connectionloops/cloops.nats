namespace CLOOPS.NATS;

/// <summary>Exponential backoff with jitter, so that clients do not all come back at the same moment.</summary>
internal static class RetryDelay
{
    /// <summary>The pause after a failed attempt: between half and all of a value that doubles up to <paramref name="max"/>.</summary>
    /// <param name="attempt">The attempt that failed, starting at 1.</param>
    /// <param name="first">The value after the first attempt.</param>
    /// <param name="max">The largest value.</param>
    internal static TimeSpan After(int attempt, TimeSpan first, TimeSpan max)
    {
        var full = Math.Min(first.TotalMilliseconds * Math.Pow(2, attempt - 1), max.TotalMilliseconds);
        return TimeSpan.FromMilliseconds(full * (0.5 + Random.Shared.NextDouble() / 2));
    }
}
