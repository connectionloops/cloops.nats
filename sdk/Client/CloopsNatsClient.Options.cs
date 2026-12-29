using System.Threading.Channels;
using CLOOPS.NATS.Serialization;
using NATS.Client.Core;

namespace CLOOPS.NATS;

/// <content>Connection options.</content>
public partial class CloopsNatsClient
{
    /// <summary>
    /// Builds the <see cref="NatsOpts"/> for a connection: the values the client has always used, overlaid
    /// with whatever <paramref name="options"/> sets, with <see cref="CloopsNatsClientOptions.Configure"/>
    /// applied last.
    /// </summary>
    internal static NatsOpts BuildNatsOpts(string url, string name, string? creds, CloopsNatsClientOptions options)
    {
        ValidateTimeout(options.RequestTimeout, nameof(options.RequestTimeout));
        ValidateTimeout(options.CommandTimeout, nameof(options.CommandTimeout));
        ValidateTimeout(options.ConnectTimeout, nameof(options.ConnectTimeout));
        if (options.StartupRetry != TimeSpan.Zero)
            ValidateTimeout(options.StartupRetry, nameof(options.StartupRetry));
        ArgumentOutOfRangeException.ThrowIfNegative(options.MaxRetryAttempts, $"{nameof(CloopsNatsClientOptions)}.{nameof(options.MaxRetryAttempts)}");

        var opts = new NatsOpts
        {
            Name = name,
            Url = url,
            SerializerRegistry = new CloopsSerializerRegistry(),
            SubPendingChannelFullMode = BoundedChannelFullMode.Wait,
            AuthOpts = new NatsAuthOpts { Creds = creds },
        };

        // Only override what the caller set, so an unset property keeps the NATS.Net default.
        if (options.RequestTimeout is { } requestTimeout)
        {
            opts = opts with { RequestTimeout = requestTimeout };
        }

        if (options.CommandTimeout is { } commandTimeout)
        {
            opts = opts with { CommandTimeout = commandTimeout };
        }

        if (options.ConnectTimeout is { } connectTimeout)
        {
            opts = opts with { ConnectTimeout = connectTimeout };
        }

        if (options.IgnoreAuthErrorAbort is { } ignoreAuthErrorAbort)
        {
            opts = opts with { IgnoreAuthErrorAbort = ignoreAuthErrorAbort };
        }

        if (options.LoggerFactory is { } loggerFactory)
        {
            opts = opts with { LoggerFactory = loggerFactory };
        }

        // Escape hatch runs last so it can see, and override, everything above.
        opts = options.Configure?.Invoke(opts) ?? opts;

        return opts;

        static void ValidateTimeout(TimeSpan? value, string propertyName)
        {
            if (value is not { } timeout || timeout == Timeout.InfiniteTimeSpan)
            {
                return;
            }

            if (timeout <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    $"{nameof(CloopsNatsClientOptions)}.{propertyName}",
                    timeout,
                    "Timeout must be greater than zero or Timeout.InfiniteTimeSpan.");
            }

            // NATS.Net hands these to CancelAfter and timers, which take at most int.MaxValue milliseconds.
            if (timeout.TotalMilliseconds > int.MaxValue)
            {
                throw new ArgumentOutOfRangeException(
                    $"{nameof(CloopsNatsClientOptions)}.{propertyName}",
                    timeout,
                    "Timeout must not exceed int.MaxValue milliseconds (about 24.8 days); use Timeout.InfiniteTimeSpan for no timeout.");
            }
        }
    }
}
