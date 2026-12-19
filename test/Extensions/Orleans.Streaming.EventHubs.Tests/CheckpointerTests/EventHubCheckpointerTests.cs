using System.Globalization;
using System.Reflection;
using Azure;
using Azure.Core;
using Azure.Data.Tables;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Providers.Streams.Common;
using Orleans.Runtime;
using Orleans.Streaming.EventHubs;
using Orleans.Streaming.EventHubs.Testing;
using Orleans.Streams;
using Xunit;

namespace ServiceBus.Tests.CheckpointerTests;

/// <summary>
/// Tests for EventHub delivery-based checkpointing via pulling-agent progress snapshots.
/// </summary>
[TestProvider("EventHub")]
[TestArea("Streaming")]
[TestCategory("EventHub"), TestCategory("Streaming")]
public class EventHubCheckpointerTests
{
    /// <summary>
    /// A test checkpointer that records all updates for verification.
    /// </summary>
    private class TestCheckpointer : IStreamQueueCheckpointer<string>
    {
        public bool CheckpointExists { get; init; } = true;
        public string LoadedOffset { get; init; } = EventHubConstants.StartOfStream;
        public string? LastOffset { get; private set; }
        public long? LastSequenceNumber { get; private set; }
        public int UpdateCount { get; private set; }
        public string? FlushedOffset { get; private set; }
        public int FlushCount { get; private set; }

        public Task<string> Load() => Task.FromResult(LoadedOffset);

        public void Update(string offset, DateTime utcNow)
            => Update(offset, sequenceNumber: null, utcNow, CancellationToken.None);

        public void Update(
            string offset,
            long? sequenceNumber,
            DateTime utcNow,
            CancellationToken cancellationToken)
        {
            if (string.IsNullOrWhiteSpace(offset)
                || string.Equals(offset, EventHubConstants.StartOfStream, StringComparison.Ordinal))
            {
                return;
            }

            if (LastOffset is not null)
            {
                if (sequenceNumber.HasValue && LastSequenceNumber.HasValue)
                {
                    if (sequenceNumber.Value <= LastSequenceNumber.Value)
                    {
                        return;
                    }
                }
                else if (StreamCheckpointComparers.Numeric.Compare(offset, LastOffset) <= 0)
                {
                    return;
                }
            }

            LastOffset = offset;
            LastSequenceNumber = sequenceNumber;
            UpdateCount++;
        }

        public virtual Task FlushAsync(CancellationToken cancellationToken)
        {
            FlushedOffset = LastOffset;
            FlushCount++;
            return Task.CompletedTask;
        }

    }

    private sealed class FailingFlushCheckpointer : TestCheckpointer
    {
        public override Task FlushAsync(CancellationToken cancellationToken)
        {
            _ = base.FlushAsync(cancellationToken);
            throw new InvalidOperationException("Flush failed");
        }
    }

    private class TestEventHubQueueCache : IEventHubQueueCache
    {
        private readonly IStreamQueueCheckpointer<string>? checkpointer;

        public TestEventHubQueueCache(IStreamQueueCheckpointer<string>? checkpointer = null)
        {
            this.checkpointer = checkpointer;
        }

        public int DisposeCount { get; private set; }
        public int AddCount { get; private set; }
        public string? PurgeOffsetToReport { get; set; }
        public object Cursor { get; } = new();
        public object? RefreshedCursor { get; private set; }
        public StreamSequenceToken? RefreshToken { get; private set; }
        public Exception? CursorException { get; set; }
        public QueueCacheMissException? MoveNextException { get; set; }
        public IBatchContainer? NoDataMessage { get; set; }

        public int GetMaxAddCount() => 1_000;

        public List<StreamPosition> Add(List<EventData> message, DateTime dequeueTimeUtc)
        {
            AddCount++;
            return [];
        }

        public object GetCursor(StreamId streamId, StreamSequenceToken? sequenceToken)
            => CursorException is { } exception ? throw exception : Cursor;

        public void Refresh(object cursor, StreamSequenceToken? sequenceToken)
        {
            RefreshedCursor = cursor;
            RefreshToken = sequenceToken;
        }

        public bool TryGetNextMessage(object cursorObj, out IBatchContainer message)
        {
            if (MoveNextException is { } exception)
            {
                throw exception;
            }

            message = NoDataMessage!;
            return false;
        }

        public void AddCachePressureMonitor(ICachePressureMonitor monitor)
        {
        }

        public void SignalPurge()
        {
            if (PurgeOffsetToReport is not null)
            {
                checkpointer?.Update(PurgeOffsetToReport, DateTime.UtcNow, TestContext.Current.CancellationToken);
            }
        }

        public void Dispose()
        {
            DisposeCount++;
        }
    }

    private sealed class TestEventHubReceiver : IEventHubReceiver
    {
        public int CloseCount { get; private set; }

        public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
        {
            return Task.FromResult<IEnumerable<EventData>>([]);
        }

        public Task CloseAsync()
        {
            CloseCount++;
            return Task.CompletedTask;
        }
    }

    [Fact, TestCategory("BVT")]
    public void GetCursorPreservesLegacyEventHubCacheBehavior()
    {
        var provider = new TestEventHubQueueCache();
        IEventHubQueueCache cache = provider;
        var streamId = StreamId.Create("namespace", Guid.NewGuid());

#pragma warning disable CS0618 // Verify compatibility of the obsolete wrapper.
        Assert.Same(provider.Cursor, cache.GetCursor(streamId, null));

        var innerException = new InvalidOperationException("inner");
        var expected = new QueueCacheMissException("provider message", innerException);
        cache = new TestEventHubQueueCache { CursorException = expected };
        var actual = Assert.Throws<QueueCacheMissException>(
            () => cache.GetCursor(streamId, null));
#pragma warning restore CS0618

        Assert.Same(expected, actual);
        Assert.Same(innerException, actual.InnerException);
    }

    [Fact, TestCategory("BVT")]
    public void TypedLatestPositionUsesEventHubTypedAcquisition()
    {
        var provider = new TypedAcquisitionEventHubQueueCache
        {
            CursorException = new InvalidOperationException("Positioning must use typed acquisition."),
        };
        IEventHubQueueCache cache = provider;
        var stream = StreamId.Create("namespace", Guid.NewGuid());

        var result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.Latest);

        Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
        Assert.Same(provider.Cursor, result.Cursor);
        Assert.Null(result.CacheMiss);
        Assert.Equal(stream, provider.Request!.Value.StreamId);
        Assert.Null(provider.Request.Value.Token);

        provider.Result = QueueCacheCursorResult<object>.FromCacheMiss(new("requested", "low", "high"));
        result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.Latest);
        Assert.Equal(QueueCacheCursorResultKind.CacheMiss, result.Kind);
        Assert.Null(result.Cursor);
        var miss = Assert.NotNull(result.CacheMiss);
        Assert.Equal("requested", miss.Requested);
        Assert.Equal("low", miss.Low);
        Assert.Equal("high", miss.High);

        provider.Result = QueueCacheCursorResult<object>.NotSupported;
        result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.Latest);
        Assert.Equal(QueueCacheCursorResultKind.NotSupported, result.Kind);
        Assert.Null(result.Cursor);
        Assert.Null(result.CacheMiss);

        provider.Request = null;
        result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.EarliestAvailable);
        Assert.Equal(QueueCacheCursorResultKind.NotSupported, result.Kind);
        Assert.Null(provider.Request);
    }

    [Fact, TestCategory("BVT")]
    public void TypedPositionPreservesLegacyEventHubDefaults()
    {
        var provider = new TestEventHubQueueCache();
        IEventHubQueueCache cache = provider;

        var latest = cache.TryGetCursorAtPosition(default, StreamSubscriptionStartPosition.Latest);
        Assert.Equal(QueueCacheCursorResultKind.Success, latest.Kind);
        Assert.Same(provider.Cursor, latest.Cursor);

        var earliest = cache.TryGetCursorAtPosition(default, StreamSubscriptionStartPosition.EarliestAvailable);
        Assert.Equal(QueueCacheCursorResultKind.NotSupported, earliest.Kind);
        Assert.Null(earliest.Cursor);
        Assert.Null(earliest.CacheMiss);

        Assert.Throws<ArgumentOutOfRangeException>(
            () => cache.TryGetCursorAtPosition(default, (StreamSubscriptionStartPosition)123));

        provider.CursorException = new QueueCacheMissException("requested", "low", "high");
        latest = cache.TryGetCursorAtPosition(default, StreamSubscriptionStartPosition.Latest);
        Assert.Equal(QueueCacheCursorResultKind.CacheMiss, latest.Kind);
        Assert.Null(latest.Cursor);
        var miss = Assert.NotNull(latest.CacheMiss);
        Assert.Equal("requested", miss.Requested);
        Assert.Equal("low", miss.Low);
        Assert.Equal("high", miss.High);
    }

    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public void TypedLatestPositionPropagatesUnexpectedEventHubErrors(bool notSupported)
    {
        Exception expected = notSupported
            ? new NotSupportedException("Token acquisition failure")
            : new InvalidOperationException("Provider failure");
        IEventHubQueueCache cache = new TestEventHubQueueCache { CursorException = expected };

        var actual = Record.Exception(
            () => cache.TryGetCursorAtPosition(default, StreamSubscriptionStartPosition.Latest));

        Assert.Same(expected, actual);
    }

    [Fact, TestCategory("BVT")]
    public void TypedNoDataClearsLegacyEventHubMessage()
    {
        var provider = new TestEventHubQueueCache
        {
            NoDataMessage = new Orleans.Providers.Streams.Generator.GeneratedBatchContainer(
                StreamId.Create("namespace", Guid.NewGuid()),
                1,
                new EventSequenceTokenV2(1)),
        };
        IEventHubQueueCache cache = provider;

        var result = cache.TryGetNextMessageWithResult(provider.Cursor, out var message);

        Assert.Equal(QueueCacheCursorMoveResultKind.NoData, result.Kind);
        Assert.Null(message);
        Assert.Null(result.CacheMiss);
    }

    private sealed class TypedAcquisitionEventHubQueueCache : TestEventHubQueueCache, IEventHubQueueCache
    {
        public QueueCacheCursorResult<object>? Result { get; set; }
        public (StreamId StreamId, StreamSequenceToken? Token)? Request { get; set; }

        QueueCacheCursorResult<object> IEventHubQueueCache.TryGetCursor(
            StreamId streamId,
            StreamSequenceToken? token)
        {
            Request = (streamId, token);
            return Result ?? QueueCacheCursorResult<object>.FromCursor(Cursor);
        }
    }

    private sealed class NullReturningEventHubReceiver : IEventHubReceiver
    {
        public int ReceiveCount { get; private set; }

        public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
        {
            ReceiveCount++;
            // Simulate a receiver binary compiled before the return value was annotated as non-null.
            return Task.FromResult<IEnumerable<EventData>>(null!);
        }

        public Task CloseAsync() => Task.CompletedTask;
    }

    private sealed class CancellableEventHubReceiver : IEventHubReceiver
    {
        public TaskCompletionSource<CancellationToken> ReceiveStarted { get; } = new(
            TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
            => Task.FromResult<IEnumerable<EventData>>([]);

        public async Task<IEnumerable<EventData>> ReceiveAsync(
            int maxCount,
            TimeSpan waitTime,
            CancellationToken cancellationToken)
        {
            ReceiveStarted.SetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            return [];
        }

        public Task CloseAsync() => Task.CompletedTask;
    }

    private sealed class BlockingEventHubReceiver : IEventHubReceiver
    {
        public int CloseCount { get; private set; }

        public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
        {
            return Task.FromResult<IEnumerable<EventData>>([]);
        }

        public Task CloseAsync() => CloseAsync(CancellationToken.None);

        public Task CloseAsync(CancellationToken cancellationToken)
        {
            CloseCount++;
            return Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }
    }

    private static EventHubSequenceToken MakeToken(long offset, long? sequenceNumber = null)
    {
        return new EventHubSequenceToken(offset.ToString(CultureInfo.InvariantCulture), sequenceNumber ?? offset, 0);
    }

    private static EventHubSequenceToken MakeToken(
        string offset,
        long sequenceNumber)
    {
        return new EventHubSequenceToken(offset, sequenceNumber, 0);
    }

    private static void UpdateDeliveryProgress(EventHubAdapterReceiver receiver, StreamSequenceToken token)
    {
        receiver.UpdateDeliveryProgress(token, DateTime.UtcNow);
    }

    private static void UpdateDeliveryProgressWithNoSubscriptions(EventHubAdapterReceiver receiver)
    {
        receiver.UpdateDeliveryProgress(null!, DateTime.UtcNow);
    }

    private static async Task<EventHubAdapterReceiver> CreateReceiver(
        TestCheckpointer checkpointer,
        TestEventHubQueueCache? cache = null,
        IEventHubReceiver? eventHubReceiver = null,
        Action<string>? onReceiverCreated = null)
    {
        var settings = new EventHubPartitionSettings
        {
            Hub = new Orleans.Configuration.EventHubOptions(),
            Partition = "TestPartition",
            ReceiverOptions = new Orleans.Configuration.EventHubReceiverOptions()
        };
        var instruments = new ServiceCollection()
            .AddMetrics()
            .AddSingleton<OrleansInstruments>()
            .BuildServiceProvider()
            .GetRequiredService<OrleansInstruments>();

        var receiver = new EventHubAdapterReceiver(
            settings,
            cacheFactory: (_, createdCheckpointer, _) => cache ?? new TestEventHubQueueCache(createdCheckpointer),
            checkpointerFactory: _ => Task.FromResult<IStreamQueueCheckpointer<string>>(checkpointer),
            loggerFactory: Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            monitor: new Orleans.Streaming.EventHubs.DefaultEventHubReceiverMonitor(
                new EventHubReceiverMonitorDimensions
                {
                    EventHubPartition = settings.Partition,
                    EventHubPath = settings.Hub.EventHubName,
                },
                instruments),
            loadSheddingOptions: new Orleans.Configuration.LoadSheddingOptions(),
            environmentStatisticsProvider: new Orleans.Statistics.EnvironmentStatisticsProvider(),
            eventHubReceiverFactory: (_, offset, _) =>
            {
                onReceiverCreated?.Invoke(offset);
                return eventHubReceiver ?? new TestEventHubReceiver();
            });

        await receiver.Initialize(TimeSpan.FromSeconds(5));

        return receiver;
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task Initialize_WhenCheckpointDoesNotExist_UsesStartOfStream()
    {
        string? receiverOffset = null;
        var checkpointer = new TestCheckpointer
        {
            CheckpointExists = false,
            LoadedOffset = string.Empty,
        };

        _ = await CreateReceiver(
            checkpointer,
            onReceiverCreated: offset => receiverOffset = offset);

        Assert.Equal(EventHubConstants.StartOfStream, receiverOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task GetQueueMessagesAsync_TreatsNullReceiverResultAsEmpty()
    {
        var cache = new TestEventHubQueueCache();
        var eventHubReceiver = new NullReturningEventHubReceiver();
        var receiver = await CreateReceiver(new TestCheckpointer(), cache, eventHubReceiver);

        var messages = await receiver.GetQueueMessagesAsync(10, TestContext.Current.CancellationToken);

        Assert.Empty(messages);
        Assert.Equal(1, eventHubReceiver.ReceiveCount);
        Assert.Equal(0, cache.AddCount);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task GetQueueMessagesAsync_ForwardsCancellationToken()
    {
        var eventHubReceiver = new CancellableEventHubReceiver();
        var receiver = await CreateReceiver(
            new TestCheckpointer(),
            eventHubReceiver: eventHubReceiver);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);

        var operation = receiver.GetQueueMessagesAsync(10, cancellation.Token);
        Assert.Equal(
            cancellation.Token,
            await eventHubReceiver.ReceiveStarted.Task.WaitAsync(TestContext.Current.CancellationToken));
        cancellation.Cancel();

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => operation);
        Assert.Equal(cancellation.Token, exception.CancellationToken);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task CancellationOverloads_FallBackToLegacyReceiver()
    {
        IEventHubReceiver receiver = new TestEventHubReceiver();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();

        Assert.Empty(await receiver.ReceiveAsync(10, TimeSpan.Zero, cancellation.Token));
        await receiver.CloseAsync(cancellation.Token);

        Assert.Equal(1, ((TestEventHubReceiver)receiver).CloseCount);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task CursorRefresh_DelegatesToEventHubCache()
    {
        var cache = new TestEventHubQueueCache();
        var receiver = await CreateReceiver(new TestCheckpointer(), cache);
        var result = ((IQueueCache)receiver).TryGetCacheCursor(
            StreamId.Create("namespace", Guid.NewGuid()),
            MakeToken(1));
        Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
        using var cursor = result.Cursor;
        Assert.NotNull(cursor);
        var refreshToken = MakeToken(2);

        cursor.Refresh(refreshToken);

        Assert.Same(cache.Cursor, cache.RefreshedCursor);
        Assert.Same(refreshToken, cache.RefreshToken);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task LegacyReceiverCursorPreservesProviderExceptions()
    {
        var acquisitionInnerException = new InvalidOperationException("acquisition inner");
        var acquisitionException = new QueueCacheMissException("acquisition", acquisitionInnerException);
        var cache = new TestEventHubQueueCache { CursorException = acquisitionException };
        var receiver = await CreateReceiver(new TestCheckpointer(), cache);
        var streamId = StreamId.Create("namespace", Guid.NewGuid());

#pragma warning disable CS0618 // Verify compatibility of the obsolete cursor APIs.
        var actualAcquisitionException = Assert.Throws<QueueCacheMissException>(
            () => ((IQueueCache)receiver).GetCacheCursor(streamId, MakeToken(1)));
#pragma warning restore CS0618
        Assert.Same(acquisitionException, actualAcquisitionException);
        Assert.Same(acquisitionInnerException, actualAcquisitionException.InnerException);

        cache.CursorException = null;
        var movementInnerException = new InvalidOperationException("movement inner");
        var movementException = new QueueCacheMissException("movement", movementInnerException);
        cache.MoveNextException = movementException;
#pragma warning disable CS0618 // Verify compatibility of the obsolete cursor APIs.
        var cursor = ((IQueueCache)receiver).GetCacheCursor(streamId, MakeToken(1));
        var actualMovementException = Assert.Throws<QueueCacheMissException>(() => cursor.MoveNext());
#pragma warning restore CS0618
        Assert.Same(movementException, actualMovementException);
        Assert.Same(movementInnerException, actualMovementException.InnerException);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task Shutdown_DisposesCacheAndClosesReceiver_WhenFlushFails()
    {
        var checkpointer = new FailingFlushCheckpointer();
        var cache = new TestEventHubQueueCache();
        var eventHubReceiver = new TestEventHubReceiver();
        var receiver = await CreateReceiver(checkpointer, cache, eventHubReceiver);

        await Assert.ThrowsAsync<InvalidOperationException>(() => receiver.Shutdown(TimeSpan.FromSeconds(5)));

        Assert.Equal(1, checkpointer.FlushCount);
        Assert.Equal(1, cache.DisposeCount);
        Assert.Equal(1, eventHubReceiver.CloseCount);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task Shutdown_CancelsBlockedReceiverClose()
    {
        var checkpointer = new TestCheckpointer();
        var cache = new TestEventHubQueueCache();
        var eventHubReceiver = new BlockingEventHubReceiver();
        var receiver = await CreateReceiver(checkpointer, cache, eventHubReceiver);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => receiver.Shutdown(TimeSpan.FromMilliseconds(50)).WaitAsync(
                TimeSpan.FromSeconds(5),
                TestContext.Current.CancellationToken));

        Assert.Equal(1, checkpointer.FlushCount);
        Assert.Equal(1, cache.DisposeCount);
        Assert.Equal(1, eventHubReceiver.CloseCount);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task FlushBeforeLoad_DoesNotPersistUninitializedOffset()
    {
        var checkpointer = CreateUninitializedCheckpointer();

        await checkpointer.FlushAsync(TestContext.Current.CancellationToken);

        Assert.False(checkpointer.CheckpointExists);
        Assert.Equal(string.Empty, GetLatestOffset(checkpointer));
    }

    [TestSuite("BVT")]
    [Theory, TestCategory("BVT")]
    [InlineData("20")]
    [InlineData("10")]
    [InlineData("not-an-offset")]
    public async Task Update_WhenOffsetDoesNotAdvance_DoesNotChangeCheckpoint(string candidate)
    {
        var checkpointer = CreateUninitializedCheckpointer();
        SetPersistedOffset(checkpointer, "20");

        checkpointer.Update(candidate, new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));
        await checkpointer.FlushAsync(TestContext.Current.CancellationToken);

        Assert.True(checkpointer.CheckpointExists);
        Assert.Equal("20", GetLatestOffset(checkpointer));
        Assert.Equal("20", GetEntityOffset(checkpointer));
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public void Update_WhenOffsetAdvances_TracksLatestCheckpoint()
    {
        var checkpointer = CreateUninitializedCheckpointer();
        SetPersistedOffset(checkpointer, "20");

        checkpointer.Update("21", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        Assert.True(checkpointer.CheckpointExists);
        Assert.Equal("21", GetLatestOffset(checkpointer));
        Assert.Equal("21", GetEntityOffset(checkpointer));
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public void Update_WithNoComparer_TracksOpaqueCheckpoint()
    {
        var checkpointer = CreateUninitializedCheckpointer(useNumericComparer: false);

        checkpointer.Update("opaque-checkpoint", new DateTime(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc));

        Assert.True(checkpointer.CheckpointExists);
        Assert.Equal("opaque-checkpoint", GetLatestOffset(checkpointer));
        Assert.Equal("opaque-checkpoint", GetEntityOffset(checkpointer));
    }

    [TestSuite("BVT")]
    [Theory, TestCategory("BVT")]
    [InlineData("", "provider_service")]
    [InlineData("EventHubCheckpoints_", "EventHubCheckpoints_provider_service")]
    public void PartitionKeyPrefix_IsAppliedPerCheckpointer(string partitionKeyPrefix, string expected)
    {
        var checkpointer = CreateUninitializedCheckpointer(partitionKeyPrefix: partitionKeyPrefix);

        Assert.Equal(expected, GetEntityPartitionKey(checkpointer));
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public void EventHubCheckpointEntity_PreservesLegacyAzureTableSchema()
    {
        var checkpointer = CreateUninitializedCheckpointer(
            partitionKeyPrefix: "EventHubCheckpoints_",
            streamProviderName: "provider/name",
            partition: "partition?1",
            serviceId: "service#id");
        var entity = GetField(checkpointer, "_entity");
        var entityType = entity.GetType();

        Assert.Equal("EventHubCheckpoints_provider_name_service_id", GetEntityPartitionKey(checkpointer));
        Assert.Equal("partition_partition_1", GetEntityRowKey(checkpointer));
        Assert.Equal(typeof(string), entityType.GetProperty("Offset")?.PropertyType);
        Assert.Equal(typeof(string), entityType.GetProperty("PartitionKey")?.PropertyType);
        Assert.Equal(typeof(string), entityType.GetProperty("RowKey")?.PropertyType);
        Assert.Equal(typeof(DateTimeOffset?), entityType.GetProperty("Timestamp")?.PropertyType);
        Assert.Equal(typeof(ETag), entityType.GetProperty("ETag")?.PropertyType);
    }

    [TestSuite("BVT")]
    [Theory, TestCategory("BVT")]
    [InlineData(false, "", EventHubConstants.StartOfStream)]
    [InlineData(true, "123", "123")]
    public async Task EventHubCompatibilityWrapper_PreservesLoadSemantics(
        bool checkpointExists,
        string loadedOffset,
        string expected)
    {
        var inner = new TestCheckpointer
        {
            CheckpointExists = checkpointExists,
            LoadedOffset = loadedOffset,
        };
        var constructor = typeof(EventHubCheckpointer).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [typeof(IStreamQueueCheckpointer<string>)],
            modifiers: null);
        Assert.NotNull(constructor);
        var checkpointer = (EventHubCheckpointer)constructor.Invoke([inner]);

        Assert.Equal(expected, await checkpointer.Load(TestContext.Current.CancellationToken));
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task SingleSubscription_CheckpointsProcessedOffset()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // Single subscription with a known processed offset.
        UpdateDeliveryProgress(receiver, MakeToken(100));

        Assert.Equal("100", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task Shutdown_FlushesLatestDeliveryProgress()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        UpdateDeliveryProgress(receiver, MakeToken(100));
        Assert.Equal("100", checkpointer.LastOffset);
        Assert.Equal(0, checkpointer.FlushCount);

        await receiver.Shutdown(TimeSpan.FromSeconds(5));

        Assert.Equal(1, checkpointer.FlushCount);
        Assert.Equal("100", checkpointer.FlushedOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task MultipleSubscriptions_CheckpointsMinimumWatermark()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // The pulling agent passes the lowest subscription offset as the watermark.
        UpdateDeliveryProgress(receiver, MakeToken(95));

        Assert.Equal("95", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task SubscriptionRemoved_NoLongerHoldsWatermark()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // Two subscriptions, one slow.
        UpdateDeliveryProgress(receiver, MakeToken(50));
        Assert.Equal("50", checkpointer.LastOffset);

        // After the slow subscription is removed, watermark advances.
        UpdateDeliveryProgress(receiver, MakeToken(200));
        Assert.Equal("200", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task WatermarkAdvances_AsSubscriptionsCatchUp()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // Three subscriptions at different positions: the pulling agent passes the lowest token.
        UpdateDeliveryProgress(receiver, MakeToken(50));
        Assert.Equal("50", checkpointer.LastOffset);

        // Slowest catches up.
        UpdateDeliveryProgress(receiver, MakeToken(80));
        Assert.Equal("80", checkpointer.LastOffset);

        // All converge.
        UpdateDeliveryProgress(receiver, MakeToken(120));
        Assert.Equal("120", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task ReplayingSubscription_DoesNotMoveCheckpointBackward()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        UpdateDeliveryProgress(receiver, MakeToken(200));
        Assert.Equal("200", checkpointer.LastOffset);

        // A newly registered subscriber can request replay from an older token,
        // but the checkpoint only advances and must not move backwards.
        UpdateDeliveryProgress(receiver, MakeToken(50));
        Assert.Equal("200", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task NoSubscriptions_NoCheckpoint()
    {
        var checkpointer = new TestCheckpointer();
        _ = await CreateReceiver(checkpointer);

        Assert.Null(checkpointer.LastOffset);
        Assert.Equal(0, checkpointer.UpdateCount);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task NoActiveSubscriptions_NoCheckpoint()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // No subscription progress is available; cache purge checkpointing is handled directly by the cache.
        UpdateDeliveryProgressWithNoSubscriptions(receiver);

        Assert.Null(checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task CachePurge_UpdatesCheckpointDirectly()
    {
        var checkpointer = new TestCheckpointer();
        var cache = new TestEventHubQueueCache(checkpointer) { PurgeOffsetToReport = "100" };
        var receiver = await CreateReceiver(checkpointer, cache);

        receiver.TryPurgeFromCache(out _);

        Assert.Equal("100", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task DeliveryProgress_UpdatesCheckpoint()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        UpdateDeliveryProgress(receiver, MakeToken(50));
        Assert.Equal("50", checkpointer.LastOffset);

        UpdateDeliveryProgress(receiver, MakeToken(75));
        Assert.Equal("75", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task Receiver_OpaqueAndCompoundOffsets_OrderBySequenceNumber()
    {
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);

        // Compound OffsetString advances checkpoint and captures SequenceNumber.
        UpdateDeliveryProgress(receiver, MakeToken("2:0:100", sequenceNumber: 10));
        Assert.Equal("2:0:100", checkpointer.LastOffset);
        Assert.Equal(10, checkpointer.LastSequenceNumber);

        // Higher SequenceNumber advances even when OffsetString is lexicographically smaller.
        UpdateDeliveryProgress(receiver, MakeToken("1:0:50", sequenceNumber: 20));
        Assert.Equal("1:0:50", checkpointer.LastOffset);
        Assert.Equal(20, checkpointer.LastSequenceNumber);

        // Older SequenceNumber is rejected regardless of OffsetString value.
        UpdateDeliveryProgress(receiver, MakeToken("9:9:999", sequenceNumber: 5));
        Assert.Equal("1:0:50", checkpointer.LastOffset);
        Assert.Equal(20, checkpointer.LastSequenceNumber);

        // Invalid/sentinel offsets are ignored.
        UpdateDeliveryProgress(receiver, MakeToken("", sequenceNumber: 30));
        UpdateDeliveryProgress(receiver, MakeToken(EventHubConstants.StartOfStream, sequenceNumber: 31));
        Assert.Equal("1:0:50", checkpointer.LastOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public void AzureTableCheckpointer_PersistsSequenceNumberAndSupportsLegacyFallback()
    {
        var checkpointer = CreateUninitializedCheckpointer();
        var now = DateTime.UtcNow;

        // Legacy integer checkpoint persisted without SequenceNumber.
        SetPersistedOffset(checkpointer, "100");
        Assert.Equal("100", GetLatestOffset(checkpointer));

        // Legacy integer regression is blocked via numeric fallback.
        checkpointer.Update("50", now);
        Assert.Equal("100", GetLatestOffset(checkpointer));

        // Upgrading from legacy numeric row to opaque OffsetString with SequenceNumber succeeds.
        checkpointer.Update("2:0:100", sequenceNumber: 42, now.AddMinutes(2), CancellationToken.None);
        Assert.Equal("2:0:100", GetLatestOffset(checkpointer));
        var entity = (StreamQueueCheckpointEntity)GetField(checkpointer, "_entity");
        Assert.Equal("2:0:100", entity.Offset);
        Assert.Equal(42, entity.SequenceNumber);

        // Legacy unwatermarked integer cannot overwrite a SequenceNumber-watermarked checkpoint.
        checkpointer.Update("999999", now.AddMinutes(4));
        Assert.Equal("2:0:100", GetLatestOffset(checkpointer));

        // Higher SequenceNumber advances opaque OffsetString.
        checkpointer.Update("3:0:0", sequenceNumber: 100, now.AddMinutes(6), CancellationToken.None);
        Assert.Equal("3:0:0", GetLatestOffset(checkpointer));
        Assert.Equal(100, entity.SequenceNumber);
        Assert.Equal("3:0:0", entity.SequenceNumberOffset);
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task AzureTableCheckpointer_RollingUpgradeMergeWithMismatchedSequenceNumber_IgnoresStaleSequenceNumber()
    {
        var tableClient = new MergeSimulatingTableClient();

        AzureTableStreamQueueCheckpointer CreateWithFakeTable()
        {
            var cp = CreateUninitializedCheckpointer();
            var dataManager = GetField(cp, "_dataManager");
            dataManager.GetType().GetProperty("Table", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)!
                .SetValue(dataManager, tableClient);
            return cp;
        }

        // 1. New writer persists { Offset = "100", SequenceNumber = 100, SequenceNumberOffset = "100" }.
        var newWriter = CreateWithFakeTable();
        Assert.Equal(string.Empty, await newWriter.Load());
        var now = DateTime.UtcNow;
        newWriter.Update("100", sequenceNumber: 100, now, CancellationToken.None);
        await newWriter.FlushAsync(CancellationToken.None);

        Assert.Equal("100", tableClient.StoredEntity?.Offset);
        Assert.Equal(100, tableClient.StoredEntity?.SequenceNumber);
        Assert.Equal("100", tableClient.StoredEntity?.SequenceNumberOffset);

        // 2. Old silo (without SequenceNumber/SequenceNumberOffset) merges { Offset = "200" }.
        //    Azure Table Merge preserves SequenceNumber = 100 and SequenceNumberOffset = "100".
        tableClient.SimulateLegacyMergeUpsert("200");
        Assert.Equal("200", tableClient.StoredEntity?.Offset);
        Assert.Equal(100, tableClient.StoredEntity?.SequenceNumber);
        Assert.Equal("100", tableClient.StoredEntity?.SequenceNumberOffset);

        // 3. New reader loads the merged row: SequenceNumberOffset ("100") != Offset ("200"),
        //    so it must ignore the stale SequenceNumber (100) and treat SequenceNumber as null.
        var newReader = CreateWithFakeTable();
        Assert.Equal("200", await newReader.Load());
        Assert.Null(GetField(newReader, "_latestSequenceNumber"));
        Assert.Null(GetField(newReader, "_persistedSequenceNumber"));

        // 4. Subsequent numeric advance (250) or lower-numbered post-reset sequence (50) is not
        //    blocked by the stale SequenceNumber = 100.
        newReader.Update("250", now.AddMinutes(2));
        await newReader.FlushAsync(CancellationToken.None);
        Assert.Equal("250", tableClient.StoredEntity?.Offset);

        newReader.Update("2:0:50", sequenceNumber: 50, now.AddMinutes(4), CancellationToken.None);
        await newReader.FlushAsync(CancellationToken.None);
        Assert.Equal("2:0:50", tableClient.StoredEntity?.Offset);
        Assert.Equal(50, tableClient.StoredEntity?.SequenceNumber);
        Assert.Equal("2:0:50", tableClient.StoredEntity?.SequenceNumberOffset);
    }

    private sealed class MergeSimulatingTableClient : TableClient
    {
        public StreamQueueCheckpointEntity? StoredEntity { get; private set; }

        public void SimulateLegacyMergeUpsert(string offset)
        {
            StoredEntity ??= new StreamQueueCheckpointEntity();
            StoredEntity.Offset = offset;
            // TableUpdateMode.Merge leaves SequenceNumber and SequenceNumberOffset untouched.
        }

        public override Task<NullableResponse<T>> GetEntityIfExistsAsync<T>(
            string partitionKey,
            string rowKey,
            IEnumerable<string>? select = null,
            CancellationToken cancellationToken = default)
        {
            if (StoredEntity is T typed)
            {
                var clone = new StreamQueueCheckpointEntity
                {
                    PartitionKey = StoredEntity.PartitionKey,
                    RowKey = StoredEntity.RowKey,
                    Offset = StoredEntity.Offset,
                    SequenceNumber = StoredEntity.SequenceNumber,
                    SequenceNumberOffset = StoredEntity.SequenceNumberOffset,
                    ETag = StoredEntity.ETag,
                };
                return Task.FromResult<NullableResponse<T>>(new FakeNullableResponse<T>((T)(object)clone));
            }

            return Task.FromResult<NullableResponse<T>>(new FakeNullableResponse<T>(default));
        }

        public override Task<Response> UpsertEntityAsync<T>(
            T entity,
            TableUpdateMode mode = TableUpdateMode.Merge,
            CancellationToken cancellationToken = default)
        {
            if (entity is StreamQueueCheckpointEntity source)
            {
                if (mode == TableUpdateMode.Merge && StoredEntity is not null)
                {
                    StoredEntity.PartitionKey = source.PartitionKey;
                    StoredEntity.RowKey = source.RowKey;
                    StoredEntity.Offset = source.Offset;
                    if (source.SequenceNumber.HasValue)
                    {
                        StoredEntity.SequenceNumber = source.SequenceNumber;
                    }
                    if (source.SequenceNumberOffset is not null)
                    {
                        StoredEntity.SequenceNumberOffset = source.SequenceNumberOffset;
                    }
                }
                else
                {
                    StoredEntity = new StreamQueueCheckpointEntity
                    {
                        PartitionKey = source.PartitionKey,
                        RowKey = source.RowKey,
                        Offset = source.Offset,
                        SequenceNumber = source.SequenceNumber,
                        SequenceNumberOffset = source.SequenceNumberOffset,
                        ETag = new ETag("\"etag\""),
                    };
                }
            }

            return Task.FromResult<Response>(new FakeResponse(204));
        }

        private sealed class FakeNullableResponse<T>(T? value) : NullableResponse<T>
        {
            public override bool HasValue => value is not null;
            public override T Value => value!;
            public override Response GetRawResponse() => new FakeResponse(value is not null ? 200 : 404);
        }

        private sealed class FakeResponse(int status) : Response
        {
            public override int Status { get; } = status;
            public override string ReasonPhrase => string.Empty;
            public override Stream? ContentStream { get; set; }
            public override string ClientRequestId { get; set; } = string.Empty;
            public override void Dispose() { }
            protected override bool ContainsHeader(string name) => false;
            protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];
            protected override bool TryGetHeader(string name, out string value) { value = null!; return false; }
            protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values) { values = null!; return false; }
        }
    }

    [TestSuite("BVT")]
    [Fact, TestCategory("BVT")]
    public async Task GrainCheckpointer_PersistsSequenceNumberAndSupportsLegacyFallback()
    {
        var state = new TestPersistentState<StreamCheckpointerGrainState>(new StreamCheckpointerGrainState
        {
            Checkpoint = "100",
        });
        var grain = new StreamCheckpointGrain(state);
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new Orleans.Configuration.GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        // Legacy grain state loads with null SequenceNumber and blocks numeric regression.
        Assert.Equal("100", await checkpointer.Load(CancellationToken.None));
        var now = DateTime.UtcNow;
        checkpointer.Update("50", now, CancellationToken.None);
        Assert.Equal("100", state.State.Checkpoint);

        // Upgrading to opaque OffsetString persists Offset and SequenceNumber.
        checkpointer.Update("2:0:100", sequenceNumber: 42, now.AddMinutes(2), CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal("2:0:100", state.State.Checkpoint);
        Assert.Equal(42, state.State.SequenceNumber);

        // Reloading restores persisted SequenceNumber and orders subsequent updates.
        var reloaded = new GrainStreamQueueCheckpointer(
            grain,
            new Orleans.Configuration.GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });
        Assert.Equal("2:0:100", await reloaded.Load(CancellationToken.None));

        reloaded.Update("1:0:10", sequenceNumber: 10, now.AddMinutes(3), CancellationToken.None);
        await reloaded.FlushAsync(CancellationToken.None);
        Assert.Equal("2:0:100", state.State.Checkpoint);
        Assert.Equal(42, state.State.SequenceNumber);

        reloaded.Update("3:0:500", sequenceNumber: 100, now.AddMinutes(4), CancellationToken.None);
        await reloaded.FlushAsync(CancellationToken.None);

        Assert.Equal("3:0:500", state.State.Checkpoint);
        Assert.Equal(100, state.State.SequenceNumber);
    }

    private sealed class TestPersistentState<T>(T initialState) : IPersistentState<T>
    {
        public T State { get; set; } = initialState;
        public string Etag => "etag";
        public bool RecordExists => true;
        public Task ClearStateAsync() => Task.CompletedTask;
        public Task ReadStateAsync() => Task.CompletedTask;
        public Task WriteStateAsync() => Task.CompletedTask;
    }

    private static AzureTableStreamQueueCheckpointer CreateUninitializedCheckpointer(
        IComparer<string>? checkpointComparer = null,
        bool useNumericComparer = true,
        string? partitionKeyPrefix = null,
        string streamProviderName = "provider",
        string partition = "partition",
        string serviceId = "service")
    {
        var constructor = typeof(AzureTableStreamQueueCheckpointer).GetConstructor(
            BindingFlags.Instance | BindingFlags.NonPublic,
            binder: null,
            [
                typeof(Orleans.Configuration.AzureTableStreamCheckpointerOptions),
                typeof(string),
                typeof(string),
                typeof(string),
                typeof(Microsoft.Extensions.Logging.ILoggerFactory),
                typeof(IComparer<string>),
                typeof(string),
            ],
            modifiers: null);
        Assert.NotNull(constructor);

        return (AzureTableStreamQueueCheckpointer)constructor.Invoke(
        [
            new Orleans.Configuration.AzureTableStreamCheckpointerOptions
            {
                CheckpointComparer = useNumericComparer ? checkpointComparer ?? StreamCheckpointComparers.Numeric : checkpointComparer,
            },
            streamProviderName,
            partition,
            serviceId,
            Microsoft.Extensions.Logging.Abstractions.NullLoggerFactory.Instance,
            null,
            partitionKeyPrefix,
        ]);
    }

    private static void SetPersistedOffset(AzureTableStreamQueueCheckpointer checkpointer, string offset)
    {
        SetField(checkpointer, "_latestCheckpoint", offset);
        SetField(checkpointer, "_persistedCheckpoint", offset);
        SetEntityOffset(checkpointer, offset);
    }

    private static string GetLatestOffset(AzureTableStreamQueueCheckpointer checkpointer)
        => (string)GetField(checkpointer, "_latestCheckpoint");

    private static string GetEntityOffset(AzureTableStreamQueueCheckpointer checkpointer)
        => (string)GetField(checkpointer, "_entity")
            .GetType()
            .GetProperty("Offset")!
            .GetValue(GetField(checkpointer, "_entity"))!;

    private static string GetEntityPartitionKey(AzureTableStreamQueueCheckpointer checkpointer)
        => (string)GetField(checkpointer, "_entity")
            .GetType()
            .GetProperty("PartitionKey")!
            .GetValue(GetField(checkpointer, "_entity"))!;

    private static string GetEntityRowKey(AzureTableStreamQueueCheckpointer checkpointer)
        => (string)GetField(checkpointer, "_entity")
            .GetType()
            .GetProperty("RowKey")!
            .GetValue(GetField(checkpointer, "_entity"))!;

    private static void SetEntityOffset(AzureTableStreamQueueCheckpointer checkpointer, string offset)
    {
        var entity = GetField(checkpointer, "_entity");
        entity.GetType().GetProperty("Offset")!.SetValue(entity, offset);
    }

    private static object GetField(AzureTableStreamQueueCheckpointer checkpointer, string name)
    {
        var field = typeof(AzureTableStreamQueueCheckpointer).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(checkpointer)!;
    }

    private static void SetField(AzureTableStreamQueueCheckpointer checkpointer, string name, object value)
    {
        var field = typeof(AzureTableStreamQueueCheckpointer).GetField(
            name,
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        field.SetValue(checkpointer, value);
    }
}
