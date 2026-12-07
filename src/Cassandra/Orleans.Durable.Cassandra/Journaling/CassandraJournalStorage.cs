using System.Buffers;
using System.Runtime.CompilerServices;
using Cassandra;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Serialization.Buffers;
using Orleans.Storage;

namespace Orleans.Durable.Journaling;

internal sealed class CassandraJournalStorage : IJournalStorage
{
    private const int ReplaceBatchSize = 32;
    private const int MaxStagingBatchBytes = 2 * 1024 * 1024;
    private const int MaxMetadataConflictRetries = 5;
    private readonly CassandraJournalStorageQueries _queries;
    private readonly JournalId _journalId;
    private HeaderState? _state;
    private bool _hasObservedState;

    public CassandraJournalStorage(
        CassandraJournalStorageQueries queries,
        JournalId journalId)
    {
        _queries = queries;
        _journalId = journalId;
    }

    public bool IsCompactionRequested
        => _state is { } state
            && (state.AppendCount >= _queries.Options.CompactionAppendCount
                || state.AppendLength >= _queries.Options.CompactionThresholdBytes);

    public async ValueTask<bool> CreateIfNotExistsAsync(
        IReadOnlyDictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var initialMetadata = JournalMetadata.CopyProperties(metadata);
        var generation = Guid.CreateVersion7();
        var revision = Guid.NewGuid();
        var nextState = new HeaderState(
            generation,
            generation,
            NextSequence: 0,
            TotalLength: 0,
            AppendCount: 0,
            AppendLength: 0,
            _queries.JournalFormatKey,
            revision,
            revision,
            RevisionWriteTimeMicros: 0);

        await _queries.RegisterCatalogEntryAsync(_journalId.Value, generation, cancellationToken).ConfigureAwait(false);
        var result = await _queries.Session.ExecuteAsync(
            _queries.CreateHeader(_journalId.Value, nextState, initialMetadata))
            .ConfigureAwait(false);
        if (CassandraJournalStorageQueries.WasApplied(result))
        {
            SetState(nextState);
            return true;
        }

        await TryCleanupRejectedCatalogEntryAsync(generation).ConfigureAwait(false);
        return false;
    }

    public async ValueTask<IJournalMetadata?> GetMetadataAsync(CancellationToken cancellationToken = default)
    {
        var header = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
        return header is { } loaded ? CreateMetadata(loaded.State, loaded.Metadata, includeETag: true) : null;
    }

    public async ValueTask<IJournalMetadata?> UpdateMetadataAsync(
        IReadOnlyDictionary<string, string>? set = null,
        IEnumerable<string>? remove = null,
        string? expectedETag = null,
        CancellationToken cancellationToken = default)
    {
        var setValues = JournalMetadata.CopyProperties(set);
        var removeValues = CopyRemove(remove, setValues);
        Guid? expectedRevision = null;
        if (expectedETag is not null)
        {
            if (!Guid.TryParseExact(expectedETag, "D", out var parsed))
            {
                return null;
            }

            expectedRevision = parsed;
        }

        for (var attempt = 0; attempt < MaxMetadataConflictRetries; attempt++)
        {
            if (attempt > 0)
            {
                _queries.Telemetry.OnRetry(CassandraJournalStorageQueries.ProviderTelemetryName, "metadata_conflict");
            }

            var header = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
            if (header is null)
            {
                return null;
            }

            var current = header.Value.State;
            var currentMetadata = header.Value.Metadata;
            if (expectedRevision is { } required && current.Revision != required)
            {
                return null;
            }

            var updatedMetadata = new Dictionary<string, string>(currentMetadata, StringComparer.Ordinal);
            foreach (var key in removeValues)
            {
                updatedMetadata.Remove(key);
            }

            foreach (var (key, value) in setValues)
            {
                updatedMetadata[key] = value;
            }

            if (DictionaryEqual(currentMetadata, updatedMetadata))
            {
                return CreateMetadata(current, currentMetadata, includeETag: true);
            }

            var revision = Guid.NewGuid();
            var result = await _queries.Session.ExecuteAsync(
                _queries.UpdateMetadata(_journalId.Value, updatedMetadata, revision, current.Revision))
                .ConfigureAwait(false);
            if (CassandraJournalStorageQueries.WasApplied(result))
            {
                current = current with { Revision = revision };
                return CreateMetadata(current, updatedMetadata, includeETag: true);
            }

            if (expectedRevision is not null)
            {
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        return null;
    }

    public async ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(consumer);
        var header = await ReadHeaderAsync(cancellationToken).ConfigureAwait(false);
        var state = header?.State;
        if (_hasObservedState && _state?.ContentRevision != state?.ContentRevision)
        {
            throw CreateInconsistentStateException(
                "Cassandra journal changed while reading it; recovery is required.",
                _state?.Revision,
                state?.Revision);
        }

        if (header is null)
        {
            using var empty = new ArcBufferWriter();
            consumer.Read(new JournalBufferReader(empty.Reader, isCompleted: true), metadata: null);
            SetState(null);
            return;
        }

        var loadedState = header.Value.State;
        var metadata = CreateMetadata(loadedState, header.Value.Metadata, includeETag: false);
        if (loadedState.NextSequence == 0)
        {
            if (loadedState.TotalLength != 0)
            {
                throw CreateInconsistentStateException(
                    $"Cassandra journal manifest expected 0 rows and {loadedState.TotalLength} bytes; recovery is required.",
                    loadedState.Revision,
                    null);
            }

            using var empty = new ArcBufferWriter();
            consumer.Read(new JournalBufferReader(empty.Reader, isCompleted: true), metadata);
            SetState(loadedState);
            return;
        }

        using var buffer = new ArcBufferWriter();
        var rows = await CassandraJournalStorageQueries.ExecuteCancellableReadAsync(
            _queries.Session,
            _queries.ReadEntries(_journalId.Value, loadedState.Generation, loadedState.NextSequence),
            cancellationToken).ConfigureAwait(false);
        long expectedSequence = 0;
        long totalBytes = 0;
        await foreach (var row in ReadRowsAsync(rows, cancellationToken).ConfigureAwait(false))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var sequence = row.GetValue<long>("sequence");
            if (sequence != expectedSequence)
            {
                throw CreateInconsistentStateException(
                    $"Cassandra journal entry sequence is invalid: expected {expectedSequence}, found {sequence}; recovery is required.",
                    loadedState.Revision,
                    null);
            }

            var payload = row.GetValue<byte[]>("payload");
            if (payload is null || payload.Length == 0)
            {
                throw CreateInconsistentStateException(
                    $"Cassandra journal entry {sequence} is empty; recovery is required.",
                    loadedState.Revision,
                    null);
            }

            buffer.Write(payload);
            totalBytes = checked(totalBytes + payload.Length);
            expectedSequence++;
            var reader = new JournalBufferReader(buffer.Reader, isCompleted: false);
            consumer.Read(reader, metadata);
        }

        if (expectedSequence != loadedState.NextSequence || totalBytes != loadedState.TotalLength)
        {
            throw CreateInconsistentStateException(
                $"Cassandra journal manifest expected {loadedState.NextSequence} rows and {loadedState.TotalLength} bytes, " +
                $"but recovery read {expectedSequence} rows and {totalBytes} bytes; recovery is required.",
                loadedState.Revision,
                null);
        }

        consumer.Read(new JournalBufferReader(buffer.Reader, isCompleted: true), metadata);
        if (buffer.Length != 0)
        {
            throw new InvalidOperationException("The journal storage consumer did not read all supplied journal data.");
        }

        SetState(loadedState);
    }

    public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfZero(value.Length, nameof(value));
        ThrowIfWriteBeforeRead(nameof(AppendAsync));

        if (value.Length > _queries.Options.MaxAppendBytes)
        {
            throw new InvalidOperationException(
                $"Cassandra journal append of {value.Length:N0} bytes exceeds the configured maximum of {_queries.Options.MaxAppendBytes:N0} bytes.");
        }

        var payload = value.ToArray();
        if (_state is null)
        {
            await AppendFromAbsentAsync(payload, cancellationToken).ConfigureAwait(false);
            return;
        }

        var initialRevision = _state.Value.Revision;
        var state = _state.Value;
        for (var attempt = 0; attempt < MaxMetadataConflictRetries; attempt++)
        {
            if (attempt > 0)
            {
                _queries.Telemetry.OnRetry(CassandraJournalStorageQueries.ProviderTelemetryName, "metadata_conflict");
            }

            var format = state.NextSequence == 0 ? _queries.JournalFormatKey : state.Format;
            var nextState = state with
            {
                NextSequence = checked(state.NextSequence + 1),
                TotalLength = checked(state.TotalLength + payload.Length),
                AppendCount = checked(state.AppendCount + 1),
                AppendLength = checked(state.AppendLength + payload.Length),
                Format = format,
                Revision = Guid.NewGuid(),
                ContentRevision = Guid.NewGuid(),
                RevisionWriteTimeMicros = 0,
            };
            var result = await _queries.Session.ExecuteAsync(
                _queries.Append(_journalId.Value, state, nextState, payload))
                .ConfigureAwait(false);

            if (CassandraJournalStorageQueries.WasApplied(result))
            {
                SetState(nextState);
                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var current = (await ReadHeaderAsync(cancellationToken).ConfigureAwait(false))?.State;
            if (current is null || current.Value.ContentRevision != state.ContentRevision)
            {
                throw CreateInconsistentStateException(
                    "Cassandra journal changed while appending; recovery is required.",
                    initialRevision,
                    current?.Revision);
            }

            state = current.Value;
        }

        throw CreateInconsistentStateException(
            "Cassandra journal metadata changed repeatedly while appending; recovery is required.",
            initialRevision,
            state.Revision);
    }

    private async ValueTask AppendFromAbsentAsync(byte[] payload, CancellationToken cancellationToken)
    {
        var generation = Guid.CreateVersion7();
        var revision = Guid.NewGuid();
        var nextState = new HeaderState(
            generation,
            generation,
            NextSequence: 1,
            TotalLength: payload.Length,
            AppendCount: 1,
            AppendLength: payload.Length,
            _queries.JournalFormatKey,
            revision,
            revision,
            RevisionWriteTimeMicros: 0);

        await _queries.RegisterCatalogEntryAsync(_journalId.Value, generation, cancellationToken).ConfigureAwait(false);
        var result = await _queries.Session.ExecuteAsync(
            _queries.CreateAndAppend(_journalId.Value, nextState, payload))
            .ConfigureAwait(false);
        if (CassandraJournalStorageQueries.WasApplied(result))
        {
            SetState(nextState);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var current = (await ReadHeaderAsync(cancellationToken).ConfigureAwait(false))?.State;
        if (current is null || current.Value.CreationId != generation)
        {
            await TryDeleteCatalogEntryAsync(generation).ConfigureAwait(false);
        }

        throw CreateInconsistentStateException(
            "Cassandra journal was created after this storage handle observed it absent; recovery is required.",
            null,
            current?.Revision);
    }

    public async ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfWriteBeforeRead(nameof(ReplaceAsync));

        var generation = Guid.CreateVersion7();
        var stagedRowCount = await StageReplacementAsync(generation, value, cancellationToken).ConfigureAwait(false);

        if (_state is null)
        {
            await PublishReplacementFromAbsentAsync(generation, stagedRowCount, value.Length, cancellationToken)
                .ConfigureAwait(false);
            return;
        }

        await PublishReplacementForExistingAsync(_state.Value, generation, stagedRowCount, value.Length, cancellationToken)
            .ConfigureAwait(false);
    }

    private async ValueTask<long> StageReplacementAsync(
        Guid generation,
        ReadOnlySequence<byte> value,
        CancellationToken cancellationToken)
    {
        var maxChunkSize = Math.Min(_queries.Options.RowSizeBytes, MaxStagingBatchBytes);
        var sequence = 0L;
        var stagedBatch = CreateReplaceBatch();
        var stagedCount = 0;
        var stagedBytes = 0;
        var anyRowsStaged = false;
        var remaining = value;

        try
        {
            while (!remaining.IsEmpty)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var length = (int)Math.Min(maxChunkSize, remaining.Length);
                if (stagedCount > 0 && (stagedCount >= ReplaceBatchSize || (long)stagedBytes + length > MaxStagingBatchBytes))
                {
                    anyRowsStaged = true;
                    await _queries.Session.ExecuteAsync(stagedBatch).ConfigureAwait(false);
                    cancellationToken.ThrowIfCancellationRequested();
                    stagedBatch = CreateReplaceBatch();
                    stagedCount = 0;
                    stagedBytes = 0;
                }

                var end = remaining.GetPosition(length);
                var payload = remaining.Slice(remaining.Start, end).ToArray();
                remaining = remaining.Slice(end);
                stagedBatch.Add(_queries.ReplaceEntry(_journalId.Value, generation, sequence, payload));
                stagedCount++;
                stagedBytes += length;
                sequence++;
            }

            if (stagedCount > 0)
            {
                anyRowsStaged = true;
                await _queries.Session.ExecuteAsync(stagedBatch).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
            }

            return sequence;
        }
        catch (Exception operationFailure)
        {
            if (anyRowsStaged)
            {
                try
                {
                    await _queries.Session.ExecuteAsync(
                        _queries.DeleteGeneration(_journalId.Value, generation, knownMaxWriteTimeMicros: 0))
                        .ConfigureAwait(false);
                }
                catch (Exception cleanupFailure)
                {
                    if (operationFailure is OperationCanceledException)
                    {
                        _queries.StorageLogger.LogWarning(
                            cleanupFailure,
                            "Failed to delete staged Cassandra journal generation {Generation} for journal {JournalId} after cancellation.",
                            generation,
                            _journalId.Value);
                    }
                    else
                    {
                        throw new AggregateException(
                            "Cassandra journal replacement staging and cleanup both failed.",
                            operationFailure,
                            cleanupFailure);
                    }
                }
            }

            throw;
        }
    }

    private async ValueTask PublishReplacementFromAbsentAsync(
        Guid generation,
        long stagedRowCount,
        long totalLength,
        CancellationToken cancellationToken)
    {
        try
        {
            await _queries.RegisterCatalogEntryAsync(_journalId.Value, generation, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception operationFailure)
        {
            if (stagedRowCount > 0)
            {
                await CleanupFailedUnpublishedGenerationAsync(generation, operationFailure).ConfigureAwait(false);
            }

            throw;
        }

        var revision = Guid.NewGuid();
        var nextState = new HeaderState(
            generation,
            generation,
            stagedRowCount,
            totalLength,
            AppendCount: 0,
            AppendLength: 0,
            _queries.JournalFormatKey,
            revision,
            revision,
            RevisionWriteTimeMicros: 0);

        var result = await _queries.Session.ExecuteAsync(
            _queries.CreateHeader(_journalId.Value, nextState))
            .ConfigureAwait(false);
        if (CassandraJournalStorageQueries.WasApplied(result))
        {
            SetState(nextState);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        var current = (await ReadHeaderAsync(cancellationToken).ConfigureAwait(false))?.State;
        // A replay can report a conflict after publishing. Retain the staged generation
        // until a serial read proves that it is no longer active.
        if (current is { } published && published.Generation == generation)
        {
            throw CreateInconsistentStateException(
                "Cassandra journal replacement may have been published; recovery is required.",
                null,
                published.Revision);
        }

        if (stagedRowCount > 0)
        {
            await TryCleanupInactiveStagedGenerationAsync(generation).ConfigureAwait(false);
        }

        if (current is null || current.Value.CreationId != generation)
        {
            await TryDeleteCatalogEntryAsync(generation).ConfigureAwait(false);
        }

        throw CreateInconsistentStateException(
            "Cassandra journal was created after this storage handle observed it absent; recovery is required.",
            null,
            current?.Revision);
    }

    private async ValueTask PublishReplacementForExistingAsync(
        HeaderState initialState,
        Guid generation,
        long stagedRowCount,
        long totalLength,
        CancellationToken cancellationToken)
    {
        var state = initialState;
        for (var attempt = 0; attempt < MaxMetadataConflictRetries; attempt++)
        {
            if (attempt > 0)
            {
                _queries.Telemetry.OnRetry(CassandraJournalStorageQueries.ProviderTelemetryName, "metadata_conflict");
            }

            var nextState = state with
            {
                Generation = generation,
                NextSequence = stagedRowCount,
                TotalLength = totalLength,
                AppendCount = 0,
                AppendLength = 0,
                Format = _queries.JournalFormatKey,
                Revision = Guid.NewGuid(),
                ContentRevision = Guid.NewGuid(),
                RevisionWriteTimeMicros = 0,
            };
            var result = await _queries.Session.ExecuteAsync(
                _queries.PublishReplacement(_journalId.Value, state, nextState))
                .ConfigureAwait(false);

            if (CassandraJournalStorageQueries.WasApplied(result))
            {
                var oldGeneration = state.Generation;
                var oldNextSequence = state.NextSequence;
                var oldWriteTimeMicros = state.RevisionWriteTimeMicros;
                SetState(nextState);
                if (oldNextSequence > 0)
                {
                    await CleanupReplacedGenerationAsync(oldGeneration, oldWriteTimeMicros).ConfigureAwait(false);
                }

                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var current = (await ReadHeaderAsync(cancellationToken).ConfigureAwait(false))?.State;
            // A replay can report a conflict after publishing. Retain the staged generation
            // until a serial read proves that it is no longer active.
            if (current is { } published && published.Generation == generation)
            {
                throw CreateInconsistentStateException(
                    "Cassandra journal replacement may have been published; recovery is required.",
                    initialState.Revision,
                    published.Revision);
            }

            if (current is null || current.Value.ContentRevision != state.ContentRevision)
            {
                if (stagedRowCount > 0)
                {
                    await TryCleanupInactiveStagedGenerationAsync(generation).ConfigureAwait(false);
                }

                throw CreateInconsistentStateException(
                    "Cassandra journal changed while replacing it; recovery is required.",
                    initialState.Revision,
                    current?.Revision);
            }

            state = current.Value;
        }

        if (stagedRowCount > 0)
        {
            await TryCleanupInactiveStagedGenerationAsync(generation).ConfigureAwait(false);
        }

        throw CreateInconsistentStateException(
            "Cassandra journal metadata changed repeatedly while replacing it; recovery is required.",
            initialState.Revision,
            state.Revision);
    }

    private async ValueTask CleanupFailedUnpublishedGenerationAsync(Guid generation, Exception operationFailure)
    {
        try
        {
            await _queries.Session.ExecuteAsync(
                _queries.DeleteGeneration(_journalId.Value, generation, knownMaxWriteTimeMicros: 0))
                .ConfigureAwait(false);
        }
        catch (Exception cleanupFailure)
        {
            if (operationFailure is OperationCanceledException)
            {
                _queries.StorageLogger.LogWarning(
                    cleanupFailure,
                    "Failed to delete staged Cassandra journal generation {Generation} for journal {JournalId} after cancellation.",
                    generation,
                    _journalId.Value);
                return;
            }

            throw new AggregateException(
                "Cassandra journal replacement staging and cleanup both failed.",
                operationFailure,
                cleanupFailure);
        }
    }

    private async ValueTask TryCleanupInactiveStagedGenerationAsync(Guid generation)
    {
        try
        {
            await _queries.Session.ExecuteAsync(
                _queries.DeleteGeneration(_journalId.Value, generation, knownMaxWriteTimeMicros: 0))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _queries.StorageLogger.LogWarning(
                exception,
                "Failed to delete unpublished Cassandra journal generation {Generation} for journal {JournalId} after replacement conflict.",
                generation,
                _journalId.Value);
        }
    }

    private async ValueTask CleanupReplacedGenerationAsync(Guid oldGeneration, long knownMaxWriteTimeMicros)
    {
        try
        {
            // When this handle appended without reading WRITETIME(revision) back, read the header's
            // Paxos write time (strictly newer than every prior LWT append into oldGeneration) so
            // DeleteGeneration beats coordinator-clock-skewed append timestamps.
            if (knownMaxWriteTimeMicros == 0)
            {
                var refreshed = await ReadHeaderAsync(CancellationToken.None).ConfigureAwait(false);
                if (refreshed is { } header)
                {
                    knownMaxWriteTimeMicros = header.State.RevisionWriteTimeMicros;
                }
            }

            await _queries.Session.ExecuteAsync(
                _queries.DeleteGeneration(_journalId.Value, oldGeneration, knownMaxWriteTimeMicros))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _queries.StorageLogger.LogWarning(exception,
                "Failed to delete previous Cassandra journal generation {Generation} for journal {JournalId}; replacement is already committed.",
                oldGeneration,
                _journalId.Value);
        }
    }

    public async ValueTask DeleteAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ThrowIfWriteBeforeRead(nameof(DeleteAsync));
        var expectedState = _state;
        Guid? lastStoredRevision = null;
        for (var attempt = 0; attempt < MaxMetadataConflictRetries; attempt++)
        {
            if (attempt > 0)
            {
                _queries.Telemetry.OnRetry(CassandraJournalStorageQueries.ProviderTelemetryName, "metadata_conflict");
            }

            var state = (await ReadHeaderAsync(cancellationToken).ConfigureAwait(false))?.State;
            if (expectedState?.ContentRevision != state?.ContentRevision)
            {
                throw CreateInconsistentStateException(
                    "Cassandra journal changed while deleting it; recovery is required.",
                    expectedState?.Revision,
                    state?.Revision);
            }

            if (state is null)
            {
                SetState(null);
                return;
            }

            var current = state.Value;
            lastStoredRevision = current.Revision;
            var result = await _queries.Session.ExecuteAsync(_queries.DeleteHeader(_journalId.Value, current.Revision))
                .ConfigureAwait(false);
            if (CassandraJournalStorageQueries.WasApplied(result))
            {
                SetState(null);
                await TryDeleteCatalogEntryAsync(current.CreationId).ConfigureAwait(false);
                if (current.NextSequence > 0)
                {
                    await _queries.Session.ExecuteAsync(
                        _queries.DeleteGeneration(_journalId.Value, current.Generation, current.RevisionWriteTimeMicros))
                        .ConfigureAwait(false);
                }

                return;
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        throw CreateInconsistentStateException(
            "Cassandra journal metadata changed repeatedly while deleting it; recovery is required.",
            expectedState?.Revision,
            lastStoredRevision);
    }

    private async ValueTask TryCleanupRejectedCatalogEntryAsync(Guid creationId)
    {
        try
        {
            var current = (await ReadHeaderAsync(CancellationToken.None).ConfigureAwait(false))?.State;
            if (current is null || current.Value.CreationId != creationId)
            {
                await TryDeleteCatalogEntryAsync(creationId).ConfigureAwait(false);
            }
        }
        catch (Exception exception)
        {
            _queries.StorageLogger.LogWarning(
                exception,
                "Failed to clean up rejected Cassandra catalog entry {CreationId} for journal {JournalId}.",
                creationId,
                _journalId.Value);
        }
    }

    private async ValueTask TryDeleteCatalogEntryAsync(Guid creationId)
    {
        if (creationId == Guid.Empty)
        {
            return;
        }

        try
        {
            await _queries.Session.ExecuteAsync(_queries.DeleteCatalogEntry(_journalId.Value, creationId))
                .ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            _queries.StorageLogger.LogWarning(
                exception,
                "Failed to delete Cassandra catalog entry {CreationId} for journal {JournalId}.",
                creationId,
                _journalId.Value);
        }
    }

    private void ThrowIfWriteBeforeRead(string operation)
    {
        if (!_hasObservedState)
        {
            throw new InvalidOperationException($"{operation} requires reading or creating the journal first.");
        }
    }

    private static BatchStatement CreateReplaceBatch()
    {
        var batch = new BatchStatement();
        batch.SetBatchType(BatchType.Unlogged);
        batch.SetConsistencyLevel(CassandraJournalStorageQueries.WriteConsistencyLevel);
        return batch;
    }

    internal static async IAsyncEnumerable<Row> ReadRowsAsync(
        RowSet rows,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action<long>? onPage = null)
    {
        while (true)
        {
            var available = rows.GetAvailableWithoutFetching();
            onPage?.Invoke(available);
            Task? nextPage = null;
            if (!rows.IsFullyFetched)
            {
                cancellationToken.ThrowIfCancellationRequested();
                nextPage = rows.FetchMoreResultsAsync();
                nextPage.Ignore();
            }

            using (var buffered = rows.GetEnumerator())
            {
                for (var i = 0; i < available; i++)
                {
                    if (!buffered.MoveNext())
                    {
                        break;
                    }

                    yield return buffered.Current;
                }
            }

            if (nextPage is null)
            {
                yield break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            await nextPage.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    private void SetState(HeaderState? state)
    {
        _state = state;
        _hasObservedState = true;
    }

    private async ValueTask<(HeaderState State, Dictionary<string, string> Metadata)?> ReadHeaderAsync(CancellationToken cancellationToken)
    {
        var result = await CassandraJournalStorageQueries.ExecuteCancellableReadAsync(
            _queries.Session,
            _queries.ReadHeader(_journalId.Value),
            cancellationToken).ConfigureAwait(false);
        var row = result.FirstOrDefault();
        if (row is null)
        {
            return null;
        }

        ValidateSchemaVersion(_journalId, row.GetValue<int>("schema_version"));

        var generation = row.GetValue<Guid>("active_generation");
        var creationId = row.GetValue<Guid>("creation_id");
        var nextSequence = row.GetValue<long>("next_sequence");
        var totalLength = row.GetValue<long>("total_length");
        var appendCount = row.GetValue<long>("append_count");
        var appendLength = row.GetValue<long>("append_length");
        var rawFormat = row.GetValue<string>("journal_format");
        var properties = row.GetValue<IDictionary<string, string>>("caller_metadata");
        var revision = row.GetValue<Guid>("revision");
        var contentRevision = row.GetValue<Guid>("content_revision");
        var revisionWriteTimeMicros = row.GetValue<long?>("revision_writetime") ?? 0L;
        if (generation == Guid.Empty || creationId == Guid.Empty || nextSequence < 0 || totalLength < 0 || appendCount < 0 || appendLength < 0
            || string.IsNullOrWhiteSpace(rawFormat) || revision == Guid.Empty || contentRevision == Guid.Empty)
        {
            throw new InvalidOperationException($"Cassandra journal '{_journalId}' has invalid provider metadata.");
        }

        var format = InternFormatKey(rawFormat, _queries.JournalFormatKey);
        var metadata = ReadPersistedMetadata(_journalId, properties);
        var state = new HeaderState(
            generation,
            creationId,
            nextSequence,
            totalLength,
            appendCount,
            appendLength,
            format,
            revision,
            contentRevision,
            revisionWriteTimeMicros);
        return (state, metadata);
    }

    internal static void ValidateSchemaVersion(JournalId journalId, int schemaVersion)
    {
        if (schemaVersion != CassandraJournalStorageQueries.CurrentSchemaVersion)
        {
            throw new InvalidOperationException(
                $"Cassandra journal '{journalId}' uses unsupported schema version {schemaVersion}.");
        }
    }

    internal static IJournalMetadata ReadCatalogMetadata(JournalId journalId, Row row, string configuredFormatKey)
    {
        ValidateSchemaVersion(journalId, row.GetValue<int>("schema_version"));
        var rawFormat = row.GetValue<string>("journal_format");
        var revision = row.GetValue<Guid>("revision");
        if (string.IsNullOrWhiteSpace(rawFormat) || revision == Guid.Empty)
        {
            throw new InvalidOperationException($"Cassandra journal '{journalId}' has invalid provider metadata.");
        }

        var properties = row.GetValue<IDictionary<string, string>>("caller_metadata");
        var metadata = ReadPersistedMetadata(journalId, properties);
        return new JournalMetadata(InternFormatKey(rawFormat, configuredFormatKey), revision.ToString("D"), metadata);
    }

    private static string InternFormatKey(string format, string configuredFormatKey)
        => string.Equals(format, configuredFormatKey, StringComparison.Ordinal) ? configuredFormatKey : format;

    private static IJournalMetadata CreateMetadata(HeaderState state, Dictionary<string, string> metadata, bool includeETag)
        => new JournalMetadata(state.Format, includeETag ? state.Revision.ToString("D") : null, metadata);

    private static Dictionary<string, string> ReadPersistedMetadata(JournalId journalId, IDictionary<string, string>? metadata)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (metadata is null)
        {
            return result;
        }

        foreach (var (key, value) in metadata)
        {
            if (string.IsNullOrWhiteSpace(key)
                || key.IndexOf('\0', StringComparison.Ordinal) >= 0
                || JournalMetadata.IsProviderOwned(key)
                || value is null)
            {
                throw new InvalidOperationException($"Cassandra journal '{journalId}' has invalid persisted caller metadata.");
            }

            result.Add(key, value);
        }

        return result;
    }

    private static HashSet<string> CopyRemove(IEnumerable<string>? remove, IReadOnlyDictionary<string, string> setValues)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (remove is null)
        {
            return result;
        }

        foreach (var key in remove)
        {
            JournalMetadata.ValidateCallerPropertyName(key);
            if (setValues.ContainsKey(key))
            {
                throw new ArgumentException($"Journal metadata property '{key}' cannot be both set and removed.", nameof(remove));
            }

            result.Add(key);
        }

        return result;
    }

    private static bool DictionaryEqual(IReadOnlyDictionary<string, string> left, IReadOnlyDictionary<string, string> right)
        => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static InconsistentStateException CreateInconsistentStateException(string message, Guid? inMemoryRevision, Guid? storedRevision)
        => new(
            message,
            storedEtag: storedRevision?.ToString("D") ?? "Unknown",
            currentEtag: inMemoryRevision?.ToString("D") ?? "Unknown");
}
