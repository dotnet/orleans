using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Data.Tables.Models;
using Microsoft.Extensions.Logging.Abstractions;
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

    private static Task<IStreamQueueCheckpointer<string>> Create(CheckpointTable table, bool useNumericComparer = true) =>
        AzureTableStreamQueueCheckpointer.Create(new AzureTableStreamCheckpointerOptions
        {
            TableServiceClient = new CheckpointService(table),
            CheckpointComparer = useNumericComparer ? StreamCheckpointComparers.Numeric : null
        }, "provider", "partition", "service", NullLoggerFactory.Instance);

    private sealed class CheckpointService(CheckpointTable table) : TableServiceClient
    {
        public override TableClient GetTableClient(string tableName) => table;
    }

    // Exercise the real data manager and checkpointer against the SDK boundary. Rows
    // are copied on reads and writes, just as separate Azure Table clients observe them.
    private sealed class CheckpointTable : TableClient
    {
        private StreamQueueCheckpointEntity? _row;
        private int _version;
        public RequestFailedException? WriteFailure { get; set; }
        public Func<Task>? BeforeWrite { get; set; }

        public override Task<Response<TableItem>> CreateIfNotExistsAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(Response.FromValue(TableModelFactory.TableItem("Checkpoints"), new TableResponse(201)));

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(string partitionKey, string rowKey,
            IEnumerable<string>? select = null, CancellationToken cancellationToken = default)
        {
            if (_row is null) throw new RequestFailedException(404, "Row not found", "ResourceNotFound", null);
            return Task.FromResult<NullableResponse<T>>(Response.FromValue((T)(object)Copy(_row), new TableResponse(200, _row.ETag)));
        }

        public override Task<Response> AddEntityAsync<T>(T entity, CancellationToken cancellationToken = default)
        {
            if (_row is not null) throw new RequestFailedException(409, "Row already exists", "EntityAlreadyExists", null);
            return Write(entity);
        }

        public override Task<Response> UpsertEntityAsync<T>(T entity, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default) => Write(entity);

        public override Task<Response> UpdateEntityAsync<T>(T entity, ETag ifMatch, TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            if (_row is null) throw new RequestFailedException(404, "Row not found", "ResourceNotFound", null);
            if (ifMatch != _row.ETag) throw new RequestFailedException(412, "Stale ETag", "UpdateConditionNotSatisfied", null);
            Assert.Equal(TableUpdateMode.Replace, mode);
            return Write(entity);
        }

        private async Task<Response> Write<T>(T entity)
        {
            if (WriteFailure is { } failure) throw failure;
            if (BeforeWrite is { } beforeWrite)
            {
                BeforeWrite = null;
                await beforeWrite();
            }

            _row = Copy(Assert.IsType<StreamQueueCheckpointEntity>(entity));
            _row.ETag = new ETag($"\"{++_version}\"");
            return new TableResponse(204, _row.ETag);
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
