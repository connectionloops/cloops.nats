# Changelog

Every change to cloops.nats gets an entry here, newest first. Each row in the index links to the detailed section below it. See [AGENTS.md](AGENTS.md#changelog-rule) for the format and a template.

| Date | Change |
| ---- | ------ |
| 2026-12-29 | [Ride out short NATS outages (v2.3.0)](#2026-12-29--ride-out-short-nats-outages-v230) |
| 2026-12-26 | [Dead-letter queue and replay (v2.2.0)](#2026-12-26--dead-letter-queue-and-replay-v220) |
| 2026-12-24 | [Consumer retries, heartbeats, graceful shutdown, metrics and tracing (v2.1.0)](#2026-12-24--consumer-retries-heartbeats-graceful-shutdown-metrics-and-tracing-v210) |
| 2026-12-24 | [Distributed locks stay held, and LockLost (v2.1.0)](#2026-12-24--distributed-locks-stay-held-and-locklost-v210) |
| 2026-10-11 | [Upgrade to NATS.Net 3.3.0 (v2.0.0)](#2026-10-11--upgrade-to-natsnet-330-v200) |
| 2026-10-11 | [Configurable client timeouts, logger factory and NatsOpts hook (v1.4.13)](#2026-10-11--configurable-client-timeouts-logger-factory-and-natsopts-hook-v1413) |
| 2026-09-13 | [Payload validation failures reach the exception handlers (v1.3.12)](#2026-09-13--payload-validation-failures-reach-the-exception-handlers-v1312) |
| 2026-09-06 | [NuGet Trusted Publishing and Node 24 actions (v1.2.11)](#2026-09-06--nuget-trusted-publishing-and-node-24-actions-v1211) |
| 2026-09-06 | [Runtime (dynamic) consumer registration (v1.2.11)](#2026-09-06--runtime-dynamic-consumer-registration-v1211) |
| 2026-07-26 | [64-bit integers serialized as JSON strings (v1.1.9)](#2026-07-26--64-bit-integers-serialized-as-json-strings-v119) |
| 2026-07-25 | [Consumer exception handlers (v1.1.8)](#2026-07-25--consumer-exception-handlers-v118) |
| 2026-07-08 | [Consumer interceptors (v1.1.7)](#2026-07-08--consumer-interceptors-v117) |
| 2025-12-14 | [Schema example and GitHub package metadata (v1.1.6)](#2025-12-14--schema-example-and-github-package-metadata-v116) |
| 2025-12-14 | [Automatic message validation (v1.1.4, v1.1.5)](#2025-12-14--automatic-message-validation-v114-v115) |

## 2026-12-29 — Ride out short NATS outages (v2.3.0)

- **Publishing (changed default, no code change needed):** a failed JetStream `PublishAsync` on the client's contexts, and so `StreamPublish` of the schema packages, is tried once more after 125 to 250 ms. Without responders always; after a missing confirmation or a passing server error only when the message has a `Nats-Msg-Id`. Results and exceptions stay those of a single attempt. `MaxRetryAttempts` sets the number, 0 turns it off. One retry covers a blip or a lost confirmation, not a server restart. Core NATS is never retried, nor is a payload in pooled memory (`NatsMemoryOwner`).
- **Starting (changed default, no code change needed):** `ConnectAsync`, `SetupKVStoresAsync` and `MapConsumers` wait up to 2 minutes for NATS and then fail as before. Wrong settings still fail at once. `StartupRetry` sets the time, zero turns it off. Pass the host's token to the new `ConnectAsync(CancellationToken)`, or a shutdown during an outage is delayed, and set a `LoggerFactory`, or the wait is silent. New `GetReadiness()`, which is not ready until every consumer is subscribed.
- **Credentials (opt-in):** `IgnoreAuthErrorAbort` keeps reconnecting after repeated rejections, which otherwise end the client for good.
- **Locks (changed):** acquiring retries a transient failure until the caller's timeout and then throws it, instead of throwing at once. `null` never stands for a failure. The first acquisition no longer waits without limit for a lost connection.
- **Fixes, hidden failures:** a handler that returned `null` had its JetStream message terminated without a log; it now counts as a failed attempt. **Without `MaxDeliver` or `MaxAttempts` it is redelivered after every `AckWait`, without end**, so return an ack for messages to drop. An invalid option on one consumer was not reported while other consumers ran; `MapConsumers` now throws before it starts any.
- **Logs (changed):** a message that cannot be deserialized is logged without its payload and without the exception text, which can repeat it. Subject, size, payload type, consumer id, stream sequence and delivery count are logged instead. Anything that parses the old text of `Can't process message` needs a change.
- **Fixes, JetStream consumers:** a message with unreadable headers is no longer handed over as an empty payload; a failed ack of another consumer's replay no longer ends the process; an `AckPolicy` other than `Explicit` and a subscription that ends by itself are logged as errors.
- **Compatibility:** no breaking API change; assemblies built against 2.x, such as published schema packages, work without a rebuild. The new `ICloopsNatsClient` members have default implementations.
- **Tests:** lame duck, restart, lost confirmations, rejected credentials and starting without a server, against real servers and a three-node cluster. A race between tests that set environment variables is fixed. **Docs:** new `docs/Outages.md`.
- **Version:** `MINOR` 2 -> 3; expected 2.3.0.

## 2026-12-26 — Dead-letter queue and replay (v2.2.0)

- **New:** `DeadLetter` on `NatsConsumerAttribute` and `NatsDynamicConsumer` names a JetStream subject. Before the SDK terminates a message for good, it stores the original payload and headers there, with the origin and the error in `Cloops-Dlq-*` headers. It terminates only after the stream has confirmed.
- **Which endings:** attempts used up (`MaxAttempts`, or the server's `MaxDeliver`), a payload that is invalid or cannot be deserialized, and a terminate by the handler, an exception handler or an interceptor.
- **Nothing is lost:** when the dead letter cannot be stored, the message is not terminated. It is logged at `Critical` and redelivered after a delay, and healthy messages go on. Setup problems (no stream, a `MaxDeliver` that leaves no room) are logged at startup.
- **Replay:** new `NatsDeadLetterQueue` lists, replays and deletes dead letters. A replay goes to `replay.<stream>.<consumer>.<id>`, so only the consumer that failed receives it. This needs `replay.<stream>.>` on the stream and `replay.<stream>.<consumer>.*` in the consumer's filter; without it a replay is refused and nothing is sent.
- **Stable id:** new `msg.GetStableId()` returns an id that survives redelivery and replay, for idempotent handlers.
- **Metric:** new counter `nats_consumer_dead_letters`. The new `INatsMetricsService` member has a default implementation, so existing implementations keep compiling.
- **Defaults:** nothing changes for consumers that do not set `DeadLetter`. Those that do fetch one message per free worker, like `MaxAttempts`.
- **Tests:** `tests/cloops.nats.sdk.Tests/DeadLetters` covers every ending, outages, a crash between store and terminate, and replays, against a real JetStream server.
- **Docs:** new `docs/DeadLetters.md`.
- **Version:** `MINOR` 1 -> 2; expected 2.2.0. No breaking API change.

## 2026-12-24 — Consumer retries, heartbeats, graceful shutdown, metrics and tracing (v2.1.0)

- **Retries:** new `MaxAttempts` and `RetryBackoff` on `NatsConsumerAttribute` and `NatsDynamicConsumer`. A throwing or nak'ing durable handler is retried with backoff, then terminated with an error log. Unset, behaviour is unchanged. Decisions by interceptors, exception handlers and the handler itself win.
- **Long handlers:** new opt-in `HeartbeatFor` extends the ack deadline while a handler runs, up to the given time, so slow handlers are not redelivered and hung ones still are. Consumers with `HeartbeatFor` or `MaxAttempts` only fetch as many messages as they have free workers, so a waiting message neither expires nor uses up an attempt. After a reconnect they start a new request, so no more messages arrive than were asked for and none is dropped.
- **Shutdown (changed default):** handlers used to see their token cancelled at once, acks of handlers finishing during shutdown were lost, and shutdown hung when the internal queue was full. Now running handlers and buffered core messages get up to `NATS_DRAIN_TIMEOUT_SECONDS` (default 20), JetStream messages not yet started are nak'd, and acks are flushed. Shutdown ends within 5 seconds of the drain period, even without a connection. Set it to `0` to cancel at once.
- **Metrics:** new `nats_consumer_pending`, `nats_consumer_in_flight`, `nats_consumer_retries` and `nats_consumer_terminations` on the `NatsMetrics` meter. The new `INatsMetricsService` members have default implementations, so existing implementations keep compiling.
- **Tracing:** handlers run in a span of the publisher's trace. Listen to the `NATS.Net` activity source; without a listener nothing is created.
- **CI:** pull requests to `main` run the build and tests; only pushes to `main` publish. Integration tests use `nats:2.14`.
- **Internal:** `Client.cs` and `NatsSubscriptionProcessor.cs` are split into small files; no public type moved namespace. Integration tests cover every item above against a real JetStream server.
- **Docs:** new `docs/ConsumerReliability.md`; samples no longer use the non-existent `NatsAck.Success` / `NatsAck.Fail`.
- **Version:** `MINOR` 0 -> 1; expected 2.1.0. No breaking API change.

## 2026-12-24 — Distributed locks stay held, and LockLost (v2.1.0)

- **Fixed, critical:** a lock was lost about 30 seconds after it was acquired, while still held. Each renewal created a new KV revision but the handle kept the old one, so the second renewal failed silently and `DisposeAsync` no longer released the lock.
- **New:** `DistributedLockHandle.LockLost`, a `CancellationToken` cancelled when the lock is taken or deleted by someone else, or 2 seconds before the lease ends without a successful renewal. Link protected work to it.
- **Renewal:** timeouts and disconnects are retried until the lease can no longer be guaranteed. A renewal that was applied but whose reply was lost is recognised as ours.
- **Release:** `DisposeAsync` waits for renewal to stop, then releases the latest revision once. It can be called repeatedly and no longer throws when NATS is unreachable. An acquisition that fails or is cancelled after its write was sent is released in the background instead of blocking the key for a whole lease.
- **Contention:** losing the race to create a lock is retried until the timeout and then returns `null`, instead of throwing `NatsKVCreateException`. Real failures still throw; acquiring while disconnected now throws after about 5 seconds (`TimeoutException` or `NatsNoReplyException`) instead of waiting for the connection to return.
- **Changed behaviour:** cancelling the token passed to `AcquireDistributedLockAsync` no longer stops renewal. The lock is held until the handle is disposed, so a handle that is never disposed keeps its lock until the process exits.
- **Compatibility:** the API change is additive. The stored document gains a `leaseId`, unique per acquisition, which older clients ignore, so both versions can run side by side. Services still on an older version keep the bug until they upgrade.
- **Tests:** new integration tests in `tests/cloops.nats.sdk.Tests/KV/Locking` cover long holds, races, theft, outages, lost replies and the old document format.
- **Version:** new feature, so CI `MINOR` 0 -> 1; expected as 2.1.0.

## 2026-10-11 — Upgrade to NATS.Net 3.3.0 (v2.0.0)

- **What:** `NATS.Net` 2.6.6 -> 3.3.0, so every `NATS.Client.*` package resolves to 3.3.0. `NATS.Jwt` 1.0.0-preview.16 -> 1.0.1 (stable, same `NATS.NKeys` 1.0.1 as Core 3.3.0). PR #7.
- **Why:** services that also referenced a NATS.Net 3.x package (CloudPathology via `NATS.Client.OpenTelemetry` 3.0.1) resolved Core 3.x under JetStream 2.6.6. That graph is binary incompatible: ordered consumers threw `MissingMethodException` (`NatsOptsExtensions.BackoffWithJitterAsync`).
- **Code:** JetStream `ConsumeAsync` yields `INatsJSMsg<T>` instead of `NatsJSMsg<T>` in 3.x; the internal durable consumer pipeline was updated. No cloops.nats public signature changed.
- **Behaviour:** the client still sets `SubPendingChannelFullMode = Wait`. Direct request-reply and a 16384 pending capacity are now the NATS.Net defaults.
- **Breaking for consumers:** code using the exposed `Connection` / `JsContext` / `KvContext` gets NATS.Net 3.x semantics: `INatsJSMsg<T>` from `ConsumeAsync` / `FetchAsync` / `NextAsync` (code using `var` is unaffected), and new members on `INatsJSContext` / `INatsJSStream` / `INatsJSConsumer` for hand-written implementations.
- **Consumers must:** move any directly referenced `NATS.Client.*` package to 3.x (preferably 3.3.0). Libraries compiled against cloops.nats 1.x plus NATS.Net 2.6 that call NATS APIs directly should be rebuilt.
- **Tests:** new `JetStreamIntegrationTests` against a real `nats:2.11.7-alpine -js` (ordered consumer, filtered consumer create, SDK durable consumer end to end). CI starts the server; locally they skip unless `NATS_TEST_URL` is set.
- **Versioning:** the major bump is wired through CI (`MAJOR: 2`, `MINOR: 0`). The patch is now the next free `v{MAJOR}.{MINOR}.*` tag instead of the run number, so this release is `2.0.0`. Runs are serialized, and the publish job reuses the build job's version.
- **Cleanup:** removed the unused `azure-pipelines.yml`, which still hard-coded `major: 1` and dated from before the move to GitHub. The csproj's local default `<Version>` is now `2.0.0`.
- **Process:** added this changelog and `AGENTS.md`, which requires a changelog entry for every change.

## 2026-10-11 — Configurable client timeouts, logger factory and NatsOpts hook (v1.4.13)

- **What:** new `CloopsNatsClientOptions` with `RequestTimeout`, `CommandTimeout`, `ConnectTimeout`, `LoggerFactory`, `LogConnectionEvents` and a `Configure` hook (`Func<NatsOpts, NatsOpts?>`) applied last. PR #6.
- **API:** new `CloopsNatsClient(url, name, creds, options)` overload. The three-argument constructor is untouched, so already-compiled callers keep working. The effective options are exposed as `CloopsNatsClient.Options`.
- **Why:** callers could not change NATS.Net's 5 s `RequestTimeout`, which also bounds JetStream publish ack waits. Under thread-pool starvation, services surfaced `NatsJSPublishNoResponseException` although the server had replied.
- **Logging:** a supplied `LoggerFactory` is handed to NATS.Net (it was a `NullLoggerFactory`, so its reconnect, ping and retry diagnostics were invisible). Connection lifecycle events are logged with the server name.
- **Robustness:** lifecycle log handlers run best-effort, so a broken logger cannot stop the NATS.Net event pump. A `LoggerFactory` supplied through `Configure` is honoured the same way as one set directly.
- **Validation:** zero, negative or out-of-range timeouts are rejected at construction; `Timeout.InfiniteTimeSpan` is allowed.
- **Impact:** opt-in only. Unset properties keep the NATS.Net defaults, so existing callers behave exactly as before.
- **Version:** CI `MINOR` 3 -> 4; published as 1.4.13.

## 2026-09-13 — Payload validation failures reach the exception handlers (v1.3.12)

- **What:** a failed `Validate()` is now offered to registered `INatsConsumerExceptionHandler`s exactly like a handler fault. PR #5.
- **Why:** validation ran on the subscription loop, before the work item, so exception handlers never saw it. Core request/reply callers got a timeout instead of a typed error.
- **How:** validation moved into the work item (`NatsConsumerHandlerInvoker.InvokeWithValidationAsync`). The reflection caches moved to `NatsMessageValidator` as `ConcurrentDictionary`, because validation now runs on the worker pool.
- **API:** `NatsConsumerExceptionContext.IsValidationFailure` is new, added as a constructor overload rather than an optional parameter so it stays binary compatible.
- **Exception type:** handlers receive the exception the schema threw, not an SDK wrapper, so existing pattern matching on validation exceptions keeps working.
- **JetStream:** a validation failure is never redelivered. An exception handler asking for redelivery is downgraded to a terminate and logged at `Warning`.
- **Impact:** with no exception handler registered, behaviour is unchanged (JetStream terminates, Core drops), except that the discard now records a fail metric.
- **Version:** published as 1.3.12.

## 2026-09-06 — NuGet Trusted Publishing and Node 24 actions (v1.2.11)

- **What:** the publish job exchanges its GitHub OIDC token for a short-lived NuGet key via `NuGet/login@v1` and runs in the `production` environment, matching the Trusted Publishing policy on nuget.org.
- **Why:** the stored `NUGET_API_KEY` had expired and the 1.2.10 publish failed with 403. There is now no stored secret to rotate.
- **Also:** bumped `actions/checkout`, `setup-dotnet` and `upload-artifact` to v5 and `github-script` to v8, clearing the Node 20 deprecation warnings.
- **Docs:** `docs/ReleaseProcess.md` describes the Trusted Publishing policy (repo, workflow file, environment).
- **Impact:** no library change. This run published 1.2.11, which first shipped the runtime consumer registration below.

## 2026-09-06 — Runtime (dynamic) consumer registration (v1.2.11)

- **What:** `NatsDynamicConsumer` binds consumers whose subjects and durable ids are only known at runtime; `INatsDynamicConsumerSource` with `AddNatsDynamicConsumerSource<T>()` discovers them when consumers are mapped. PR #4.
- **Why:** `[NatsConsumer]` is not `AllowMultiple` and takes compile-time constants, so "one handler, N durable consumers" (for example re-sharded lanes) was not expressible.
- **API:** a new `MapConsumers` overload takes the runtime consumer list. The four-argument overload is untouched, keeping cloops.microservices 1.1.25 binary compatible. `ICloopsNatsClient` gets a default implementation for existing implementers.
- **Discovery budget:** each source gets 30 s (`NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS`, `0` disables), enforced even if the source ignores cancellation. On expiry it logs `Critical` and throws `TimeoutException`.
- **Bug fix:** the consumer id -> processor map is built once across all assemblies. A consumer id declared in two assemblies previously produced two processors attached to the same JetStream consumer.
- **Validation:** the handler signature is checked in the `NatsDynamicConsumer` constructor. A `QueueGroupName` on a durable consumer is now rejected instead of silently ignored.
- **Default change:** `NATS_SUBSCRIPTION_QUEUE_SIZE` now defaults to 2 x MaxDOP (256) instead of 20,000, so queued messages do not outlive `AckWait` and get redelivered while still in memory.
- **Default change:** JetStream ack, nak and terminate use `DoubleAck` by default (`NATS_CONSUMER_DOUBLE_ACK=false` restores fire-and-forget). A handler's explicit `AckOpts.DoubleAck` wins.
- **CI:** 15-minute job timeout. `MINOR` 1 -> 2. The 1.2.10 publish failed (expired key), so this first shipped in 1.2.11.

## 2026-07-26 — 64-bit integers serialized as JSON strings (v1.1.9)

- **What:** new public `Int64StringJsonConverter` and `UInt64StringJsonConverter`, registered in the SDK's shared `JsonSerializerOptions`.
- **Effect:** 64-bit values stay exact for JSON readers that parse numbers as doubles (JavaScript loses precision above 2^53). The commit (`handle long and ulong`) gives no further rationale.
- **Reading:** both converters accept string and numeric tokens, so payloads from older producers still deserialize.
- **Impact (wire format):** `long` and `ulong` fields are now written as JSON strings. Consumers on an SDK older than 1.1.9, or non-SDK consumers expecting numbers, must accept string-encoded integers.
- **Tests:** `LongJsonConvertersTests` cover string output, string and numeric input, and `MinValue` / `MaxValue` boundaries.
- **Version:** published as 1.1.9.

## 2026-07-25 — Consumer exception handlers (v1.1.8)

- **What:** `INatsConsumerExceptionHandler`, registered with `AddNatsConsumerExceptionHandler<T>()`, maps a handler exception to a `NatsAck` (ack, nak, terminate or Core reply). Handlers run in registration order and the first non-null result wins. PR #3.
- **Observability:** mapped exceptions are logged at `Warning`. The resulting `NatsAck` carries `IsExceptionMapped`, `MappedException` and `MappedByHandlerType`, and the invocation still counts as a failure in metrics.
- **Isolation:** an exception handler that throws is logged at `Error` and the next one runs. `OperationCanceledException` during shutdown is never converted to an ack.
- **Behaviour change:** an unhandled handler exception now leaves the JetStream message unacked (redelivery follows `AckWait` / `MaxDeliver`) instead of an immediate NAK.
- **Unmatched subjects:** a delivered subject with no handler is logged and left unacked for the stream's DLQ policy instead of faulting the listener loop.
- **Context:** `NatsConsumerInterceptorContext` and `NatsConsumerExceptionContext` gained public constructors for unit testing, plus `IsJetStream` and a read-only `JetStream` delivery view (`NatsConsumerJetStreamMetadata`).
- **Internals:** added `NatsConsumerHandlerInvoker`, `NatsConsumerInvocationPlan` and `NatsMsgAccessor` (compiled per-type message factories instead of per-message reflection).
- **Tests and CI:** added the `cloops.nats.sdk.Tests` project. CI runs it without `continue-on-error`, so failing tests now fail the build.
- **Version:** published as 1.1.8.

## 2026-07-08 — Consumer interceptors (v1.1.7)

- **What:** `INatsConsumerInterceptor` runs before a consumer handler and can inspect, replace or reject the message. Interceptors are resolved from DI and run in registration order. PR #2.
- **Results:** `NatsConsumerInterceptorResult.Continue()` or `Reject(reason, shouldRetryDelivery, reply)`. A rejected JetStream message is NAKed when `shouldRetryDelivery` is true and terminated otherwise. A rejected Core request can be answered with `reply`.
- **Context:** `NatsConsumerInterceptorContext` exposes the matched and actual subject, payload type, handler type and method, the typed message and the raw bytes.
- **Message replacement:** `BaseNatsUtil.CreateTypedMsgWrapper` builds a typed `NatsMsg<T>` with a new payload while preserving subject, reply-to, headers and connection.
- **Impact:** opt-in. With no interceptor registered, processing is unchanged.
- **Version:** published as 1.1.7.

## 2025-12-14 — Schema example and GitHub package metadata (v1.1.6)

- **What:** the `examples/schema` folder shows schema-based messaging: a `BaseMessage` with Data Annotations `Validate()`, typed `P_` / `S_` / `R_` subject types, and a `cnc.Subjects().Example()` extension entry point.
- **Docs:** new `examples/schema/README.md` covers one message per subject, validation on publish and consume, and best practices. The README tip now points to it.
- **Examples:** the request example sends a typed `Person` and expects it echoed back. Example IDs use `SequentialGuid`.
- **Package metadata:** `RepositoryUrl` and `PackageProjectUrl` now point to GitHub instead of Azure DevOps, and the package description was updated.
- **Impact:** no library behaviour change.
- **Version:** published as 1.1.6.

## 2025-12-14 — Automatic message validation (v1.1.4, v1.1.5)

- **What:** if a consumer's payload type has a public parameterless `Validate()` method, the SDK calls it before the handler runs.
- **Failure handling:** an invalid JetStream message is terminated (`AckTerminate`, never retried); an invalid Core message is dropped. Both are logged at `Error`, and the handler is never invoked.
- **Performance:** the `Validate()` method and the message `Data` property are looked up once per type and cached.
- **Impact:** payload types without a `Validate()` method are unaffected. Types that have one now reject invalid messages before dispatch.
- **Docs:** README and `CurrentFunctionality.md` describe the feature. A same-day README follow-up (0b52335, v1.1.5) clarifies that invalid messages never reach handlers.
- **Version:** shipped in 1.1.4; the README clarification in 1.1.5.
