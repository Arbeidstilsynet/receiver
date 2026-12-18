# Architecture

The `receiver` service is designed to be used as a publisher, which means it requires a set of consumers to work as intended. The workflow goes as follows:

1) a `consumer` notifies the `receiver` with a so called `ConsumerManifest`, which basically contains a list of sources the consumer is interested in.
2) the `receiver` registers the consumer, and (if necessary) also sets up a subscription to an altinn app
3) the `receiver` will from now on be ready to receive messages / documents from these sources and:

- process these messages (virus scan / document storage / persistence of structured data)
- notify all consumers if a new message is available

4) each `consumer` is (technically) responsible on its own to read / consume messages from valkey. But the `Arbeidstilsynet.Receiver` nuget package will provide convenience methods and extensions to fix this.

The following diagram illustrates with which kind of external services the **receiver** app communicates:

![architecture](./diagrams/architecture.svg)

## Event driven `Melding` distribution

![valkey](./diagrams/stream.svg)
## Document soft deletion

Only attachments can be soft-deleted, for every application and message source. Deleting
main content or structured data returns `400 Bad Request`. The database row, metadata and
stored file are kept, nothing is deleted in Altinn, and no new message notification is published.

- `DELETE /meldinger/{meldingId}/documents/{documentId}` soft-deletes an attachment.
- `POST /meldinger/{meldingId}/documents/{documentId}/restore` restores it.
- `GET /meldinger/{meldingId}/documents/deleted` lists soft-deleted attachments with `deletedAt`.

Delete and restore are idempotent and return `204 No Content`, or `404` when the document does
not belong to the melding. Soft-deleted attachments are hidden from every other read: melding
lookups and listings (`attachmentIds`), document listings, document metadata and downloads.
Restore an attachment before downloading it.
These operations rely on cluster network access restrictions, not endpoint authentication.

## Consumer management

Every consumer is a Valkey **consumer group** (named after `ConsumerName`) on the shared
`meldinger-receiver` stream. Removing a consumer destroys its group; the stream itself is never deleted.

Each consumer also has its own **dead-letter queue (DLQ)**, the stream
`{meldinger-receiver}:dlq:<ConsumerName>`, managed by the `Arbeidstilsynet.Receiver` client. Failed
meldinger stay pending in the consumer group and are retried with `XAUTOCLAIM` once they have been
idle for the retry delay (default 2 min). After the last attempt (default 3) the client moves them to the
DLQ in one `MULTI` transaction (`XADD` to the DLQ + `XACK` on the main stream), so the consumer group's
pending entries list only holds in-flight work. The client's `IMeldingerRedriver` and `/dead-letters`
endpoints list, redrive and delete dead letters (entries in the DLQ). The `{meldinger-receiver}` hash tag keeps the DLQ in the same cluster slot as the main stream.
The marker key `{meldinger-receiver}:dlq-migrated:<ConsumerName>` records that the one-time move of
pending meldinger from 1.x clients to the DLQ has been done.

- `DELETE /subscriptions/{consumerName}?force=false` removes the registration and the consumer group,
  together with its DLQ and migration marker, and returns `204 No Content`. It returns `404` when none of the
  registration, group and DLQ exists, and `409` when the group still has unacknowledged (pending) messages or the
  DLQ is not empty, unless `force=true`. Altinn app subscriptions are only removed
  when no other consumer still registers the same app.
- `POST /subscriptions/{consumerName}/rename` with `{ "newConsumerName": "..." }` moves the registration
  to the new name, copies the consumer group state (read position and pending messages) and renames the DLQ
  and migration marker, so the consumer neither replays history nor loses messages. Dead letters keep their IDs.
  Then the old group is removed. It returns the
  updated `ConsumerManifest`, `400` for an invalid name, `404` for an unknown consumer, and `409` when
  the new name is already in use (registration, group or non-empty DLQ). Altinn subscriptions are not touched.

Rename runbook:

1. Stop (scale down) the app that uses the old consumer name, so it neither reads from the stream nor
   re-registers itself.
2. Call the rename endpoint (or `IMeldingerClient.RenameConsumer`).
3. Deploy the app with the new consumer name.

Subscription changes are serialized (see below), but a still-running old app re-registers itself through
`POST /subscriptions` after the rename and recreates the old group. The copy keeps the delivered position, but delivery counts of pending
messages are reset. Stream retention never deletes pending entries.
These operations rely on cluster network access restrictions, not endpoint authentication.

## Stream retention

The `meldinger-receiver` stream keeps a melding notification for `Domain__StreamRetention` (default 90 days)
**after** it was added, and only deletes it once **every** consumer group has acknowledged it. The Quartz job
`StreamRetentionJob` runs nightly at 03:00 (Europe/Oslo):

1. it computes the cut-off as the oldest of: now − retention, the oldest pending (unacknowledged) entry of each
   group, and the first undelivered entry of each group;
2. it deletes everything before the cut-off with `XTRIM MINID` (stream IDs are millisecond timestamps).

A consumer group that has unacknowledged or undelivered entries older than the retention keeps those entries,
and everything after them, on the stream. Such a group is logged as a warning and counted in
`meldinger_stream_retention_blocked_count` (tag `consumerGroup`). Delete or rename an abandoned consumer so it no
longer blocks retention. `meldinger_stream_retention_deleted_count` counts the deleted entries.
Dead-letter queues are not trimmed: dead letters stay until they are redriven or deleted.

Consumer replicas create their group at the start of the stream on first read, without the
`receiver:subscriptions` lock. To keep such a group from losing entries, retention holds the Valkey key
`{meldinger-receiver}:group-creation-lock` while it reads the groups and trims, and runs `XTRIM` in a transaction
that only executes while it still owns that key. Consumers create their group in a transaction that only executes
while the key does not exist, and otherwise wait for retention to finish.

## Running multiple replicas

Both the receiver and consuming apps can run with several replicas.

Receiver:

- **Subscription changes** (`POST /subscriptions`, delete, rename, retrigger Altinn validation) take one global
  Postgres advisory lock (`receiver:subscriptions`), so replicas of a consumer that register at the same time
  don't create duplicate registrations or Altinn subscriptions. `registered_subscriptions.ConsumerName` has a
  unique index. The migration that adds it fails while duplicates exist, because each duplicate may track its own
  Altinn subscription. Find them with
  `SELECT "ConsumerName", count(*) FROM registered_subscriptions GROUP BY 1 HAVING count(*) > 1`, then unsubscribe
  the obsolete Altinn subscriptions and delete the obsolete rows (their apps are removed by the cascading foreign
  keys).
- A consuming app registers itself on startup and retries with backoff (up to every 5 minutes) until the
  registration succeeds, e.g. while another registration holds the lock.
- **Database migrations** run on startup under an advisory lock (`receiver:migrations`), because concurrent
  EF Core migrations are not safe. The database is created first if it doesn't exist, since the lock needs it.
- **Melding processing** can run for the same melding on several replicas (Altinn webhook, recovery job,
  `/altinn/process`). Inserting a melding takes a transaction-scoped advisory lock on its ID. The replica that
  loses the race returns the stored melding and removes the files it uploaded that are not part of it. Like a
  request for an already stored melding, it runs the post actions again, so the stream notification is
  at-least-once. The notification is sent before the Altinn instance is completed, and a failed post action skips
  the rest, so a melding whose notification failed stays non-completed and is picked up by the recovery job.
- The Quartz jobs run clustered, on one replica per firing. The stream retention job additionally
  disallows concurrent execution, requests recovery (another replica re-runs it if the executing one dies),
  fires once after a missed run, and holds the `receiver:subscriptions` lock while it reads the consumer
  groups and trims. A run that can't get the lock within a minute is skipped until the next night. Trimming is
  idempotent, so overlapping runs never delete unacknowledged entries.

`Arbeidstilsynet.Receiver` client:

- All replicas of a consumer share its consumer group, but read as separate Valkey consumers
  (`<machine name>-<process id>`). Concurrent group creation is handled (`BUSYGROUP` is ignored).
- While processing, a replica renews its pending entries (`XCLAIM … JUSTID`), so other replicas only claim
  meldinger (`XAUTOCLAIM`) of a replica that stopped. Before moving meldinger to the DLQ it checks
  (`XPENDING`) that they are still pending for itself.
- Consumers of stopped replicas (and the `consumer_1` consumer of 1.x clients) stay in the group. This is
  harmless: their pending entries are claimed by the other replicas. Remove them manually with
  `XGROUP DELCONSUMER` once they have no pending entries, if needed. An automatic cleanup was left out, because
  it can't check and delete atomically without a Lua script.
- A redrive takes the lock key `{meldinger-receiver}:redrive-lock:<ConsumerName>` (`SET NX` with expiry and a
  token, renewed and released with conditional transactions); a concurrent redrive gets `409`. If the lock
  can't be renewed (lost, or not renewed for its expiry), the redrive stops starting dead letters and keeps the
  consumed ones in the DLQ instead of deleting them.
  Removing the consumer deletes the lock key.
- Every replica reports the same DLQ length, so aggregate `meldinger_consumer_pending_melding_count`
  with `max by (consumerName)`.

No Lua scripts are used, so a few check-then-act windows remain (for example between the `XPENDING` ownership
check and the DLQ transaction). They only matter when another replica claims a melding at that moment, which
requires the melding to be idle for `RetryAfterMilliseconds`. Delivery is at-least-once, so consumers must be
idempotent.
