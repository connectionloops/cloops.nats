using System.Reflection;
using CLOOPS.NATS.Attributes;

namespace CLOOPS.NATS;

/// <content>Consumer discovery and startup.</content>
public partial class CloopsNatsClient
{
    /// <summary>
    /// Discovers and registers NATS consumer methods decorated with <see cref="NatsConsumerAttribute"/>.
    /// </summary>
    /// <param name="sp">Service provider used to resolve any dependencies required by consumer containing types.</param>
    /// <param name="ct">Cancellation token to abort discovery/registration.</param>
    /// <param name="assemblyNameFilters">Optional assembly simple names or prefixes (case-insensitive). When supplied, only assemblies whose simple name equals or starts with one of the filters are scanned.</param>
    /// <param name="throwOnDuplicate">If true, the process fails fast if a duplicate consumer subject is found.</param>
    /// <remarks>
    /// <para>Performance considerations: The method limits reflection cost by (1) filtering assemblies early, (2) using <see cref="MemberInfo.IsDefined(System.Type,bool)"/> for a fast attribute existence check before instantiation, (3) restricting method lookup to <c>DeclaredOnly</c> to avoid inherited duplication, and (4) gracefully handling partial type load failures.</para>
    /// <para>Idempotency: Repeated calls will create additional subscriptions; typically call once during startup.</para>
    /// <para>Any <see cref="INatsDynamicConsumerSource"/> registered in <paramref name="sp"/> is queried as well.</para>
    /// </remarks>
    public Task MapConsumers(IServiceProvider sp, CancellationToken ct = default, string[]? assemblyNameFilters = null, bool throwOnDuplicate = true)
        => MapConsumers(sp, ct, assemblyNameFilters, throwOnDuplicate, dynamicConsumers: null);

    /// <inheritdoc />
    public async Task MapConsumers(IServiceProvider sp, CancellationToken ct, string[]? assemblyNameFilters, bool throwOnDuplicate, IEnumerable<NatsDynamicConsumer>? dynamicConsumers)
    {
        var consumerIdToSubscriptionProcessor = await BuildSubscriptionProcessors(sp, assemblyNameFilters, throwOnDuplicate, dynamicConsumers, ct).ConfigureAwait(false);

        var registrationTasks = new List<Task>(consumerIdToSubscriptionProcessor.Count);
        foreach (var sub in consumerIdToSubscriptionProcessor.Values)
        {
            registrationTasks.Add(sub.Setup(ct));
        }

        // Await all registration tasks
        if (registrationTasks.Count > 0)
        {
            await Task.WhenAll(registrationTasks).ConfigureAwait(false);
            await FlushAsync().ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits, briefly, until the server has processed the acks and replies sent so far.
    /// </summary>
    private async Task FlushAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        try
        {
            await PingAsync(timeout.Token).AsTask().WaitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (Exception)
        {
            // Not connected: unconfirmed acks are redelivered, which handlers must tolerate anyway.
        }
    }

    /// <summary>
    /// Discovers consumers (attribute decorated and runtime supplied) and builds one
    /// <see cref="NatsSubscriptionProcessor"/> per consumer id, without starting them.
    /// </summary>
    /// <remarks>
    /// The processor map is deliberately built once for <b>all</b> scanned assemblies: a consumer id
    /// shared by two assemblies must resolve to a single processor, otherwise two processors would
    /// attach to the same JetStream consumer.
    /// </remarks>
    internal async Task<Dictionary<string, NatsSubscriptionProcessor>> BuildSubscriptionProcessors(
        IServiceProvider sp,
        string[]? assemblyNameFilters,
        bool throwOnDuplicate,
        IEnumerable<NatsDynamicConsumer>? dynamicConsumers,
        CancellationToken ct)
    {
        // Choose target assemblies (filter if provided)
        var allAssemblies = AppDomain.CurrentDomain.GetAssemblies();
        var targetAssemblies = (assemblyNameFilters != null && assemblyNameFilters.Length > 0)
            ? allAssemblies.Where(a =>
                {
                    var name = a.GetName().Name ?? string.Empty;
                    return assemblyNameFilters.Any(f =>
                        name.Equals(f, StringComparison.OrdinalIgnoreCase) ||
                        name.StartsWith(f, StringComparison.OrdinalIgnoreCase));
                })
                .ToArray()
            : allAssemblies;

        var subjectSet = new HashSet<string>();

        // one nats subscription processor per consumer id (for all subjects it represents),
        // shared across every scanned assembly and across runtime supplied consumers
        Dictionary<string, NatsSubscriptionProcessor> consumerIdToSubscriptionProcessor = new();

        foreach (var assembly in targetAssemblies)
        {
            IEnumerable<Type> types;
            try
            {
                types = assembly.GetTypes();
            }
            catch (ReflectionTypeLoadException ex)
            {
                types = ex.Types.Where(t => t != null)!; // Skip types that failed to load
            }

            foreach (var type in types)
            {
                // Restrict binding flags to declared methods only to avoid scanning inherited base methods repeatedly
                var methods = type.GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
                foreach (var method in methods)
                {
                    if (!method.IsDefined(typeof(NatsConsumerAttribute), inherit: false))
                        continue; // quick filter without creating the attribute instance

                    var consumerAttr = method.GetCustomAttribute<NatsConsumerAttribute>();
                    if (consumerAttr == null)
                        continue; // safety

                    if (subjectSet.Contains(consumerAttr.Subject) && throwOnDuplicate)
                    {
                        Environment.FailFast($"Duplicate consumer found for subject {consumerAttr.Subject} in {assembly.GetName().Name}. Please make sure you have only one consumer per subject.");
                    }

                    subjectSet.Add(consumerAttr.Subject);
                    AddSubjectToProcessor(sp, consumerIdToSubscriptionProcessor, consumerAttr, type, method);
                }
            }
        }

        // Runtime supplied consumers go through the exact same registration path
        var runtimeConsumers = await ResolveDynamicConsumers(sp, dynamicConsumers, ct).ConfigureAwait(false);
        foreach (var dynamicConsumer in runtimeConsumers)
        {
            if (subjectSet.Contains(dynamicConsumer.Subject))
            {
                if (throwOnDuplicate)
                {
                    // Runtime registrations come from application code while the host is starting,
                    // so throw (and let the lifecycle service report it) instead of FailFast-ing.
                    throw new InvalidOperationException(
                        $"Duplicate consumer found for subject {dynamicConsumer.Subject} supplied as a dynamic consumer. Please make sure you have only one consumer per subject.");
                }

                continue; // duplicate ignored
            }

            subjectSet.Add(dynamicConsumer.Subject);
            AddSubjectToProcessor(sp, consumerIdToSubscriptionProcessor, dynamicConsumer.Attribute, dynamicConsumer.HandlerType, dynamicConsumer.HandlerMethod);
        }

        return consumerIdToSubscriptionProcessor;
    }

    /// <summary>
    /// Gets (or creates) the processor owning <paramref name="consumerAttr"/>'s consumer id and binds the subject to it.
    /// </summary>
    private void AddSubjectToProcessor(
        IServiceProvider sp,
        Dictionary<string, NatsSubscriptionProcessor> consumerIdToSubscriptionProcessor,
        NatsConsumerAttribute consumerAttr,
        Type handlerClassType,
        MethodInfo handlerMethod)
    {
        // Create subscription processor and queue setup task
        consumerIdToSubscriptionProcessor.TryGetValue(consumerAttr.ConsumerId, out var sub);
        if (sub == null)
        {
            sub = new NatsSubscriptionProcessor(sp, this, consumerAttr.ConsumerId, _IsDurable: consumerAttr.IsDurable);
            consumerIdToSubscriptionProcessor.Add(consumerAttr.ConsumerId, sub);
        }
        sub.AddSubject(consumerAttr.Subject, consumerAttr, handlerClassType, handlerMethod);
    }
}
