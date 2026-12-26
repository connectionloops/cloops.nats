using Microsoft.Extensions.Logging;
using NATS.Client.Core;

namespace CLOOPS.NATS;

/// <content>Connection lifecycle logging.</content>
public partial class CloopsNatsClient
{
    /// <summary>
    /// Logs the connection lifecycle events. These are the signals that explain a
    /// <c>NatsJSPublishNoResponseException</c> or a stalled consumer after the fact, and NATS.Net does not
    /// log them itself.
    /// </summary>
    private static void SubscribeConnectionEventLogging(INatsConnection connection, ILogger logger)
    {
        connection.ConnectionOpened += (_, e) => Log(() =>
            logger.LogInformation("NATS connection opened to server {NatsServer}: {Message}", ServerName(connection), e.Message));

        connection.ConnectionDisconnected += (_, e) => Log(() =>
            logger.LogWarning("NATS connection disconnected from server {NatsServer}: {Message}", ServerName(connection), e.Message));

        connection.ReconnectFailed += (_, e) => Log(() =>
            logger.LogWarning("NATS reconnect attempt failed (last server {NatsServer}): {Message}", ServerName(connection), e.Message));

        connection.MessageDropped += (_, e) => Log(() =>
            logger.LogWarning("NATS message dropped on subject {Subject} with {Pending} pending messages (server {NatsServer}); the subscription's pending channel is full", e.Subject, e.Pending, ServerName(connection)));

        connection.LameDuckModeActivated += (_, e) => Log(() =>
            logger.LogWarning("NATS server {NatsServer} at {Uri} entered lame duck mode; expect a reconnect", ServerName(connection), e.Uri));

        static string ServerName(INatsConnection connection)
            => connection.ServerInfo?.Name is { Length: > 0 } serverName ? serverName : "(unknown)";

        // NATS.Net raises every connection event from one pump; an exception escaping a handler ends that
        // pump and every later event, including the application's own subscriptions, is lost for the life
        // of the connection. A faulty or already-disposed logger provider must not have that blast radius.
        static ValueTask Log(Action log)
        {
            try
            {
                log();
            }
            catch
            {
                // Logging is best effort.
            }

            return default;
        }
    }
}
