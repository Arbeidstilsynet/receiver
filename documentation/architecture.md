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

There is no locking: a still-running old app re-registers itself through `POST /subscriptions`
and recreates the old group. The copy keeps the delivered position, but delivery counts of pending
messages are reset, and pending entries that were already removed from the stream are lost.
These operations rely on cluster network access restrictions, not endpoint authentication.
