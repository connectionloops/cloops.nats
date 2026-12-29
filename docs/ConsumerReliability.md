# Consumer reliability: retries, long handlers, shutdown, metrics and tracing

Everything here is optional or automatic. A consumer that sets none of the options below acks, naks and redelivers exactly as in 2.0.

## Retries

```csharp
[NatsConsumer("orders.created", "orders-worker", MaxAttempts = 5, RetryBackoff = "1s,5s,30s")]
public async Task<NatsAck> Handle(NatsMsg<Order> msg, CancellationToken ct = default)
{
    await Process(msg.Data!, ct);
    return new NatsAck(true);
}
```

`NatsDynamicConsumer` has the same properties. They need a durable consumer; setting them on a core subscription fails at startup, as does an invalid duration (units: `ms`, `s`, `m`, `h`).

When the handler throws, or returns `new NatsAck(false)` without a `NakDelay`:

| Option | Effect |
| --- | --- |
| `RetryBackoff` | The message is nak'd with the delay for that attempt; the last value repeats |
| `MaxAttempts` | On that attempt the message is terminated and logged at `Error`. It is not delivered again; set [`DeadLetter`](./DeadLetters.md) to keep it |
| neither | A throw waits for the consumer's `AckWait`; a nak is redelivered at once |

- These always win over the policy: an interceptor's reject, any ack from an exception handler, and a handler's own `NakDelay` or terminate.
- Attempts are the server's delivery count. A run cut short by a crash, or by the end of the drain period, counts too, so allow for one or two extra. Messages that never started do not count (see [below](#one-message-per-free-worker)).
- The consumer's `MaxDeliver` still applies. Keep it above `MaxAttempts`, or the server gives up first without the error log.

## Handlers slower than AckWait

By default a handler that outlives the consumer's `AckWait` is redelivered while it is still running. Set `HeartbeatFor` to prevent that:

```csharp
[NatsConsumer("reports.build", "report-builder", HeartbeatFor = "10m")]
```

While the handler runs, the SDK tells the server that work is in progress, about every third of `AckWait`. A handler that finishes sooner sends nothing, and one timer serves the whole consumer.

It is opt-in, and limited to the time you give, because a heartbeat also keeps the message of a **hung** handler away from every other instance. After the limit the SDK logs a warning and the message is redelivered after `AckWait`. The handler itself is not cancelled.

## One message per free worker

A consumer normally reads ahead of its workers. With `HeartbeatFor`, `MaxAttempts` or `DeadLetter` it only asks the server for as many messages as it has free workers (`NATS_CONSUMER_MAX_DOP`). No message then waits in memory past its `AckWait`, or uses up an attempt without having run.

The price is a round trip per batch. With handlers that do nothing, throughput on a local server fell by almost half; with 5 ms handlers, by about 15%. Expect more with a distant server and very fast handlers. Other consumers are not affected.

## When the connection drops

The client reconnects by itself and consumers resume, usually within a second for consumers that pull per free worker and within about 30 seconds for those that read ahead, as in 2.0. The latter notice a lost request only after two missed heartbeats, which come every 15 seconds. Do not lower `IdleHeartbeat` in `DefaultConsumeOpts` to speed this up: if every worker is busy for longer than two heartbeats, the client asks for more and more messages, and acks and replies on the whole connection can time out.

Messages that already reached the client are still handled. A message or ack that was on the wire is lost with the connection and the message is redelivered after `AckWait`, so keep handlers idempotent. With `MaxDeliver` = 1 on the server there is no redelivery: a message on the wire at that moment never runs.

## When a message is acked

Only when the handler, or an exception handler, returns an ack that says so. A handler that throws, is cancelled at shutdown or returns `null` leaves its message unacked, so it is redelivered after every `AckWait`, without end if neither `MaxDeliver` nor `MaxAttempts` is set. These cases still end a message, so know them for data that must not be lost:

- A payload whose `Validate()` throws is terminated, with an error log. Set [`DeadLetter`](./DeadLetters.md) to keep it.
- When the server's `MaxDeliver` is reached, the message is never delivered again, and without `DeadLetter` nothing says so. Set `MaxAttempts` below it.
- A payload that cannot be deserialized is logged (without its content, see [Logs](#logs)) and redelivered until `MaxDeliver`. Without a `MaxDeliver` that is forever.
- The consumer's `AckPolicy` must be `Explicit`. `None` and `All` confirm messages whose handler failed; the SDK logs an error at startup.
- Core subscriptions have no acks: a message whose handler fails is gone.

## Logs

The SDK writes no payloads and no header values to the log, because they can hold personal data. A message that cannot be read is logged with its subject, size, payload type, consumer id, stream sequence and delivery count. The text of the exception is replaced by its type and position, since it can repeat a part of the payload. Use the stream sequence to look the message up: `nats stream get <stream> <sequence>`.

Exceptions of your own code (handlers, `Validate()`, interceptors, exception handlers) and the reason an interceptor gives are logged as they are, so keep message content out of them.

## Graceful shutdown

When the token given to `MapConsumers` is cancelled:

1. The subscription stops taking new messages.
2. Running handlers continue with a live token for up to `NATS_DRAIN_TIMEOUT_SECONDS` (default 20). Core messages already received are processed in the same period.
3. JetStream messages that were read ahead but not started are nak'd at once, even while every worker is busy, so another instance gets them immediately.
4. When the period ends, handler tokens are cancelled. Unacked JetStream messages are redelivered after `AckWait`; core messages still queued are lost.
5. Acks are flushed and `MapConsumers` returns.

`MapConsumers` returns at most **5 seconds after the drain period** (25 seconds by default): 3 for cancelled handlers to return and for acks to be sent, 2 for the flush. This holds without a connection, and with a handler that ignores its token; the SDK then gives up on those acks and logs an error, and the messages are redelivered.

The .NET host stops waiting after 30 seconds (`HostOptions.ShutdownTimeout`), as does Kubernetes (`terminationGracePeriodSeconds`). Keep both above the drain period plus 5 seconds.

## Metrics

On the `NatsMetrics` meter, when `INatsMetricsService` is registered:

| Metric | Type | Labels |
| --- | --- | --- |
| `nats_sub_msg_process` (ms) | Histogram | `fn`, `status`, `retryable` |
| `nats_consumer_pending` | Gauge | `consumer` |
| `nats_consumer_in_flight` | Gauge | `consumer` |
| `nats_consumer_retries` | Counter | `consumer`, `fn` |
| `nats_consumer_terminations` | Counter | `consumer`, `fn` |
| `nats_consumer_dead_letters` | Counter | `consumer`, `fn` |

`nats_consumer_pending` is the lag reported with the last message received, so it does not move while a consumer receives nothing. No label contains a message's subject or any payload value.

## Tracing

NATS.Net has one `ActivitySource`, named `NATS.Net` (`NatsTelemetry.SourceName`). It adds the trace context to published messages and creates the `publish` and `receive` spans. The SDK runs each handler in a `<consumer subject> process` span from the same source, so the handler, its acks and anything it publishes belong to the publisher's trace:

```csharp
services.AddOpenTelemetry().WithTracing(t => t.AddSource("NATS.Net"));
```

Interceptors run before that span starts. Without a listener, no spans or trace headers are created.
