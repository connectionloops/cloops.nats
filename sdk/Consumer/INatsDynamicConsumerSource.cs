using CLOOPS.NATS.Attributes;
using Microsoft.Extensions.DependencyInjection;

namespace CLOOPS.NATS;

/// <summary>
/// Supplies NATS consumers that are only known at runtime.
/// </summary>
/// <remarks>
/// <para>
/// Register an implementation with
/// <see cref="NatsDynamicConsumerServiceCollectionExtensions.AddNatsDynamicConsumerSource{TSource}"/>
/// before the host starts. All registered sources are resolved and awaited once, at the start of
/// <see cref="ICloopsNatsClient.MapConsumers(IServiceProvider,CancellationToken,string[],bool)"/>, and their consumers are registered alongside the
/// ones discovered from <see cref="NatsConsumerAttribute"/>.
/// </para>
/// <para>
/// The call is asynchronous so an implementation can query NATS (for example, list the durable
/// consumers that currently exist on a stream) before deciding what to bind. It runs while the
/// host is starting and <b>before any subscription is opened</b>, so a source that hangs stalls every
/// consumer - including attribute declared ones - while the host still reports healthy. Each source is
/// therefore given a bounded budget (30s by default, see
/// <c>NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS</c>); exceeding it throws a
/// <see cref="TimeoutException"/>. Honour the supplied <see cref="CancellationToken"/>.
/// </para>
/// <para>
/// Sources are resolved as singletons, in registration order, at <c>MapConsumers</c> time. Like
/// interceptors and exception handlers, they cannot depend on scoped services; inject
/// <see cref="IServiceProvider"/> and create a scope if you need one.
/// </para>
/// </remarks>
public interface INatsDynamicConsumerSource
{
    /// <summary>
    /// Returns the consumers to register. Return an empty collection to register nothing.
    /// </summary>
    /// <param name="ct">Cancellation token.</param>
    ValueTask<IReadOnlyCollection<NatsDynamicConsumer>> GetConsumersAsync(CancellationToken ct = default);
}

/// <summary>
/// Registers runtime NATS consumer sources with dependency injection.
/// </summary>
public static class NatsDynamicConsumerServiceCollectionExtensions
{
    /// <summary>
    /// Adds a runtime NATS consumer source. Sources are queried in registration order when
    /// consumers are mapped.
    /// </summary>
    /// <typeparam name="TSource">Source implementation type.</typeparam>
    /// <param name="services">Service collection.</param>
    /// <returns>The same service collection for chaining.</returns>
    public static IServiceCollection AddNatsDynamicConsumerSource<TSource>(this IServiceCollection services)
        where TSource : class, INatsDynamicConsumerSource
    {
        services.AddSingleton<INatsDynamicConsumerSource, TSource>();
        return services;
    }
}
