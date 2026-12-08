using System.Buffers;
using System.Diagnostics.Metrics;
using System.Reflection;
using Cassandra;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.Metrics.Testing;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Durable.Journaling;
using Orleans.Runtime;
using Orleans.Storage;
using TestExtensions;
using Xunit;

namespace Tester.Cassandra.Journaling;

[TestSuite("BVT")]
[TestProvider("Cassandra")]
[TestArea("Journaling")]
[TestCategory("BVT")]
[TestCategory("Cassandra")]
public sealed class CassandraJournalStorageValidationTests
{
    [Fact]
    public async Task WritesBeforeReadOrCreateThrowWithoutContactingCassandra()
    {
        var storage = await CreateStorageAsync();
        var value = new ReadOnlySequence<byte>(new byte[] { 1 });
        var cancellationToken = TestContext.Current.CancellationToken;

        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.AppendAsync(value, cancellationToken).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.ReplaceAsync(value, cancellationToken).AsTask());
        await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteAsync(cancellationToken).AsTask());
    }

    [Fact]
    public async Task EmptyAppendThrowsWithoutContactingCassandra()
    {
        var storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => storage.AppendAsync(ReadOnlySequence<byte>.Empty, TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ReadAsync_NullConsumer_ThrowsArgumentNullException()
    {
        var storage = await CreateStorageAsync();

        await Assert.ThrowsAsync<ArgumentNullException>(
            () => storage.ReadAsync(null!, TestContext.Current.CancellationToken).AsTask());
    }

    [Theory]
    [InlineData("observed")]
    [InlineData("observed_after_append")]
    [InlineData("read_failure")]
    [InlineData("cancelled")]
    [InlineData("conflict")]
    [InlineData("deleted")]
    public async Task ReplaceAsync_WhenPublicationIsReplayed_CleansOnlyAnInactiveGeneration(string outcome)
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("replay");
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        proxy.Outcome = outcome;
        proxy.Cancellation = cancellation;

        var replace = () => storage.ReplaceAsync(new ReadOnlySequence<byte>(new byte[] { 1, 2 }), cancellation.Token).AsTask();
        if (outcome == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(replace);
        }
        else if (outcome == "read_failure")
        {
            await Assert.ThrowsAsync<TimeoutException>(replace);
        }
        else
        {
            await Assert.ThrowsAsync<InconsistentStateException>(replace);
        }

        Assert.Equal(1, proxy.PublicationAttempts);
        Assert.NotEqual(Guid.Empty, proxy.PublishedGeneration);
        if (outcome is "conflict" or "deleted")
        {
            Assert.NotEqual(proxy.ActiveGeneration, proxy.PublishedGeneration);
            Assert.Contains(proxy.PublishedGeneration, proxy.DeletedGenerations);
        }
        else
        {
            Assert.Equal(proxy.PublishedGeneration, proxy.ActiveGeneration);
            Assert.DoesNotContain(proxy.ActiveGeneration, proxy.DeletedGenerations);
        }
    }

    [Fact]
    public async Task ReplaceAsync_WhenMetadataChangesDuringPublication_RetriesAndDeletesOnlyNonEmptyOldGeneration()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("metadata-race");
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), TestContext.Current.CancellationToken);
        var oldGeneration = proxy.ActiveGeneration;
        proxy.Outcome = "metadata_only";

        await storage.ReplaceAsync(new ReadOnlySequence<byte>(new byte[] { 1, 2 }), TestContext.Current.CancellationToken);

        Assert.Equal(2, proxy.PublicationAttempts);
        Assert.Equal(proxy.PublishedGeneration, proxy.ActiveGeneration);
        Assert.Contains(oldGeneration, proxy.DeletedGenerations);
        Assert.DoesNotContain(proxy.ActiveGeneration, proxy.DeletedGenerations);
    }

    [Fact]
    public async Task ReplaceAsync_WhenConflictAndCleanupBothFail_PreservesInconsistentStateException()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("conflict-cleanup-failure");
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        proxy.Outcome = "conflict";
        proxy.FailGenerationDelete = true;

        await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([1, 2]), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ReplaceAsync_WhenEmptyReplacementConflicts_DoesNotDeleteGeneration()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("empty-replace-conflict");
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        proxy.Outcome = "conflict";

        await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.ReplaceAsync(ReadOnlySequence<byte>.Empty, TestContext.Current.CancellationToken).AsTask());

        Assert.Empty(proxy.DeletedGenerations);
    }

    [Fact]
    public async Task ReplaceAsync_WhenStagingAndCleanupBothFail_ThrowsAggregateExceptionWithBothFailures()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("staging-double-failure");
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);
        proxy.FailStagingBatch = true;
        proxy.FailGenerationDelete = true;

        var aggregate = await Assert.ThrowsAsync<AggregateException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([1, 2, 3]), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(2, aggregate.InnerExceptions.Count);
        Assert.IsType<TimeoutException>(aggregate.InnerExceptions[0]);
        Assert.IsType<InvalidOperationException>(aggregate.InnerExceptions[1]);
        // Staging failed on an absent journal: no phantom header or catalog row was created.
        Assert.False(proxy.HasHeader);
        Assert.Equal(0, proxy.CatalogInsertCount);
    }

    [Fact]
    public async Task AppendAsync_FromAbsentJournal_PublishesAtomicallyInOneConditionalBatch()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("atomic-first-append");
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);

        await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), TestContext.Current.CancellationToken);

        Assert.Equal(1, proxy.LoggedBatchCount);
        Assert.Equal(0, proxy.StandaloneCreateHeaderCount);
        Assert.Equal(1, proxy.CatalogInsertCount);
        Assert.True(proxy.HasHeader);
    }

    [Fact]
    public async Task AppendAsync_FromAbsentJournal_WhenCompetingCreateWins_LeavesStateAbsentAndCleansCatalog()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("atomic-first-append-conflict");
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);
        proxy.SeedExistingHeader(Guid.CreateVersion7(), Guid.CreateVersion7());

        await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([1]), TestContext.Current.CancellationToken).AsTask());

        Assert.Equal(1, proxy.CatalogDeleteCount);
        // Handle retains its absent precondition and still rejects a retry.
        await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ReplaceAsync_FromAbsentJournal_PublishesDirectlyWithoutExtraEmptyHeaderLwt()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("atomic-first-replace");
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([1, 2, 3, 4]), TestContext.Current.CancellationToken);

        Assert.Equal(1, proxy.StandaloneCreateHeaderCount);
        Assert.Equal(0, proxy.PublicationAttempts);
        Assert.Empty(proxy.DeletedGenerations);
        Assert.True(proxy.HasHeader);
    }

    [Fact]
    public async Task ConfirmedLwtCommits_SucceedEvenWhenCancellationArrivesInFlight()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("cancel-after-lwt");
        using var createCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        proxy.CancelOnNextLwtCommit = createCts;
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: createCts.Token));

        using var updateCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        proxy.CancelOnNextLwtCommit = updateCts;
        var updated = await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["k"] = "v" },
            cancellationToken: updateCts.Token);
        Assert.NotNull(updated);
        Assert.Equal("v", updated.Properties["k"]);

        using var appendCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        proxy.CancelOnNextLwtCommit = appendCts;
        await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2]), appendCts.Token);
        Assert.Equal(1, proxy.NextSequence);

        using var deleteCts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        proxy.CancelOnNextLwtCommit = deleteCts;
        await storage.DeleteAsync(deleteCts.Token);
        Assert.False(proxy.HasHeader);
        Assert.Equal(1, proxy.CatalogDeleteCount);
        Assert.Single(proxy.DeletedGenerations);
    }

    [Fact]
    public async Task ReplaceAsync_CapsChunkSizeAtStagingBatchByteLimit()
    {
        var options = new CassandraJournalStorageOptions { RowSizeBytes = 4 * 1024 * 1024 };
        var (storage, proxy) = await CreateSimulatedStorageAsync("staging-cap", options);
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);
        var payload = new byte[3 * 1024 * 1024];

        await storage.ReplaceAsync(new ReadOnlySequence<byte>(payload), TestContext.Current.CancellationToken);

        Assert.Equal([2 * 1024 * 1024, 1 * 1024 * 1024], proxy.StagedBatchByteSizes);
    }

    [Fact]
    public async Task ReplaceAsync_AfterSameHandleAppend_RefreshesWriteTimeUnderCoordinatorClockSkew()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("append-replace-skew");
        var skewedCoordinatorWriteTimeMicros = DateTimeOffset.UtcNow.AddHours(1).ToUnixTimeMilliseconds() * 1000L;
        proxy.HeaderWriteTimeMicros = skewedCoordinatorWriteTimeMicros;
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), TestContext.Current.CancellationToken);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([4, 5]), TestContext.Current.CancellationToken);

        var deleteTimestamp = Assert.Single(proxy.DeletedGenerationTimestamps);
        Assert.True(
            deleteTimestamp > skewedCoordinatorWriteTimeMicros,
            $"Expected delete timestamp {deleteTimestamp} to exceed skewed coordinator write time {skewedCoordinatorWriteTimeMicros}.");
    }

    [Fact]
    public async Task CompactionThresholdBytes_RequestsCompactionAndResetsAfterReplace()
    {
        var options = new CassandraJournalStorageOptions
        {
            CompactionAppendCount = 100,
            CompactionThresholdBytes = 10,
        };
        var (storage, _) = await CreateSimulatedStorageAsync("compaction-bytes", options);
        await storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken);

        await storage.AppendAsync(new ReadOnlySequence<byte>(new byte[9]), TestContext.Current.CancellationToken);
        Assert.False(storage.IsCompactionRequested);

        await storage.AppendAsync(new ReadOnlySequence<byte>(new byte[1]), TestContext.Current.CancellationToken);
        Assert.True(storage.IsCompactionRequested);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([1, 2]), TestContext.Current.CancellationToken);
        Assert.False(storage.IsCompactionRequested);
    }

    [Fact]
    public async Task UpdateMetadataAsync_ValidatesArgumentsAndHandlesOpaqueEtagAndRetryExhaustion()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("metadata-validation");
        Assert.True(await storage.CreateIfNotExistsAsync(
            new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" },
            TestContext.Current.CancellationToken));

        // Overlapping set and remove must throw ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["a"] = "x" },
            remove: ["a"],
            cancellationToken: TestContext.Current.CancellationToken).AsTask());

        // Provider-owned and invalid keys must throw ArgumentException.
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["$reserved"] = "x" },
            cancellationToken: TestContext.Current.CancellationToken).AsTask());
        await Assert.ThrowsAsync<ArgumentException>(() => storage.UpdateMetadataAsync(
            remove: ["$reserved"],
            cancellationToken: TestContext.Current.CancellationToken).AsTask());

        // Opaque non-GUID expectedETag returns null rather than throwing.
        Assert.Null(await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["a"] = "9" },
            expectedETag: "not-a-guid",
            cancellationToken: TestContext.Current.CancellationToken));

        // Removing existing key succeeds.
        var removed = await storage.UpdateMetadataAsync(
            remove: ["b"],
            cancellationToken: TestContext.Current.CancellationToken);
        Assert.NotNull(removed);
        Assert.False(removed.Properties.ContainsKey("b"));
        Assert.Equal("1", removed.Properties["a"]);

        // Exhausting unconditional retries returns null.
        proxy.AlwaysRejectMetadataUpdates = true;
        Assert.Null(await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["a"] = "changed" },
            cancellationToken: TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ReadAsync_DetectsUnsupportedSchemaVersionCorruptHeaderAndCorruptEntries()
    {
        var (storage, proxy) = await CreateSimulatedStorageAsync("corrupt-read");
        proxy.SeedExistingHeader(Guid.CreateVersion7(), Guid.CreateVersion7());

        proxy.HeaderSchemaVersion = 2;
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken).AsTask());
        proxy.HeaderSchemaVersion = 1;

        proxy.HeaderCallerMetadata = new Dictionary<string, string> { ["$corrupt"] = "1" };
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken).AsTask());
        proxy.HeaderCallerMetadata = new Dictionary<string, string>();

        // Empty journal (next_sequence == 0) completes without querying entries.
        proxy.NextSequence = 0;
        proxy.TotalLength = 0;
        var emptyReader = new ConsumingReader();
        await storage.ReadAsync(emptyReader, TestContext.Current.CancellationToken);
        Assert.True(emptyReader.Completed);
        Assert.Equal(0, proxy.ReadEntriesCount);

        // Fresh handle for corrupt entry checks.
        var (entryStorage, entryProxy) = await CreateSimulatedStorageAsync("corrupt-entries");
        entryProxy.SeedExistingHeader(Guid.CreateVersion7(), Guid.CreateVersion7());
        entryProxy.NextSequence = 1;
        entryProxy.TotalLength = 3;

        // Out-of-order sequence.
        entryProxy.Entries = [(1L, [1, 2, 3])];
        await Assert.ThrowsAsync<InconsistentStateException>(
            () => entryStorage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken).AsTask());

        // Empty payload.
        entryProxy.Entries = [(0L, [])];
        await Assert.ThrowsAsync<InconsistentStateException>(
            () => entryStorage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken).AsTask());

        // Byte-length mismatch.
        entryProxy.Entries = [(0L, [1, 2])];
        await Assert.ThrowsAsync<InconsistentStateException>(
            () => entryStorage.ReadAsync(new ConsumingReader(), TestContext.Current.CancellationToken).AsTask());

        // Consumer failing to drain buffered data on completion.
        entryProxy.Entries = [(0L, [1, 2, 3])];
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => entryStorage.ReadAsync(new NonConsumingReader(), TestContext.Current.CancellationToken).AsTask());
    }

    [Fact]
    public async Task ConditionalStatements_OverrideIdempotentPreparedStatements_AndUseClockSkewSafeTimestamps()
    {
        var session = DispatchProxy.Create<ISession, SimulatedSessionProxy>();
        var queries = await CassandraJournalStorageQueries.CreateAsync(
            session,
            new CassandraJournalStorageOptions(),
            "json",
            NullLogger<CassandraJournalStorage>.Instance,
            cancellationToken: TestContext.Current.CancellationToken);
        var revision = Guid.NewGuid();
        var generation = Guid.CreateVersion7();
        var current = new HeaderState(generation, generation, 0, 0, 0, 0, "json", revision, revision, 5_000_000_000_000L);
        var next = current with { NextSequence = 1, TotalLength = 1, AppendCount = 1, AppendLength = 1 };

        Assert.Equal((bool?)false, queries.CreateHeader("journal", current, []).IsIdempotent);
        Assert.Equal((bool?)false, queries.CreateAndAppend("journal", next, [1]).IsIdempotent);
        Assert.Equal((bool?)false, queries.Append("journal", current, next, [1]).IsIdempotent);
        Assert.Equal((bool?)false, queries.PublishReplacement("journal", current, next).IsIdempotent);
        Assert.Equal((bool?)false, queries.UpdateMetadata("journal", [], revision, revision).IsIdempotent);
        Assert.Equal((bool?)false, queries.DeleteHeader("journal", revision).IsIdempotent);

        // DeleteGeneration timestamp must strictly exceed both UUIDv7 generation time and observed WRITETIME(revision).
        var deleteStatement = (SimulatedBoundStatement)queries.DeleteGeneration("journal", generation, knownMaxWriteTimeMicros: 5_000_000_000_000L);
        Assert.True((long)deleteStatement.Values[0] > 5_000_000_000_000L);
        Assert.True((long)deleteStatement.Values[0] > CassandraJournalStorageQueries.GetUuidV7TimestampMicros(generation));

        // Catalog delete timestamp strictly exceeds catalog insert timestamp for the same creationId.
        var catalogDelete = (SimulatedBoundStatement)queries.DeleteCatalogEntry("journal", generation);
        Assert.Equal(CassandraJournalStorageQueries.GetUuidV7TimestampMicros(generation) + 1, (long)catalogDelete.Values[0]);
    }

    [Fact]
    public async Task ProviderListAsync_DeduplicatesBatchesAndRecordsTelemetry()
    {
        var session = DispatchProxy.Create<ISession, SimulatedSessionProxy>();
        var proxy = (SimulatedSessionProxy)(object)session;
        var ids = Enumerable.Range(0, 18).Select(i => $"batch/j-{i:D2}").ToArray();
        proxy.CatalogRowsByBucket[0] = [ids[0], ids[0], .. ids.Skip(1)];
        foreach (var id in ids)
        {
            proxy.LiveCatalogHeaders.Add(id);
        }

        using var meterFactory = new TestMeterFactory();
        var instruments = new OrleansInstruments(meterFactory);
        using var pages = new MetricCollector<long>(instruments.Meter, "orleans-journaling-provider-catalog-pages");
        using var items = new MetricCollector<long>(instruments.Meter, "orleans-journaling-provider-catalog-items");
        using var entries = new MetricCollector<long>(instruments.Meter, "orleans-journaling-provider-catalog-entries");

        var options = new CassandraJournalStorageOptions();
        options.ConfigureClient(_ => Task.FromResult(session));
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new CassandraJournalStorageProvider(
            Options.Create(options),
            Options.Create(new JournaledStateManagerOptions { JournalFormatKey = "json" }),
            services,
            NullLogger<CassandraJournalStorage>.Instance,
            instruments);

        // Uninitialized provider throws even for an empty catalog range.
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await foreach (var _ in provider.ListAsync(
                new JournalCatalogListOptions { MinId = new JournalId("z"), MaxId = new JournalId("a") },
                TestContext.Current.CancellationToken))
            {
            }
        });

        await provider.InitializeAsync(TestContext.Current.CancellationToken);
        var listed = new List<JournalCatalogEntry>();
        await foreach (var entry in provider.ListAsync(
            new JournalCatalogListOptions { IncludeMetadata = false },
            TestContext.Current.CancellationToken))
        {
            listed.Add(entry);
        }

        Assert.Equal(18, listed.Count);
        Assert.All(listed, entry => Assert.Null(entry.Metadata));
        Assert.Equal(18, proxy.CatalogPresenceReads);
        Assert.Equal(0, proxy.CatalogMetadataReads);
        Assert.True(pages.GetMeasurementSnapshot().Count > 0);
        Assert.Equal(19, items.GetMeasurementSnapshot().Sum(m => m.Value));
        Assert.Equal(18, entries.GetMeasurementSnapshot().Sum(m => m.Value));

        await provider.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Throws<InvalidOperationException>(() => provider.CreateStorage(new JournalId("after-close")));
    }

    [Fact]
    public async Task Provider_SessionOwnership_ShutsDownOnlyWhenOwned()
    {
        var session = DispatchProxy.Create<ISession, SimulatedSessionProxy>();
        var proxy = (SimulatedSessionProxy)(object)session;
        var options = new CassandraJournalStorageOptions();
        options.ConfigureClient(_ => Task.FromResult(session));
        using var services = new ServiceCollection().BuildServiceProvider();
        var provider = new CassandraJournalStorageProvider(
            Options.Create(options),
            Options.Create(new JournaledStateManagerOptions { JournalFormatKey = "json" }),
            services,
            NullLogger<CassandraJournalStorage>.Instance);

        await provider.InitializeAsync(TestContext.Current.CancellationToken);
        await provider.CloseAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, proxy.ShutdownCount);
    }

    private static async Task<CassandraJournalStorage> CreateStorageAsync()
    {
        var session = DispatchProxy.Create<ISession, SimulatedSessionProxy>();
        var queries = await CassandraJournalStorageQueries.CreateAsync(
            session,
            new CassandraJournalStorageOptions(),
            "json",
            NullLogger<CassandraJournalStorage>.Instance,
            cancellationToken: TestContext.Current.CancellationToken);
        return new CassandraJournalStorage(queries, new JournalId("validation"));
    }

    private static async Task<(CassandraJournalStorage Storage, SimulatedSessionProxy Proxy)> CreateSimulatedStorageAsync(
        string journalId,
        CassandraJournalStorageOptions? options = null)
    {
        var session = DispatchProxy.Create<ISession, SimulatedSessionProxy>();
        var proxy = (SimulatedSessionProxy)(object)session;
        options ??= new CassandraJournalStorageOptions();
        var queries = await CassandraJournalStorageQueries.CreateAsync(
            session,
            options,
            "json",
            NullLogger<CassandraJournalStorage>.Instance,
            cancellationToken: TestContext.Current.CancellationToken);
        return (new CassandraJournalStorage(queries, new JournalId(journalId)), proxy);
    }

    private sealed class ConsumingReader : IJournalStorageConsumer
    {
        public bool Completed { get; private set; }

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
            buffer.Skip(buffer.Length);
            Completed = buffer.IsCompleted;
        }
    }

    private sealed class NonConsumingReader : IJournalStorageConsumer
    {
        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
        }
    }

    private sealed class TestMeterFactory : IMeterFactory
    {
        private readonly List<Meter> _meters = [];

        public Meter Create(MeterOptions options)
        {
            var meter = new Meter(options);
            _meters.Add(meter);
            return meter;
        }

        public void Dispose()
        {
            foreach (var meter in _meters)
            {
                meter.Dispose();
            }
        }
    }

    private class SimulatedSessionProxy : DispatchProxy
    {
        private Guid _revision;
        private Guid _contentRevision;
        private Guid _creationId;
        private string _format = "json";

        public string Outcome { get; set; } = "";
        public CancellationTokenSource? Cancellation { get; set; }
        public CancellationTokenSource? CancelOnNextLwtCommit { get; set; }
        public bool FailStagingBatch { get; set; }
        public bool FailGenerationDelete { get; set; }
        public bool AlwaysRejectMetadataUpdates { get; set; }
        public bool HasHeader { get; private set; }
        public Guid ActiveGeneration { get; private set; }
        public Guid PublishedGeneration { get; private set; }
        public long NextSequence { get; set; }
        public long TotalLength { get; set; }
        public int HeaderSchemaVersion { get; set; } = 1;
        public Dictionary<string, string> HeaderCallerMetadata { get; set; } = new(StringComparer.Ordinal);
        public (long Sequence, byte[] Payload)[] Entries { get; set; } = [];
        public Dictionary<int, string[]> CatalogRowsByBucket { get; } = [];
        public HashSet<string> LiveCatalogHeaders { get; } = new(StringComparer.Ordinal);
        public int PublicationAttempts { get; private set; }
        public int LoggedBatchCount { get; private set; }
        public int StandaloneCreateHeaderCount { get; private set; }
        public int CatalogInsertCount { get; private set; }
        public int CatalogDeleteCount { get; private set; }
        public int CatalogPresenceReads { get; private set; }
        public int CatalogMetadataReads { get; private set; }
        public int ReadEntriesCount { get; private set; }
        public int ShutdownCount { get; private set; }
        public long? HeaderWriteTimeMicros { get; set; }
        public List<Guid> DeletedGenerations { get; } = [];
        public List<long> DeletedGenerationTimestamps { get; } = [];
        public List<int> StagedBatchByteSizes { get; } = [];

        public void SeedExistingHeader(Guid generation, Guid creationId)
        {
            HasHeader = true;
            ActiveGeneration = generation;
            _creationId = creationId;
            _revision = Guid.NewGuid();
            _contentRevision = Guid.NewGuid();
            _format = "json";
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "get_Keyspace")
            {
                return null;
            }

            if (targetMethod?.Name == "get_Cluster")
            {
                return null;
            }

            if (targetMethod?.Name == nameof(ISession.ShutdownAsync))
            {
                ShutdownCount++;
                return Task.CompletedTask;
            }

            if (targetMethod?.Name == nameof(ISession.PrepareAsync))
            {
                return Task.FromResult<PreparedStatement>(new SimulatedPreparedStatement((string)args![0]!));
            }

            if (targetMethod?.Name != nameof(ISession.ExecuteAsync))
            {
                throw new NotSupportedException($"Unexpected session member: {targetMethod?.Name}");
            }

            if (args![0] is BatchStatement batch)
            {
                if (batch.BatchType == BatchType.Unlogged)
                {
                    if (FailStagingBatch)
                    {
                        return Task.FromException<RowSet>(new TimeoutException("Injected staging batch failure."));
                    }

                    var batchBytes = GetBatchStatements(batch)
                        .OfType<SimulatedBoundStatement>()
                        .Sum(s => ((byte[])s.Values[3]).Length);
                    StagedBatchByteSizes.Add(batchBytes);
                    return Task.FromResult(new RowSet());
                }

                LoggedBatchCount++;
                var statements = GetBatchStatements(batch);
                var headerStatement = statements.OfType<SimulatedBoundStatement>().Last();
                if (headerStatement.Query.Contains("IF NOT EXISTS", StringComparison.Ordinal))
                {
                    if (HasHeader)
                    {
                        return Applied(false);
                    }

                    ApplyCreateHeader(headerStatement.Values);
                    CancelIfArmed();
                    return Applied(true);
                }

                // Append to existing header.
                var expectedRevision = (Guid)headerStatement.Values[10];
                if (!HasHeader || expectedRevision != _revision)
                {
                    return Applied(false);
                }

                _format = (string)headerStatement.Values[0];
                NextSequence = (long)headerStatement.Values[1];
                TotalLength = (long)headerStatement.Values[2];
                _revision = (Guid)headerStatement.Values[5];
                _contentRevision = (Guid)headerStatement.Values[6];
                CancelIfArmed();
                return Applied(true);
            }

            if (args[0] is not SimulatedBoundStatement statement)
            {
                return Task.FromResult(new RowSet());
            }

            var query = statement.Query;
            var values = statement.Values;

            if (query.Contains("(bucket, journal_id, creation_id)", StringComparison.Ordinal))
            {
                CatalogInsertCount++;
                return Task.FromResult(new RowSet());
            }

            if (query.Contains("WHERE bucket = ? AND journal_id = ? AND creation_id = ?", StringComparison.Ordinal))
            {
                CatalogDeleteCount++;
                return Task.FromResult(new RowSet());
            }

            if (query.StartsWith("SELECT journal_id FROM", StringComparison.Ordinal))
            {
                var bucket = (int)values[0];
                if (CatalogRowsByBucket.TryGetValue(bucket, out var rows))
                {
                    return Task.FromResult<RowSet>(new SimulatedRowSet(
                        rows.Select(id => (Row)new SimulatedRow(new Dictionary<string, object> { ["journal_id"] = id })).ToArray()));
                }

                return Task.FromResult(new RowSet());
            }

            if (query.Contains("SELECT schema_version", StringComparison.Ordinal)
                && !query.Contains("active_generation", StringComparison.Ordinal))
            {
                CatalogPresenceReads++;
                var id = (string)values[0];
                if (!LiveCatalogHeaders.Contains(id))
                {
                    return Task.FromResult(new RowSet());
                }

                return Task.FromResult<RowSet>(new SimulatedRowSet(
                    new SimulatedRow(new Dictionary<string, object> { ["schema_version"] = HeaderSchemaVersion })));
            }

            if (query.Contains("SELECT journal_format, caller_metadata, revision, schema_version", StringComparison.Ordinal))
            {
                CatalogMetadataReads++;
                var id = (string)values[0];
                if (!LiveCatalogHeaders.Contains(id))
                {
                    return Task.FromResult(new RowSet());
                }

                return Task.FromResult<RowSet>(new SimulatedRowSet(new SimulatedRow(new Dictionary<string, object>
                {
                    ["schema_version"] = HeaderSchemaVersion,
                    ["journal_format"] = _format,
                    ["caller_metadata"] = HeaderCallerMetadata,
                    ["revision"] = Guid.NewGuid(),
                })));
            }

            if (query.Contains("SELECT sequence, payload", StringComparison.Ordinal))
            {
                ReadEntriesCount++;
                return Task.FromResult<RowSet>(new SimulatedRowSet(
                    Entries.Select(e => (Row)new SimulatedRow(new Dictionary<string, object>
                    {
                        ["sequence"] = e.Sequence,
                        ["payload"] = e.Payload,
                    })).ToArray()));
            }

            if (query.Contains("IF NOT EXISTS", StringComparison.Ordinal))
            {
                StandaloneCreateHeaderCount++;
                if (HasHeader)
                {
                    return Applied(false);
                }

                ApplyCreateHeader(values);
                CancelIfArmed();
                return Applied(true);
            }

            if (query.Contains("SET active_generation", StringComparison.Ordinal))
            {
                PublicationAttempts++;
                PublishedGeneration = (Guid)values[0];
                if (Outcome == "metadata_only" && PublicationAttempts == 1)
                {
                    _revision = Guid.NewGuid();
                    return Applied(false);
                }

                if (Outcome == "")
                {
                    ActiveGeneration = PublishedGeneration;
                    NextSequence = (long)values[1];
                    TotalLength = (long)values[2];
                    _format = (string)values[3];
                    _revision = (Guid)values[4];
                    _contentRevision = (Guid)values[5];
                    CancelIfArmed();
                    return Applied(true);
                }

                ActiveGeneration = Outcome switch
                {
                    "conflict" => Guid.NewGuid(),
                    "deleted" => Guid.Empty,
                    _ => PublishedGeneration,
                };
                HasHeader = Outcome != "deleted";
                NextSequence = (long)values[1];
                TotalLength = (long)values[2];
                _format = (string)values[3];
                _revision = (Guid)values[4];
                _contentRevision = (Guid)values[5];
                if (Outcome is "conflict" or "observed_after_append")
                {
                    _revision = Guid.NewGuid();
                    _contentRevision = Guid.NewGuid();
                }

                if (Outcome == "observed_after_append")
                {
                    NextSequence++;
                    TotalLength++;
                }

                if (Outcome == "cancelled")
                {
                    Cancellation!.Cancel();
                }

                if (Outcome == "metadata_only")
                {
                    return Applied(true);
                }

                // The original publication committed, but its replay returned a failed condition.
                return Applied(false);
            }

            if (query.Contains("SET caller_metadata", StringComparison.Ordinal))
            {
                if (AlwaysRejectMetadataUpdates || !HasHeader || (Guid)values[5] != _revision)
                {
                    return Applied(false);
                }

                HeaderCallerMetadata = new Dictionary<string, string>((Dictionary<string, string>)values[0], StringComparer.Ordinal);
                _revision = (Guid)values[1];
                CancelIfArmed();
                return Applied(true);
            }

            if (query.Contains("SELECT active_generation", StringComparison.Ordinal))
            {
                if (Outcome == "read_failure")
                {
                    return Task.FromException<RowSet>(new TimeoutException("Injected header read failure."));
                }

                if (!HasHeader || Outcome == "deleted")
                {
                    return Task.FromResult(new RowSet());
                }

                return Task.FromResult<RowSet>(new SimulatedRowSet(new SimulatedRow(new Dictionary<string, object>
                {
                    ["schema_version"] = HeaderSchemaVersion,
                    ["active_generation"] = ActiveGeneration,
                    ["creation_id"] = _creationId,
                    ["next_sequence"] = NextSequence,
                    ["total_length"] = TotalLength,
                    ["append_count"] = 0L,
                    ["append_length"] = 0L,
                    ["journal_format"] = _format,
                    ["caller_metadata"] = HeaderCallerMetadata,
                    ["revision"] = _revision,
                    ["content_revision"] = _contentRevision,
                    ["revision_writetime"] = HeaderWriteTimeMicros ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() * 1000L,
                })));
            }

            if (query.Contains("DELETE FROM", StringComparison.Ordinal)
                && query.Contains("IF revision", StringComparison.Ordinal))
            {
                if (!HasHeader || (Guid)values[3] != _revision)
                {
                    return Applied(false);
                }

                HasHeader = false;
                CancelIfArmed();
                return Applied(true);
            }

            if (query.Contains("DELETE FROM", StringComparison.Ordinal))
            {
                if (FailGenerationDelete)
                {
                    return Task.FromException<RowSet>(new InvalidOperationException("Injected generation delete failure."));
                }

                DeletedGenerationTimestamps.Add((long)values[0]);
                DeletedGenerations.Add((Guid)values[2]);
            }

            return Task.FromResult(new RowSet());
        }

        private void ApplyCreateHeader(object[] values)
        {
            HasHeader = true;
            ActiveGeneration = (Guid)values[3];
            _creationId = (Guid)values[4];
            NextSequence = (long)values[5];
            TotalLength = (long)values[6];
            _format = (string)values[9];
            HeaderCallerMetadata = new Dictionary<string, string>((Dictionary<string, string>)values[10], StringComparer.Ordinal);
            _revision = (Guid)values[11];
            _contentRevision = (Guid)values[12];
        }

        private void CancelIfArmed()
        {
            var cts = CancelOnNextLwtCommit;
            CancelOnNextLwtCommit = null;
            cts?.Cancel();
        }

        private static IEnumerable<Statement> GetBatchStatements(BatchStatement batch)
        {
            var field = typeof(BatchStatement).GetField("_queries", BindingFlags.Instance | BindingFlags.NonPublic);
            return field?.GetValue(batch) as IEnumerable<Statement> ?? [];
        }

        private static Task<RowSet> Applied(bool applied)
            => Task.FromResult<RowSet>(new SimulatedRowSet(
                new SimulatedRow(new Dictionary<string, object> { ["[applied]"] = applied })));
    }

    private sealed class SimulatedPreparedStatement : PreparedStatement
    {
        private readonly string _query;

        public SimulatedPreparedStatement(string query)
        {
            _query = query;
            SetIdempotence(true);
        }

        public override BoundStatement Bind(params object[] values) => new SimulatedBoundStatement(this, _query, values);
    }

    private sealed class SimulatedBoundStatement(PreparedStatement prepared, string query, object[] values) : BoundStatement(prepared)
    {
        public string Query { get; } = query;
        public object[] Values { get; } = values;
    }

    private sealed class SimulatedRowSet : RowSet
    {
        public SimulatedRowSet(params Row[] rows)
        {
            foreach (var row in rows)
            {
                RowQueue.Enqueue(row);
            }
        }
    }

    private sealed class SimulatedRow(Dictionary<string, object> values) : Row
    {
        public override T GetValue<T>(string name) => (T)values[name];
    }
}
