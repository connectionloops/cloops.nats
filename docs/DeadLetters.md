# Dead letters: keep messages that failed for good, and replay them

```csharp
[NatsConsumer("orders.created", "billing", MaxAttempts = 5, DeadLetter = "dlq.billing")]
```

Before the SDK terminates a message, it stores it on the `DeadLetter` subject and waits until the stream confirms. `NatsDynamicConsumer` has the same property. Startup fails for a core consumer, for a wildcard, and when the subject matches the one in the same attribute. Do not point it at a subject that another handler of the same consumer listens to; the SDK does not check that.

## Which messages become dead letters

| Ending | Error type in the dead letter |
| --- | --- |
| `MaxAttempts` used up, or the server's `MaxDeliver` reached | The exception, or `HandlerNak` |
| The payload cannot be deserialized, or its `Validate()` throws. At once, without retries | The exception |
| The handler returns a terminate | `HandlerTerminate` |
| An exception handler returns a terminate | The exception |
| An interceptor rejects without redelivery | `InterceptorReject` |
| An interceptor throws, and the attempts are used up | The exception |

Not dead letters: anything that is acked, including by an exception handler, and a message whose subject no handler matches. That one stays unacked, as before.

An exception handler's nak and a handler's own `NakDelay` still win over `MaxAttempts`, so they can retry past it until `MaxDeliver`.

## Set up the streams

| Where | Setting | Why |
| --- | --- | --- |
| Dead-letter stream | Captures `dlq.>`, retention `limits`, with a long `MaxAge` | With `interest` retention and no consumer, the server confirms a message and drops it |
| Dead-letter stream | No `MaxMsgsPerSubject` | All dead letters of a consumer share one subject, so older ones would be deleted |
| Dead-letter stream | `DuplicateWindow` longer than the consumer's `AckWait` and its last `RetryBackoff` (30 seconds without one) | A crash after storing, or a lost confirmation, stores the message twice; this drops the second one |
| Service credentials | May publish on the `DeadLetter` subject | Otherwise every store times out |
| Consumer | `MaxDeliver` -1, with `MaxAttempts` in code | See [below](#when-the-dead-letter-cannot-be-stored) |
| Original stream, for replays | One more subject: `replay.<stream>.>` | See [replay](#replay) |
| Consumer, for replays | One more filter subject: `replay.<stream>.<consumer>.*` | The same |

At startup the SDK looks up the stream, with the same permission it already uses to find the consumer's stream. If there is none it logs an error and keeps consuming, because nothing is lost in the meantime.

## When the dead letter cannot be stored

NATS is unreachable, the service may not publish, no stream captures the subject, the stream is full, the message is too large with the added headers (under 2 KB), or NATS.Net cannot parse its headers. Then the message is **not** terminated. The SDK logs `Critical` and asks for redelivery after the last `RetryBackoff` value (at least 5 seconds), or 30 seconds. The handler runs again on redelivery.

A worker waits at most 5 seconds for the store. If nothing answers, the SDK stops trying for 5 seconds, then tries with one message at a time, so healthy messages go on. The messages in between are logged as warnings. The last delivery before `MaxDeliver` is always tried.

**Waiting messages count towards `MaxAckPending`** (1000 by default). When that many wait, the server delivers nothing more to the consumer, healthy messages included, until some are due again. Fix the dead-letter stream before then, or raise the limit.

A message that is always too large, or has unreadable headers, repeats this until you raise the limit or delete it from its stream.

**Keep `MaxDeliver` at -1.** Otherwise the server can give up first. The SDK dead-letters on the last delivery, but if that one is lost in a crash or the store fails, there is no other. The message then only remains in its original stream, until that stream's limits remove it. The SDK warns about this at startup.

## What a dead letter contains

The payload, byte for byte, the original headers, and:

| Header | Value |
| --- | --- |
| `Cloops-Dlq-Subject`, `-Stream`, `-Sequence`, `-Timestamp` | Where the message was first published, and when (Unix ms) |
| `Cloops-Dlq-Consumer` | The consumer that failed |
| `Cloops-Dlq-Attempts` | Deliveries, counted from the last replay |
| `Cloops-Dlq-Time` | When it failed (UTC) |
| `Cloops-Dlq-Error-Type`, `-Error-Message` | The error, on one line, at most 512 characters |
| `Cloops-Dlq-Replays` | How often it was replayed. Absent before the first replay |

Original `Nats-*` headers are stored as `Cloops-Dlq-Original-Nats-*`, because the server would act on them again: a copied `Nats-Rollup` would purge the dead-letter stream. With tracing on, `traceparent` is that of the failed attempt. Header values are ASCII: other characters, also in the error message, become `?`. The payload is not affected.

There is no stack trace; it is in the log. The error message is the exception's own, so do not put secrets in exception messages. The payload is a full copy: give the dead-letter stream the same access rules as the original.

## Replay

```csharp
var queue = new NatsDeadLetterQueue(client, "dlq.billing");

await foreach (var letter in queue.ListAsync(ct))
    Console.WriteLine($"{letter.Sequence} {letter.Consumer} {letter.Attempts}x {letter.ErrorType}: {letter.ErrorMessage}");

if (await queue.GetAsync(42, ct) is { } one)                              // a sequence from the list
    await queue.ReplayAsync(one.Sequence, ct);
await queue.ReplayAllAsync(letter => letter.Consumer == "billing", ct);   // many
await queue.DeleteAsync(43, ct);                                          // give up on it
```

A dead letter is removed only after the original stream has stored its replay. Replaying it again returns `false`.

**Only the consumer that failed receives it.** The replay is published on `replay.<stream>.<consumer>.<id>`, not on the original subject, and the server's own filters do the rest. This holds for other SDK versions, other languages and core subscribers. The handler does not notice: it sees the original subject, payload and headers, plus the `Cloops-Dlq-*` ones.

Good to know:

- Without the [setup](#set-up-the-streams), a replay throws, says which subject to add, and sends nothing.
- A subject transform of the stream that would rename the replay is refused too. The SDK cannot see subject mappings of the NATS account: do not map `replay.>`.
- Each replay has its own subject, so replays do not replace each other in a stream with `MaxMsgsPerSubject`.
- Attempts start again at 1. If the replay fails again, it returns to the dead-letter queue with its first origin and `Replays` one higher. `ReplayAllAsync` handles only what was there when it started, so this cannot loop.
- A replay is a new message at the end of the stream, so it is out of order.
- A consumer without any filter receives every subject of its stream, so also the replays meant for others. The SDK acks those without running a handler. SDK versions before 2.2 do not run a handler either (unless one listens to `>`), but log an error and leave the message unacked. Other clients do process it: give them a filter.
- Replay after every instance of the service runs 2.2 or later. An older one does not know the replay subject and leaves the message for redelivery.
- Two replays of the same dead letter are stored once within the original stream's `DuplicateWindow` (2 minutes by default). Beyond it, a crash between storing and removing can replay twice.
- The caller needs to publish on `replay.<stream>.<consumer>.*`, and the JetStream API calls `STREAM.NAMES`, `STREAM.INFO`, `STREAM.MSG.GET` and `STREAM.MSG.DELETE` for the dead-letter stream, and `STREAM.INFO` and `CONSUMER.INFO` for the original one.

## Handle a message once

Delivery is at least once. A message can even succeed after its dead letter was stored, if the process crashed in between. Remember what you handled by an id that never changes:

```csharp
var id = msg.GetStableId(); // Nats-Msg-Id, else "stream:sequence:timestamp" of the original message
```

It is the same on every redelivery and replay. Save it in the same transaction as the work: a failed attempt rolls it back, so the replay runs; a finished one keeps it, so the replay is skipped. Make it unique per consumer. Publishers must not reuse a `Nats-Msg-Id` for a different message.

## Alert on it

A dead-letter queue nobody watches still loses messages. `nats_consumer_dead_letters` counts them, with the labels `consumer` and `fn`:

```yaml
- alert: NatsDeadLetters
  expr: sum by (consumer) (increase(nats_consumer_dead_letters_total[10m])) > 0
  annotations:
    summary: "{{ $labels.consumer }} gave up on messages. List them, fix the cause, replay."
```

Some setups store the counter without `_total`. Also alert on the `Critical` log `Could not store message`: those messages are waiting for a working dead-letter stream.
