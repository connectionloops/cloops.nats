using System.Net.Sockets;
using System.Security.Authentication;
using NATS.Client.Core;
using NATS.Client.JetStream;
using NATS.Client.JetStream.Models;

namespace CLOOPS.NATS;

/// <summary>
/// Tells failures that a short outage causes from those that trying again cannot fix. Anything unknown counts
/// as permanent, so that a mistake is reported instead of retried.
/// </summary>
internal static class TransientNatsErrors
{
    /// <summary>
    /// True when the same call may succeed shortly. A cancellation counts as a timeout, so rule out the
    /// caller's own token first.
    /// </summary>
    /// <param name="error">What the call failed with.</param>
    /// <param name="opts">The connection's options. Rejected credentials are only temporary with <c>IgnoreAuthErrorAbort</c>.</param>
    internal static bool IsTransient(Exception error, NatsOpts opts) => error switch
    {
        NatsConnectionFailedException => false, // the client has given up and never reconnects
        NatsJSApiException api => IsTransient(api.Error),

        // No answer. Also what a subject without a stream gives, which cannot be told apart.
        NatsJSPublishNoResponseException or NatsJSApiNoResponseException or NatsJSTimeoutException or NatsJSConnectionException => true,
        NatsNoRespondersException or NatsNoReplyException or NatsTimeoutException => true,
        OperationCanceledException or TimeoutException or IOException or SocketException => true,

        // NATS.Net has no types for a failed first connection. The first has no cause attached.
        NatsException { Message: var message } when message.StartsWith("can not connect uris", StringComparison.Ordinal) => true,
        NatsException { Message: var message, InnerException: { } cause } when message.StartsWith("can not start to connect", StringComparison.Ordinal)
            => IsTransientHandshake(cause, opts),
        _ => false,
    };

    /// <summary>True when the server says that it cannot handle the request at the moment.</summary>
    internal static bool IsTransient(ApiError error) => error.ErrCode switch
    {
        10008 => true, // JetStream system temporarily unavailable
        10009 => true, // not the cluster leader
        10118 or 10119 => true, // stream or consumer is offline
        10163 => true, // expected last sequence per subject temporarily unavailable
        10167 => true, // too many requests
        _ => IsStoreClosed(error),
    };

    /// <summary>
    /// True when the server was shutting down while it stored a message, which may be there after the restart.
    /// The same code with another description means that a limit was reached.
    /// </summary>
    internal static bool IsStoreClosed(ApiError error) => error is { ErrCode: 10077, Description: "store is closed" };

    private static bool IsTransientHandshake(Exception cause, NatsOpts opts) => cause switch
    {
        NatsServerException { IsAuthError: true } => opts.IgnoreAuthErrorAbort,
        NatsServerException => true, // for example, too many connections
        NatsException { Message: "TLS authentication timed out" } => true,
        NatsException or AuthenticationException => false, // TLS or protocol setup
        _ => true,
    };
}
