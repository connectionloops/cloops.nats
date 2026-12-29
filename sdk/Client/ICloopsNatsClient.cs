using CLOOPS.NATS.Attributes;
using CLOOPS.NATS.Locking;
using Microsoft.Extensions.DependencyInjection;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;

namespace CLOOPS.NATS;

/// <summary>
/// Interface for Cloops Nats Client
/// </summary>
public interface ICloopsNatsClient : INatsClient
{
    /// <summary>
    /// Default JS context
    /// </summary>
    public INatsJSContext JsContext { get; }

    /// <summary>
    /// Connects, and stops waiting when <paramref name="cancellationToken"/> is cancelled. Retries for
    /// <see cref="CloopsNatsClientOptions.StartupRetry"/>.
    /// </summary>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="TimeoutException">No answer within <see cref="CloopsNatsClientOptions.StartupRetry"/>. When the server could not be reached, the exception is NATS.Net's.</exception>
    public ValueTask ConnectAsync(CancellationToken cancellationToken)
        => new(ConnectAsync().AsTask().WaitAsync(cancellationToken)); // default, so existing implementations keep compiling

    /// <summary>
    /// Reports whether the client is connected and its consumers are subscribed. It sends nothing to the server.
    /// </summary>
    public NatsReadiness GetReadiness()
        => throw new NotSupportedException($"{GetType().FullName} does not report readiness. Use CloopsNatsClient, or implement this member.");

    /// <summary>
    /// Creates a JetStream Context
    /// </summary>
    /// <returns></returns>
    public INatsJSContext CreateJetStreamContext();

    /// <summary>
    /// Creates a JetStream Context
    /// </summary>
    /// <param name="opts"></param>
    /// <returns></returns>
    public INatsJSContext CreateJetStreamContext(NatsJSOpts opts);

    /// <summary>
    /// Create a KV context
    /// </summary>
    /// <returns></returns>
    public INatsKVContext CreateKVContext();

    /// <summary>
    /// Create a KV context
    /// </summary>
    /// <param name="opts"></param>
    /// <returns></returns>
    public INatsKVContext CreateKVContext(NatsKVOpts opts);

    /// <summary>
    /// Scans loaded assemblies (optionally filtered by simple name) and registers all NATS consumers
    /// decorated with <see cref="NatsConsumerAttribute"/>.
    /// </summary>
    /// <param name="sp">Service provider.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="assemblyNameFilters">Optional assembly simple name filters (exact or prefix, case-insensitive). If omitted / empty, scans all loaded assemblies.</param>
    /// <param name="throwOnDuplicate">If true, the process fails fast if a duplicate consumer subject is found. If false, the duplicate is not reported here (see remarks).</param>
    /// <remarks>
    /// <para>
    /// <see cref="CloopsNatsClient"/> forwards this to the five argument overload, so any
    /// <see cref="INatsDynamicConsumerSource"/> registered in <paramref name="sp"/> is queried as well and
    /// runtime consumer registration needs no change at this call site. That is behaviour of the SDK's own
    /// client, not a guarantee of this interface - see below.
    /// </para>
    /// <para>
    /// <b>Implementers:</b> this is the member callers reach for, and the SDK cannot police it for you.
    /// A call that lands here runs none of the SDK's code, so if you implement
    /// <see cref="ICloopsNatsClient"/> yourself you must query <see cref="INatsDynamicConsumerSource"/> from
    /// <paramref name="sp"/> in <b>this</b> method - the default implementation of the five argument
    /// overload cannot do it for you. The correct pattern is the one <see cref="CloopsNatsClient"/> uses:
    /// <b>override the five argument overload too</b>, and forward this method to your override.
    /// Never forward this method into the five argument overload while relying on its default
    /// implementation: when there is nothing dynamic to register, that default forwards straight back
    /// to this method, and the two recurse until the stack overflows - even in an application that
    /// uses no dynamic consumers at all.
    /// </para>
    /// </remarks>
    public Task MapConsumers(IServiceProvider sp, CancellationToken ct = default, string[]? assemblyNameFilters = null, bool throwOnDuplicate = true);

    /// <summary>
    /// Same as <see cref="MapConsumers(IServiceProvider,CancellationToken,string[],bool)"/>, plus consumers
    /// supplied directly by the caller.
    /// </summary>
    /// <param name="sp">Service provider.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <param name="assemblyNameFilters">Optional assembly simple name filters (exact or prefix, case-insensitive). If omitted / empty, scans all loaded assemblies.</param>
    /// <param name="throwOnDuplicate">If true, a duplicate consumer subject is reported instead of being ignored.</param>
    /// <param name="dynamicConsumers">
    /// Consumers discovered at runtime, registered in addition to the attribute decorated ones and to
    /// anything the registered <see cref="INatsDynamicConsumerSource"/> implementations return.
    /// </param>
    /// <remarks>
    /// <para>
    /// This is a separate overload rather than an optional parameter on the four argument method on purpose:
    /// C# binds optional arguments at the call site, so adding one would remove the four argument member
    /// reference and break already-compiled callers at runtime.
    /// Most applications should register an <see cref="INatsDynamicConsumerSource"/> instead of calling this;
    /// it is here for callers that own the consumer lifecycle themselves.
    /// </para>
    /// <para>
    /// <b>Implementers:</b> the default implementation below cannot register runtime consumers, so it refuses
    /// as soon as there are any - whether passed in <paramref name="dynamicConsumers"/> or registered in
    /// <paramref name="sp"/> as an <see cref="INatsDynamicConsumerSource"/>. If you implement
    /// <see cref="ICloopsNatsClient"/> yourself and want runtime consumers to work, override <b>this</b>
    /// overload and honour both, then forward the four argument overload to it - the caveat on that member
    /// explains why doing so is on you rather than on the SDK.
    /// </para>
    /// </remarks>
    public Task MapConsumers(IServiceProvider sp, CancellationToken ct, string[]? assemblyNameFilters, bool throwOnDuplicate, IEnumerable<NatsDynamicConsumer>? dynamicConsumers)
    {
        // Default implementation so existing ICloopsNatsClient implementations keep compiling. It cannot
        // honour runtime consumers, so it refuses loudly rather than silently dropping them. Registered
        // sources count: they are the documented way to supply consumers, so ignoring them here would
        // reintroduce exactly the silent drop this guard exists to prevent.
        var hasExplicitConsumers = dynamicConsumers is not null && dynamicConsumers.Any();
        var hasRegisteredSources = sp.GetServices<INatsDynamicConsumerSource>().Any();

        if (hasExplicitConsumers || hasRegisteredSources)
        {
            throw new NotSupportedException(
                $"{GetType().FullName} does not implement dynamic NATS consumer registration, but " +
                (hasExplicitConsumers ? "consumers were supplied" : $"an {nameof(INatsDynamicConsumerSource)} is registered") +
                ". Use CloopsNatsClient, or override this overload.");
        }

        return MapConsumers(sp, ct, assemblyNameFilters, throwOnDuplicate);
    }

    /// <summary>
    /// Sets Up All the KV Stores
    /// </summary>
    /// <param name="ct">Cancellation token</param>
    /// <returns></returns>
    public Task SetupKVStoresAsync(CancellationToken ct = default);


    /// <summary>
    /// Tries to acquire a distributed lock for given key
    /// If lock is acquired, a lock handle is returned
    /// otherwise null: someone else holds it, or the timeout is zero or less and nothing was tried. When NATS does not answer, this keeps trying
    /// until the timeout and then throws the last error.
    /// </summary>
    /// <param name="key">key to get lock for</param>
    /// <param name="timeout">keep trying for this timeout. default: 750ms</param>
    /// <param name="ownerId">who are you. defaults to assembly plus host</param>
    /// <param name="ct">Cancellation token</param>
    /// <returns></returns>
    public Task<DistributedLockHandle?> AcquireDistributedLockAsync(string key, TimeSpan? timeout = null, string? ownerId = null, CancellationToken ct = default);
}
