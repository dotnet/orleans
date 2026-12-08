# Microsoft Orleans Durable Jobs for Cassandra

This package persists Orleans Durable Jobs in Cassandra using the Cassandra
journal storage provider. Jobs survive silo restarts and cluster reconfigurations.

Install this provider:

```shell
dotnet add package Microsoft.Orleans.Durable.Cassandra --prerelease
```

Configure a Cassandra connection on the silo:

```csharp
siloBuilder.UseCassandraDurableJobs(options =>
{
    options.ConfigureClient("Contact Points=localhost;Port=9042", keyspace: "orleans");
});
```

`UseCassandraDurableJobs` supports both `ISiloBuilder` and
`IServiceCollection`. It configures Cassandra journal storage and registers
the journal-backed Durable Jobs services and JSON metadata. The provider checks
`system_schema.tables` at silo startup and creates the journal table and its
sharded catalog index when missing.

The catalog index uses 32 hash partitions keyed by `(journal_id, creation_id)`
to spread catalog writes. Deleting a journal removes its creation-scoped index
entry without racing concurrent recreations, and catalog listing validates each
indexed ID against its current header so abandoned index entries are skipped.
By default, the catalog table name is the journal table name with `_catalog`
appended; set `CatalogTableName` to use another valid CQL identifier.
