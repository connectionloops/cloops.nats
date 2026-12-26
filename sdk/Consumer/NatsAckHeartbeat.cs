using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging;
using NATS.Client.JetStream;

namespace CLOOPS.NATS;

/// <summary>
/// Extends the ack deadline of messages whose handlers are still running. One timer serves the whole
/// consumer, and a handler that finishes within a third of <c>AckWait</c> never causes a send.
/// </summary>
internal sealed class NatsAckHeartbeat : IDisposable
{
    private readonly ConcurrentDictionary<Entry, byte> running = new();
    private readonly PeriodicTimer timer;
    private readonly TimeSpan interval;
    private readonly ILogger logger;

    internal NatsAckHeartbeat(TimeSpan ackWait, ILogger logger)
    {
        // A message has been running for at most two intervals when it is first extended, which leaves one spare.
        interval = ackWait / 3;
        timer = new PeriodicTimer(interval);
        this.logger = logger;
        _ = RunAsync();
    }

    /// <summary>
    /// Keeps <paramref name="msg"/> alive until the result is disposed or <paramref name="limit"/> has passed.
    /// </summary>
    /// <param name="msg">The message being handled.</param>
    /// <param name="limit">Longest time to keep it alive.</param>
    internal IDisposable Track(INatsJSMsg<byte[]> msg, TimeSpan limit)
    {
        var entry = new Entry(this, msg, limit);
        running.TryAdd(entry, 0);
        return entry;
    }

    /// <summary>Stops the timer.</summary>
    public void Dispose() => timer.Dispose();

    private async Task RunAsync()
    {
        while (await timer.WaitForNextTickAsync().ConfigureAwait(false))
        {
            try
            {
                foreach (var (entry, _) in running)
                    await BeatAsync(entry).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Most likely disconnected, so the other messages would fail too. Try again next tick.
                logger.LogWarning(ex, "Could not extend the ack deadline of running messages");
            }
        }
    }

    private ValueTask BeatAsync(Entry entry)
    {
        if (Stopwatch.GetElapsedTime(entry.StartedAt) >= entry.Limit)
        {
            entry.Dispose();
            logger.LogWarning(
                "Handler for {Subject} is still running after {HeartbeatFor}; no longer extending its ack deadline, so the message will be redelivered",
                entry.Msg.Subject, entry.Limit);
            return default;
        }

        if (Stopwatch.GetElapsedTime(entry.ExtendedAt) < interval)
            return default;

        entry.ExtendedAt = Stopwatch.GetTimestamp();
        return entry.Msg.AckProgressAsync(new AckOpts { DoubleAck = false });
    }

    private sealed class Entry(NatsAckHeartbeat owner, INatsJSMsg<byte[]> msg, TimeSpan limit) : IDisposable
    {
        internal INatsJSMsg<byte[]> Msg => msg;

        internal TimeSpan Limit => limit;

        internal long StartedAt { get; } = Stopwatch.GetTimestamp();

        internal long ExtendedAt { get; set; } = Stopwatch.GetTimestamp();

        public void Dispose() => owner.running.TryRemove(this, out _);
    }
}
