# Riding out short NATS outages

A server restart, a lame duck shutdown or a leader change interrupts JetStream for some seconds. Two things help by default, without any change to the application: a failed JetStream publish is tried once more, and a start waits up to 2 minutes for NATS. Both can be adjusted:

```csharp
var client = new CloopsNatsClient(url, name, creds, new CloopsNatsClientOptions
{
    LoggerFactory = loggerFactory,             // without it, retries are not logged
    MaxRetryAttempts = 1,                      // JetStream publishes; the default, 0 turns it off
    StartupRetry = TimeSpan.FromMinutes(2),    // the default; zero turns it off, Timeout.InfiniteTimeSpan never gives up
    IgnoreAuthErrorAbort = true,               // keep reconnecting after rejected credentials; off by default
});
```

This is not a buffer. A message that cannot be published is the caller's to keep, for example in an outbox table.

## Publishing

`PublishAsync` on `client.JsContext`, and on contexts from `client.CreateJetStreamContext`, makes `MaxRetryAttempts` more attempts after a failure. Code that publishes through them, such as `StreamPublish` of the schema packages, needs no change.

| Failure | Stored? | Tried again |
| --- | --- | --- |
| No responders | No | Always |
| No confirmation, a lost connection, or a passing server error ("temporarily unavailable", "too many requests", "store is closed") | Possibly | Only with a `Nats-Msg-Id` |
| Any other answer, such as a reached limit or a wrong expected stream | No | Never |

**Give messages an id** (`MsgId`, the `Nats-Msg-Id` header in exactly this spelling, or `dedupeId` of `StreamPublish`) if a lost confirmation should be retried. The SDK never makes one up: a service that copies incoming headers to its own messages would pass it on, and the stream would drop those messages as duplicates.

- **What one retry covers:** a short interruption or a lost confirmation. A planned restart (lame duck mode) depends on the server version. From nats-server 2.14.10, JetStream works until the clients are disconnected, and a publish then waits for the reconnect. Up to 2.14.9, JetStream stops at once and stays away until the server is back, usually 10 seconds or more, and nearly every publish in that time fails with or without the retry. There, set a higher `MaxRetryAttempts`, or keep the message.
- **Time:** the pause is 125 to 250 ms, and doubles up to 5 seconds with more attempts. Without responders the default call takes no longer than before, because NATS.Net waits 250 ms before it reports that. Without a confirmation, each retry takes up to one more `RequestTimeout` (5 seconds by default) plus the pause, also when the connection is lost meanwhile.
- **Result:** the same as of a single attempt. When the server answered, that answer is returned, also a refusal, so check it with `EnsureSuccess()`. Otherwise NATS.Net's exception is thrown, usually `NatsJSPublishNoResponseException`; the message may then have been stored.
- **Duplicates:** when an earlier attempt may have been stored and a later one finds the message, that is taken for our own copy: `Duplicate = false`. A duplicate on the first attempt is reported as before.
- **Limit:** nothing is sent again later than 90 seconds after the call began, because a stream recognises a copy for 2 minutes by default. On a stream with a shorter `DuplicateWindow`, keep all attempts within it: with the defaults that is `RequestTimeout` plus a second.
- **Disconnected:** a publish that starts without a connection still waits for the reconnect without a limit. Pass a cancellation token to end it. A retry of a message that may be stored waits for `RequestTimeout` at most.
- **Never retried:** core NATS publishes and requests, because core NATS has no deduplication and a missing responder should fail fast. Also `TryPublishAsync`, `PublishConcurrentAsync`, KV and locks.
- **Pooled payloads:** a `NatsMemoryOwner<byte>`, or any other `IMemoryOwner<byte>`, is sent once, whatever the settings, because its memory goes back to the pool with the first attempt.
- Retry loops of your own around these calls multiply the attempts.

## Starting

`ConnectAsync`, `SetupKVStoresAsync` and `MapConsumers` each keep trying for `StartupRetry` when NATS or JetStream is not available yet. Then they fail as they would have at once: with NATS.Net's exception, or, for a consumer, by ending the process. A long outage therefore stays visible and Kubernetes restarts the pod.

- **Wrong settings fail at once:** a missing stream, consumer or bucket, an invalid consumer option, and rejected credentials unless `IgnoreAuthErrorAbort` is set.
- **Log:** a warning at the first failure and every 15 seconds, and one line on recovery. **When upgrading:** without a `LoggerFactory` in the client options, `ConnectAsync` and `SetupKVStoresAsync` now wait silently for up to 2 minutes, where they used to throw at once. Consumers also use the application's logger.
- **Shutdown:** **when upgrading**, change `ConnectAsync()` to `ConnectAsync(stoppingToken)`. Without a token, a host that is stopped while NATS is down waits for the connection attempt until its own shutdown timeout (30 seconds by default). Cancel the token **before** you dispose the client: disposing also ends the wait, but as an error, and ends the process if a consumer is still starting.
- **Dynamic consumers:** `StartupRetry` never interrupts an `INatsDynamicConsumerSource`. Only `NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS` limits how long it may take, and the time for the consumers starts after it. When a source fails with a passing NATS error within `StartupRetry`, it is asked again; every other error, and its time limit, fails at once.
- **`RetryOnInitialConnect`** of NATS.Net, set through `Configure`, waits without a limit as before, unless `StartupRetry` is zero, which leaves everything to NATS.Net.
- A consumer that fails after it has started ends the process, as before.

### Readiness

`client.GetReadiness()` tells whether the connection is open and every consumer is subscribed. It sends nothing to the server:

```csharp
app.MapGet("/ready", (ICloopsNatsClient nats) =>
    nats.GetReadiness() is { IsReady: true } ? Results.Ok() : Results.StatusCode(503));
```

- It is not ready until `MapConsumers` has been called and its consumers run, and again from the start of a shutdown. An application that never calls `MapConsumers` should look at `ConnectionState` only.
- It also turns not ready while the connection is lost. To keep serving HTTP then, use `ConsumersRunning` instead of `IsReady`.
- Do not use it for liveness: a restart does not help against an outage. The exception is `ConnectionState` `Failed`, from which the client never recovers.
- It does not notice that JetStream is down while the connection is open, nor a core subscription that the server refused for lack of permission.

## Rejected credentials

After two identical rejections in a row NATS.Net stops for good, even if the server accepts the credentials again a second later. The process then runs without NATS: JetStream consumers end it, but core subscriptions and publishers do not. `IgnoreAuthErrorAbort = true` keeps reconnecting. Rejections are logged as failed reconnects.

## Locks

`AcquireDistributedLockAsync` retries through an outage until its timeout (750 ms by default, so give a longer one to ride out a restart). If NATS still does not answer it throws. `null` means that someone else holds the lock, or that the timeout was zero or less: then the lock is not tried at all.

## Consumers

Running consumers reconnect by themselves, see [Consumer reliability](./ConsumerReliability.md#when-the-connection-drops).
