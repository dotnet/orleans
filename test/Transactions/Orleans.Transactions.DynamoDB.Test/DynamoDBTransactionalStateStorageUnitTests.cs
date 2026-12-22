using System.Globalization;
using System.Reflection;
using Amazon.DynamoDBv2;
using Amazon.DynamoDBv2.Model;
using Amazon.Runtime;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Serialization;
using Orleans.Storage;
using Orleans.Transactions.Abstractions;
using Orleans.Transactions.DynamoDB.TransactionalState;
using Xunit;

namespace Orleans.Transactions.DynamoDB.Tests;

[TestSuite("BVT")]
[TestProvider("DynamoDB")]
[TestArea("Transactions")]
[TestCategory("BVT")]
[TestCategory("AWS")]
[TestCategory("DynamoDB")]
[TestCategory("Transactions")]
public sealed class DynamoDBTransactionalStateStorageUnitTests
{
    private const string TableName = "unit-test-tx-table";
    private const string PartitionKey = "test-partition";

    [Fact]
    public async Task Store_DeletesObsoleteStatesAfterKeyCommitOutsideTransaction()
    {
        var (storage, client, logger) = CreateStorage();
        var initial = await storage.Load();

        var preparedETag = await storage.Store(
            initial.ETag,
            initial.Metadata,
            [CreatePendingState(1, 10), CreatePendingState(2, 20), CreatePendingState(3, 30)],
            commitUpTo: null,
            abortAfter: null);

        client.ClearRecordedCalls();

        var committedETag = await storage.Store(
            preparedETag,
            initial.Metadata,
            [],
            commitUpTo: 3,
            abortAfter: null);

        Assert.Equal(["TransactWriteItems", "BatchWriteItem"], client.Operations);

        var txRequest = Assert.Single(client.TransactWriteItemsCalls);
        var keyItem = Assert.Single(txRequest.TransactItems);
        Assert.NotNull(keyItem.Put);
        Assert.Null(keyItem.Delete);
        Assert.Equal(KeyEntity.RK, keyItem.Put.Item[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);
        Assert.Equal("3", keyItem.Put.Item[nameof(KeyEntity.CommittedSequenceId)].N);

        var batchRequest = Assert.Single(client.BatchWriteItemCalls);
        var deleteRequests = batchRequest.RequestItems[TableName];
        Assert.Equal(
            [StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2)],
            deleteRequests.Select(request => request.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(3)], client.GetRowKeys(PartitionKey));
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Warning);

        var loaded = await storage.Load();
        Assert.Equal(committedETag, loaded.ETag);
        Assert.Equal(3, loaded.CommittedSequenceId);
        Assert.Equal(30, loaded.CommittedState.State);
        Assert.Empty(loaded.PendingStates);
    }

    [Fact]
    public async Task Store_WithPreparesAbortsAndObsoleteStates_KeepsAbortsInTransactionAndDeletesObsoleteOutside()
    {
        var (storage, client, _) = CreateStorage();
        var initial = await storage.Load();

        var preparedETag = await storage.Store(
            initial.ETag,
            initial.Metadata,
            [
                CreatePendingState(1, 10),
                CreatePendingState(2, 20),
                CreatePendingState(3, 30),
                CreatePendingState(4, 40)
            ],
            commitUpTo: null,
            abortAfter: null);

        client.ClearRecordedCalls();

        var committedETag = await storage.Store(
            preparedETag,
            initial.Metadata,
            [CreatePendingState(3, 35)],
            commitUpTo: 3,
            abortAfter: 3);

        Assert.Equal(["TransactWriteItems", "BatchWriteItem"], client.Operations);

        var txRequest = Assert.Single(client.TransactWriteItemsCalls);
        Assert.Equal(3, txRequest.TransactItems.Count);
        Assert.Equal(
            StateEntity.MakeRowKey(4),
            txRequest.TransactItems[0].Delete?.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);
        Assert.Equal(
            StateEntity.MakeRowKey(3),
            txRequest.TransactItems[1].Put?.Item[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);
        Assert.Equal(
            KeyEntity.RK,
            txRequest.TransactItems[2].Put?.Item[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);

        var batchRequest = Assert.Single(client.BatchWriteItemCalls);
        Assert.Equal(
            [StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2)],
            batchRequest.RequestItems[TableName]
                .Select(request => request.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(3)], client.GetRowKeys(PartitionKey));

        var loaded = await storage.Load();
        Assert.Equal(committedETag, loaded.ETag);
        Assert.Equal(3, loaded.CommittedSequenceId);
        Assert.Equal(35, loaded.CommittedState.State);
        Assert.Empty(loaded.PendingStates);
    }

    [Fact]
    public async Task Store_ChunksObsoleteStateDeletesInto25ItemBatches()
    {
        var (storage, client, _) = CreateStorage();
        var initial = await storage.Load();

        var pending = Enumerable.Range(1, 60)
            .Select(sequenceId => CreatePendingState(sequenceId, sequenceId * 10))
            .ToList();
        var preparedETag = await storage.Store(
            initial.ETag,
            initial.Metadata,
            pending,
            commitUpTo: null,
            abortAfter: null);

        client.ClearRecordedCalls();

        var committedETag = await storage.Store(
            preparedETag,
            initial.Metadata,
            [],
            commitUpTo: 60,
            abortAfter: null);

        Assert.Equal(
            ["TransactWriteItems", "BatchWriteItem", "BatchWriteItem", "BatchWriteItem"],
            client.Operations);

        var txRequest = Assert.Single(client.TransactWriteItemsCalls);
        Assert.Single(txRequest.TransactItems);
        Assert.Equal(KeyEntity.RK, txRequest.TransactItems[0].Put.Item[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);

        Assert.Equal([25, 25, 9], client.BatchWriteItemCalls.Select(call => call.RequestItems[TableName].Count));
        var deletedRowKeys = client.BatchWriteItemCalls
            .SelectMany(call => call.RequestItems[TableName])
            .Select(request => request.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S)
            .ToList();
        Assert.Equal(Enumerable.Range(1, 59).Select(sequenceId => StateEntity.MakeRowKey(sequenceId)), deletedRowKeys);
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(60)], client.GetRowKeys(PartitionKey));

        var loaded = await storage.Load();
        Assert.Equal(committedETag, loaded.ETag);
        Assert.Equal(60, loaded.CommittedSequenceId);
        Assert.Equal(600, loaded.CommittedState.State);
        Assert.Empty(loaded.PendingStates);
    }

    [Fact]
    public async Task Store_ObsoleteDeleteFailureAfterCommit_ReturnsCommittedETagAndRetriesOnNextStore()
    {
        var (storage, client, logger) = CreateStorage();
        var initial = await storage.Load();

        var preparedETag = await storage.Store(
            initial.ETag,
            initial.Metadata,
            [CreatePendingState(1, 10), CreatePendingState(2, 20), CreatePendingState(3, 30)],
            commitUpTo: null,
            abortAfter: null);

        client.ClearRecordedCalls();
        client.OnBatchWriteItem = _ => Task.FromException<BatchWriteItemResponse>(new AmazonDynamoDBException("throttled"));

        var committedETag = await storage.Store(
            preparedETag,
            initial.Metadata,
            [],
            commitUpTo: 3,
            abortAfter: null);

        Assert.Equal(["TransactWriteItems", "BatchWriteItem"], client.Operations);
        Assert.Equal(
            [KeyEntity.RK, StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2), StateEntity.MakeRowKey(3)],
            client.GetRowKeys(PartitionKey));
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains("2 obsolete transactional state record(s)", warning.Message);
        Assert.DoesNotContain(logger.Entries, entry => entry.Level >= LogLevel.Error);

        // The storage instance remains usable without Load and retries deleting leftover obsolete rows.
        client.ClearRecordedCalls();
        client.OnBatchWriteItem = null;

        var nextETag = await storage.Store(
            committedETag,
            initial.Metadata,
            [CreatePendingState(4, 40)],
            commitUpTo: null,
            abortAfter: null);

        Assert.Equal(["TransactWriteItems", "BatchWriteItem"], client.Operations);
        var retryBatch = Assert.Single(client.BatchWriteItemCalls);
        Assert.Equal(
            [StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2)],
            retryBatch.RequestItems[TableName]
                .Select(request => request.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(3), StateEntity.MakeRowKey(4)], client.GetRowKeys(PartitionKey));

        var loaded = await storage.Load();
        Assert.Equal(nextETag, loaded.ETag);
        Assert.Equal(3, loaded.CommittedSequenceId);
        Assert.Equal(30, loaded.CommittedState.State);
        Assert.Equal(4, Assert.Single(loaded.PendingStates).SequenceId);
    }

    [Fact]
    public async Task Store_PartialObsoleteDeleteFailure_RetriesOnlyFailedBatch()
    {
        var (storage, client, logger) = CreateStorage();
        var preparedETag = await PrepareStates(storage, count: 60);

        client.ClearRecordedCalls();
        client.OnBatchWriteItem = request => client.BatchWriteItemCalls.Count == 2
            ? Task.FromResult(new BatchWriteItemResponse { UnprocessedItems = request.RequestItems })
            : null;

        var committedETag = await storage.Store(preparedETag, new(), [], commitUpTo: 60, abortAfter: null);

        var failedRowKeys = Enumerable.Range(26, 25).Select(id => StateEntity.MakeRowKey(id)).ToList();
        Assert.Equal([KeyEntity.RK, .. failedRowKeys, StateEntity.MakeRowKey(60)], client.GetRowKeys(PartitionKey));
        var warning = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains("25 obsolete transactional state record(s)", warning.Message);

        client.ClearRecordedCalls();
        client.OnBatchWriteItem = null;
        await storage.Store(committedETag, new(), [], commitUpTo: null, abortAfter: null);

        var retryBatch = Assert.Single(client.BatchWriteItemCalls);
        Assert.Equal(failedRowKeys, GetDeletedRowKeys(retryBatch));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(60)], client.GetRowKeys(PartitionKey));
    }

    [Fact]
    public async Task Store_LimitsConcurrentObsoleteDeleteBatches()
    {
        var (storage, client, _) = CreateStorage();
        var preparedETag = await PrepareStates(storage, count: 200);

        client.ClearRecordedCalls();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BatchWriteGate = gate.Task;

        // The client completes synchronously except at the gate, so the first group is in flight when Store returns.
        var store = storage.Store(preparedETag, new(), [], commitUpTo: 200, abortAfter: null);
        Assert.False(store.IsCompleted);
        Assert.Equal(5, client.BatchWriteItemCalls.Count);

        gate.SetResult();
        await store;

        Assert.Equal([25, 25, 25, 25, 25, 25, 25, 24], client.BatchWriteItemCalls.Select(call => call.RequestItems[TableName].Count));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(200)], client.GetRowKeys(PartitionKey));
    }

    [Fact]
    public async Task Store_ObsoleteDeleteFailure_StopsAfterCurrentGroupAndResumesOnNextStore()
    {
        var (storage, client, _) = CreateStorage();
        var preparedETag = await PrepareStates(storage, count: 200);

        client.ClearRecordedCalls();
        client.OnBatchWriteItem = _ => client.BatchWriteItemCalls.Count == 1
            ? Task.FromException<BatchWriteItemResponse>(new AmazonDynamoDBException("throttled"))
            : null;

        var committedETag = await storage.Store(preparedETag, new(), [], commitUpTo: 200, abortAfter: null);

        // The first group had five batches; four succeeded and the second group was not attempted.
        Assert.Equal(5, client.BatchWriteItemCalls.Count);
        Assert.Equal(1 + 25 + 75, client.GetRowKeys(PartitionKey).Count);

        client.OnBatchWriteItem = null;
        await storage.Store(committedETag, new(), [], commitUpTo: null, abortAfter: null);

        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(200)], client.GetRowKeys(PartitionKey));
    }

    [Fact]
    public async Task Store_ObsoleteDeleteHangs_ReturnsCommittedETagAfterTimeoutAndRetriesOnNextStore()
    {
        var (storage, client, logger) = CreateStorage();
        var preparedETag = await PrepareStates(storage, count: 3);

        client.ClearRecordedCalls();
        // The delete never completes, so Store can only return if its timeout cancels the SDK call.
        client.BatchWriteGate = new TaskCompletionSource().Task;

        var committedETag = await storage.Store(preparedETag, new(), [], commitUpTo: 3, abortAfter: null)
            .WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);

        Assert.Single(client.BatchWriteItemCalls);
        Assert.Equal(4, client.GetRowKeys(PartitionKey).Count);
        var warning = Assert.Single(logger.Entries, entry => entry.Level >= LogLevel.Warning);
        Assert.Contains("2 obsolete transactional state record(s)", warning.Message);

        client.BatchWriteGate = Task.CompletedTask;
        var nextETag = await storage.Store(committedETag, new(), [], commitUpTo: null, abortAfter: null);

        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(3)], client.GetRowKeys(PartitionKey));
        var loaded = await storage.Load();
        Assert.Equal(nextETag, loaded.ETag);
        Assert.Equal(30, loaded.CommittedState.State);
    }

    [Fact]
    public async Task Store_ObsoleteDeleteFailure_ReleasesObsoleteStateBuffers()
    {
        var (storage, client, _) = CreateStorage();
        var preparedETag = await PrepareStates(storage, count: 3);
        client.OnBatchWriteItem = _ => Task.FromException<BatchWriteItemResponse>(new AmazonDynamoDBException("throttled"));

        await storage.Store(preparedETag, new(), [], commitUpTo: 3, abortAfter: null);

        var states = (List<KeyValuePair<long, StateEntity>>)typeof(DynamoDBTransactionalStateStorage<TestState>)
            .GetField("states", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(storage)!;
        Assert.Equal([1L, 2L, 3L], states.Select(state => state.Key));
        Assert.All(states.Take(2), state => Assert.Empty(state.Value.State));
    }

    [Fact]
    public async Task Store_TransactionFailure_DoesNotDeleteObsoleteStates()
    {
        var (winner, client, _) = CreateStorage();
        var loser = CreateStorageWithClient(client, new RecordingLogger());

        var initial = await winner.Load();
        var preparedETag = await winner.Store(
            initial.ETag,
            initial.Metadata,
            [CreatePendingState(1, 10), CreatePendingState(2, 20)],
            commitUpTo: 1,
            abortAfter: null);

        var staleSnapshot = await loser.Load();

        // Advance the key ETag via winner without deleting state_1 (no new commit).
        await winner.Store(
            preparedETag,
            initial.Metadata,
            [],
            commitUpTo: null,
            abortAfter: null);

        client.ClearRecordedCalls();

        await Assert.ThrowsAsync<InconsistentStateException>(() => loser.Store(
            staleSnapshot.ETag,
            staleSnapshot.Metadata,
            [],
            commitUpTo: 2,
            abortAfter: null));

        Assert.Equal(["TransactWriteItems"], client.Operations);
        Assert.Empty(client.BatchWriteItemCalls);
        Assert.Equal(
            [KeyEntity.RK, StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2)],
            client.GetRowKeys(PartitionKey));
    }

    [Fact]
    public async Task Load_WithLeftoverObsoleteStates_LoadsCommittedStateAndCleansUpOnNextStore()
    {
        var (writer, client, _) = CreateStorage();
        var initial = await writer.Load();
        var preparedETag = await writer.Store(
            initial.ETag,
            initial.Metadata,
            [CreatePendingState(1, 10), CreatePendingState(2, 20), CreatePendingState(3, 30)],
            commitUpTo: null,
            abortAfter: null);

        // Simulate a failure/crash after key commit before obsolete rows were deleted.
        client.OnBatchWriteItem = _ => Task.FromException<BatchWriteItemResponse>(new AmazonDynamoDBException("simulated crash"));
        var committedETag = await writer.Store(
            preparedETag,
            initial.Metadata,
            [],
            commitUpTo: 3,
            abortAfter: null);

        client.OnBatchWriteItem = null;
        client.ClearRecordedCalls();

        var reader = CreateStorageWithClient(client, new RecordingLogger());
        var loaded = await reader.Load();
        Assert.Equal(committedETag, loaded.ETag);
        Assert.Equal(3, loaded.CommittedSequenceId);
        Assert.Equal(30, loaded.CommittedState.State);
        Assert.Empty(loaded.PendingStates);

        client.ClearRecordedCalls();
        await reader.Store(
            loaded.ETag,
            loaded.Metadata,
            [],
            commitUpTo: null,
            abortAfter: null);

        Assert.Equal(["TransactWriteItems", "BatchWriteItem"], client.Operations);
        var batchRequest = Assert.Single(client.BatchWriteItemCalls);
        Assert.Equal(
            [StateEntity.MakeRowKey(1), StateEntity.MakeRowKey(2)],
            batchRequest.RequestItems[TableName]
                .Select(request => request.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S));
        Assert.Equal([KeyEntity.RK, StateEntity.MakeRowKey(3)], client.GetRowKeys(PartitionKey));
    }

    private static (
        DynamoDBTransactionalStateStorage<TestState> Storage,
        InMemoryAmazonDynamoDBClient Client,
        RecordingLogger Logger) CreateStorage()
    {
        var client = new InMemoryAmazonDynamoDBClient();
        var logger = new RecordingLogger();
        var storage = CreateStorageWithClient(client, logger);
        return (storage, client, logger);
    }

    private static DynamoDBTransactionalStateStorage<TestState> CreateStorageWithClient(
        InMemoryAmazonDynamoDBClient client,
        ILogger<DynamoDBTransactionalStateStorage<TestState>> logger)
    {
        var ddbStorage = new DynamoDBStorage(
            NullLogger.Instance,
            "http://127.0.0.1:65535",
            accessKey: "dummy",
            secretKey: "dummy");
        typeof(DynamoDBStorage)
            .GetField("_ddbClient", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(ddbStorage, client);

        var orleansJsonSerializer = new OrleansJsonSerializer(
            new OptionsWrapper<OrleansJsonSerializerOptions>(new OrleansJsonSerializerOptions()));
        var options = new DynamoDBTransactionalStorageOptions
        {
            TableName = TableName,
            GrainStorageSerializer = new JsonGrainStorageSerializer(orleansJsonSerializer)
        };

        return new DynamoDBTransactionalStateStorage<TestState>(ddbStorage, options, PartitionKey, logger);
    }

    private static async Task<string> PrepareStates(DynamoDBTransactionalStateStorage<TestState> storage, int count)
    {
        var initial = await storage.Load();
        var pending = Enumerable.Range(1, count).Select(id => CreatePendingState(id, id * 10)).ToList();
        return await storage.Store(initial.ETag, initial.Metadata, pending, commitUpTo: null, abortAfter: null);
    }

    private static IEnumerable<string> GetDeletedRowKeys(BatchWriteItemRequest request) =>
        request.RequestItems[TableName]
            .Select(item => item.DeleteRequest.Key[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);

    private static PendingTransactionState<TestState> CreatePendingState(long sequenceId, int value)
    {
        return new PendingTransactionState<TestState>
        {
            SequenceId = sequenceId,
            TransactionId = Guid.NewGuid().ToString(),
            TimeStamp = DateTime.UtcNow,
            TransactionManager = default!,
            State = new TestState { State = value }
        };
    }

    private sealed class RecordingLogger : ILogger<DynamoDBTransactionalStateStorage<TestState>>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            // Concurrent delete batches log from different threads.
            var message = formatter(state, exception);
            lock (this.Entries)
            {
                this.Entries.Add((logLevel, message));
            }
        }
    }

    private sealed class InMemoryAmazonDynamoDBClient : AmazonDynamoDBClient
    {
        private readonly Dictionary<(string PartitionKey, string RowKey), Dictionary<string, AttributeValue>> items = [];

        public InMemoryAmazonDynamoDBClient()
            : base(
                new BasicAWSCredentials("dummy", "dummy"),
                new AmazonDynamoDBConfig { ServiceURL = "http://127.0.0.1:65535" })
        {
        }

        public List<string> Operations { get; } = [];
        public List<TransactWriteItemsRequest> TransactWriteItemsCalls { get; } = [];
        public List<BatchWriteItemRequest> BatchWriteItemCalls { get; } = [];
        public Func<BatchWriteItemRequest, Task<BatchWriteItemResponse>?>? OnBatchWriteItem { get; set; }
        public Task BatchWriteGate { get; set; } = Task.CompletedTask;

        public void ClearRecordedCalls()
        {
            this.Operations.Clear();
            this.TransactWriteItemsCalls.Clear();
            this.BatchWriteItemCalls.Clear();
        }

        public List<string> GetRowKeys(string partitionKey) =>
            this.items.Keys
                .Where(key => string.Equals(key.PartitionKey, partitionKey, StringComparison.Ordinal))
                .Select(key => key.RowKey)
                .OrderBy(rowKey => rowKey, StringComparer.Ordinal)
                .ToList();

        public override Task<GetItemResponse> GetItemAsync(GetItemRequest request, CancellationToken cancellationToken = default)
        {
            this.Operations.Add("GetItem");
            var key = ExtractKey(request.Key);
            if (this.items.TryGetValue(key, out var stored))
            {
                return Task.FromResult(new GetItemResponse
                {
                    Item = CloneItem(stored),
                    IsItemSet = true
                });
            }

            return Task.FromResult(new GetItemResponse { IsItemSet = false });
        }

        public override Task<QueryResponse> QueryAsync(QueryRequest request, CancellationToken cancellationToken = default)
        {
            this.Operations.Add("Query");
            var partitionKey = request.ExpressionAttributeValues[":partitionKey"].S;
            var minRowKey = request.ExpressionAttributeValues[":minRowKeyPrefix"].S;
            var maxRowKey = request.ExpressionAttributeValues[":maxRowKeyPrefix"].S;

            var matched = this.items
                .Where(pair =>
                    string.Equals(pair.Key.PartitionKey, partitionKey, StringComparison.Ordinal)
                    && string.CompareOrdinal(pair.Key.RowKey, minRowKey) >= 0
                    && string.CompareOrdinal(pair.Key.RowKey, maxRowKey) <= 0)
                .OrderBy(pair => pair.Key.RowKey, StringComparer.Ordinal)
                .Select(pair => CloneItem(pair.Value))
                .ToList();

            return Task.FromResult(new QueryResponse { Items = matched });
        }

        public override Task<TransactWriteItemsResponse> TransactWriteItemsAsync(
            TransactWriteItemsRequest request,
            CancellationToken cancellationToken = default)
        {
            this.Operations.Add("TransactWriteItems");
            this.TransactWriteItemsCalls.Add(request);

            var reasons = new List<CancellationReason>(request.TransactItems.Count);
            var failed = false;

            foreach (var item in request.TransactItems)
            {
                if (item.Put is { } put)
                {
                    var key = ExtractKey(put.Item);
                    var conditionMet = EvaluateCondition(key, put.ConditionExpression, put.ExpressionAttributeValues);
                    reasons.Add(conditionMet
                        ? new CancellationReason { Code = "None" }
                        : new CancellationReason { Code = "ConditionalCheckFailed", Message = "The conditional request failed" });
                    failed |= !conditionMet;
                }
                else if (item.Delete is { } delete)
                {
                    var key = ExtractKey(delete.Key);
                    var conditionMet = EvaluateCondition(key, delete.ConditionExpression, delete.ExpressionAttributeValues);
                    reasons.Add(conditionMet
                        ? new CancellationReason { Code = "None" }
                        : new CancellationReason { Code = "ConditionalCheckFailed", Message = "The conditional request failed" });
                    failed |= !conditionMet;
                }
                else
                {
                    throw new NotSupportedException("Only Put and Delete transact items are supported in this test double.");
                }
            }

            if (failed)
            {
                throw new TransactionCanceledException("Transaction cancelled, please refer cancellation reasons for specific reasons [ConditionalCheckFailed]")
                {
                    CancellationReasons = reasons
                };
            }

            foreach (var item in request.TransactItems)
            {
                if (item.Put is { } put)
                {
                    this.items[ExtractKey(put.Item)] = CloneItem(put.Item);
                }
                else if (item.Delete is { } delete)
                {
                    this.items.Remove(ExtractKey(delete.Key));
                }
            }

            return Task.FromResult(new TransactWriteItemsResponse());
        }

        public override async Task<BatchWriteItemResponse> BatchWriteItemAsync(
            BatchWriteItemRequest request,
            CancellationToken cancellationToken = default)
        {
            this.Operations.Add("BatchWriteItem");
            this.BatchWriteItemCalls.Add(request);

            if (this.OnBatchWriteItem?.Invoke(request) is { } overrideResponse)
            {
                return await overrideResponse;
            }

            await this.BatchWriteGate.WaitAsync(cancellationToken);

            // Batches released by the gate resume concurrently.
            lock (this.items)
            {
                foreach (var tableRequests in request.RequestItems.Values)
                {
                    if (tableRequests.Count > 25)
                    {
                        throw new AmazonDynamoDBException("Too many items requested for the BatchWriteItem call.");
                    }

                    foreach (var writeRequest in tableRequests)
                    {
                        if (writeRequest.DeleteRequest is { } deleteRequest)
                        {
                            this.items.Remove(ExtractKey(deleteRequest.Key));
                        }
                        else if (writeRequest.PutRequest is { } putRequest)
                        {
                            this.items[ExtractKey(putRequest.Item)] = CloneItem(putRequest.Item);
                        }
                    }
                }
            }

            return new BatchWriteItemResponse();
        }

        private bool EvaluateCondition(
            (string PartitionKey, string RowKey) key,
            string? conditionExpression,
            Dictionary<string, AttributeValue>? expressionAttributeValues)
        {
            if (string.IsNullOrEmpty(conditionExpression))
            {
                return true;
            }

            if (conditionExpression.Contains("attribute_not_exists", StringComparison.Ordinal))
            {
                return !this.items.ContainsKey(key);
            }

            if (conditionExpression.Contains(DynamoDBTransactionalStateConstants.CURRENT_ETAG_ALIAS, StringComparison.Ordinal))
            {
                if (!this.items.TryGetValue(key, out var existing))
                {
                    return false;
                }

                if (!existing.TryGetValue(DynamoDBTransactionalStateConstants.ETAG_PROPERTY_NAME, out var existingETag))
                {
                    return false;
                }

                var expectedETag = expressionAttributeValues![DynamoDBTransactionalStateConstants.CURRENT_ETAG_ALIAS].N;
                return long.Parse(existingETag.N, NumberStyles.Integer, CultureInfo.InvariantCulture)
                    == long.Parse(expectedETag, NumberStyles.Integer, CultureInfo.InvariantCulture);
            }

            throw new NotSupportedException($"Unsupported condition expression '{conditionExpression}'.");
        }

        private static (string PartitionKey, string RowKey) ExtractKey(Dictionary<string, AttributeValue> attributes) =>
            (attributes[DynamoDBTransactionalStateConstants.PARTITION_KEY_PROPERTY_NAME].S,
             attributes[DynamoDBTransactionalStateConstants.ROW_KEY_PROPERTY_NAME].S);

        private static Dictionary<string, AttributeValue> CloneItem(Dictionary<string, AttributeValue> item)
        {
            var copy = new Dictionary<string, AttributeValue>(item.Count, StringComparer.Ordinal);
            foreach (var (name, value) in item)
            {
                if (value.S is not null)
                {
                    copy[name] = new AttributeValue { S = value.S };
                }
                else if (value.N is not null)
                {
                    copy[name] = new AttributeValue { N = value.N };
                }
                else if (value.B is not null)
                {
                    copy[name] = new AttributeValue { B = new MemoryStream(value.B.ToArray()) };
                }
                else
                {
                    throw new NotSupportedException($"Unsupported attribute value for '{name}'.");
                }
            }

            return copy;
        }
    }
}
