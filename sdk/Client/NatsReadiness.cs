using NATS.Client.Core;

namespace CLOOPS.NATS;

/// <summary>Whether a client is connected and its consumers receive messages. For a readiness probe.</summary>
/// <param name="ConnectionState">State of the connection.</param>
/// <param name="ConsumersRunning">
/// True once <c>MapConsumers</c> was called and every consumer is subscribed. False again when one stops,
/// for example at shutdown. It says nothing about the connection.
/// </param>
/// <param name="ConsumersNotRunning">Ids of the known consumers that are not subscribed.</param>
public sealed record NatsReadiness(
    NatsConnectionState ConnectionState,
    bool ConsumersRunning,
    IReadOnlyList<string> ConsumersNotRunning)
{
    /// <summary>True when the connection is open and every consumer is subscribed.</summary>
    public bool IsReady => ConnectionState == NatsConnectionState.Open && ConsumersRunning;
}
