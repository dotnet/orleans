using System.Globalization;
using System.IO;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Testing;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Streams;
using Xunit;

namespace ServiceBus.Tests.CheckpointerTests;

[TestSuite("BVT"), TestProvider("None"), TestArea("Streaming")]
public sealed class AzureTableCheckpointConcurrencyTests
{
    private static readonly DateTime Now = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    [Theory, TestCategory("BVT")]
    [InlineData(true, "110", "200")]
    [InlineData(true, "250", "250")]
    [InlineData(true, "200", "200")]
    [InlineData(false, "110", "200")]
    [InlineData(false, "250", "250")]
    [InlineData(false, "200", "200")]
    public async Task StaleWriterPreservesTheFurthestCheckpoint(bool existingRow, string staleCandidate, string expected)
    {
        var table = new CheckpointTable();
        var first = await Create(table);
        if (existingRow)
        {
            await first.Load(TestContext.Current.CancellationToken);
            first.Update("100", Now, TestContext.Current.CancellationToken);
            await first.FlushAsync(TestContext.Current.CancellationToken);
        }

        var second = await Create(table);
        await first.Load(TestContext.Current.CancellationToken);
        await second.Load(TestContext.Current.CancellationToken);
        second.Update("200", Now, TestContext.Current.CancellationToken);
        await second.FlushAsync(TestContext.Current.CancellationToken);
        first.Update(staleCandidate, Now.AddMinutes(1), TestContext.Current.CancellationToken);
        await first.FlushAsync(TestContext.Current.CancellationToken);

        var reloaded = await Create(table);
        Assert.Equal(expected, await reloaded.Load(TestContext.Current.CancellationToken));
        // Having adopted a remote checkpoint must also advance the stale writer's baseline.
        first.Update("150", Now.AddMinutes(2), TestContext.Current.CancellationToken);
        await first.FlushAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expected, await reloaded.Load(TestContext.Current.CancellationToken));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OpaqueConflictOnlyAcceptsAnIdenticalCheckpoint(bool existingRow, bool identical)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var first = await Create(table, useNumericComparer: false);
        if (existingRow)
        {
            first.Update("initial", Now, token);
            await first.FlushAsync(token);
        }

        var second = await Create(table, useNumericComparer: false);
        await first.Load(token);
        await second.Load(token);
        second.Update("newer", Now, token);
        await second.FlushAsync(token);
        first.Update(identical ? "newer" : "older", Now.AddMinutes(1), token);
        if (identical)
        {
            await first.FlushAsync(token);
        }
        else
        {
            await Assert.ThrowsAsync<RequestFailedException>(() => first.FlushAsync(token));
            // A failed conflict must not authorize the next flush with the remote ETag.
            await Assert.ThrowsAsync<RequestFailedException>(() => first.FlushAsync(token));
        }

        Assert.Equal("newer", await second.Load(token));
    }

    [Fact, TestCategory("BVT")]
    public async Task FailedWriteIsVisibleAndCanBeRetried()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var checkpointer = await Create(table);
        checkpointer.Update("100", Now, token);
        await checkpointer.FlushAsync(token);
        table.WriteFailure = new RequestFailedException(500, "Storage unavailable");
        checkpointer.Update("200", Now.AddMinutes(1), token);
        await Assert.ThrowsAsync<RequestFailedException>(() => checkpointer.FlushAsync(token));
        table.WriteFailure = null;
        await checkpointer.FlushAsync(token);
        var reader = await Create(table);
        Assert.Equal("200", await reader.Load(token));
    }

    [Fact, TestCategory("BVT")]
    public async Task UpdateDuringAnInFlightWriteIsFlushedWithTheNewETag()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        table.BeforeWrite = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        var checkpointer = await Create(table);
        checkpointer.Update("100", Now, token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            checkpointer.Update("200", Now.AddMinutes(1), token);
        }
        finally
        {
            release.TrySetResult();
        }

        await checkpointer.FlushAsync(token);
        var reader = await Create(table);
        Assert.Equal("200", await reader.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false, "ResourceNotFound")]
    [InlineData(true, "ResourceNotFound")]
    [InlineData(false, "EntityNotFound")]
    [InlineData(true, "EntityNotFound")]
    public async Task DeletedRowIsRecreated(bool reloadBeforeSaving, string missingRowCode)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable { MissingRowCode = missingRowCode };
        var checkpointer = await Create(table);
        checkpointer.Update("100", Now, token);
        await checkpointer.FlushAsync(token);
        table.DeleteRow();
        if (reloadBeforeSaving) Assert.Equal(string.Empty, await checkpointer.Load(token));
        checkpointer.Update("200", Now.AddMinutes(1), token);
        await checkpointer.FlushAsync(token);
        Assert.Equal("200", await checkpointer.Load(token));
    }

    [Fact, TestCategory("BVT")]
    public async Task MissingTableRemainsAnError()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var checkpointer = await Create(table);
        checkpointer.Update("100", Now, token);
        await checkpointer.FlushAsync(token);
        table.TableExists = false;
        checkpointer.Update("200", Now.AddMinutes(1), token);
        var exception = await Assert.ThrowsAsync<RequestFailedException>(() => checkpointer.FlushAsync(token));
        Assert.Equal("TableNotFound", exception.ErrorCode);
    }

    [Theory, TestCategory("BVT")]
    [InlineData("bad")]
    [InlineData("0200")]
    public async Task AdoptedEqualValueReplacesThePendingRepresentation(string candidate)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var first = await Create(table);
        var second = await Create(table);
        second.Update("200", Now, token);
        await second.FlushAsync(token);
        first.Update(candidate, Now, token);
        await first.FlushAsync(token);
        Assert.Equal("200", await second.Load(token));
        first.Update("150", Now.AddMinutes(1), token);
        await first.FlushAsync(token);
        Assert.Equal("200", await second.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OpaqueConflictRequiresProducerRestartFromLoadedCheckpoint(bool existingRow)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var logger = new FakeLogger();
        using var factory = new TestLoggerFactory(logger);
        var first = await Create(table, useNumericComparer: false, loggerFactory: factory);
        if (existingRow)
        {
            first.Update("100", Now, token);
            await first.FlushAsync(token);
        }

        var second = await Create(table, useNumericComparer: false);
        await first.Load(token);
        await second.Load(token);
        second.Update("200", Now, token);
        await second.FlushAsync(token);
        first.Update("110", Now.AddMinutes(1), token);
        await Assert.ThrowsAsync<RequestFailedException>(() => first.FlushAsync(token));
        Assert.Contains(logger.Collector.GetSnapshot(), record => record.Level == LogLevel.Warning
            && record.Exception is RequestFailedException);
        Assert.Equal("200", await second.Load(token));
        // Stop the old producer and restart from the loaded checkpoint, rather
        // than submitting its next value (120) with the refreshed ETag.
        var restartCheckpoint = await first.Load(token);
        Assert.Equal("200", restartCheckpoint);
        var resumedCheckpoint = (long.Parse(restartCheckpoint, CultureInfo.InvariantCulture) + 10).ToString(CultureInfo.InvariantCulture);
        first.Update(resumedCheckpoint, Now.AddMinutes(2), token);
        await first.FlushAsync(token);
        Assert.Equal("210", await second.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task OverlappingWritesPreserveTheLatestProgress(bool existingRow, bool updateWhileSaving)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var first = await Create(table);
        if (existingRow)
        {
            first.Update("100", Now, token);
            await first.FlushAsync(token);
        }

        var second = await Create(table);
        await first.Load(token);
        await second.Load(token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        table.BeforeWrite = async () =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(token);
        };
        first.Update("200", Now.AddMinutes(1), token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            second.Update("300", Now.AddMinutes(1), token);
            await second.FlushAsync(token);
            if (updateWhileSaving) first.Update("400", Now.AddMinutes(2), token);
        }
        finally
        {
            release.TrySetResult();
        }

        await first.FlushAsync(token);
        Assert.Equal(updateWhileSaving ? "400" : "300", await second.Load(token));
    }

    [Fact, TestCategory("BVT")]
    public async Task ConflictRetryBudgetIsBoundedAndExhaustionIsVisible()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var logger = new FakeLogger();
        using var factory = new TestLoggerFactory(logger);
        var checkpointer = await Create(table, loggerFactory: factory);
        checkpointer.Update("100", Now, token);
        await checkpointer.FlushAsync(token);
        // Simulate a competing write winning every conditional-write race.
        table.ConflictsRemaining = 100;
        try
        {
            checkpointer.Update("200", Now.AddMinutes(1), token);
            var exception = await Assert.ThrowsAsync<RequestFailedException>(() => checkpointer.FlushAsync(token)
                .WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.Equal(412, exception.Status);
            // The initial save and FlushAsync's retry each allow at most four writes.
            Assert.Equal(8, table.ConditionalWrites);
            Assert.Contains(logger.Collector.GetSnapshot(), record => record.Level == LogLevel.Warning
                && record.Exception is RequestFailedException { Status: 412 });
        }
        finally
        {
            table.ConflictsRemaining = 0;
        }

        await checkpointer.FlushAsync(token);
        Assert.Equal("200", await checkpointer.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MalformedStoredCheckpointIsRejectedBeforeItBecomesTheBaseline(bool loadFirst)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var writer = await Create(table, useNumericComparer: false);
        writer.Update("bad", Now, token);
        await writer.FlushAsync(token);
        var numeric = await Create(table);
        if (loadFirst)
        {
            await Assert.ThrowsAsync<InvalidDataException>(() => numeric.Load(token));
        }
        else
        {
            numeric.Update("200", Now, token);
            await Assert.ThrowsAsync<InvalidDataException>(() => numeric.FlushAsync(token));
        }

        Assert.Equal("bad", await writer.Load(token));
        // Repairing storage must allow the valid pending checkpoint to progress.
        writer.Update("100", Now.AddMinutes(1), token);
        await writer.FlushAsync(token);
        numeric.Update("200", Now.AddMinutes(1), token);
        await numeric.FlushAsync(token);
        Assert.Equal("200", await writer.Load(token));
    }

    [Fact, TestCategory("BVT")]
    public async Task InvalidNumericCandidateDoesNotCreateACheckpoint()
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var numeric = await Create(table);
        numeric.Update("bad", Now, token);
        await numeric.FlushAsync(token);
        var reader = await Create(table, useNumericComparer: false);
        Assert.Equal(string.Empty, await reader.Load(token));
        Assert.False(numeric.CheckpointExists);
    }

    [Fact, TestCategory("BVT")]
    public async Task ReceiverFactoryRequiresACheckpointComparer()
    {
        IStreamQueueCheckpointerFactory factory = new AzureTableStreamQueueCheckpointerFactory(
            "provider", new AzureTableStreamCheckpointerOptions { TableServiceClient = new CheckpointService(new CheckpointTable()) },
            Options.Create(new ClusterOptions { ServiceId = "service" }), NullLoggerFactory.Instance);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => factory.Create("partition", TestContext.Current.CancellationToken));
        Assert.Contains(nameof(AzureTableStreamCheckpointerOptions.CheckpointComparer), exception.Message);
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReceiverFactoryRecoversWithoutReloadingItsProducer(bool ambiguousCommit)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        IStreamQueueCheckpointerFactory factory = new AzureTableStreamQueueCheckpointerFactory(
            "provider", new AzureTableStreamCheckpointerOptions
            {
                TableServiceClient = new CheckpointService(table),
                CheckpointComparer = StringComparer.Ordinal
            }, Options.Create(new ClusterOptions { ServiceId = "service" }), NullLoggerFactory.Instance);
        var first = await factory.Create("partition", token);
        var second = await factory.Create("partition", token);
        await first.Load(token);
        await second.Load(token);
        if (ambiguousCommit)
        {
            table.AfterWrite = () => Task.FromException(new RequestFailedException(500, "Committed but response lost"));
            first.Update("b", Now, token);
        }
        else
        {
            second.Update("b", Now, token);
            await second.FlushAsync(token);
            first.Update("a", Now, token);
        }

        await first.FlushAsync(token);
        first.Update("c", Now.AddMinutes(1), token);
        await first.FlushAsync(token);
        Assert.Equal("c", await second.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DelayedSaveResponseCannotReplaceALaterLoad(bool useNumericComparer)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var first = await Create(table, useNumericComparer);
        var second = await Create(table, useNumericComparer);
        var committed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        table.AfterWrite = async () =>
        {
            committed.TrySetResult();
            await releaseResponse.Task.WaitAsync(token);
        };
        first.Update("100", Now, token);
        try
        {
            await committed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal("100", await second.Load(token));
            second.Update("200", Now, token);
            await second.FlushAsync(token);
            Assert.Equal("200", await first.Load(token));
            first.Update("300", Now.AddMinutes(1), token);
        }
        finally
        {
            releaseResponse.TrySetResult();
        }

        await first.FlushAsync(token);
        Assert.Equal("300", await second.Load(token));
    }

    [Theory, TestCategory("BVT")]
    [InlineData(404, "TableNotFound")]
    [InlineData(409, "TableBeingDeleted")]
    public async Task TerminalBackgroundWriteFailureIsLoggedBeforeFlushing(int status, string errorCode)
    {
        var token = TestContext.Current.CancellationToken;
        var table = new CheckpointTable();
        var logger = new FakeLogger();
        using var factory = new TestLoggerFactory(logger);
        var checkpointer = await Create(table, loggerFactory: factory);
        checkpointer.Update("100", Now, token);
        await checkpointer.FlushAsync(token);
        table.WriteFailure = new RequestFailedException(status, "Storage unavailable", errorCode, null);
        checkpointer.Update("200", Now.AddMinutes(1), token);
        Assert.Contains(logger.Collector.GetSnapshot(), record => record.Level >= LogLevel.Warning
            && ReferenceEquals(record.Exception, table.WriteFailure));
        await Assert.ThrowsAsync<RequestFailedException>(() => checkpointer.FlushAsync(token));
    }

    private static Task<IStreamQueueCheckpointer<string>> Create(CheckpointTable table, bool useNumericComparer = true,
        ILoggerFactory? loggerFactory = null) =>
        AzureTableStreamQueueCheckpointer.Create(new AzureTableStreamCheckpointerOptions
        {
            TableServiceClient = new CheckpointService(table),
            CheckpointComparer = useNumericComparer ? StreamCheckpointComparers.Numeric : null
        }, "provider", "partition", "service", loggerFactory ?? NullLoggerFactory.Instance);

    private sealed class TestLoggerFactory(ILogger logger) : ILoggerFactory
    {
        public ILogger CreateLogger(string categoryName) => logger;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() { }
    }

    private sealed class CheckpointService(CheckpointTable table) : TableServiceClient
    {
        public override TableClient GetTableClient(string tableName) => table;
    }

    // Exercise the real data manager and checkpointer against the SDK boundary. Rows
    // are copied on reads and writes, just as separate Azure Table clients observe them.
    private sealed class CheckpointTable : TableClient
    {
        private readonly object _lock = new();
        private StreamQueueCheckpointEntity? _row;
        private int _version;
        public RequestFailedException? WriteFailure { get; set; }
        public Func<Task>? BeforeWrite { get; set; }
        public Func<Task>? AfterWrite { get; set; }
        public bool TableExists { get; set; } = true;
        public string MissingRowCode { get; set; } = "ResourceNotFound";
        public int ConflictsRemaining { get; set; }
        public int ConditionalWrites { get; private set; }

        public void DeleteRow()
        {
            lock (_lock) _row = null;
        }

        public override Task<Response<TableItem>> CreateIfNotExistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(TableModelFactory.TableItem("Checkpoints"), new TableResponse(201)));

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            lock (_lock)
            {
                if (!TableExists) throw new RequestFailedException(404, "Table not found", "TableNotFound", null);
                if (_row is null) throw new RequestFailedException(404, "Row not found", MissingRowCode, null);
                return Task.FromResult<NullableResponse<T>>(Response.FromValue((T)(object)Copy(_row), new TableResponse(200, _row.ETag)));
            }
        }

        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
            => Write(entity, insert: true, cancellationToken: cancellationToken);

        public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default) => Write(entity, cancellationToken: cancellationToken);

        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            Assert.Equal(TableUpdateMode.Replace, mode);
            return Write(entity, ifMatch: ifMatch, cancellationToken: cancellationToken);
        }

        private async Task<Response> Write<T>(T entity, bool insert = false, ETag? ifMatch = null, CancellationToken cancellationToken = default)
        {
            var candidate = Copy(Assert.IsType<StreamQueueCheckpointEntity>(entity));
            Func<Task>? beforeWrite;
            Func<Task>? afterWrite;
            lock (_lock)
            {
                beforeWrite = BeforeWrite;
                BeforeWrite = null;
                afterWrite = AfterWrite;
                AfterWrite = null;
            }

            if (beforeWrite is not null) await beforeWrite();
            cancellationToken.ThrowIfCancellationRequested();
            Response response;
            lock (_lock)
            {
                if (!TableExists) throw new RequestFailedException(404, "Table not found", "TableNotFound", null);
                if (WriteFailure is { } failure) throw failure;
                if (insert && _row is not null) throw new RequestFailedException(409, "Row already exists", "EntityAlreadyExists", null);
                if (ifMatch is { } expected)
                {
                    ConditionalWrites++;
                    if (_row is null) throw new RequestFailedException(404, "Row not found", MissingRowCode, null);
                    if (ConflictsRemaining > 0)
                    {
                        ConflictsRemaining--;
                        _row.ETag = new ETag($"\"{++_version}\"");
                    }

                    if (expected != ETag.All && expected != _row.ETag)
                        throw new RequestFailedException(412, "Stale ETag", "UpdateConditionNotSatisfied", null);
                }

                _row = candidate;
                _row.ETag = new ETag($"\"{++_version}\"");
                response = new TableResponse(204, _row.ETag);
            }

            if (afterWrite is not null) await afterWrite();
            return response;
        }

        private static StreamQueueCheckpointEntity Copy(StreamQueueCheckpointEntity entity) => new()
        {
            PartitionKey = entity.PartitionKey,
            RowKey = entity.RowKey,
            Offset = entity.Offset,
            ETag = entity.ETag
        };
    }

    private sealed class TableResponse(int status, ETag etag = default) : Response
    {
        public override int Status => status;
        public override string ReasonPhrase => string.Empty;
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;
        public override void Dispose() { }
        protected override bool ContainsHeader(string name) => string.Equals(name, "ETag", StringComparison.OrdinalIgnoreCase);
        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [new("ETag", etag.ToString())];
        protected override bool TryGetHeader(string name, out string value)
        {
            value = etag.ToString();
            return ContainsHeader(name);
        }
        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            values = [etag.ToString()];
            return ContainsHeader(name);
        }
    }
}
