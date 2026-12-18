using System.Runtime.CompilerServices;
using Cassandra;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Runtime;

namespace Orleans.Durable.Journaling;

internal sealed class CassandraJournalStorageProvider : IJournalStorageProvider, IJournalStorageCatalog, ILifecycleParticipant<ISiloLifecycle>
{
    internal const int CatalogPartitionCount = 32;
    private const int CatalogHeaderReadConcurrency = 16;
    private readonly Lock _lifecycleLock = new();
    private readonly CassandraJournalStorageOptions _options;
    private readonly string _journalFormatKey;
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<CassandraJournalStorage> _storageLogger;
    private readonly JournalStorageTelemetry _telemetry;
    private volatile CassandraJournalStorageQueries? _queries;
    private ISession? _session;
    private bool _isClosed;

    public CassandraJournalStorageProvider(
        IOptions<CassandraJournalStorageOptions> options,
        IOptions<JournaledStateManagerOptions> managerOptions,
        IServiceProvider serviceProvider,
        ILogger<CassandraJournalStorage> storageLogger,
        OrleansInstruments? instruments = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(managerOptions);
        ArgumentNullException.ThrowIfNull(serviceProvider);
        ArgumentNullException.ThrowIfNull(storageLogger);

        _options = options.Value;
        _options.Validate();
        _journalFormatKey = managerOptions.Value.JournalFormatKey;
        if (string.IsNullOrWhiteSpace(_journalFormatKey))
        {
            throw new InvalidOperationException("The configured journal format key must be non-empty.");
        }

        _serviceProvider = serviceProvider;
        _storageLogger = storageLogger;
        _telemetry = instruments is null
            ? JournalStorageTelemetry.CreateForDirectConstruction()
            : new JournalStorageTelemetry(instruments);
    }

    public IJournalStorage CreateStorage(JournalId journalId)
    {
        if (journalId.IsDefault)
        {
            throw new ArgumentException("The journal id must not be the default value.", nameof(journalId));
        }

        var queries = _queries
            ?? throw new InvalidOperationException(
                $"{nameof(CassandraJournalStorageProvider)} has not been initialized. Ensure the silo lifecycle has started before using journal storage.");
        return new CassandraJournalStorage(queries, journalId);
    }

    public async IAsyncEnumerable<JournalCatalogEntry> ListAsync(
        JournalCatalogListOptions? options = null,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var queries = _queries
            ?? throw new InvalidOperationException(
                $"{nameof(CassandraJournalStorageProvider)} has not been initialized. Ensure the silo lifecycle has started before listing journals.");
        var range = new JournalCatalogRange(options);
        if (range.IsEmpty)
        {
            yield break;
        }

        var partitionTasks = new Task<RowSet>[CatalogPartitionCount];
        for (var bucket = 0; bucket < CatalogPartitionCount; bucket++)
        {
            partitionTasks[bucket] = CassandraJournalStorageQueries.ExecuteCancellableReadAsync(
                queries.Session,
                queries.ReadCatalogEntries(bucket, range),
                cancellationToken);
        }

        var catalogPartitions = await Task.WhenAll(partitionTasks).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();

        var candidates = new List<JournalId>(CatalogHeaderReadConcurrency);
        foreach (var rows in catalogPartitions)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string? lastJournalId = null;
            await foreach (var row in CassandraJournalStorage.ReadRowsAsync(rows, cancellationToken, onPage: pageItems =>
                queries.Telemetry.OnCatalogPage(CassandraJournalStorageQueries.ProviderTelemetryName, pageItems)).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                var rawId = row.GetValue<string>("journal_id");
                // Transient delete/recreate overlap can produce adjacent rows with distinct creation_ids.
                if (string.Equals(rawId, lastJournalId, StringComparison.Ordinal))
                {
                    continue;
                }

                lastJournalId = rawId;
                if (!range.Contains(rawId))
                {
                    continue;
                }

                candidates.Add(new JournalId(rawId));
                if (candidates.Count >= CatalogHeaderReadConcurrency)
                {
                    var entries = await ReadCatalogHeadersAsync(queries, candidates, range.IncludeMetadata, cancellationToken)
                        .ConfigureAwait(false);
                    foreach (var entry in entries)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        if (entry is { } catalogEntry)
                        {
                            queries.Telemetry.OnCatalogEntry(CassandraJournalStorageQueries.ProviderTelemetryName);
                            yield return catalogEntry;
                        }
                    }

                    candidates.Clear();
                }
            }
        }

        if (candidates.Count > 0)
        {
            var entries = await ReadCatalogHeadersAsync(queries, candidates, range.IncludeMetadata, cancellationToken)
                .ConfigureAwait(false);
            foreach (var entry in entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (entry is { } catalogEntry)
                {
                    queries.Telemetry.OnCatalogEntry(CassandraJournalStorageQueries.ProviderTelemetryName);
                    yield return catalogEntry;
                }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
    }

    private static async Task<JournalCatalogEntry?[]> ReadCatalogHeadersAsync(
        CassandraJournalStorageQueries queries,
        List<JournalId> journalIds,
        bool includeMetadata,
        CancellationToken cancellationToken)
    {
        var tasks = new Task<JournalCatalogEntry?>[journalIds.Count];
        for (var index = 0; index < journalIds.Count; index++)
        {
            tasks[index] = ReadCatalogHeaderAsync(queries, journalIds[index], includeMetadata, cancellationToken);
        }

        return await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task<JournalCatalogEntry?> ReadCatalogHeaderAsync(
        CassandraJournalStorageQueries queries,
        JournalId journalId,
        bool includeMetadata,
        CancellationToken cancellationToken)
    {
        // Confirm the header to hide abandoned index entries left by failed creates or interrupted deletes.
        if (!includeMetadata)
        {
            var presenceResult = await CassandraJournalStorageQueries.ExecuteCancellableReadAsync(
                queries.Session,
                queries.ReadCatalogPresence(journalId.Value),
                cancellationToken).ConfigureAwait(false);
            var presenceRow = presenceResult.FirstOrDefault();
            if (presenceRow is null)
            {
                return null;
            }

            CassandraJournalStorage.ValidateSchemaVersion(journalId, presenceRow.GetValue<int>("schema_version"));
            return new JournalCatalogEntry(journalId);
        }

        var metadataResult = await CassandraJournalStorageQueries.ExecuteCancellableReadAsync(
            queries.Session,
            queries.ReadCatalogMetadata(journalId.Value),
            cancellationToken).ConfigureAwait(false);
        var metadataRow = metadataResult.FirstOrDefault();
        if (metadataRow is null)
        {
            return null;
        }

        var metadata = CassandraJournalStorage.ReadCatalogMetadata(journalId, metadataRow, queries.JournalFormatKey);
        return new JournalCatalogEntry(journalId, metadata);
    }

    public void Participate(ISiloLifecycle observer)
    {
        observer.Subscribe(
            nameof(CassandraJournalStorageProvider),
            ServiceLifecycleStage.RuntimeInitialize,
            onStart: InitializeAsync,
            onStop: CloseAsync);
    }

    internal async Task InitializeAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (_lifecycleLock)
        {
            if (_isClosed)
            {
                throw new InvalidOperationException($"{nameof(CassandraJournalStorageProvider)} has already been closed.");
            }
        }

        var session = await _options.CreateSessionAsync(_serviceProvider).ConfigureAwait(false)
            ?? throw new InvalidOperationException("The configured Cassandra session factory returned null.");
        try
        {
            var queries = await CassandraJournalStorageQueries.CreateAsync(
                session,
                _options,
                _journalFormatKey,
                _storageLogger,
                _telemetry,
                cancellationToken).ConfigureAwait(false);

            bool closedDuringInit;
            lock (_lifecycleLock)
            {
                closedDuringInit = _isClosed;
                if (!closedDuringInit)
                {
                    _session = session;
                    _queries = queries;
                }
            }

            if (closedDuringInit)
            {
                throw new InvalidOperationException($"{nameof(CassandraJournalStorageProvider)} was closed during initialization.");
            }
        }
        catch
        {
            await ShutdownOwnedSessionAsync(session).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task CloseAsync(CancellationToken cancellationToken)
    {
        ISession? session;
        lock (_lifecycleLock)
        {
            _isClosed = true;
            session = _session;
            _session = null;
            _queries = null;
        }

        if (session is not null)
        {
            await ShutdownOwnedSessionAsync(session).ConfigureAwait(false);
        }
    }

    private async Task ShutdownOwnedSessionAsync(ISession session)
    {
        if (!_options.OwnsSession)
        {
            return;
        }

        if (session.Cluster is { } cluster)
        {
            await cluster.ShutdownAsync().ConfigureAwait(false);
        }
        else
        {
            await session.ShutdownAsync().ConfigureAwait(false);
        }
    }
}

internal sealed class CassandraJournalStorageQueries
{
    internal const ConsistencyLevel ReadConsistencyLevel = ConsistencyLevel.Quorum;
    internal const ConsistencyLevel WriteConsistencyLevel = ConsistencyLevel.Quorum;
    internal const ConsistencyLevel SerialConsistencyLevel = ConsistencyLevel.Serial;
    internal const long HeaderSequence = -1L;
    internal const int CurrentSchemaVersion = 1;
    internal const string ProviderTelemetryName = "cassandra";
    internal static readonly Guid HeaderGenerationId = Guid.Empty;
    private static readonly Dictionary<string, string> EmptyMetadata = new(StringComparer.Ordinal);
    private static readonly TimeSpan MaxTableCreationRetryDelay = TimeSpan.FromSeconds(5);

    private readonly ISession _session;
    private readonly CassandraJournalStorageOptions _options;
    private readonly string _journalFormatKey;
    private readonly ILogger<CassandraJournalStorage> _storageLogger;
    private readonly JournalStorageTelemetry _telemetry;

    private readonly PreparedStatement _createHeader;
    private readonly PreparedStatement _readHeader;
    private readonly PreparedStatement _readCatalogPresence;
    private readonly PreparedStatement _readCatalogMetadata;
    private readonly PreparedStatement _readEntries;
    private readonly PreparedStatement _appendEntry;
    private readonly PreparedStatement _appendHeader;
    private readonly PreparedStatement _replaceEntry;
    private readonly PreparedStatement _publishReplacement;
    private readonly PreparedStatement _updateMetadata;
    private readonly PreparedStatement _deleteHeader;
    private readonly PreparedStatement _deleteGeneration;
    private readonly PreparedStatement _registerCatalogEntry;
    private readonly PreparedStatement _deleteCatalogEntry;
    private readonly PreparedStatement[] _readCatalogEntries;

    private CassandraJournalStorageQueries(
        ISession session,
        CassandraJournalStorageOptions options,
        string journalFormatKey,
        ILogger<CassandraJournalStorage> storageLogger,
        JournalStorageTelemetry telemetry,
        PreparedStatement createHeader,
        PreparedStatement readHeader,
        PreparedStatement readCatalogPresence,
        PreparedStatement readCatalogMetadata,
        PreparedStatement readEntries,
        PreparedStatement appendEntry,
        PreparedStatement appendHeader,
        PreparedStatement replaceEntry,
        PreparedStatement publishReplacement,
        PreparedStatement updateMetadata,
        PreparedStatement deleteHeader,
        PreparedStatement deleteGeneration,
        PreparedStatement registerCatalogEntry,
        PreparedStatement deleteCatalogEntry,
        PreparedStatement[] readCatalogEntries)
    {
        _session = session;
        _options = options;
        _journalFormatKey = journalFormatKey;
        _storageLogger = storageLogger;
        _telemetry = telemetry;
        _createHeader = createHeader;
        _readHeader = readHeader;
        _readCatalogPresence = readCatalogPresence;
        _readCatalogMetadata = readCatalogMetadata;
        _readEntries = readEntries;
        _appendEntry = appendEntry;
        _appendHeader = appendHeader;
        _replaceEntry = replaceEntry;
        _publishReplacement = publishReplacement;
        _updateMetadata = updateMetadata;
        _deleteHeader = deleteHeader;
        _deleteGeneration = deleteGeneration;
        _registerCatalogEntry = registerCatalogEntry;
        _deleteCatalogEntry = deleteCatalogEntry;
        _readCatalogEntries = readCatalogEntries;
    }

    public ISession Session => _session;
    public CassandraJournalStorageOptions Options => _options;
    public string JournalFormatKey => _journalFormatKey;
    public ILogger<CassandraJournalStorage> StorageLogger => _storageLogger;
    public JournalStorageTelemetry Telemetry => _telemetry;

    public static async Task<CassandraJournalStorageQueries> CreateAsync(
        ISession session,
        CassandraJournalStorageOptions options,
        string journalFormatKey,
        ILogger<CassandraJournalStorage> storageLogger,
        JournalStorageTelemetry? telemetry = null,
        CancellationToken cancellationToken = default)
    {
        telemetry ??= JournalStorageTelemetry.CreateForDirectConstruction();
        var tableName = options.TableName;
        var catalogTableName = options.EffectiveCatalogTableName;

        await EnsureTableExistsAsync(
            session,
            tableName,
            $"""
            CREATE TABLE IF NOT EXISTS {tableName} (
                journal_id text,
                generation uuid,
                sequence bigint,
                active_generation uuid,
                creation_id uuid,
                next_sequence bigint,
                total_length bigint,
                append_count bigint,
                append_length bigint,
                journal_format text,
                caller_metadata map<text, text>,
                revision uuid,
                content_revision uuid,
                schema_version int,
                payload blob,
                PRIMARY KEY ((journal_id), generation, sequence)
            ) WITH CLUSTERING ORDER BY (generation ASC, sequence ASC)
            """,
            cancellationToken).ConfigureAwait(false);

        await EnsureTableExistsAsync(
            session,
            catalogTableName,
            $"""
            CREATE TABLE IF NOT EXISTS {catalogTableName} (
                bucket int,
                journal_id text,
                creation_id uuid,
                PRIMARY KEY ((bucket), journal_id, creation_id)
            ) WITH CLUSTERING ORDER BY (journal_id ASC, creation_id ASC)
            """,
            cancellationToken).ConfigureAwait(false);

        var registerCatalogTask = PrepareAsync(
            session,
            $"INSERT INTO {catalogTableName} (bucket, journal_id, creation_id) VALUES (?, ?, ?) USING TIMESTAMP ?",
            cancellationToken);
        var deleteCatalogTask = PrepareAsync(
            session,
            $"DELETE FROM {catalogTableName} USING TIMESTAMP ? WHERE bucket = ? AND journal_id = ? AND creation_id = ?",
            cancellationToken);

        var catalogQueryKinds = Enum.GetValues<CatalogRangeQueryKind>();
        var catalogReadTasks = new Task<PreparedStatement>[catalogQueryKinds.Length];
        foreach (var queryKind in catalogQueryKinds)
        {
            catalogReadTasks[(int)queryKind] = PrepareAsync(
                session,
                GetCatalogReadQuery(catalogTableName, queryKind),
                cancellationToken);
        }

        var createHeaderTask = PrepareAsync(
            session,
            $"""
            INSERT INTO {tableName} (
                journal_id, generation, sequence, active_generation, creation_id, next_sequence, total_length,
                append_count, append_length, journal_format, caller_metadata, revision, content_revision,
                schema_version)
            VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?, {CurrentSchemaVersion})
            IF NOT EXISTS
            """,
            cancellationToken);
        var readHeaderTask = PrepareAsync(
            session,
            $"""
            SELECT active_generation, creation_id, next_sequence, total_length, append_count, append_length,
                journal_format, caller_metadata, revision, content_revision, schema_version,
                WRITETIME(revision) AS revision_writetime
            FROM {tableName} WHERE journal_id = ? AND generation = ? AND sequence = ?
            """,
            cancellationToken);
        var readCatalogPresenceTask = PrepareAsync(
            session,
            $"""
            SELECT schema_version
            FROM {tableName} WHERE journal_id = ? AND generation = ? AND sequence = ?
            """,
            cancellationToken);
        var readCatalogMetadataTask = PrepareAsync(
            session,
            $"""
            SELECT journal_format, caller_metadata, revision, schema_version
            FROM {tableName} WHERE journal_id = ? AND generation = ? AND sequence = ?
            """,
            cancellationToken);
        var readEntriesTask = PrepareAsync(
            session,
            $"""
            SELECT sequence, payload FROM {tableName}
            WHERE journal_id = ? AND generation = ? AND sequence >= 0 AND sequence < ?
            """,
            cancellationToken);
        var appendEntryTask = PrepareAsync(
            session,
            $"""
            INSERT INTO {tableName} (journal_id, generation, sequence, payload)
            VALUES (?, ?, ?, ?) IF NOT EXISTS
            """,
            cancellationToken);
        var appendHeaderTask = PrepareAsync(
            session,
            $"""
            UPDATE {tableName}
            SET journal_format = ?, next_sequence = ?, total_length = ?, append_count = ?, append_length = ?,
                revision = ?, content_revision = ?
            WHERE journal_id = ? AND generation = ? AND sequence = ?
            IF revision = ? AND active_generation = ? AND next_sequence = ?
            """,
            cancellationToken);
        var replaceEntryTask = PrepareAsync(
            session,
            $"""
            INSERT INTO {tableName} (journal_id, generation, sequence, payload)
            VALUES (?, ?, ?, ?) USING TIMESTAMP ?
            """,
            cancellationToken);
        var publishReplacementTask = PrepareAsync(
            session,
            $"""
            UPDATE {tableName}
            SET active_generation = ?, next_sequence = ?, total_length = ?, append_count = 0,
                append_length = 0, journal_format = ?, revision = ?, content_revision = ?
            WHERE journal_id = ? AND generation = ? AND sequence = ?
            IF revision = ? AND active_generation = ? AND next_sequence = ?
            """,
            cancellationToken);
        var updateMetadataTask = PrepareAsync(
            session,
            $"""
            UPDATE {tableName}
            SET caller_metadata = ?, revision = ?
            WHERE journal_id = ? AND generation = ? AND sequence = ?
            IF revision = ?
            """,
            cancellationToken);
        var deleteHeaderTask = PrepareAsync(
            session,
            $"""
            DELETE FROM {tableName}
            WHERE journal_id = ? AND generation = ? AND sequence = ?
            IF revision = ?
            """,
            cancellationToken);
        var deleteGenerationTask = PrepareAsync(
            session,
            $"""
            DELETE FROM {tableName}
            USING TIMESTAMP ?
            WHERE journal_id = ? AND generation = ?
            """,
            cancellationToken);

        await Task.WhenAll(
            registerCatalogTask,
            deleteCatalogTask,
            createHeaderTask,
            readHeaderTask,
            readCatalogPresenceTask,
            readCatalogMetadataTask,
            readEntriesTask,
            appendEntryTask,
            appendHeaderTask,
            replaceEntryTask,
            publishReplacementTask,
            updateMetadataTask,
            deleteHeaderTask,
            deleteGenerationTask,
            Task.WhenAll(catalogReadTasks)).ConfigureAwait(false);

        var readCatalogEntries = new PreparedStatement[catalogReadTasks.Length];
        for (var i = 0; i < catalogReadTasks.Length; i++)
        {
            readCatalogEntries[i] = await catalogReadTasks[i].ConfigureAwait(false);
        }

        return new CassandraJournalStorageQueries(
            session,
            options,
            journalFormatKey,
            storageLogger,
            telemetry,
            await createHeaderTask.ConfigureAwait(false),
            await readHeaderTask.ConfigureAwait(false),
            await readCatalogPresenceTask.ConfigureAwait(false),
            await readCatalogMetadataTask.ConfigureAwait(false),
            await readEntriesTask.ConfigureAwait(false),
            await appendEntryTask.ConfigureAwait(false),
            await appendHeaderTask.ConfigureAwait(false),
            await replaceEntryTask.ConfigureAwait(false),
            await publishReplacementTask.ConfigureAwait(false),
            await updateMetadataTask.ConfigureAwait(false),
            await deleteHeaderTask.ConfigureAwait(false),
            await deleteGenerationTask.ConfigureAwait(false),
            await registerCatalogTask.ConfigureAwait(false),
            await deleteCatalogTask.ConfigureAwait(false),
            readCatalogEntries);
    }

    public BoundStatement CreateHeader(string journalId, HeaderState next, Dictionary<string, string>? metadata = null)
    {
        var statement = _createHeader.Bind(
            journalId,
            HeaderGenerationId,
            HeaderSequence,
            next.Generation,
            next.CreationId,
            next.NextSequence,
            next.TotalLength,
            next.AppendCount,
            next.AppendLength,
            next.Format,
            metadata ?? EmptyMetadata,
            next.Revision,
            next.ContentRevision);
        ConfigureLwt(statement);
        return statement;
    }

    public async Task RegisterCatalogEntryAsync(string journalId, Guid creationId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var bucket = GetCatalogBucket(journalId);
        var statement = _registerCatalogEntry.Bind(bucket, journalId, creationId, GetUuidV7TimestampMicros(creationId));
        statement.SetConsistencyLevel(WriteConsistencyLevel);
        await _session.ExecuteAsync(statement).ConfigureAwait(false);
    }

    public BoundStatement DeleteCatalogEntry(string journalId, Guid creationId)
    {
        var bucket = GetCatalogBucket(journalId);
        var statement = _deleteCatalogEntry.Bind(GetUuidV7TimestampMicros(creationId) + 1, bucket, journalId, creationId);
        statement.SetConsistencyLevel(WriteConsistencyLevel);
        return statement;
    }

    public BoundStatement ReadCatalogEntries(int bucket, JournalCatalogRange range)
    {
        var lowerBound = GetCqlOrderingSafeBound(range.LowerBound);
        var upperBound = GetCqlOrderingSafeBound(range.UpperBound);
        var upperBoundInclusive = upperBound is not null && range.Contains(upperBound);
        return ReadCatalogEntries(bucket, lowerBound, upperBound, upperBoundInclusive);
    }

    private static string? GetCqlOrderingSafeBound(string? bound)
    {
        if (bound is null)
        {
            return null;
        }

        // Cassandra orders text by UTF-8 bytes, while catalog ranges use UTF-16 ordinal comparison.
        foreach (var character in bound)
        {
            if (character > 0x7F)
            {
                return null;
            }
        }

        return bound;
    }

    internal BoundStatement ReadCatalogEntries(int bucket, string? lowerBound, string? upperBound, bool upperBoundInclusive)
    {
        var queryKind = (lowerBound is not null, upperBound is not null, upperBoundInclusive) switch
        {
            (false, false, _) => CatalogRangeQueryKind.Unbounded,
            (true, false, _) => CatalogRangeQueryKind.LowerBound,
            (false, true, true) => CatalogRangeQueryKind.UpperBoundInclusive,
            (false, true, false) => CatalogRangeQueryKind.UpperBoundExclusive,
            (true, true, true) => CatalogRangeQueryKind.BoundedInclusive,
            (true, true, false) => CatalogRangeQueryKind.BoundedExclusive,
        };
        var values = new object[1 + (lowerBound is null ? 0 : 1) + (upperBound is null ? 0 : 1)];
        values[0] = bucket;
        var valueIndex = 1;
        if (lowerBound is not null)
        {
            values[valueIndex++] = lowerBound;
        }

        if (upperBound is not null)
        {
            values[valueIndex] = upperBound;
        }

        var statement = _readCatalogEntries[(int)queryKind].Bind(values);
        statement.SetConsistencyLevel(ReadConsistencyLevel);
        statement.SetPageSize(_options.ReadPageSize);
        return statement;
    }

    internal static int GetCatalogBucket(string journalId)
    {
        // Use a stable hash: process-randomized string hashes would place the same id in
        // different catalog partitions after a restart.
        uint hash = 2166136261;
        foreach (var character in journalId)
        {
            hash = unchecked((hash ^ character) * 16777619);
        }

        return (int)(hash % CassandraJournalStorageProvider.CatalogPartitionCount);
    }

    internal static long GetUuidV7TimestampMicros(Guid id)
    {
        Span<byte> bytes = stackalloc byte[16];
        id.TryWriteBytes(bytes, bigEndian: true, out _);
        long milliseconds = ((long)bytes[0] << 40)
            | ((long)bytes[1] << 32)
            | ((long)bytes[2] << 24)
            | ((long)bytes[3] << 16)
            | ((long)bytes[4] << 8)
            | bytes[5];
        return checked(milliseconds * 1000L);
    }

    private static string GetCatalogReadQuery(string catalogTableName, CatalogRangeQueryKind queryKind)
    {
        var query = $"SELECT journal_id FROM {catalogTableName} WHERE bucket = ?";
        if (queryKind is CatalogRangeQueryKind.LowerBound or CatalogRangeQueryKind.BoundedInclusive or CatalogRangeQueryKind.BoundedExclusive)
        {
            query += " AND journal_id >= ?";
        }

        if (queryKind is CatalogRangeQueryKind.UpperBoundInclusive or CatalogRangeQueryKind.BoundedInclusive)
        {
            query += " AND journal_id <= ?";
        }
        else if (queryKind is CatalogRangeQueryKind.UpperBoundExclusive or CatalogRangeQueryKind.BoundedExclusive)
        {
            query += " AND journal_id < ?";
        }

        return query;
    }

    private enum CatalogRangeQueryKind
    {
        Unbounded,
        LowerBound,
        UpperBoundExclusive,
        UpperBoundInclusive,
        BoundedExclusive,
        BoundedInclusive
    }

    public BoundStatement ReadHeader(string journalId)
    {
        var statement = _readHeader.Bind(journalId, HeaderGenerationId, HeaderSequence);
        // SERIAL here requests a serial read, which completes any pending Paxos round for this partition.
        statement.SetConsistencyLevel(SerialConsistencyLevel);
        return statement;
    }

    public BoundStatement ReadCatalogPresence(string journalId)
    {
        var statement = _readCatalogPresence.Bind(journalId, HeaderGenerationId, HeaderSequence);
        statement.SetConsistencyLevel(ReadConsistencyLevel);
        return statement;
    }

    public BoundStatement ReadCatalogMetadata(string journalId)
    {
        var statement = _readCatalogMetadata.Bind(journalId, HeaderGenerationId, HeaderSequence);
        statement.SetConsistencyLevel(ReadConsistencyLevel);
        return statement;
    }

    public BoundStatement ReadEntries(string journalId, Guid generation, long nextSequence)
    {
        var statement = _readEntries.Bind(journalId, generation, nextSequence);
        statement.SetConsistencyLevel(ReadConsistencyLevel);
        statement.SetPageSize(_options.ReadPageSize);
        return statement;
    }

    public BatchStatement CreateAndAppend(string journalId, HeaderState next, byte[] payload)
    {
        var batch = new BatchStatement();
        batch.SetBatchType(BatchType.Logged);
        var entry = _appendEntry.Bind(journalId, next.Generation, 0L, payload);
        ConfigureLwt(entry);
        batch.Add(entry);
        var header = CreateHeader(journalId, next);
        batch.Add(header);
        ConfigureLwt(batch);
        return batch;
    }

    public BatchStatement Append(string journalId, HeaderState current, HeaderState next, byte[] payload)
    {
        var batch = new BatchStatement();
        batch.SetBatchType(BatchType.Logged);
        var entry = _appendEntry.Bind(journalId, current.Generation, current.NextSequence, payload);
        ConfigureLwt(entry);
        batch.Add(entry);
        var header = _appendHeader.Bind(
            next.Format,
            next.NextSequence,
            next.TotalLength,
            next.AppendCount,
            next.AppendLength,
            next.Revision,
            next.ContentRevision,
            journalId,
            HeaderGenerationId,
            HeaderSequence,
            current.Revision,
            current.Generation,
            current.NextSequence);
        ConfigureLwt(header);
        batch.Add(header);
        ConfigureLwt(batch);
        return batch;
    }

    public BoundStatement ReplaceEntry(string journalId, Guid generation, long sequence, byte[] payload)
    {
        var statement = _replaceEntry.Bind(journalId, generation, sequence, payload, GetUuidV7TimestampMicros(generation));
        statement.SetConsistencyLevel(WriteConsistencyLevel);
        return statement;
    }

    public BoundStatement PublishReplacement(string journalId, HeaderState current, HeaderState next)
    {
        var statement = _publishReplacement.Bind(
            next.Generation,
            next.NextSequence,
            next.TotalLength,
            next.Format,
            next.Revision,
            next.ContentRevision,
            journalId,
            HeaderGenerationId,
            HeaderSequence,
            current.Revision,
            current.Generation,
            current.NextSequence);
        ConfigureLwt(statement);
        return statement;
    }

    public BoundStatement UpdateMetadata(string journalId, Dictionary<string, string> metadata, Guid revision, Guid expectedRevision)
    {
        var statement = _updateMetadata.Bind(metadata, revision, journalId, HeaderGenerationId, HeaderSequence, expectedRevision);
        ConfigureLwt(statement);
        return statement;
    }

    public BoundStatement DeleteHeader(string journalId, Guid expectedRevision)
    {
        var statement = _deleteHeader.Bind(journalId, HeaderGenerationId, HeaderSequence, expectedRevision);
        ConfigureLwt(statement);
        return statement;
    }

    public BoundStatement DeleteGeneration(string journalId, Guid generation, long knownMaxWriteTimeMicros)
    {
        var nowMicros = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L;
        var generationDeleteMicros = GetUuidV7TimestampMicros(generation) + 1;
        var writeTimeDeleteMicros = knownMaxWriteTimeMicros > 0 ? checked(knownMaxWriteTimeMicros + 1) : 0L;
        var deleteTimestamp = Math.Max(nowMicros, Math.Max(generationDeleteMicros, writeTimeDeleteMicros));
        var statement = _deleteGeneration.Bind(deleteTimestamp, journalId, generation);
        statement.SetConsistencyLevel(WriteConsistencyLevel);
        return statement;
    }

    public static bool WasApplied(RowSet result)
    {
        var row = result.FirstOrDefault();
        return row is not null && row.GetValue<bool>("[applied]");
    }

    public static Task<RowSet> ExecuteCancellableReadAsync(ISession session, IStatement statement, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = session.ExecuteAsync(statement);
        if (!cancellationToken.CanBeCanceled)
        {
            return task;
        }

        task.Ignore();
        return task.WaitAsync(cancellationToken);
    }

    private static void ConfigureLwt(Statement statement)
    {
        // A replay can return a failed condition after the first execution succeeded.
        statement.SetIdempotence(false);
        statement.SetConsistencyLevel(WriteConsistencyLevel);
        statement.SetSerialConsistencyLevel(SerialConsistencyLevel);
    }

    private static async Task EnsureTableExistsAsync(
        ISession session,
        string tableName,
        string createTableCql,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (await DoesTableExistAsync(session, tableName, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        var statement = new SimpleStatement(createTableCql).SetConsistencyLevel(WriteConsistencyLevel);
        try
        {
            await session.ExecuteAsync(statement).ConfigureAwait(false);
        }
        catch (WriteTimeoutException)
        {
            // Back off with jitter on concurrent DDL contention across silos and re-check before retrying once.
            var delay = MaxTableCreationRetryDelay * Math.Sqrt(Random.Shared.NextSingle());
            await Task.Delay(delay, cancellationToken).ConfigureAwait(false);
            if (!await DoesTableExistAsync(session, tableName, cancellationToken).ConfigureAwait(false))
            {
                await session.ExecuteAsync(statement).ConfigureAwait(false);
            }
        }
    }

    private static async Task<bool> DoesTableExistAsync(ISession session, string tableName, CancellationToken cancellationToken)
    {
        var keyspace = session.Keyspace;
        if (string.IsNullOrEmpty(keyspace))
        {
            return false;
        }

        var statement = new SimpleStatement(
            "SELECT table_name FROM system_schema.tables WHERE keyspace_name = ? AND table_name = ?",
            keyspace,
            tableName.ToLowerInvariant()).SetConsistencyLevel(ConsistencyLevel.LocalOne);
        var rows = await ExecuteCancellableReadAsync(session, statement, cancellationToken).ConfigureAwait(false);
        return rows.FirstOrDefault() is not null;
    }

    private static Task<PreparedStatement> PrepareAsync(ISession session, string query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var task = session.PrepareAsync(query);
        if (!cancellationToken.CanBeCanceled)
        {
            return task;
        }

        task.Ignore();
        return task.WaitAsync(cancellationToken);
    }
}

internal readonly record struct HeaderState(
    Guid Generation,
    Guid CreationId,
    long NextSequence,
    long TotalLength,
    long AppendCount,
    long AppendLength,
    string Format,
    Guid Revision,
    Guid ContentRevision,
    long RevisionWriteTimeMicros);
