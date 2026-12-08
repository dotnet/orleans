# Microsoft Orleans Journaling Cassandra Provider

This package stores Orleans journals in Cassandra. It uses an immutable row sequence per journal generation and lightweight transactions (LWTs) to publish appends and generation replacements. Generation IDs are UUIDv7 values, which Cassandra orders by creation timestamp; IDs created in the same millisecond are ordered by their random bits. Entry sequence numbers restart at zero for each generation.

Maintainers can read [Implementation.md](Implementation.md) for the data model, consistency protocol, Cassandra query rationale, and cleanup behavior.

Configure the provider on a silo:

```csharp
 siloBuilder.AddCassandraJournalStorage(options =>
 {
     options.ConfigureClient("Contact Points=localhost;Port=9042", keyspace: "orleans");
 });
```

The provider checks `system_schema.tables` at silo startup and creates the journal table and its sharded catalog index only when they are missing, so pre-provisioned tables work without table-creation permission. By default, the catalog table name is the journal table name with `_catalog` appended; set `CatalogTableName` to override it. Appends are limited by `MaxAppendBytes`; replacement snapshots are written in rows no larger than `RowSizeBytes`. Reads use `ReadPageSize` to page through the active generation and await subsequent pages asynchronously, so cancellation does not block on the driver's synchronous page enumerator.

The catalog index uses 32 hash partitions keyed by `(journal_id, creation_id)`. Bounded ASCII listings query the matching journal-ID clustering-key range in each partition; non-ASCII bounds are filtered client-side. Listing validates each indexed ID against its current journal header, so abandoned index entries do not appear and metadata reflects the current header. Deleting a journal removes its creation-scoped catalog entry without racing concurrent recreations.

Delete uses optimistic content fencing: a handle which observed older journal content, or observed that the journal was absent, cannot delete a later content version. Metadata-only updates do not block deletion.

Each journal is one Cassandra partition so its header and entry rows can participate in same-partition conditional batches. The append-count and appended-byte compaction thresholds request a replacement snapshot before a later write; they do not impose a hard limit on snapshot size or total partition size. Choose thresholds and row sizes for the expected workload, and account for Cassandra tombstone compaction and repair behavior in the table's operational policy.

Before publication, a failed replacement attempts to delete its staged generation. After publication, the provider attempts to delete the previous generation. A process failure or an ambiguous publication outcome can leave inactive generations behind; these rows remain in the partition.

Cleanup runs after the replacement is published. Cleanup failures are logged and do not make `ReplaceAsync` fail after the new generation is active. Cassandra deletes create tombstones, and physical removal occurs later during compaction.
