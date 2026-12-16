# Arbeidstilsynet.Receiver

Client library for consuming _meldinger_ (messages/notifications) from **MeldingerReceiver**.

MeldingerReceiver receives meldinger from external sources — primarily Digdir's Altinn
platform — scans and stores them, and notifies registered consumers over a Valkey (Redis)
stream. This package lets a consumer application subscribe to that stream, react to new
meldinger, and download the structured data and documents that belong to them.

> Domain terms are kept in Norwegian on purpose (e.g. `Melding`, `ConsumerManifest`) to stay
> consistent with the naming used across the domain.

## 📦 This client integrates with a MeldingerReceiver container

This package is a **client** — it does not host the receiver itself. It talks to a running
MeldingerReceiver service, distributed as the container image
[`ghcr.io/arbeidstilsynet/receiver`](https://github.com/Arbeidstilsynet/receiver/pkgs/container/receiver).

**Use the container image tag that matches this package's version.** The NuGet package and the
container image are built and released together from the same version, so a given package
version is verified against the container image carrying the same tag:

```
Arbeidstilsynet.Receiver  vX.Y.Z   ⟷   ghcr.io/arbeidstilsynet/receiver:X.Y.Z
```

Point `MeldingerReceiverApiConfiguration.BaseUrl` at that container, and connect both the
container and this client to the same Valkey (Redis) instance. Running mismatched versions is
not supported and may break message compatibility.

## 🧑‍💻 Getting started

### 1. Register the receiver

Register MeldingerReceiver and your consumer in the service collection. Use
`AddMeldingerReceiverWithBackgroundService<T>` to also start a hosted background service that
listens on the stream and dispatches new meldinger to your consumer:

```csharp
using Arbeidstilsynet.Receiver.DependencyInjection;

services.AddMeldingerReceiverWithBackgroundService<MyMeldingerConsumer>(
    new ValkeyConfiguration { ConnectionString = "localhost:6379" },
    new MeldingerReceiverApiConfiguration { BaseUrl = "https://your-receiver-host" }
);
```

Your consumer (`T`) is registered as a scoped `IMeldingerConsumer`. If you want to wire the
dependencies yourself (for example in tests), call `AddMeldingerReceiver(...)` instead, which
registers everything except the background listener.

> `BaseUrl` must point at a MeldingerReceiver container whose tag matches this package's version
> (see [above](#-this-client-integrates-with-a-meldingerreceiver-container)), and
> `ConnectionString` must reference the same Valkey instance the container is connected to.

The client talks to Valkey through [Valkey GLIDE](https://glide.valkey.io/), which ships a native
library for Windows, macOS and glibc-based Linux (x64/arm64). Alpine (musl) images are not supported.
Valkey commands issued by the client are traced as child spans on the `AT.Common.MeldingerReceiver`
activity source (registered by `AddReceiverInstrumentation()`). `ValkeyConfiguration.TracesEndpoint`
(for example `grpc://otel-collector:4317`) and `TracesSamplePercentage` (default 1) additionally enable
GLIDE's native exporter, but those spans are not linked to your application's traces until
[valkey-glide-csharp#162](https://github.com/valkey-io/valkey-glide-csharp/issues/162) is resolved.

### 2. Implement `IMeldingerConsumer`

`IMeldingerConsumer` is the single contract you implement. It tells the receiver **what** your
consumer subscribes to (`ConsumerManifest`), **how** it should be polled, and **what to do**
when a new melding arrives (`ConsumeMelding`).

Before dispatching a notification (including redrive), the client refetches the melding from
the receiver API so the consumer receives current metadata and document references rather
than the stream snapshot. If the melding is missing or the fetch fails, the consumer is not
called; the error is logged and it counts as a failed delivery attempt.

| Member             | Purpose                                                                                                                   |
| ------------------ | ------------------------------------------------------------------------------------------------------------------------- |
| `ConsumerManifest` | Declares the consumer's unique name and which app registrations (`AppId` + `MessageSource`) it should receive meldinger for. |
| `PollInterval`     | Backup poll interval in milliseconds. Delivery is push-based, so polling is only a safety net. `null` uses the default (1h). |
| `MaxConcurrency`   | Maximum number of meldinger processed in parallel. `null` means sequential processing (1).                                |
| `MaxDeliveryAttempts` | Optional. Delivery attempts before a failing melding is moved to the dead-letter queue. `null` uses the default (3).    |
| `RetryMinIdleTime` | Optional. Milliseconds a failed melding waits before it is retried. `null` uses the default (120000 = 2 min).             |
| `ConsumeMelding`   | Called for each new `Melding`. **Throw** to signal failure. The melding is retried and then dead-lettered (see below).    |

```csharp
using Arbeidstilsynet.MeldingerReceiver.Domain.Data;
using Arbeidstilsynet.Receiver.Ports;

public class MyMeldingerConsumer(
    IMeldingerAdapter meldingerAdapter,
    IOrderService orderService,
    ILogger<MyMeldingerConsumer> logger
) : IMeldingerConsumer
{
    private const string OrderAppId = "my-order-app";

    public ConsumerManifest ConsumerManifest =>
        new()
        {
            ConsumerName = "my-consumer",
            AppRegistrations =
            [
                new() { AppId = OrderAppId, MessageSource = MessageSource.Altinn },
            ],
        };

    // Use the defaults: hourly backup poll, sequential processing.
    public int? PollInterval => null;
    public int? MaxConcurrency => null;

    public async Task ConsumeMelding(Melding newMelding)
    {
        // Route on ApplicationId if your consumer handles more than one app.
        if (newMelding.ApplicationId != OrderAppId)
        {
            throw new InvalidOperationException(
                $"Unexpected ApplicationId '{newMelding.ApplicationId}' for melding {newMelding.Id}."
            );
        }

        // Download and deserialize the structured data (JSON) into your own model.
        if (await meldingerAdapter.FetchStructuredData<OrderForm>(newMelding) is not { } form)
        {
            throw new InvalidOperationException(
                $"Melding {newMelding.Id} has no structured data to process."
            );
        }

        // Do your work. Throwing here makes the receiver retry the melding later.
        await orderService.Process(form, newMelding.Id, newMelding.AttachmentIds);

        logger.LogInformation("Processed melding {MeldingId}", newMelding.Id);
    }
}
```

### 3. Fetch structured data with `IMeldingerAdapter`

A `Melding` carries **references** (`MainContentId`, `StructuredDataId`, `AttachmentIds`), not
the document contents themselves. Inject `IMeldingerAdapter` and call
`FetchStructuredData<T>` to download and deserialize the structured data (always JSON) into your
own type:

```csharp
Task<TStructuredData?> FetchStructuredData<TStructuredData>(Melding melding);
```

It returns `null` when the melding has no structured data, so pattern-match the result before
using it (as shown above). `TStructuredData` is your own DTO that mirrors the form's JSON shape.

## 📨 The `Melding` record

`ConsumeMelding` receives a `Melding` describing a received message:

| Property           | Type                         | Description                                                                               |
| ------------------ | ---------------------------- | ----------------------------------------------------------------------------------------- |
| `Id`               | `Guid`                       | Unique id of the melding. Assume the same id can be resubmitted (redrive).                 |
| `Source`           | `MessageSource`              | Where the melding came from (`Altinn` or `Api`).                                           |
| `ApplicationId`    | `string`                     | The app that produced the melding — use it to route between handlers.                      |
| `ReceivedAt`       | `DateTime`                   | When the melding was received.                                                             |
| `MainContentId`    | `Guid?`                      | Reference to the human-readable main document (e.g. a PDF form), if any.                   |
| `StructuredDataId` | `Guid?`                      | Reference to the structured JSON payload, if any — fetched via `FetchStructuredData<T>`.   |
| `AttachmentIds`    | `List<Guid>`                 | References to supplementary attachment documents, if any.                                  |
| `Tags`             | `Dictionary<string, string>` | Tags supplied by the sender.                                                               |
| `InternalTags`     | `Dictionary<string, string>` | Tags added internally by the receiver.                                                     |

For meldinger received from Altinn, `MainContentId`, `StructuredDataId`, and each value in
`AttachmentIds` are the IDs of the corresponding Altinn data elements. This lets consumers use
the same ID to identify a document in the receiver and its source data element in Altinn.

Altinn file metadata is copied into `Document.Tags` for main content, structured data and
attachments. The receiver also adds `AltinnId` and `AltinnDataType` when available. These
canonical tags take precedence over application metadata with the same key. Conflicting
values produce a warning containing the key and document ID, but not the metadata values;
identical values do not produce a warning. This applies to webhook ingestion, recovery and
manual instance processing.

## ♻️ Delivery, retry and dead-letter semantics

- Delivery is **push-based** over a Valkey stream; the `PollInterval` job is only a backup.
- `ConsumeMelding` should be **idempotent**: a melding with the same `Id` can be delivered more
  than once.
- **Throw from `ConsumeMelding` to signal failure.** Only return normally once the melding has
  been fully handled.
- A failed melding is retried automatically once it has been idle for `RetryMinIdleTime`
  (default 2 min), up to `MaxDeliveryAttempts` deliveries in total (default 3). The listener checks
  for retries at least every `RetryMinIdleTime`.
- After the last failed attempt the melding is moved to the consumer's own **dead-letter queue
  (DLQ)**, the Valkey stream `{meldinger-receiver}:dlq:<ConsumerName>`. The move is atomic: the
  melding is acknowledged on the main stream and added to the DLQ in a single transaction. A
  melding whose consumer crashed during its last attempt is dead-lettered without another attempt.
  The DLQ is never trimmed; it is emptied only by redriving or acknowledging its entries.
- Each DLQ entry stores the melding snapshot together with `original-id` (main stream ID),
  `attempts`, `reason` (`max-attempts` or `migrated`), `error`, `failed-at`, `trace-id` and
  `original-trace-id`.
- Stream entries that cannot be parsed as a `Melding` are acknowledged and logged as errors; they
  are not dead-lettered.
- **`ConsumeMelding` must finish within `RetryMinIdleTime`.** All replicas of a consumer share one
  Valkey consumer, so a melding that is still being processed after `RetryMinIdleTime` can be
  claimed and processed again by another replica.
- **Upgrading from 1.x:** on its first start, each consumer moves its existing pending (unacknowledged)
  entries that have been idle for `RetryMinIdleTime` into the DLQ with reason `migrated`, without
  reprocessing them. This happens once per consumer (tracked by the Valkey key
  `{meldinger-receiver}:dlq-migrated:<ConsumerName>`). Review and redrive them with the endpoints below.

The `meldinger_consumer_pending_melding_count` gauge reports the DLQ length, so alert on it being
above zero. The `meldinger_consumer_melding_retried_count` and
`meldinger_consumer_melding_dead_lettered_count` (tag `reason`) counters track retries and dead-lettered meldinger.

If you host redrive tooling, `MapCommonRedriveEndpoints(...)` exposes endpoints to inspect and
re-drive the dead-letter queue. The endpoint names still say "pending" for compatibility, but they
operate on the DLQ.

| Method | Default path | Behaviour |
| --- | --- | --- |
| `GET` | `/redrive-actions/get-pending-messages` | Returns the dead-lettered meldinger keyed by DLQ entry ID. |
| `POST` | `/redrive-actions/redrive-pending-messages` | Reprocesses all dead-lettered messages, or only the IDs selected by the optional `messageIds` query parameter. Successful messages are removed from the DLQ. |
| `POST` | `/redrive-actions/acknowledge-pending-messages` | Removes all dead-lettered messages, or only the IDs selected by the optional `messageIds` query parameter, from the DLQ without reprocessing them. |

For example, to retry two dead-lettered messages:

```http
POST /redrive-actions/redrive-pending-messages?messageIds=1720000000000-0&messageIds=1720000000001-0
```

These IDs are the **DLQ entry IDs** (Valkey stream message IDs of the DLQ stream) returned as keys by
`get-pending-messages`, not melding IDs or main stream IDs. Unknown or already removed IDs are ignored and
do not contribute to the result counts. Failed messages are reported in `RedriveExceptions` and remain in the DLQ unchanged.
Omitting the query filter (or supplying an empty array) preserves the endpoint's redrive-all
behaviour. The query parameter is also exposed in the consumer host's generated OpenAPI.

For programmatic use, inject `IMeldingerRedriver` and call
`RedrivePendingMessages(IReadOnlyCollection<string> messageIds)` with the DLQ entry IDs. Unlike the HTTP endpoint, an **empty collection redrives
nothing**; use the parameterless `RedrivePendingMessages()` to retry everything.
