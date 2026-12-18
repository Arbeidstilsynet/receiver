# Changelog

All notable changes to this project will be documented in this file.

The format is based on [Keep a Changelog](https://keepachangelog.com/en/1.1.0/),
and this project adheres to [Semantic Versioning](https://semver.org/spec/v2.0.0.html).

## [Unreleased]

## [2.0.0]

### Added

- feat: stream retention. A nightly Quartz job (03:00 Europe/Oslo) deletes melding notifications from the `meldinger-receiver` stream that are older than `Domain__StreamRetention` (default 90 days) and acknowledged by every consumer group. Unacknowledged and undelivered entries are never deleted; consumer groups that keep old entries are logged and counted in `meldinger_stream_retention_blocked_count`. Dead-letter queues are not trimmed. The job is safe with multiple replicas (clustered, no concurrent execution, recovery, `receiver:subscriptions` lock). Set `Domain__StreamRetention` to `00:00:00` to disable it.

### Changed

- refactor(nuget): the Valkey connection is now owned by an internal `ValkeyConnection` that connects asynchronously on first use and retries after a failed attempt. `IConnectionMultiplexer` is still registered and resolves the same shared connection.
- **BREAKING** chore(deps): replaced `StackExchange.Redis` with the native Valkey client [`Valkey.Glide`](https://glide.valkey.io/) in the receiver and the `Arbeidstilsynet.Receiver` package. GLIDE ships native binaries for Windows, macOS and glibc Linux (x64/arm64); Alpine/musl is not supported.
- **BREAKING** chore(deps): removed `OpenTelemetry.Instrumentation.StackExchangeRedis`. `AddReceiverInstrumentation()` now only registers the receiver activity source. Valkey commands are traced as client spans (`db.system.name=valkey`) on the `AT.Common.MeldingerReceiver` / `Infrastructure` activity sources, parented to the current trace. The new optional `ValkeyConfiguration.TracesEndpoint` / `TracesSamplePercentage` settings enable GLIDE's native OpenTelemetry exporter, whose spans are not linked to .NET request traces yet ([valkey-glide-csharp#162](https://github.com/valkey-io/valkey-glide-csharp/issues/162)).
- fix: the Valkey health check pings the server instead of relying on the connection flag, and the Valkey connection is opened lazily so the receiver still starts while Valkey is unreachable. The `ReceiverListener` background service retries connecting to Valkey with exponential backoff (up to 30s) instead of faulting and stopping the host.
- **BREAKING** feat: proper per-consumer dead-letter queue (DLQ) instead of using the consumer group's pending entries list as one. Failed meldinger stay pending and are retried automatically (`XAUTOCLAIM`) after `IMeldingerConsumer.RetryAfterMilliseconds` (default 2 min) and moved to the Valkey stream `{meldinger-receiver}:dlq:<ConsumerName>` after `IMeldingerConsumer.MaxDeliveryAttempts` (default 3) delivery attempts. Both settings are optional default interface members. On first start, each consumer moves its idle pending meldinger to the DLQ once (reason `migrated`) without consuming them; if this fails, it is repeated on the next start. The listener reads and claims at most `MaxConcurrency` meldinger at a time and acknowledges (or dead-letters) each one as soon as it completes, so `ConsumeMelding` only has to finish within `RetryAfterMilliseconds` per melding.
- **BREAKING** feat(nuget): the redrive API works on dead letters, keyed by **dead-letter IDs** (`string`, the stream ID in the DLQ) instead of main stream `RedisValue`s:
  - `IMeldingerRedriver`: `GetPendingMessages()` → `GetDeadLetters()`, `RedrivePendingMessages(...)` → `RedriveDeadLetters(...)`, `AcknowledgePendingMessages(List<string>)` → `DeleteDeadLetters(IReadOnlyCollection<string>)`.
  - `RedriveException` → `ConsumeFailure` (`ValkeyMessageId` → `MessageId`, `ExceptionMessage` → `Error`), `RedriveResult.RedriveExceptions` → `Failures`.
  - `IConstants.Stream.DeadLetterQueueName(...)` / `DeadLetterQueueMigratedKey(...)` return the Valkey keys of a consumer's DLQ.
  - `MapCommonRedriveEndpoints("/redrive-actions")` → `MapDeadLetterEndpoints("/dead-letters")` with `GET /dead-letters`, `POST /dead-letters/redrive?ids=…` (all when `ids` is omitted) and `DELETE /dead-letters?ids=…`. `DELETE` requires `ids` and returns `400` without them, it no longer removes everything. The query parameter `messageIds` is now `ids`. The method returns the `RouteGroupBuilder`, so conventions apply to all endpoints.
- feat(nuget): the `meldinger_consumer_pending_melding_count` gauge reports the DLQ length (XLEN) instead of reading all pending entries. The metric name is unchanged. New counters `meldinger_consumer_melding_retried_count` and `meldinger_consumer_melding_dead_lettered_count` (tag `reason`).
- fix(nuget): stream entries that cannot be parsed as a `Melding` are now acknowledged (and logged) instead of staying pending forever.
- feat: `DELETE /subscriptions/{consumerName}` also deletes the consumer's DLQ and returns `409` for a non-empty DLQ unless `force=true`. `POST /subscriptions/{consumerName}/rename` moves the DLQ to the new name.
- fix: the receiver is safe to run with multiple replicas. Subscription changes are serialized with a Postgres advisory lock and `registered_subscriptions.ConsumerName` is unique; the migration fails while duplicate registrations exist (**check for duplicates before deploying** and reconcile them manually: unsubscribe the obsolete Altinn subscriptions and delete the obsolete rows). Startup migrations run under an advisory lock, after creating the database if it doesn't exist. Concurrent processing of the same melding (webhook, recovery job, `/altinn/process`) no longer fails with a primary key violation; the losing request returns the stored melding, removes its unused uploads and runs the post actions again (at-least-once notification). The stream notification now runs before the Altinn completion, and a failed post action skips the remaining ones, so a melding whose notification failed is not completed in Altinn and is retried by the recovery job.
- fix: changing a consumer's manifest no longer unsubscribes Altinn apps that other consumers still use.
- **BREAKING** fix(nuget): the client is safe to run with multiple replicas. Each replica reads as its own Valkey consumer (`<machine name>-<process id>` instead of the shared `consumer_1`) and renews its claim on meldinger while consuming them, so long-running meldinger are no longer processed twice. Replicas only move meldinger to the DLQ that are still pending for them, and ignore `BUSYGROUP` when creating the group at the same time. Only one redrive per consumer runs at a time: `IMeldingerRedriver` throws the new `RedriveInProgressException` and `POST /dead-letters/redrive` returns `409`; a redrive that loses its lock stops and keeps the remaining and consumed dead letters in the DLQ (reported as failures). `IMeldingerConsumer.RetryAfterMilliseconds` now only limits how quickly meldinger of a stopped replica are retried, and must be at least 1000 (smaller values are raised). The consumer registration on startup is retried with backoff until it succeeds instead of being skipped after one failure. Aggregate the DLQ gauge with `max by (consumerName)` across replicas.

### Fixed

- fix(nuget): consumers create their consumer group only while stream retention does not hold `{meldinger-receiver}:group-creation-lock`, and otherwise wait, so retention can't trim entries of a group created while it runs.

## [1.18.1]

### Fixed

- fix: Receiver 1.18.0 failed to start because Quartz 4.10 rejected the `quartz` schema (missing `qrtz_fired_triggers.occurrence_time` and `retry_attempt`, #373). The new migration adds them where missing, so databases patched by hand upgrade as well.

### Changed

- chore(deps): the EF Core model for the Quartz tables now comes from the first-party `Quartz.EntityFrameworkCore` (kept on the same version as `Quartz`) instead of `AppAny.Quartz.EntityFrameworkCore.Migrations.PostgreSQL` (#375). The one-way `MoveToQuartzEntityFrameworkCore` migration brings existing tables to the Quartz 4.10 schema without touching their data.

## [1.18.0]

### Changed

- build: `TreatWarningsAsErrors` is enabled in all projects and all existing build warnings are fixed.
- docs(nuget): added missing XML documentation for public types in `Arbeidstilsynet.Receiver`.
- fix(nuget): `RedriveException.ValkeyMessageId` defaults to an empty string and `RedriveResult.RedriveExceptions` to an empty list instead of `null`.

### Security

- chore(deps): pin `Microsoft.Bcl.Cryptography` to `11.0.1` ([GHSA-jhxf-6qff-p2jg](https://github.com/advisories/GHSA-jhxf-6qff-p2jg)).

## [1.17.2]

### Changed

- chore: update quartz postgres extensions to latest v3

## [1.17.1]

### Changed

- chore(deps): update non major dependencies

## [1.17.0]

### Added

- feat(api): `DELETE /subscriptions/{consumerName}?force=false` deletes a consumer registration and its consumer group on the valkey stream. Altinn subscriptions are only removed for apps no other consumer is registered for. Returns `409 Conflict` if the consumer has unacknowledged messages, unless `force=true`.
- feat(api): `POST /subscriptions/{consumerName}/rename` renames a consumer. The new consumer group gets the old group's read position and unacknowledged messages, so nothing is replayed or lost; the old registration and consumer group are removed.
- feat(nuget): `IMeldingerClient.DeleteConsumer` and `IMeldingerClient.RenameConsumer`.

## [1.16.0]

### Changed

- build: the receiver service now runs on .NET 11 (SDK `11.0.100`). The NuGet package `Arbeidstilsynet.Receiver` now multi-targets `net10.0` and `net11.0`, so .NET 10 consumers are still supported.
- build(docker): the runtime image is now `mcr.microsoft.com/dotnet/aspnet:11.0-resolute-chiseled-extra` (Ubuntu 26.04 "resolute", still distroless and non-root).
- chore(api): the OpenAPI document is generated with Microsoft.OpenApi 3 and now includes additional XML-doc descriptions; `ContentType.parameters` is no longer nullable in the generated client.

## [1.15.2]

### Security

- build(docker): the runtime image is now the distroless `mcr.microsoft.com/dotnet/aspnet:10.0-noble-chiseled-extra` instead of `aspnet:10.0-alpine`, which removes the Alpine `libssl3`/`libcrypto3` vulnerabilities. The image has no shell, `curl` or package manager, and runs as non-root (`app`, UID 1654) by default. Container healthchecks that use `curl` or `sh` must switch to HTTP probes (`/healthz/live`, `/healthz/ready`).

## [1.15.1]

### Changed

- chore(deps): update non major dependencies

## [1.15.0]

### Fixed

- fix: If we are receiving a response including an error message from our antivirus service, we automatically set the ScanResult to `UNKOWN`, which makes the attachment indirectly unsafe to use and might be a problem for workflows depending on it. Now, if we are getting a result with an explicit error type, we are throwing an exception to interrupt the workflow - making it retryable from hand.

## [1.14.0]

### Changed

- **BREAKING (cluster-internal API):** attachment soft deletion is simplified to a plain state change. The preview/`apply`/`expectedRevision` flow, the `attachment-detachments` and `attachment-restorations` endpoints and the `AttachmentDetachmentRequest`/`AttachmentDetachmentResponse` types are removed. Use `DELETE /meldinger/{meldingId}/documents/{documentId}` and `POST /meldinger/{meldingId}/documents/{documentId}/restore` instead; both return `204 No Content`, `404` when the document is not on the melding, and `400` for main content and structured data.
- **BREAKING (cluster-internal API):** the `includeDeleted` query parameter is removed from all reads. Use the new `GET /meldinger/{meldingId}/documents/deleted` to list soft-deleted attachments. `Document.isDeleted` is replaced by `Document.deletedAt`.
- Soft deletion is stored in a new `documents.DeletedAt` column with an EF Core global query filter instead of the `DetachedAttachment` document type. A migration converts existing detached attachments.
- fix(consumer): drop the redundant identity check after refetching a melding; a missing melding or failed fetch still leaves the notification unacknowledged.

## [1.13.0]

### Changed

- **BREAKING (npm):** the npm package is renamed from `@arbeidstilsynet/receiver-types` to `@arbeidstilsynet/receiver` and now ships a typed fetch SDK generated by [`@hey-api/openapi-ts`](https://heyapi.dev/) (compiled ESM JavaScript + `.d.ts`) instead of `openapi-typescript` declarations. This is breaking for consumers of the old types package, which will be deprecated: install `@arbeidstilsynet/receiver`, drop `openapi-fetch`, create a client with `createClient`/`createConfig` from `@arbeidstilsynet/receiver/client`, call SDK functions (e.g. `getMeldinger`, `getSubscriptions`) and import schema types by name (e.g. `Melding`, `ConsumerManifest`). See the package README. The NuGet package and container image are unchanged.
- `POST /meldinger` now also accepts `Metadata` as a single multipart form field containing a JSON object of string values (`Metadata={"key":"value"}`), which is what the generated `postMeldinger` sends. Bracketed `Metadata[key]` fields keep working as before (non-breaking). Invalid JSON, non-string values, or sending both forms in one request return `400 Bad Request`.
- ci: `pnpm generate:types` is replaced by `pnpm generate:client`; the PR drift check now covers `src/generated/api-client` and the npm package is built with `pnpm --filter @arbeidstilsynet/receiver build` before publishing.

## [1.12.2]

### Changed

- chore(deps): update Arbeidstilsynet.Common.Altinn to 4.3.0. Local Altinn organization test tokens now default to authentication level 4 instead of 2. Tests can optionally override `Infrastructure__AltinnConfiguration__LocalAuthenticationLevel` (1 through 4); TT02 and Production authentication are unchanged.

## [1.12.1]

### Fixed

- fix(security): pin multi-architecture Alpine 3.24 container images to .NET SDK 10.0.403 and ASP.NET runtime 10.0.14, the patched versions for [CVE-2026-111497](https://github.com/dotnet/announcements/issues/494).

## [1.12.0]

### Added

- feat(consumer): support redriving selected pending Valkey stream messages through `IMeldingerRedriver.RedrivePendingMessages(messageIds)` and the optional `messageIds` query filter on `MapCommonRedriveEndpoints()`. Unknown or already acknowledged IDs are ignored; unsuccessful messages remain pending.

### Fixed

- fix(consumer): paginate pending-message lookups so inspection, acknowledgement and redrive include messages beyond the first ten pending entries.

## [1.11.2]

### Fixed

- fix(consumer): refetch meldinger before listener and redrive dispatch so consumers receive current metadata and attachment references after soft deletion. Reject missing meldinger and identity changes without acknowledging the notification.

## [1.11.1]

### Changed

- chore(nuget): standardize package authorship, MIT license metadata, embedded icon, and project/repository links for NuGet prefix reservation.

## [1.11.0]

### Added

- feat: add preview and revision-checked soft deletion and restoration of attachments for all message sources and applications. Main content and structured data cannot be deleted.
- feat: hide deleted attachments from document and melding reads by default, with `includeDeleted=true` on listings and metadata lookups. Restore deleted attachments before downloading them.

## [1.10.3]

### Changed

- chore(deps): update .NET SDK, runtime images, and .NET dependencies.
- chore(deps): update non-major dependencies and build tooling.

## [1.10.2]

### Fixed

- fix(altinn): stop storing user-supplied filenames for attachments. Use sanitized data types and document IDs instead, preserving the stable filenames of PDF main content and structured data.
- fix(altinn): derive canonical file extensions from an explicit Content-Type allowlist, omitting extensions for unknown types without consulting the original filename.

### Changed

- Altinn attachments without a data type use `document` in the generated filename. Attachments without an Altinn data element ID use a generated Receiver document ID in both the document and filename.
- Existing stored documents and direct (non-Altinn) uploads keep their existing filenames.

## [1.10.1]

### Changed

- chore(deps): update gcp storage client to v5

## [1.10.0]

### Changed

- chore(deps): update quartz (job scheduling) to v4 and enable clustering so that it can run smoothly on multiple instances.

## [1.9.6]

### Changed

- chore(deps): update non major dependencies

## [1.9.5]

### Fixed

- fix(altinn): propagate file metadata to document tags for main content, structured data and attachments.
- fix(altinn): retain canonical `AltinnId` and `AltinnDataType` tags on metadata collisions, logging a warning only when the values differ without exposing metadata values.

### Changed

- chore(deps): update Arbeidstilsynet.Common.Altinn from 4.0.3 to 4.0.5.

## [1.9.4]

### Fixed

- fix(altinn): request `altinn:serviceowner/instances.read` in addition to `altinn:events.subscribe` for the Altinn events client.

## [1.9.3]

### Fixed

- fix(altinn): update Arbeidstilsynet.Common.Altinn to 4.0.2, which generates unique Maskinporten grants (`jti`) and shares the token cache across scopes. Fixes the Maskinporten 400 `invalid_grant` "Grant has been used before" (MP-012).

## [1.9.2]

### Changed

- feat(altinn): update Arbeidstilsynet.Common.Altinn to 4.0.1 for improved exception messages.

### Fixed

- fix(altinn): restore per-client Maskinporten scopes, including the required `altinn:events.subscribe` scope for creating and reading event subscriptions.

## [1.9.1]

### Fixed

- fix(altinn): request the shared Maskinporten scopes (`altinn:serviceowner/instances.read` and `altinn:serviceowner/instances.write`) for all Altinn clients again, replacing the per-client scopes. The `altinn:events.subscribe` scope requested by the events client was rejected by Maskinporten with a 400.

## [1.9.0]

### Changed

- feat(altinn): use Arbeidstilsynet.Common.Altinn 4.0.0 API clients and package-provided storage and subscription adapters.
- feat(altinn): configure explicit target environments and per-client Maskinporten scopes.
- fix: propagate cancellation tokens through post-persistence actions.

## [1.8.8]

### Changed

- feat(altinn): use Altinn data element IDs as document IDs and document this behavior for consumers.

## [1.8.7]

### Added

- feat: altinn endpoint to complete single, non completed instance (for testing or cleaning up)

## [1.8.6]

### Changed

- chore: support docker multi platform build

## [1.8.5]

### Changed

- chore(deps): update dependency mapster to v10

## [1.8.4]

### Changed

- chore(deps): update dependency stackexchange.redis to v3

## [1.8.3]

### Added

- feat: enhanced `IMeldingerAdapter` to support providing of custom `JsonSerializerOptions`

## [1.8.2]

### Changed

- chore: moved the .NET solution into `src/` and updated build references
- docs: rewrote the published package README with a consumer implementation guide

## [1.8.1]

### Changed

- chore(deps): updated all patch and minor dependencies

## [1.8.0]

### Added

- feat(altinn): add `POST /altinn/process/{appId}/{instanceGuid}` endpoint to process a single registered Altinn instance. Returns `200 OK` with the processed melding ID on success, `400 Bad Request` when the instance is not in a processable state (not a non-completed instance), and `404 Not Found` when the instance cannot be found within the app's registrations.

## [1.7.0]

### Added

- feat(altinn): add `GET /altinn/instances/{instanceGuid}/metadata` to retrieve instance metadata including process status.
- feat(altinn): add `GET /altinn/instances/{instanceGuid}/data-elements` to enumerate data elements on an instance.
- feat(altinn): add `GET /altinn/instances/{instanceGuid}/data-elements/{dataElementId}` to download a specific data element.

### Changed

- feat(altinn): resolve instance lookups across registered apps via Altinn storage queries instead of limiting to non-completed instances.

## [1.6.5]

### Fixed

- fix(ci): restore SBOM attestation image reference format to `receiver:<version>@sha256:<digest>` (revert 1.6.4)

## [1.6.4]

### Fixed

- fix(ci): attest SBOM against the version-tagged NAIS image reference (`receiver:<version>:sha256:<digest>`) so it actually matches the deployed image identity. nth time's the charm.

## [1.6.3]

### Fixed

- fix(ci): attest SBOM against the version-tagged NAIS image reference (`receiver:<version>@sha256:<digest>`) so it matches the deployed image identity.

## [1.6.2]

### Fixed

- fix(ci): use `nais/docker-build-push` image and digest outputs directly for `nais/attest-sign` so SBOM attestations are created for the deployed NAIS registry image reference.

## [1.6.1]

### Fixed

- fix(ci): use the GHCR manifest digest after mirroring the release image from the NAIS registry, so SBOM attestation and signing target the actual GHCR image reference.

## [1.6.0]

### Added

- ci: Added npm package based on open api typescript definitions. This package is published to npmjs.com as `@arbeidstilsynet/receiver-types` and can be used by consumer applications to get type safe access to the API. The package is automatically published on new releases via the publish workflow.
- docs: describe npm type package publishing and csproj-driven versioning

## [1.5.2]

### Changed

- chore(ci): generate and sign SBOM attestations for Receiver images published to GHCR

## [1.5.1]

### Added

- feat: added `Validated` on `AltinnEventsSubscription`, which indicates that Altinn has successfully validated the subscription.
- feat: add `POST /altinn/subscriptions/{id}/retrigger-altinn-validation` endpoint to re-trigger Altinn subscription validation. Checks current validation state first and only re-posts if not yet validated. Intended for operators to recover from transient Altinn infrastructure failures without requiring consumer app redeployment.

## [1.5.0]

### Added

- feat: add `GET /meldinger/by-short-id/{shortId}` endpoint to resolve a melding by its short id (the trailing 12 hex characters of the melding GUID). Returns `404` when no melding matches and `409 Conflict` with the list of matching full ids when the short id is ambiguous. Lookups are backed by a stored, indexed computed column so they remain fast as the table grows. The `IMeldingerClient` SDK exposes this via `GetMeldingByShortId`, which throws `MeldingShortIdCollisionException` on collisions.

## [1.4.0]

### Added

- feat: updated `IMeldingerConsumer` to include `MaxConcurrency`. If not set, it defaults to 1. If set to a value > 1, the consumer will consume tasks parallel instead of sequential.

## [1.3.0]

### Added

- feat: add optional key (meldingId) in `PostMeldingBody` to avoid duplicate persistence when receiving the same request twice.

## [1.2.11]

### Fixed

- fix: fixed missing service when starting with the SkipVirusScan flag.

## [1.2.10]

### Fixed

- chore: bump `Arbeidstilsynet.Common.Altinn` to v3.1.1 which includes a fix for potential null reference exceptions.

## [1.2.9]

### Fixed

- fix: fixed RuntimeException when starting with the SkipVirusScan flag.

## [1.2.8]

### Added

- chore: added flag to skip virus scanning. This can be useful when running integration tests in docker.

### Fixed

- fix: The `MeldingerClient` implementation returned a mismatching dto from what we get in return from our internal API. Get melding detials via this client is working as it should now

## [1.2.7]

### Changed

- feat: updated Arbeidstilsynet.Common.Altinn package to save more altinn metadata, e.g. the provided dialogId

## [1.2.6]

### Fixed

- fix: remove unncessary `Database.EnsureCreated()` calls

## [1.2.5]

### Security

- chore(deps): remove unused otel exporter package and update otel instrumentation to latest versions

## [1.2.4]

### Changed

- Migrated to new (non-deprecated) configuration API from `Arbeidstilsynet.Common.AspNetCore.Extensions` (upgraded to 2.5.1)
- Updated NuGet dependencies

## [1.2.3]

### Fixed

- Added explicit `[FromServices]` attribute to `IMeldingerRedriver` parameters in `MapCommonRedriveEndpoints` to ensure correct service resolution in minimal API endpoint handlers.

## [1.2.2]

### Fixed

- Throw exception when altinn file metadata is missing required fields, instead of falling back to a dummy value.

## [1.2.1]

### Fixed

- fix: Install curl as last step in dockerfile to make internal healthcheck via curl available. This was unintentionally removed during refactoring.

## [1.2.0]

### Changed

- chore: Applied new hexarch v3 (updated file structure and renamed all hexarch related terms we used)

## [1.1.3]

### Removed

- Removed the adhoc function to set the main document. This is no longer necessary since the database migration is now complete.

## [1.1.2]

### Changed

- Applied new file structure for this repository. All files which are required to build and run the receiver are now placed under `./src`. Also added documentation which can be found within the `./documentation` directory.

## [1.1.1]

### Fixed

- Nothing changed from 1.1.0, just fixed a pipeline issue which caused the publish workflow to fail.

## [1.1.0]

### Added

- Added adhoc function to set the main document, and re-publish the melding. This is necessary due to incomplete info in the db-layer during normal database migration.

### Changed

- Differentiate between MainContent and StructuredData on Melding
- Add Tags to Documents
- Add GetMeldinger to IMeldingerClient
- Treat structured data and main content as clean when coming from Altinn (since they are both generated based on the DataModel of the instance)
- Consumers should assume a melding can be republished, and should update their internals if they get another melding with the same meldingId.

## [1.0.0]

### Added

- feat: possibility to configure altinn app related config via env variables

### Changed

- chore: moved all core `receiver` functionality from the meldinger repo to this repository. We will from now on start tracking changes, and deploy changes in this repository

## [0.X.X]

### Fixed

- fix: reverted the way we handled valkey consumers since it created unnecessary overhead. With this change, each consumer is creating one valkey consumer group, and filters relevant messages based on its `AppRegistrations`.

### Added

- feat: added possibility to define multiple `AppRegistrations` per consumer. The contract which defines this is called `ConsumerManifest` and is to be defined by potential consumers / when using the `POST /subscriptions` endpoint. This makes it possible that one consumer can consume e.g. multiple altinn apps.
