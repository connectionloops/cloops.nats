using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace CLOOPS.NATS;

/// <summary>
/// Optional connection settings for <see cref="CloopsNatsClient"/>.
/// </summary>
/// <remarks>
/// <para>
/// Every property is optional, and a client built without an options object uses the same defaults. A property
/// left <c>null</c> keeps the NATS.Net default. Two defaults go beyond NATS.Net: <see cref="MaxRetryAttempts"/>
/// and <see cref="StartupRetry"/>.
/// </para>
/// <para>
/// The timeouts matter most for services that publish to JetStream from request paths: a JetStream publish
/// waits for the server's acknowledgement for at most <see cref="RequestTimeout"/> (NATS.Net default: 5s)
/// and surfaces a miss as <c>NatsJSPublishNoResponseException</c>, even when the server did reply but the
/// process was too busy (thread-pool starvation, GC pause) to observe the reply in time.
/// </para>
/// </remarks>
public sealed class CloopsNatsClientOptions
{
    /// <summary>
    /// Maximum time to wait for a reply to a request, including JetStream publish acknowledgements.
    /// NATS.Net default: 5 seconds. Services publishing to JetStream from request paths should use 15-30 seconds.
    /// </summary>
    public TimeSpan? RequestTimeout { get; init; }

    /// <summary>
    /// Maximum time to wait for a protocol command (publish, subscribe, flush) to be written to the socket.
    /// NATS.Net default: 5 seconds.
    /// </summary>
    public TimeSpan? CommandTimeout { get; init; }

    /// <summary>
    /// Maximum time to wait for the TCP/TLS connection to be established. NATS.Net default: 2 seconds.
    /// </summary>
    public TimeSpan? ConnectTimeout { get; init; }

    /// <summary>
    /// Keep reconnecting when the server rejects the credentials. NATS.Net default: <c>false</c>, which stops the
    /// client for good after two identical rejections in a row, even if the server accepts them again later.
    /// Set it to <c>true</c> in services. Rejections are logged as <c>ReconnectFailed</c>.
    /// </summary>
    public bool? IgnoreAuthErrorAbort { get; init; }

    /// <summary>
    /// How often a JetStream <c>PublishAsync</c> is tried again after a failure, on <c>JsContext</c> and the contexts
    /// of <c>CreateJetStreamContext</c>. Default: 1. Zero turns it off.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Without responders nothing was stored, so any message is sent again. After a missing confirmation or a
    /// passing server error it may have been stored, so only a message with a <c>Nats-Msg-Id</c> (<c>MsgId</c>
    /// or header) is; no id is ever added. When the attempts run out, the call ends as a single attempt does.
    /// </para>
    /// <para>
    /// Core NATS publishes and requests are never retried: they have no deduplication, and a missing responder
    /// should fail fast. Neither are <c>TryPublishAsync</c>, <c>PublishConcurrentAsync</c>, KV and locks, nor a
    /// payload in pooled memory (<c>NatsMemoryOwner</c>), which is gone after the first attempt.
    /// </para>
    /// </remarks>
    public int MaxRetryAttempts { get; init; } = 1;

    /// <summary>
    /// How long <c>ConnectAsync</c>, <c>SetupKVStoresAsync</c> and the start of the consumers in
    /// <c>MapConsumers</c> each keep trying when NATS or JetStream is not available yet. Then they fail with the last error.
    /// Default: 2 minutes. <see cref="TimeSpan.Zero"/> fails on the first error,
    /// <see cref="Timeout.InfiniteTimeSpan"/> waits until cancelled. Wrong settings always fail at once: a missing
    /// stream or consumer, an invalid consumer option, or, without <see cref="IgnoreAuthErrorAbort"/>, rejected
    /// credentials. <c>RetryOnInitialConnect</c> of NATS.Net, set through <see cref="Configure"/>, waits without a limit. See <see cref="CloopsNatsClient.GetReadiness"/> for a readiness probe.
    /// </summary>
    public TimeSpan StartupRetry { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Logger factory handed to NATS.Net so its own connect, reconnect, ping and retry diagnostics become
    /// visible. NATS.Net default: <c>NullLoggerFactory</c>, which discards everything. Always set this in services.
    /// </summary>
    public ILoggerFactory? LoggerFactory { get; init; }

    /// <summary>
    /// When a logger factory is in effect, also log the connection lifecycle events
    /// (<c>ConnectionOpened</c>, <c>ConnectionDisconnected</c>, <c>ReconnectFailed</c>, <c>MessageDropped</c>,
    /// <c>LameDuckModeActivated</c>) under the <see cref="CloopsNatsClient"/> category. The final
    /// <see cref="NatsOpts.LoggerFactory"/> is what is checked, so this applies whether the factory comes from
    /// <see cref="LoggerFactory"/> or is supplied through <see cref="Configure"/>. Default: <c>true</c>.
    /// Set to <c>false</c> if the application subscribes to those events itself.
    /// </summary>
    public bool LogConnectionEvents { get; init; } = true;

    /// <summary>
    /// Escape hatch applied last: receives the fully built <see cref="NatsOpts"/> and returns the one to use.
    /// <see cref="NatsOpts"/> is an init-only record, so use a <c>with</c> expression:
    /// <c>Configure = o => o with { MaxReconnectRetry = 10 }</c>. Returning <c>null</c> keeps the options unchanged.
    /// </summary>
    public Func<NatsOpts, NatsOpts?>? Configure { get; init; }

    /// <summary>
    /// The options used when none are supplied: every property at its default.
    /// </summary>
    public static CloopsNatsClientOptions Default { get; } = new();
}
