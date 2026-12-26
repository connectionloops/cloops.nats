using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace CLOOPS.NATS;

/// <content>Runtime consumer discovery.</content>
public partial class CloopsNatsClient
{
    /// <summary>
    /// Default per-source budget for <see cref="INatsDynamicConsumerSource.GetConsumersAsync"/>, in seconds.
    /// </summary>
    /// <remarks>
    /// Discovery runs after the connection is up and is normally a single JetStream metadata round trip
    /// (sub-second on a healthy cluster), so 30s is generous by an order of magnitude while still bounding
    /// a hang well inside a typical Kubernetes startup budget. Override with
    /// <c>NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS</c>; <c>0</c> or a negative value disables the
    /// timeout (not recommended - a hanging source blocks every consumer, including attribute declared ones).
    /// </remarks>
    internal const int DefaultDynamicConsumerDiscoveryTimeoutSeconds = 30;

    /// <summary>
    /// Resolves the discovery timeout from <c>NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS</c>.
    /// </summary>
    internal static TimeSpan GetDynamicConsumerDiscoveryTimeout()
    {
        var seconds = int.TryParse(Environment.GetEnvironmentVariable("NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS"), out int configured)
            ? configured
            : DefaultDynamicConsumerDiscoveryTimeoutSeconds;

        return seconds <= 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Merges the explicitly supplied runtime consumers with everything the registered
    /// <see cref="INatsDynamicConsumerSource"/> implementations return.
    /// </summary>
    /// <remarks>
    /// Every source is given a bounded budget. Subscriptions are only started once discovery finishes, so
    /// a source that never returns would otherwise stall <b>all</b> consumers - including attribute declared
    /// ones - while the host stays healthy and ready but consumes nothing. Expiry is therefore a loud
    /// <see cref="TimeoutException"/>, not a warning.
    /// </remarks>
    private static async Task<List<NatsDynamicConsumer>> ResolveDynamicConsumers(
        IServiceProvider sp,
        IEnumerable<NatsDynamicConsumer>? dynamicConsumers,
        CancellationToken ct)
    {
        var resolved = new List<NatsDynamicConsumer>();
        if (dynamicConsumers != null)
        {
            AddAll(resolved, dynamicConsumers, "the dynamicConsumers argument");
        }

        var logger = sp.GetService<ILogger<CloopsNatsClient>>();
        var sources = sp.GetServices<INatsDynamicConsumerSource>().ToArray();
        if (sources.Length == 0)
        {
            return resolved;
        }

        var timeout = GetDynamicConsumerDiscoveryTimeout();

        foreach (var source in sources)
        {
            var sourceName = source.GetType().FullName ?? source.GetType().Name;

            using var discoveryCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            if (timeout != Timeout.InfiniteTimeSpan)
            {
                // Ask the source to stop cooperatively...
                discoveryCts.CancelAfter(timeout);
            }

            var discovery = InvokeSourceAsync(source, discoveryCts.Token);

            if (timeout != Timeout.InfiniteTimeSpan)
            {
                // ...but do not depend on it obeying. Racing the call against the budget is what
                // actually bounds a source that ignores the token it was handed.
                using var budgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var budget = Task.Delay(timeout, budgetCts.Token);
                var finished = await Task.WhenAny(discovery, budget).ConfigureAwait(false);

                if (!ReferenceEquals(finished, discovery))
                {
                    // The host is shutting down; that is a cancellation, not a discovery timeout.
                    ct.ThrowIfCancellationRequested();

                    // A running Task cannot be stopped. Abandon it, but observe any later fault so it
                    // does not resurface as an unobserved task exception.
                    Forget(discovery);

                    logger?.LogCritical("Dynamic consumer source {Source} did not return within {DiscoveryTimeout} and did not honour its cancellation token; no NATS consumers were started", sourceName, timeout);
                    throw new TimeoutException(
                        $"Dynamic consumer source {sourceName} did not return within {timeout} and did not honour its cancellation token. Consumer startup is blocked until every source completes; keep discovery bounded or raise NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS.");
                }

                budgetCts.Cancel(); // release the timer
            }

            IReadOnlyCollection<NatsDynamicConsumer>? fromSource;
            try
            {
                fromSource = await discovery.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (discoveryCts.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                // The cooperative case: the source honoured the token and bailed out.
                logger?.LogCritical("Dynamic consumer source {Source} did not return within {DiscoveryTimeout}; no NATS consumers were started", sourceName, timeout);
                throw new TimeoutException(
                    $"Dynamic consumer source {sourceName} did not return within {timeout}. Consumer startup is blocked until every source completes; keep discovery bounded or raise NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS.");
            }

            if (fromSource == null)
            {
                throw new InvalidOperationException(
                    $"Dynamic consumer source {sourceName} returned null. Return an empty collection instead.");
            }

            logger?.LogInformation("Dynamic consumer source {Source} supplied {Count} NATS consumer(s)", source.GetType().Name, fromSource.Count);
            AddAll(resolved, fromSource, sourceName);
        }

        return resolved;

        // Calls the source, turning a synchronous throw into a faulted task so every failure is
        // observed through the same await.
        static Task<IReadOnlyCollection<NatsDynamicConsumer>> InvokeSourceAsync(INatsDynamicConsumerSource source, CancellationToken ct)
        {
            try
            {
                return source.GetConsumersAsync(ct).AsTask();
            }
            catch (Exception ex)
            {
                return Task.FromException<IReadOnlyCollection<NatsDynamicConsumer>>(ex);
            }
        }

        static void Forget(Task task) =>
            _ = task.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        static void AddAll(List<NatsDynamicConsumer> target, IEnumerable<NatsDynamicConsumer> items, string origin)
        {
            foreach (var item in items)
            {
                if (item is null)
                {
                    throw new InvalidOperationException($"A null NatsDynamicConsumer was supplied by {origin}.");
                }
                target.Add(item);
            }
        }
    }
}
