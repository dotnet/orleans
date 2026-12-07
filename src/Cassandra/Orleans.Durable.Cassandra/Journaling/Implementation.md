# Cassandra journaling implementation

This document describes the storage protocol for maintainers. The public
configuration surface is described in [README.md](README.md).

## Design goals

The provider stores an Orleans journal as a sequence of opaque bytes. Storage
chunks and Cassandra row boundaries are not journal-entry boundaries. The
provider must preserve the journal format's byte stream and expose one committed
version of that stream to recovery.

Cassandra is a partitioned, query-driven database. A table is not a general
relational store: efficient queries normally identify a partition key and then
read or mutate a known range of clustering keys. The schema is therefore built
around the operations this provider must make efficient and consistent.

## Table and partition layout

The table's primary key is:

```text
PRIMARY KEY ((journal_id), generation, sequence)
```

Each journal ID is one Cassandra partition. Within that partition, rows are
clustered by generation and then sequence. The partition contains:

| Row | `generation` | `sequence` | Populated data |
|---|---|---:|---|
| Header | `Guid.Empty` | `-1` | Active generation, creation ID, expected row count and byte length, compaction counters, format, caller metadata, revision tokens, schema version |
| Entry | UUIDv7 generation | `0..N-1` | Payload bytes |

The sentinel key reserves one row for the header without requiring a separate
table. Keeping the header and entries in one partition is intentional: a
conditional logged batch can atomically insert an append row and advance its
header. Splitting the header and entries across partitions or tables would
remove that same-partition atomicity.

Do not add queries which scan across journal partitions or use `ALLOW FILTERING`
for ordinary journal operations. Reads and deletes should include the journal
partition key and, where applicable, a generation and sequence range.

The provider projects only the columns needed for each operation. Header reads
fetch the manifest and metadata columns (plus `WRITETIME(revision)` to bound
later generation-delete timestamps). Entry reads fetch `sequence` and
`payload`; they do not fetch header fields. Cassandra pages the selected
generation's clustering range in sequence order. Clustering order is a logical
query order; SSTable compaction and Cassandra's merge process determine
physical storage layout.

The storage contract permits a row or page boundary to split encoded journal
data. `ReadAsync` appends each row to one incremental buffer and invokes the
consumer with `IsCompleted` false; it allows the consumer to leave an incomplete
trailing record for the next row. After validating the manifest's row and byte
counts, it invokes the consumer once more with `IsCompleted` true and requires
all bytes to have been consumed. Empty journals (`next_sequence == 0`) complete
directly from the header without issuing an entry query. Page iteration
prefetches the next page asynchronously while draining rows already buffered by
the Cassandra driver and awaits `FetchMoreResultsAsync` before reading the next
page. Synchronous `RowSet` enumeration can block while fetching a page and
cannot observe cancellation until the fetch returns. Cancellation stops the
caller's wait; the driver does not cancel the underlying page request, so its
eventual failure is observed via `.Ignore()`.

## Consistency and revisions

All conditional mutations use Cassandra lightweight transactions (LWTs), with
serial consistency set to `Serial` and regular consistency set to `Quorum`.
LWTs use Paxos and cost more than ordinary writes; they are used here because
append, replace, metadata, and delete operations require conditional
serialization on the header.

The header has two random revision tokens:

- `revision` changes on every header mutation, including metadata-only updates.
- `content_revision` changes when journal bytes or the active generation change.

Header reads use a `SERIAL` read consistency level to complete any pending Paxos
round for that journal partition before interpreting the header. This is distinct
from the serial consistency setting on LWT statements: those use `QUORUM` for
the regular consistency level and `SERIAL` for the Paxos phase. Entry reads and
catalog header confirmation reads use `QUORUM`.

Append and replacement publication compare the expected header revision,
active generation, and next sequence. A mismatch means another writer changed
the header. A metadata-only revision change can be refreshed and retried when
the content revision is unchanged. A content change is an optimistic
concurrency failure and is reported as an inconsistent-state error.

Each storage handle establishes its content precondition by successfully reading
or creating the journal. Metadata operations leave that precondition unchanged.
When appending after observing an absent journal, the handle registers a
creation-scoped catalog entry and atomically inserts both entry sequence zero
and the journal header (`IF NOT EXISTS`) in one same-partition conditional
logged batch. If another writer created the journal first, storage and the
handle's observed-absence precondition remain unchanged.

An append to an existing journal inserts the next entry with `IF NOT EXISTS`
and conditionally updates the header in one **logged, same-partition conditional
batch**. Both `IF` conditions participate in the same Paxos transaction so the
entry insert and header update commit together. This prevents publishing a
sequence/count/length that does not match the inserted entry and prevents two
writers from successfully claiming the same sequence.
When appending the first entry to an empty journal, the same LWT updates the
header's format key to the configured write format. This handles an empty
journal created under a different format, where recovery has no bytes from
which to request a migration snapshot. Non-empty journals retain their format
until replacement publishes a snapshot in the configured format. Appends
require a non-empty segment. `MaxAppendBytes` bounds one append payload, not the
lifetime journal size.

## Replacement protocol

Replacement uses a new generation so the large snapshot does not need to be
written inside an LWT or one large Cassandra batch:

1. Generate a fresh UUIDv7 generation ID.
2. Split the snapshot into rows of at most `min(RowSizeBytes, 2 MiB)`, starting
   at sequence zero. Write staging rows in unlogged batches bounded by at most
   32 rows and 2 MiB per batch, stamped with the generation's UUIDv7
   microsecond timestamp. Staging rows are not visible to recovery because the
   header does not yet point to the new generation.
3. Publish atomically with one header LWT:
   - When the handle observed an absent journal, register a creation-scoped
     catalog entry and insert the header `IF NOT EXISTS` pointing directly to
     the staged generation.
   - When replacing an existing journal, conditionally update the header to set
     the new active generation, sequence count, byte length, format, and fresh
     revisions against the header state read before staging.
4. After publication succeeds for an existing non-empty generation, attempt an
   exact delete of the prior active generation using a timestamp strictly above
   both its UUIDv7 timestamp and the last observed header `WRITETIME(revision)`.

An empty replacement publishes a generation with zero entries. Row sequence
numbers restart at zero because generation identity distinguishes replacement
contents from prior contents.

If staging fails before publication after at least one batch was sent, the
provider attempts to delete the staged generation. If that cleanup also fails
(for a non-cancellation staging failure), both failures are reported via
`AggregateException`. Conditional statements declare their non-idempotence so
the driver's speculative execution honors their one-shot applied result,
including when a session uses an idempotent default.

If the publication LWT returns a conflict, the provider performs a serial
header read. A replay can return a conflict after an earlier execution
published the generation, so a generation still referenced by the header is
retained and the operation fails for recovery. When the read proves the
staged generation is inactive, metadata-only changes can be retried, while a
content change fails the replacement with `InconsistentStateException` and
attempts best-effort staged-generation cleanup (logging cleanup failures so
conflict exceptions are never masked). If cancellation or a read failure
prevents that determination, the staged generation is retained for recovery.

If the publication request fails without a definitive LWT result, the
operation's outcome is ambiguous: Cassandra may have committed the header
update even though the client did not receive its result. In this case, the
provider must not delete the staged generation, since the header may already
point to it. The exception is surfaced; recovery reads the header to determine
the committed generation.

After the LWT reports success, cleanup is not part of the commit. Failure of
the post-publication delete is logged and does not cause `ReplaceAsync` to
fail.

The handle first reads or creates the journal to establish its write
precondition. Delete compares the freshly read header's `content_revision`
with the content revision last observed by that handle, when one exists. A
content change (including deletion and recreation) or a header appearing
after the handle observed absence is reported as a stale-state error.
Metadata-only changes are allowed because they do not change
`content_revision`; the delete uses the fresh header revision in its LWT to
fence changes which race after the read.
Delete removes the header with an LWT, attempts best-effort deletion of the
creation-scoped catalog row, and then deletes the active generation when it
contains entries. Removing the header makes the journal absent to new readers.
Unlike replacement cleanup, a failure to delete the active generation is
surfaced by `DeleteAsync` after the header has been removed; the surviving rows
are unreachable. Cassandra removes tombstoned data later during compaction; no
provider background task currently reclaims unreachable rows.

## UUIDv7 generations and cleanup

Generation IDs are UUID version 7. Their leading bits encode Unix time in
milliseconds, followed by random bits. The provider deletes only a generation
known to have been superseded. Age alone cannot establish that a generation is
abandoned: a writer may still be staging it or its clock may be skewed.
A reader which selected a superseded generation can race its deletion and fail
consistency checks. Process failures, ambiguous publication outcomes, and
cleanup failures can leave inactive rows in the partition.

## Compaction and capacity

The storage layer counts successful appends and appended bytes. When either
`CompactionAppendCount` or `CompactionThresholdBytes` is reached, it requests a
snapshot. The journaling state manager observes that request before a later
write and calls `ReplaceAsync`. These thresholds are triggers, not hard caps:
one append can cross a threshold, replacement snapshots are not capped by
`MaxAppendBytes`, and failed-generation debris can remain.

Each journal's active rows and inactive generations share one partition.
`RowSizeBytes`, append thresholds, journal workload, partition growth, and
tombstone accumulation must be considered together. Cassandra repair and
compaction operations govern physical reclamation of deleted rows.

## Schema and deployment

Provider initialization checks `system_schema.tables` for each table and
executes `CREATE TABLE IF NOT EXISTS` only when missing (retrying once with
jitter on `WriteTimeoutException`), then prepares statements concurrently for
the journal table and the catalog table. Pre-provisioned tables therefore skip
DDL at startup and work with DML-only Cassandra permissions. The journal table
keeps one partition per journal so header LWTs and entry writes remain atomic.
The catalog table uses 32 hash partitions with `(journal_id, creation_id)` as
clustering keys; a stable FNV-1a hash places each ID in the same partition on
every silo. This sharded index avoids `ALLOW FILTERING` and scans of journal
payload partitions. The catalog row `(bucket, journal_id, creation_id)` is
inserted (at the UUIDv7 `creation_id` microsecond timestamp) before the journal
header is created, so a failed create can leave an index-only entry until
reclaimed or filtered, and a live journal is always discoverable.

Catalog queries apply ASCII lower and upper ID bounds to the `journal_id`
clustering key, including an exclusive upper bound for a prefix successor;
non-ASCII bounds are evaluated client-side because Cassandra compares `text` by
UTF-8 bytes rather than UTF-16 ordinal order. Adjacent duplicate `journal_id`
rows (from a transient delete/recreate overlap) are deduplicated per bucket,
and the provider confirms each candidate against its current header at `QUORUM`
using a minimal presence projection when metadata is not requested. After a
journal header is deleted or a creation loses a race and is proven inactive,
the provider deletes that specific `(bucket, journal_id, creation_id)` row at
`creation_id_micros + 1`. Because each recreation uses a distinct `creation_id`,
deleting an old catalog row cannot hide a concurrently recreated journal and is
immune to inter-silo clock skew. Bounded catalog listings read only matching
clustering-key ranges; an unbounded listing scans live entries in the index,
not journal payload partitions. Catalog reads are paged.

Keep schema changes explicit and versioned: the journal header includes
`schema_version`, and recovery rejects unknown versions instead of silently
interpreting them.

The table name is validated as a simple CQL identifier because it is embedded
in prepared CQL text; values such as journal IDs, generations, and payloads are
bound parameters.

## Tests that protect the design

The Cassandra integration tests use Testcontainers, the `CASSANDRAVERSION`
environment variable, and a single-node keyspace. The important protocol
coverage includes:

- round-trip recovery and Cassandra paging;
- absent-journal reads, create-if-absent metadata, and empty
  append/replacement behavior;
- first append updates the format key for an empty journal after a format
  change;
- append and replacement rejection after another handle creates a journal
  which this handle observed as absent, and write preconditions for unread
  handles;
- detection of missing active-generation rows before reporting a complete read;
- generation replacement, restarted sequence numbers, and exact old-generation
  deletion;
- replacement spanning multiple full staging batches plus a partial final
  batch, and failure in the second batch with old-generation recovery intact;
- preservation of other generations regardless of age;
- successful replacement when a post-publication delete fails;
- replacement whose publication commits but whose client response is lost;
- delete LWT conflict when a concurrent append wins after the delete header read;
- a surfaced active-generation cleanup failure after the delete LWT, with the
  journal remaining absent and leftover rows unreachable;
- LWT metadata ETags and stale-writer conflicts;
- stale replacement publication and staged-row cleanup;
- stale delete rejection after append, replace, delete/recreate, and a prior
  observation that the journal was absent, while allowing metadata-only
  changes;
- cancellation while waiting for a subsequent Cassandra read page;
- delete and recreation with a fresh generation; and
- append-size validation before storage mutation.

When changing the schema or protocol, extend these tests for the failure or
concurrency transition introduced by the change. Run against the Cassandra
versions in the repository's CI matrix, not only an in-memory substitute.
