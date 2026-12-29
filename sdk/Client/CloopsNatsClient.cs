using CLOOPS.NATS.Locking;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.KeyValueStore;
using NATS.Net;

namespace CLOOPS.NATS;

/// <summary>
/// Cloops NATS Client. Use this to connect to NATS
/// Implements same interface as official NATS Client
/// More Info: https://nats-io.github.io/nats.net/documentation/intro.html?tabs=core-nats
/// </summary>
public partial class CloopsNatsClient : ICloopsNatsClient
{
    /// <inheritdoc />
    public INatsConnection Connection { get; }

    /// <summary>
    /// Default JS context. Its <c>PublishAsync</c> retries, see <see cref="CloopsNatsClientOptions.MaxRetryAttempts"/>.
    /// </summary>
    public INatsJSContext JsContext { get; }

    /// <summary>
    /// A context that never retries, for the SDK's own writes, which have their own limits, and for KV.
    /// </summary>
    internal INatsJSContext SingleAttemptJsContext { get; }

    /// <summary>
    /// Default KV context
    /// </summary>
    public INatsKVContext KvContext { get; }

    internal KvDistributedLock? Locker { get; set; }

    /// <summary>
    /// The connection options this client was built with. Never null: a client constructed without an
    /// options object reports <see cref="CloopsNatsClientOptions.Default"/>. Useful for logging the
    /// effective configuration at startup; the applied values are on <c>Connection.Opts</c>.
    /// </summary>
    public CloopsNatsClientOptions Options { get; }

    /// <summary>
    /// Initializes a new instance of the <see cref="CloopsNatsClient"/> class with NATS.Net default
    /// timeouts and no logging. See <see cref="CloopsNatsClient(string, string, string?, CloopsNatsClientOptions?)"/>
    /// to configure timeouts and logging.
    /// </summary>
    /// <param name="url">NATS server URL to connect to. (default: nats://localhost:4222)</param>
    /// <param name="name">Client name. (default: NATS .NET Client)</param>
    /// <param name="creds">The content of the creds for NATS Connection</param>
    /// <remarks>
    /// <para>
    /// You can set more than one server as seed servers in a comma-separated list in the <paramref name="url"/>.
    /// The client will randomly select a server from the list to connect.
    /// </para>
    /// <para>
    /// User-password or token authentication can be set in the <paramref name="url"/>.
    /// For example, <c>nats://derek:s3cr3t@localhost:4222</c> or <c>nats://token@localhost:4222</c>.
    /// You should URL-encode the username and password or token if they contain special characters.
    /// </para>
    /// <para>
    /// If multiple servers are specified and user-password or token authentication is used in the <paramref name="url"/>,
    /// only the credentials in the first server URL will be used; credentials in the remaining server
    /// URLs will be ignored.
    /// </para>
    /// </remarks>
    public CloopsNatsClient(
        string url = "nats://dev.nats.cloops.in:4222",
        string name = "CLOOPS NATS .NET Client",
        string? creds = null)
        : this(url, name, creds, options: null)
    {
    }

    /// <summary>
    /// Initializes a new instance of the <see cref="CloopsNatsClient"/> class with explicit connection options.
    /// </summary>
    /// <param name="url">NATS server URL to connect to, see <see cref="CloopsNatsClient(string, string, string?)"/> for the accepted forms.</param>
    /// <param name="name">Client name as reported to the server.</param>
    /// <param name="creds">The content of the creds for NATS Connection, or null.</param>
    /// <param name="options">
    /// Timeouts, logging and an escape hatch for any other <see cref="NatsOpts"/> value. Null, or an
    /// options object with nothing set, gives exactly the behaviour of the three argument constructor.
    /// </param>
    /// <remarks>
    /// <para>
    /// This is a separate overload rather than an optional parameter on the three argument constructor on
    /// purpose: C# binds optional arguments at the call site, so adding one would remove the three argument
    /// member reference and break already-compiled callers at runtime.
    /// </para>
    /// <para>
    /// When <see cref="CloopsNatsClientOptions.LoggerFactory"/> is set it is handed to NATS.Net (making its
    /// internal reconnect, ping and retry diagnostics visible) and, unless
    /// <see cref="CloopsNatsClientOptions.LogConnectionEvents"/> is false, the connection lifecycle events are
    /// logged under the <see cref="CloopsNatsClient"/> category.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentOutOfRangeException">A timeout is zero or negative (other than <see cref="Timeout.InfiniteTimeSpan"/>), or exceeds <see cref="int.MaxValue"/> milliseconds, or <see cref="CloopsNatsClientOptions.MaxRetryAttempts"/> is negative.</exception>
    public CloopsNatsClient(
        string url,
        string name,
        string? creds,
        CloopsNatsClientOptions? options)
    {
        Options = options ?? CloopsNatsClientOptions.Default;

        var opts = BuildNatsOpts(url, name, creds, Options);
        Connection = new NatsConnection(opts);
        SingleAttemptJsContext = Connection.CreateJetStreamContext();
        JsContext = CreateJetStreamContext();
        KvContext = Connection.CreateKeyValueStoreContext();

        // Decide from the final NatsOpts rather than the options object, so a LoggerFactory supplied through
        // Configure gets the same lifecycle logging as one supplied through LoggerFactory.
        if (Options.LogConnectionEvents && opts.LoggerFactory is not NullLoggerFactory)
        {
            SubscribeConnectionEventLogging(Connection, opts.LoggerFactory.CreateLogger<CloopsNatsClient>());
        }
    }

    /// <inheritdoc />
    public async ValueTask DisposeAsync()
    {
        await disposing.CancelAsync().ConfigureAwait(false); // ends a start that is still waiting for NATS
        await Connection.DisposeAsync().ConfigureAwait(false);
    }
}
