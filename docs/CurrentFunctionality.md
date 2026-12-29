# CLOOPS NATS SDK - Current Functionality

This document outlines the currently available features and capabilities of the CLOOPS NATS SDK. The SDK is designed to provide type-safe, reliable messaging patterns for distributed microservices.

## 📑 Index

Quick navigation to key features:

- [Architecture Overview](#️-architecture-overview)
- [Available Features](#️-available-features)
  - [Client Connection Options (Timeouts & Logging)](#-client-connection-options-timeouts--logging)
  - [Message Subscription & Consumption](#-message-subscription--consumption)
  - [JetStream Durable Consumers](#-jetstream-durable-consumers)
  - [Runtime (Dynamic) Consumer Registration](#-runtime-dynamic-consumer-registration)
  - [High-Performance Processing](#-high-performance-processing)
  - [Distributed Locking](#-distributed-locking)
  - [Queue Groups Implementation](#-queue-groups-implementation)
  - [Request-Reply Communication](#-request-reply-communication)
  - [Metrics & Observability](#-metrics--observability)
  - [Token Minting Service](#-token-minting-service)
  - [Subject Builders (External Package)](#-subject-builders-external-package)
  - [NATS Core Publishing](#-nats-core-publishing)
  - [JetStream Publishing](#-jetstream-publishing)
- [SDK Components](#-sdk-components)
- [Example Workflows](#-example-workflows)
- [Work In Progress](#-work-in-progress)

## 🏗️ Architecture Overview

The SDK provides a framework for building reliable, type-safe NATS messaging applications with a clean separation of concerns:

- **Client Layer**: High-level API for connecting to NATS and performing operations (publish, subscribe, request-reply)
- **Consumer Framework**: Attribute-driven message consumption with automatic routing and type-safe handling
- **Transport Abstraction**: Seamless support for both NATS Core and JetStream protocols
- **Infrastructure Services**: Built-in support for metrics collection, distributed locking, and token minting
- **Serialization**: JSON serialization with customizable options for message encoding/decoding

**Note**: Message schemas, subject builders, and subject definitions are defined externally (typically in a separate schema package). The SDK works with any strongly-typed message types and subject strings.

## ✅ Available Features

### 🔌 Client Connection Options (Timeouts & Logging)

**Purpose**: Let a service tune the NATS.Net connection it runs on, and see what NATS.Net is doing, without the SDK changing behaviour for anyone who does not ask.

**Key Features**:

- **Backward compatible**: `new CloopsNatsClient(url, name, creds)` still works, with the same defaults as an options object with nothing set. The options overload is a separate constructor, not an optional parameter, so already-compiled callers keep working
- **Timeouts**: `RequestTimeout` (also bounds JetStream publish acknowledgement waits), `CommandTimeout`, `ConnectTimeout`. An unset property keeps the NATS.Net default (5s / 5s / 2s)
- **Logging**: `LoggerFactory` is handed to NATS.Net so its reconnect, ping and retry diagnostics become visible (default is a `NullLoggerFactory`, which discards them). The client additionally logs `ConnectionOpened`, `ConnectionDisconnected`, `ReconnectFailed`, `MessageDropped` and `LameDuckModeActivated` with the server name under the `CLOOPS.NATS.CloopsNatsClient` category (`LogConnectionEvents = false` opts out)
- **Outages**: `MaxRetryAttempts` (JetStream publishes, default 1) and `StartupRetry` (default 2 minutes) are on by default, `IgnoreAuthErrorAbort` is off. See [Short outages](./Outages.md)
- **Escape hatch**: `Configure = o => o with { ... }` receives the fully built `NatsOpts` and runs last
- **Inspectable**: `cnc.Options` returns the options the client was built with, `cnc.Connection.Opts` the values actually applied

**Why it matters**: a JetStream publish waits at most `RequestTimeout` for the server's ack and surfaces a miss as `NatsJSPublishNoResponseException`. A service under thread-pool starvation or a GC pause can miss the default 5 second window even though the server replied. Services that publish to JetStream from request paths should run with `RequestTimeout` of 15-30 seconds, and every service should pass a `LoggerFactory`.

**Quick Example**:

```csharp
var cnc = new CloopsNatsClient(
    url: natsUrl,
    name: "my-service",
    creds: natsCreds,
    options: new CloopsNatsClientOptions
    {
        RequestTimeout = TimeSpan.FromSeconds(30),
        LoggerFactory = loggerFactory,
        Configure = o => o with { MaxReconnectRetry = -1 },
    });

logger.LogInformation("NATS RequestTimeout={Timeout}", cnc.Connection.Opts.RequestTimeout);
```

**Validation**: a timeout of zero or a negative value (other than `Timeout.InfiniteTimeSpan`) throws `ArgumentOutOfRangeException` at construction.

### 📥 Message Subscription & Consumption

- **Attribute-driven**: Use `[NatsConsumer]` to mark methods as message handlers
- **Automatic routing**: SDK automatically routes messages to appropriate handlers
- **Type safety**: Strongly-typed message handling with compile-time validation
- **Queue groups**: Built-in load balancing across multiple consumer instances
- **Dual protocol support**: Seamless handling of both NATS Core and JetStream messages
- **Automatic message validation**: If a message type has a `Validate()` method, the SDK automatically validates messages before the handler runs. The handler is never invoked for an invalid payload.
- **Validation failures reach your exception handlers**: A failed `Validate()` is offered to the registered `INatsConsumerExceptionHandler`s exactly like a handler fault, so a core request/reply caller can be answered with a typed error instead of being left to time out. The context reports `IsValidationFailure = true` and carries **the exception your schema threw**, not an SDK wrapper, so a handler that already classifies its own validation exception needs no change. If no handler claims it the message is discarded exactly as before: terminated on JetStream, dropped on Core. On JetStream a validation failure is never redelivered — an ack asking for redelivery is downgraded to a terminate and logged at `Warning`, because a payload that failed validation cannot become valid on a retry.
- **Explicit ACK/NAK contract**: **All handlers** must return `Task<NatsAck>`. JetStream uses the result to `Ack` on `Success` or `Nak` on `Fail`; Core ignores it.
- **Handler signature enforcement**: The SDK validates at startup that handlers return `Task<NatsAck>`, preventing misconfiguration.
- **Automatic ACK/NAK (JetStream)**: After handler execution, the processor calls `AckAsync` or `NakAsync` based on the handler’s result, guaranteeing at-least-once delivery.
- **Exception safety**: If a handler throws and no exception handler claims it, the processor logs the error and rethrows with the original stack trace intact. The JetStream message is left unacked, so redelivery follows the consumer's `AckWait` / `MaxDeliver` configuration.
- **Consumer exception handlers**: Register `INatsConsumerExceptionHandler` implementations via `AddNatsConsumerExceptionHandler<T>()`. When a JetStream or Core handler throws, handlers run in registration order; the first non-null `NatsAck` is applied (ack / nak / terminate / Core reply) instead of faulting the work item. `OperationCanceledException` during shutdown is never converted to an ack.
- **Mapped exceptions stay observable**: Every mapped exception is logged at `Warning` with the original exception, the failing handler, and the exception handler that claimed it. The resulting `NatsAck` carries `IsExceptionMapped`, `MappedException`, and `MappedByHandlerType`, and the processor records the invocation as `fail` in metrics even when the exception handler chose to ACK. Mapping an exception changes the delivery outcome, never the error rate.
- **Exception handler isolation**: If an exception handler itself throws, the failure is logged at `Error` and the next registered handler runs. A broken exception handler can never replace or hide the original handler exception.
- **Testable contexts**: `NatsConsumerInterceptorContext` and `NatsConsumerExceptionContext` expose public constructors, so applications can unit test their own interceptors and exception handlers without a NATS server. The supplied message must be a `NatsMsg<T>` matching the declared payload type.
- **Delivery context**: Both contexts expose `IsJetStream` and a read-only `JetStream` view (`NumDelivered`, `IsRedelivery`, `NumPending`, stream/consumer sequence, timestamp, stream, consumer, domain), which is `null` for Core NATS. This is observability only: limit attempts with `MaxAttempts`, and keep messages that failed for good with [`DeadLetter`](./DeadLetters.md).
- **Unmatched subjects**: If a delivered subject matches no registered handler, the SDK logs an error and leaves the JetStream message unacked so the stream's own `MaxDeliver` / DLQ policy applies. It no longer faults the listener loop.

**Example**:

```csharp
[NatsConsumer("events.process")]
public async Task<NatsAck> HandleEvent(NatsMsg<Event> msg, CancellationToken ct)
{
    await ProcessEvent(msg.Data);
    return new NatsAck(true);
}
```

### 📥 JetStream Durable Consumers

**Purpose**: Enterprise-grade message consumption with persistence and at-least-once delivery.

**Key Features (Updated):**

- **Control-plane ownership**: Streams and durable consumers are provisioned via GitOps. At runtime the SDK **does not create/update** them. It:

  - Resolves the stream **by subject** (`ListStreamNamesAsync(subject)`), then
  - **Attaches** to the existing consumer with `GetConsumerAsync(streamName, consumerId)`.

- **Durable persistence**: Messages remain in the stream until the consumer **explicitly ACKs** them (consumer AckPolicy must be Explicit).

- **At-least-once delivery**: With durable consumers and explicit acks, JetStream redelivers until ACKed (subject to consumer/stream config).

- **Explicit ACK/NAK contract**: All handlers must return `Task<NatsAck>`.

  - `new NatsAck(true)` → SDK calls `AckAsync`
  - `new NatsAck(false)` → SDK calls `NakAsync` or `AckTerminateAsync` based on `ShouldRetryDelivery`
  - Unhandled exceptions → SDK leaves the message unacked (JetStream retry behavior applies); registered exception handlers may map the exception to a `NatsAck` instead

- **Retry behavior**: Redelivery timing and limits are controlled by JetStream consumer/stream config (e.g., MaxDeliver, Backoff), or per handler with `MaxAttempts` and `RetryBackoff`.

- **Long handlers, shutdown and tracing**: see [Consumer reliability](./ConsumerReliability.md).

**Example**:

```csharp
[NatsConsumer("CP.*.EffectTriggered.Durable", _consumerId: "effect-durable")]
public async Task<NatsAck> ProcessDurableEffect(NatsMsg<EffectTriggered> msg, CancellationToken ct)
{
    try
    {
        await ProcessCriticalEffect(msg.Data);
        return new NatsAck(true); // SDK will Ack
    }
    catch (Exception ex)
    {
        return new NatsAck(false); // SDK will Nak (JetStream retries per config)
    }
}
```

### 🧩 Runtime (Dynamic) Consumer Registration

**Purpose**: Bind consumers whose subjects / durable consumer ids are only known at runtime.

`[NatsConsumer]` is not `AllowMultiple` and its values are compile-time constants, so it cannot express
_"one handler, N durable consumers"_. When the set of durables is owned by the control plane and changes
over time (for example a stream that is re-sharded into lanes), the service can discover them at startup
and register them itself.

**Key Features**:

- **Same code path**: dynamic consumers are validated, multiplexed per consumer id, intercepted, metered
  and acked exactly like attribute declared ones. Nothing about the runtime behaviour differs.
- **Fails loudly**: `NatsDynamicConsumer` validates the handler contract
  (`Task<NatsAck> H(NatsMsg<T> msg, CancellationToken ct = default)`) in its constructor, so a bad binding
  throws where you create it instead of at subscribe time.
- **Async discovery**: `INatsDynamicConsumerSource.GetConsumersAsync` is awaited, so a source can query
  JetStream for the durables that currently exist before deciding what to bind.
- **Opt-in**: with no source registered and no argument passed, discovery is unchanged.

**Registration (preferred)** — register a source before the host starts; it is resolved and awaited once,
when consumers are mapped:

```csharp
// Program.cs, before RunAsync()
app.builder.Services.AddSingleton<LaneConsumer>();
app.builder.Services.AddNatsDynamicConsumerSource<LaneDiscoverySource>();
```

```csharp
public class LaneDiscoverySource(ICloopsNatsClient nats) : INatsDynamicConsumerSource
{
    public async ValueTask<IReadOnlyCollection<NatsDynamicConsumer>> GetConsumersAsync(CancellationToken ct = default)
    {
        var handler = typeof(LaneConsumer).GetMethod(nameof(LaneConsumer.Handle))!;
        var consumers = new List<NatsDynamicConsumer>();

        // durables are created in the control plane; discover the ones that exist right now
        await foreach (var name in nats.JsContext.ListConsumerNamesAsync("CBB_WORK", ct))
        {
            if (!name.StartsWith("cbb-lane-", StringComparison.Ordinal)) continue;
            consumers.Add(new NatsDynamicConsumer(
                subject: $"cbb.work.{name["cbb-lane-".Length..]}.>",
                handlerType: typeof(LaneConsumer),
                handlerMethod: handler,
                consumerId: name));
        }

        return consumers;
    }
}
```

The handler class is resolved from DI (`GetRequiredService`), so it must be registered like any other
consumer class. Consumers can also be passed straight to `MapConsumers(..., dynamicConsumers: [...])`
when the caller owns the lifecycle.

**Discovery is bounded**: subscriptions only start once every source has returned, so a source that hangs
would stall **all** consumers - including attribute declared ones - while the pod still reports healthy and
ready. Each source therefore gets a budget of **30 seconds**
(`NATS_DYNAMIC_CONSUMER_DISCOVERY_TIMEOUT_SECONDS`, `0` disables it). On expiry the SDK logs `Critical` and
throws `TimeoutException` - a crash-loop is visible, a silently idle pod is not. The budget is raced against
the call rather than merely signalled through the cancellation token, so it bounds a source that ignores its
token too; honour the token anyway, since an abandoned discovery task keeps running until the process exits.

**Limits**:

- A subject can only be bound once per process. Two lanes must have distinct subject filters.
- Queue groups are core-subscription only. Passing one together with a consumer id throws: the attribute
  discards it on the durable branch and the processor only reads it on the core path, so honouring it is
  impossible and silently accepting it would mislead.
- Registration happens once, when consumers are mapped. Lane membership changes are picked up on the next
  restart - which is what the control-plane lane-split runbook expects.
- Durable consumers must already exist; the SDK attaches, it never creates.

**Duplicate subject handling** - the two paths differ, and the attribute path behaviour is pre-existing:

| Path | `throwOnDuplicate: true` | `throwOnDuplicate: false` |
| --- | --- | --- |
| `[NatsConsumer]` attribute | `Environment.FailFast` - the process is killed | ⚠️ the duplicate is **not** ignored. Same consumer id -> `ArgumentException: An item with the same key has already been added`. Different consumer ids -> the subject is **silently bound twice** and every message is delivered to both handlers |
| `NatsDynamicConsumer` | `InvalidOperationException` - it throws rather than `FailFast`, since runtime registrations come from application code | the duplicate registration is skipped |

Do not rely on `throwOnDuplicate: false` to deduplicate attribute declared consumers; it does not.

### ⚡ High-Performance Processing

**Purpose**: Optimized message processing with configurable parallelism and backpressure control.

**Key Features**:

- **Configurable parallelism**: Control concurrent message processing via environment variables
- **Backpressure management**: Bounded queues prevent memory overflow
- **Resource management**: Environment-based configuration for production flexibility

**Configuration via Environment Variables**:

The SDK supports high-performance processing through environment variables (see [Environment Variables Documentation](./EnvironmentVariables.md)):

- **`NATS_CONSUMER_MAX_DOP`**: Maximum degree of parallelism (default: 128)
  - Controls how many messages can be processed concurrently
  - Higher values increase throughput but require more CPU/memory
- **`NATS_SUBSCRIPTION_QUEUE_SIZE`**: Maximum queue capacity per subscription (default: 2 × `NATS_CONSUMER_MAX_DOP`, i.e. 256 with the default DOP)
  - Controls backpressure when processing is slower than message arrival
  - When full, the SDK applies backpressure to prevent memory overflow
  - The default is deliberately tied to the worker pool: every queued message waits roughly `depth × avg handler time / MaxDOP` before it is even started, and once that exceeds the consumer's `AckWait` the server redelivers messages that are still sitting in memory
- **`NATS_CONSUMER_DOUBLE_ACK`**: Ask the server to confirm JetStream acks (default: `true`)
  - With double-ack, awaiting an ack/nak/terminate completes only after the server confirms it recorded it, closing the window where a crash right after the handler completes loses the ack and the message is processed again after `AckWait`
  - Costs one extra round trip per message, paid inside the parallel worker pool; set to `false` to restore fire-and-forget acks
  - A handler that sets `AckOpts.DoubleAck` on its returned `NatsAck` always wins over this default

**Ordering**: messages are pulled from the subscription in delivery order, but they are *processed* by up
to `NATS_CONSUMER_MAX_DOP` workers concurrently, so processing/completion order is **not** guaranteed
(redeliveries reorder things further). If strict per-message ordering matters for a consumer, it needs
`NATS_CONSUMER_MAX_DOP=1` (or ordering by design, e.g. idempotent/commutative handlers).

**Example Consumer**:

```csharp
[NatsConsumer("analytics.events")]
public async Task<NatsAck> ProcessAnalytics(NatsMsg<AnalyticsEvent> msg, CancellationToken ct = default)
{
    // Processing happens with parallelism and backpressure controlled by environment variables
    await analyticsService.ProcessEvent(msg.Data);
    return new NatsAck(true);
}
```

**Performance Tuning**:

- For high-throughput scenarios, increase `NATS_CONSUMER_MAX_DOP` (e.g., 200-500)
- Monitor queue depth; if it consistently reaches capacity, either:
  - Increase processing speed (optimize handlers)
  - Increase `NATS_SUBSCRIPTION_QUEUE_SIZE` (with more memory)
  - Scale horizontally (more consumer instances)

### 🔒 Distributed Locking

**Purpose**: Provide distributed locking capabilities using NATS Key-Value stores for coordination across multiple service instances.

**Key Features**:

- **Distributed coordination**: Lock resources across multiple service instances
- **Automatic renewal**: A lock is held for as long as the handle is not disposed, however long the work takes
- **Automatic cleanup**: Locks are automatically released when the handle is disposed
- **Loss signal**: `handle.LockLost` is cancelled when the lock can no longer be guaranteed
- **Timeout support**: Configurable timeout for lock acquisition attempts
- **Owner identification**: Track which instance holds the lock
- **Resource isolation**: Different keys provide independent locks

**Quick Example**:

```csharp
var cnc = new CloopsNatsClient();
await cnc.SetupKVStoresAsync();

var lockHandle = await cnc.AcquireDistributedLockAsync("my-resource");
if (lockHandle != null)
{
    await using (lockHandle)
    {
        // Critical section - only this instance can access
        await ProcessCriticalOperation();
    }
}
```

**Setup Requirements**:

Before using distributed locks, you must initialize the KV stores:

```csharp
var cnc = new CloopsNatsClient();
await cnc.SetupKVStoresAsync(); // Required before using locks
```

**Basic Lock Usage**:

```csharp
// Acquire a lock with default timeout (750 ms)
var lockHandle = await cnc.AcquireDistributedLockAsync("my-resource-key");
if (lockHandle != null)
{
    await using (lockHandle) // Automatic cleanup when disposed
    {
        // Critical section - only this instance can access the resource
        await ProcessCriticalOperation();
    }
    // Lock is automatically released here
}
else
{
    // Failed to acquire lock - another instance holds it
    Console.WriteLine("Resource is currently locked by another instance");
}
```

**Stop When the Lock Is Lost**:

Renewal can fail, for example during a long NATS outage. Link the protected work to `LockLost`, otherwise it carries on while another instance takes the lock:

```csharp
await using var lockHandle = await cnc.AcquireDistributedLockAsync("nightly-report", ct: ct);
if (lockHandle is null) return; // another instance holds it

using var work = CancellationTokenSource.CreateLinkedTokenSource(ct, lockHandle.LockLost);
await GenerateReportAsync(work.Token);
```

**Guarantees and Limits**:

- A lease lasts 20 seconds and is renewed every 10. Failed renewals are retried; `LockLost` is cancelled 18 seconds after the last successful renewal, or as soon as a renewal finds that someone else has written or deleted the key.
- `null` means someone else still held the lock when the timeout ended, or that the timeout was zero or less. A failure that a short outage explains is retried until the timeout and then thrown; without a connection one try takes about 5 seconds. Any other failure (missing bucket, invalid key) throws at once.
- If the acquisition fails or is cancelled after its request was sent, the lock is released in the background, for up to 2 seconds.
- `ct` covers only the acquisition. After that the lock is renewed until `DisposeAsync`, so it still protects work that is winding down. Always dispose the handle.
- `DisposeAsync` never throws and can be called more than once. If NATS cannot be reached within 2 seconds, the lock expires by itself.
- **Clocks:** the stored expiry is the holder's UTC time, and other instances compare it with their own. Keep hosts on NTP. A contender whose clock runs more than about 2 seconds ahead can take the lock of a holder that is cut off from NATS before that holder sees `LockLost`; one running more than about 10 seconds ahead can take a healthy lock.
- Callbacks registered on `LockLost` must not throw: it can be cancelled from a timer, where an unhandled exception ends the process.
- `LockLost` is a signal, not a fence. If overlapping work would corrupt data, also make the write itself conditional.

**Advanced Lock Configuration**:

```csharp
// Custom timeout and owner identification
var lockHandle = await cnc.AcquireDistributedLockAsync(
    key: "database-migration-lock",
    timeout: TimeSpan.FromSeconds(30),  // Try for 30 seconds
    ownerId: "service-instance-001"     // Identify this instance
);

if (lockHandle != null)
{
    await using (lockHandle)
    {
        // Perform database migration or other critical operation
        await PerformDatabaseMigration();
    }
}
```

**Lock Contention Handling**:

```csharp
// Handle lock contention gracefully
var lockHandle = await cnc.AcquireDistributedLockAsync("shared-resource");
if (lockHandle == null)
{
    // Resource is busy - implement retry logic or alternative path
    await Task.Delay(1000); // Wait before retry
    return; // Or implement exponential backoff
}

await using (lockHandle)
{
    // Exclusive access to shared resource
    await UpdateSharedResource();
}
```

**Multiple Resource Locks**:

```csharp
// Lock different resources independently
var lock1 = await cnc.AcquireDistributedLockAsync("resource-a");
var lock2 = await cnc.AcquireDistributedLockAsync("resource-b");

if (lock1 != null && lock2 != null)
{
    await using (lock1)
    await using (lock2)
    {
        // Both resources are locked
        await ProcessWithMultipleResources();
    }
}
else
{
    // Release any acquired locks
    if (lock1 != null) await lock1.DisposeAsync();
    if (lock2 != null) await lock2.DisposeAsync();
}
```

### 🔧 Queue Groups Implementation

**Purpose**: Load balancing and horizontal scaling for message consumers.

**Implementation Details**:

- **Automatic load balancing**: Messages distributed across queue group members
- **Fault tolerance**: Surviving members continue processing if instances fail
- **No configuration required**: Just specify queue group name in attribute
- **Multiple queue groups**: Different groups can process same subjects independently

**Examples**:

```csharp
// No queue group - all instances receive all messages (broadcast)
[NatsConsumer("notifications.all")]
public async Task<NatsAck> HandleAllNotifications(NatsMsg<Notification> msg, CancellationToken ct)
{
    return new NatsAck(true);
}

// Queue group - load balanced across group members
[NatsConsumer("orders.process", _QueueGroupName: "order-workers")]
public async Task<NatsAck> ProcessOrder(NatsMsg<Order> msg, CancellationToken ct)
{
    return new NatsAck(true);
}
```

### 🔄 Request-Reply Communication

**Purpose**: Synchronous communication pattern for immediate response requirements.

**Characteristics**:

- **Bidirectional**: Send request and await typed response
- **Timeout support**: Configurable timeouts for reliability
- **Type safety**: Both request and response are strongly typed

**Use Cases**:

- Data queries
- Service-to-service API calls
- Validation requests

**Example**:

**Responder using annotation-based handler:**

```csharp
// Responder handler using [NatsConsumer] attribute
[NatsConsumer("service.query")]
public async Task<NatsAck> HandleQuery(NatsMsg<string> msg, CancellationToken ct)
{
    // Process the request
    var result = $"Processed: {msg.Data}";

    // Return NatsAck with reply data - SDK automatically sends reply to requester
    return new NatsAck(true, result);
}
```

**Sending request from NATS CLI:**

```bash
# Send request and await response
nats req service.query "request-data"
```

**Or using SDK programmatically:**

```csharp
var cnc = new CloopsNatsClient();
var response = await cnc.RequestAsync<string, string>("service.query", "request-data");
Console.WriteLine($"Response: {response.Data}");
```

### 📊 Metrics & Observability

**Purpose**: Built-in metrics collection for monitoring message processing performance.

**Key Features**:

- **Automatic metrics**: SDK records message processing duration and status
- **System.Diagnostics.Metrics integration**: Uses standard .NET metrics infrastructure
- **Function-level tracking**: Metrics tagged with handler function name
- **Status tracking**: Success/failure and retryability information

**Available Metrics**:

- **`nats_sub_msg_process_milliseconds`**: Histogram tracking message processing time
  - Labels: `fn` (function name), `status` (success/fail), `retryable` (true/false)
  - Automatically generates count, sum, and bucket metrics for quantiles
- Lag, in-flight, retry and termination metrics: see [Consumer reliability](./ConsumerReliability.md#metrics)

**Quick Example**:

```csharp
// Register metrics service
services.AddSingleton<INatsMetricsService, NatsMetricsService>();

// Metrics automatically tracked for all handlers
[NatsConsumer("events.process")]
public async Task<NatsAck> ProcessEvent(NatsMsg<Event> msg, CancellationToken ct)
{
    await ProcessMessage(msg.Data);
    return new NatsAck(true); // Duration and status automatically recorded
}
```

**Metrics Integration**:

The `NatsMetricsService` uses `System.Diagnostics.Metrics`, which integrates with:

- OpenTelemetry exporters
- Application Insights
- Prometheus
- Custom metrics collectors

### 🔑 Token Minting Service

> Only applicable if you are using NATS with decentralized auth.

This is typically used to issue short lived JWT to UI.

**Purpose**: Programmatically mint NATS user credentials (JWT tokens) for dynamic user provisioning.

**Key Features**:

- **Dynamic credential generation**: Create NATS credentials on-demand
- **Fine-grained permissions**: Specify allow/deny lists for publish and subscribe
- **Expiration control**: Set credential expiration times
- **Environment-based configuration**: Secure credential storage via environment variables

**Security Note**: This service requires account signing credentials and should only be used in trusted, secure services.

**Quick Example**:

```csharp
// Register service (uses env vars: NATS_ACCOUNT_SIGNING_SEED, NATS_ACCOUNT_PUBLIC_KEY)
services.AddSingleton<INatsTokenMintingService, NatsTokenMintingService>();

// Mint credentials
var creds = mintingService.MintNatsUserCreds(new NatsCredsRequest
{
    userName = "user-001",
    allowPubs = new List<string> { "events.>" },
    allowSubs = new List<string> { "events.>" },
    expMs = 3600_000 // 1 hour
});
```

**Environment Variables** (see [Environment Variables](./EnvironmentVariables.md)):

- `NATS_ACCOUNT_SIGNING_SEED`: Account signing key seed (highly confidential)
- `NATS_ACCOUNT_PUBLIC_KEY`: Main account public key

### 📋 Subject Builders (External Package)

**Purpose**: Type-safe subject construction (available via external schema packages, e.g. for connection loops, `cloops.nats.schema`). You can build your own package that provides schema.

**Note**: Subject builders are defined in external packages and are **optional**. You can use plain subject strings directly with the SDK.

**Using Subject Builders** (if available from external package):

```csharp
var sb = new CPSubjectBuilder(cnc); // From external schema package
var subject = sb.EventSubjects("cloudpathology_test").P_EffectTriggered;
await subject.Publish(new EffectTriggered { Id = "123" });
```

**Using Plain Subject Strings** (SDK-native approach):

```csharp
var cnc = new CloopsNatsClient();
await cnc.PublishAsync("CP.test.EffectTriggered", new EffectTriggered { Id = "123" });
```

using a schema package will allow you to -

- **Strong typing** for all messages, subjects and their associations. This is provided through `cloops.nats.schema`.
- **Compile-time safety** for event publishing
- **Well-defined patterns** for message governance

These schemas are specific to organization functions and therefore are not included in this SDK. You'd typically want to only allow one schema per subject for reliability. Make sure to version your schemas to be backward compatible.

### 📤 NATS Core Publishing

**Purpose**: Lightweight, fire-and-forget message publishing for high-throughput scenarios.

**Characteristics**:

- **At-most-once delivery**: Messages may be lost if no subscribers are available
- **Low latency**: Minimal overhead for real-time communication
- **Stateless**: No message persistence or durability guarantees

**Use Cases**:

- Real-time notifications
- Telemetry data
- Non-critical updates

**Example**:

```csharp
var cnc = new CloopsNatsClient();
var sb = new CPSubjectBuilder(cnc);
var subject = sb.EventSubjects("cloudpathology_test").P_EffectTriggered;
await subject.Publish(new EffectTriggered { Id = "123" });
```

### 📦 JetStream Publishing

**Purpose**: Durable, reliable message publishing with persistence and delivery guarantees.

**Characteristics**:

- **At-least-once delivery**: Messages are persisted and guaranteed delivery
- **Stream persistence**: Messages stored in streams for replay and durability
- **Acknowledgment support**: Confirm successful message processing
- **Short outages**: a failed publish is tried once more by default. A server restart needs more attempts or an outbox, see [Short outages](./Outages.md#publishing)
- **ACK/NAK contract**: Implemented. Handlers return `Task<NatsAck>`; processor ACKs or NAKs JetStream messages accordingly.

**Use Cases**:

- Critical business events
- Audit trails
- Data synchronization between services

**Example**:

```csharp
var cnc = new CloopsNatsClient();
var sb = new CPSubjectBuilder(cnc);
var subject = sb.EventSubjects("cloudpathology_test").P_EffectTriggered;
await subject.StreamPublish(new EffectTriggered { Id = "123" }, dedupeId: "unique-123");
```

> Please note: subject builders, subjects and their associated message type bindings are external to this SDK. Please use your own implementations for these.

## 🏛️ Examples Project Architecture

**Purpose**: Demonstrate SDK usage as a separate consumer project.

**Project Structure**:

- **Separate executable project**: `examples/cloops.nats.examples.csproj`
- **SDK consumption**: References SDK as DLL through project reference
- **Command-line interface**: Complete CLI for running all examples
- **Production patterns**: Shows real-world usage scenarios

**Available Examples**:

- `dotnet run pub` - Basic NATS Core publishing
- `dotnet run req` - Request-reply communication
- `dotnet run locking` - distributed lock demo
- `dotnet run minting` - jwt minting demo

**Example Files**:

- **`ConsumerExample.cs`**: Comprehensive consumer examples
- **`NatsConsumerHost.cs`**: Host and DI setup for consumers
- **`TokenMintingExample.cs`**: How to mint a JWT programmatically. Note: only works when you are using NATS decentralized auth.

## 🔧 SDK Components

### Core Classes

**Client & Connectivity**:

- **`Client/CloopsNatsClient*.cs`**: Main SDK client for NATS operations and connection management
- **`CloopsNatsClient`**: Primary interface for all NATS operations
- **`CloopsNatsClientOptions.cs`**: Optional timeouts, logger factory and `NatsOpts` escape hatch for `CloopsNatsClient`

**Consumer Framework**:

- **`NatsSubscriptionProcessor*.cs`**: Handles consumer registration and message routing (both NATS Core and JetStream)
- **`NatsSubscriptionQueue.cs`**: Queue management for consumer groups and batch processing
- **`NatsConsumerAttribute.cs`**: Attribute for marking consumer methods with configuration options

**Serialization & Utilities**:

- **`Util.cs`** / **`BaseNatsUtil`**: Type conversion utilities for NatsMsg processing and JSON serialization
- **`CloopsSerializer.cs`**: Custom serializer implementation with camelCase naming and flexible number handling
- **Method overloading**: Handles both `NatsMsg<byte[]>` and `INatsJSMsg<byte[]>` message types

**Infrastructure Services**:

- **`NatsMetricsService.cs`**: Metrics collection using System.Diagnostics.Metrics
- **`NatsTokenMintingService.cs`**: Programmatic NATS credential generation
- **`KV/Locking/`**: Distributed locking using NATS Key-Value stores
- **`SubjectMatcher.cs`**: Efficient subject pattern matching for wildcard subscriptions

**Note**: Subject builders, message schemas, and event definitions are provided by external packages (e.g., `cloops.nats.schema`). The SDK works with any strongly-typed message types.

> There is an quick example of schema in examples folder.
