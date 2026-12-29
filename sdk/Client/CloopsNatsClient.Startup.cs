using System.Diagnostics;
using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace CLOOPS.NATS;

/// <content>Starting during an outage, and readiness.</content>
public partial class CloopsNatsClient
{
    private static readonly TimeSpan StartupFirstDelay = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan StartupMaxDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan StartupLogInterval = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource disposing = new();

    // One entry per MapConsumers call that has not ended; null until its consumers are known.
    private readonly Dictionary<object, IReadOnlyCollection<NatsSubscriptionProcessor>?> mappedConsumers = [];

    /// <inheritdoc />
    public ValueTask ConnectAsync()
        => Options.StartupRetry == TimeSpan.Zero ? Connection.ConnectAsync() : ConnectAsync(CancellationToken.None);

    /// <inheritdoc />
    public async ValueTask ConnectAsync(CancellationToken cancellationToken)
        => await RetryAtStartupAsync(
            "The connection to NATS",
            async token =>
            {
                await Connection.ConnectAsync().AsTask().WaitAsync(token).ConfigureAwait(false);
                return true;
            },
            Stopwatch.GetTimestamp(),
            logger: null,
            cancellationToken).ConfigureAwait(false);

    /// <inheritdoc />
    public NatsReadiness GetReadiness()
    {
        lock (mappedConsumers)
        {
            var stopped = mappedConsumers.Values.SelectMany(consumers => consumers ?? []).Where(consumer => !consumer.IsSubscribed).Select(consumer => consumer.RegisteredConsumerId).ToArray();
            var running = mappedConsumers.Count > 0 && stopped.Length == 0 && mappedConsumers.Values.All(consumers => consumers is not null);
            return new NatsReadiness(Connection.ConnectionState, running, stopped);
        }
    }

    /// <summary>
    /// Runs one step of the start. A failure that a short outage explains is retried for
    /// <see cref="CloopsNatsClientOptions.StartupRetry"/>; every other one is thrown at once.
    /// </summary>
    /// <param name="step">What is started, for the log.</param>
    /// <param name="run">The step.</param>
    /// <param name="startedAt">When the start began (a <see cref="Stopwatch"/> timestamp), so that its steps share the limit.</param>
    /// <param name="logger">Used when the client has no logger factory of its own.</param>
    /// <param name="ct">Ends the wait.</param>
    /// <param name="isTransient">Which failures to retry. Null means every one that an outage explains.</param>
    /// <param name="limitsAttempts">False when <paramref name="run"/> ignores its token, so that its errors are never taken for the end of the wait.</param>
    /// <exception cref="TimeoutException">The step did not end within the limit, and had not failed before.</exception>
    internal async Task<T> RetryAtStartupAsync<T>(
        string step,
        Func<CancellationToken, Task<T>> run,
        long startedAt,
        ILogger? logger,
        CancellationToken ct,
        Func<Exception, bool>? isTransient = null,
        bool limitsAttempts = true)
    {
        var limit = Options.StartupRetry;
        if (limit == TimeSpan.Zero)
            return await run(ct).ConfigureAwait(false);

        if (logger is null || Connection.Opts.LoggerFactory is not NullLoggerFactory)
            logger = Connection.Opts.LoggerFactory.CreateLogger<CloopsNatsClient>();
        isTransient ??= ex => TransientNatsErrors.IsTransient(ex, Connection.Opts);
        using var whole = CancellationTokenSource.CreateLinkedTokenSource(ct, disposing.Token);
        if (limit != Timeout.InfiniteTimeSpan && !Connection.Opts.RetryOnInitialConnect) // which asks NATS.Net to wait without a limit
        {
            var left = limit - Stopwatch.GetElapsedTime(startedAt);
            whole.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
        }

        Exception? last = null;
        long? warnedAt = null;
        var pausing = false;
        try
        {
            for (var attempt = 1; ; attempt++)
            {
                try
                {
                    var result = await run(whole.Token).ConfigureAwait(false);
                    if (last is not null)
                        logger.LogInformation("{Step} is available after {Attempts} attempts", step, attempt);
                    return result;
                }
                catch (Exception ex) when (!whole.IsCancellationRequested && isTransient(ex))
                {
                    last = ex;
                }

                var delay = RetryDelay.After(attempt, StartupFirstDelay, StartupMaxDelay);
                var warn = warnedAt is not { } at || Stopwatch.GetElapsedTime(at) >= StartupLogInterval;
                if (warn)
                    warnedAt = Stopwatch.GetTimestamp();
                logger.Log(warn ? LogLevel.Warning : LogLevel.Debug, last, "{Step} is not available yet, attempt {Attempt}. Trying again for up to {Limit}", step, attempt, limit);
                pausing = true;
                await Task.Delay(delay, whole.Token).ConfigureAwait(false);
                pausing = false;
            }
        }
        catch (OperationCanceledException ex) when (whole.IsCancellationRequested && (limitsAttempts || pausing))
        {
            ct.ThrowIfCancellationRequested();
            ObjectDisposedException.ThrowIf(disposing.IsCancellationRequested, this);
            if (last is not null)
                ExceptionDispatchInfo.Throw(last);
            throw new TimeoutException($"{step} was not available within {limit}.", ex);
        }
    }

    private void TrackConsumers(object call, IReadOnlyCollection<NatsSubscriptionProcessor>? consumers)
    {
        lock (mappedConsumers)
            mappedConsumers[call] = consumers;
    }

    private void ForgetConsumers(object call)
    {
        lock (mappedConsumers)
            mappedConsumers.Remove(call);
    }
}
