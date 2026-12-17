using System.Globalization;
using System.Reflection;
using Azure;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Orleans.Providers.Streams.Common;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Streaming.EventHubs;
using Orleans.Streaming.EventHubs.StatisticMonitors;
using Orleans.Streaming.EventHubs.Testing;
using Orleans.Streams;
using ServiceBus.Tests.TestStreamProviders.EventHub;
using UnitTests.StreamingTests;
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
    private const string LocalPartition = "TestPartition";

    /// <summary>
    /// A test checkpointer that records all updates for verification.
    /// </summary>
    private class TestCheckpointer : IStreamQueueCheckpointer<string>
    {
        public bool CheckpointExists { get; init; } = true;
        public string LoadedOffset { get; init; } = EventHubConstants.StartOfStream;
        public string? LastOffset { get; private set; }
        public int UpdateCount { get; private set; }
        public string? FlushedOffset { get; private set; }
        public int FlushCount { get; private set; }

        public Task<string> Load() => Task.FromResult(FlushedOffset ?? LoadedOffset);

        public void Update(string offset, DateTime utcNow)
        {
            if (LastOffset is not null
                && long.Parse(offset, CultureInfo.InvariantCulture) <= long.Parse(LastOffset, CultureInfo.InvariantCulture))
            {
                return;
            }

            LastOffset = offset;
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
        public IEnumerable<EventData> Messages { get; init; } = [];

        public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
        {
            return Task.FromResult(Messages);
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

    private static EventHubSequenceToken MakeToken(long offset, long sequenceNumber = 0)
    {
        return new EventHubSequenceToken(offset.ToString(), sequenceNumber, 0);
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
        IEventHubQueueCache? cache = null,
        IEventHubReceiver? eventHubReceiver = null,
        Action<string>? onReceiverCreated = null,
        string partition = LocalPartition)
    {
        var settings = new EventHubPartitionSettings
        {
            Hub = new Orleans.Configuration.EventHubOptions(),
            Partition = partition,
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
    [Fact]
    public async Task ActivityToken_PreservesReceiverPartitionWhenAdapterSuppliesOnlyAnOffset()
    {
        using var services = new ServiceCollection().AddMetrics().AddSerializer().BuildServiceProvider();
        var adapter = new StreamPerPartitionDataAdapter(services.GetRequiredService<Serializer>());
        var factory = new EventHubQueueCacheFactory(
            new(), new(), new(), adapter, new EventHubMonitorAggregationDimensions("hub"),
            new OrleansInstruments(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        var checkpointer = new TestCheckpointer();
        var cache = factory.CreateCache(LocalPartition, checkpointer, NullLoggerFactory.Instance);
        var message = EventHubsModelFactory.EventData(eventBody: new BinaryData("payload"), offsetString: "123", sequenceNumber: 10);
        var receiver = await CreateReceiver(checkpointer, cache, new TestEventHubReceiver { Messages = [message] });

        // A notification decorator can preserve only the stream ID and token.
        var notification = Assert.Single(await receiver.GetQueueMessagesAsync(1, TestContext.Current.CancellationToken));
        await receiver.Shutdown(TimeSpan.FromSeconds(5));
        var token = Assert.IsType<EventHubSequenceTokenV2>(notification.SequenceToken);
        Assert.Equal((LocalPartition, "123", 10L), (token.PartitionId, token.EventHubOffset, token.SequenceNumber));
    }

    [TestSuite("BVT")]
    [Theory]
    [InlineData("OtherPartition", "200", "100")] // Same sequence and offset in both partitions.
    [InlineData("OtherPartition", "250", "100")] // Within the local offset range.
    [InlineData("OtherPartition", "1000", "100")] // Beyond the local tail.
    [InlineData(LocalPartition, "200", "200")]
    public async Task Shutdown_RestartsFromLastPartitionOwnedProgress(
        string sourcePartition, string sourceOffset, string expectedOffset)
    {
        using var services = new ServiceCollection().AddMetrics().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var body = EventHubBatchContainer.ToEventData(serializer, StreamId.Create("ns", "stream"), new[] { 42 }, null).EventBody;
        var factory = new EventHubQueueCacheFactory(
            new(), new(), new(), new EventHubDataAdapter(serializer),
            new EventHubMonitorAggregationDimensions("hub"),
            new OrleansInstruments(services.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()));
        var checkpointer = new TestCheckpointer();
        var source = factory.CreateCache(sourcePartition, NoOpCheckpointer.Instance, NullLoggerFactory.Instance);
        var previous = await CreateReceiver(
            new TestCheckpointer(), source, new TestEventHubReceiver { Messages = [Message(2, sourceOffset)] }, partition: sourcePartition);
        var local = factory.CreateCache(LocalPartition, checkpointer, NullLoggerFactory.Instance);
        var receiver = await CreateReceiver(checkpointer, local);
        var positions = local.Add([Message(1, "100"), Message(2, "200"), Message(3, "300")], DateTime.UtcNow);
        var prior = Assert.IsType<EventHubAdapterReceiver.StreamActivityNotificationBatch>(
            Assert.Single(await previous.GetQueueMessagesAsync(1, TestContext.Current.CancellationToken)));
        Assert.Equal(sourcePartition, prior.PartitionId);

        var localEvent = Assert.Single(ReadBatch(receiver, positions[0]).GetEvents<int>());
        UpdateDeliveryProgress(receiver, localEvent.Item2);
        var batch = ReadBatch(previous, prior.Position);
        await previous.Shutdown(TimeSpan.FromSeconds(5));
        var progress = await LegacyTokenRecoveryFixture.DeliverAndGetHandshakeProgress(batch, serializer, receiver);
        Assert.Equal(sourcePartition == LocalPartition, progress is not null);

        // Exercise the receiver's partition check even when the agent withheld the foreign token.
        UpdateDeliveryProgress(receiver, progress ?? batch.SequenceToken);
        await receiver.Shutdown(TimeSpan.FromSeconds(5));

        string? restartOffset = null;
        var restarted = await CreateReceiver(checkpointer, onReceiverCreated: offset => restartOffset = offset);
        await restarted.Shutdown(TimeSpan.FromSeconds(5));
        Assert.Equal(expectedOffset, restartOffset);

        EventData Message(long sequence, string offset) => EventHubsModelFactory.EventData(
            eventBody: body, partitionKey: "stream", sequenceNumber: sequence, offsetString: offset);

        static IBatchContainer ReadBatch(IQueueCache cache, StreamPosition position)
        {
            using var cursor = cache.TryGetCacheCursor(position.StreamId, position.SequenceToken).Cursor!;
            Assert.Equal(QueueCacheCursorMoveResultKind.Success, cursor.MoveNextWithResult().Kind);
            return Assert.IsType<EventHubBatchContainer>(cursor.GetCurrent(out _));
        }
    }

    [TestSuite("BVT")]
    [Fact]
    public async Task PartitionMetadata_RoundTripsAndOlderTokensRemainPositionsOnly()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var token = new EventHubSequenceToken("123", 10, 1) { PartitionId = LocalPartition };
        var json = JsonConvert.SerializeObject(token);
        var stored = Assert.IsType<EventHubSequenceToken>(JsonConvert.DeserializeObject<EventHubSequenceToken>(json));
        Assert.Equal(LocalPartition, stored.PartitionId);

        var oldReader = serializer.Deserialize<LegacyEventHubToken>(serializer.SerializeToArray(token));
        Assert.NotNull(oldReader);
        Assert.Equal(("123", 10L, 1), (oldReader.EventHubOffset, oldReader.SequenceNumber, oldReader.EventIndex));
        var restored = serializer.Deserialize<EventHubSequenceToken>(serializer.SerializeToArray(oldReader));
        Assert.NotNull(restored);
        Assert.Equal(token, restored);
        Assert.Equal("123", restored.EventHubOffset);
        Assert.Null(restored.PartitionId);

        var receiver = await CreateReceiver(new TestCheckpointer());
        Assert.Null(await LegacyTokenRecoveryFixture.DeliverAndGetHandshakeProgress(new CustomBatch(() => restored), serializer, receiver));
        await receiver.Shutdown(TimeSpan.FromSeconds(5));
    }

    // The shipped EventHubSequenceToken schema, before partition metadata.
    [Orleans.GenerateSerializer]
    internal sealed class LegacyEventHubToken : EventSequenceToken
    {
        [Orleans.Id(0)] public string EventHubOffset { get; set; } = null!;
    }

    [TestSuite("BVT")]
    [Fact]
    public async Task UnqualifiedToken_OnlyContributesProgressWhenDeliveredLocally()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var checkpointer = new TestCheckpointer();
        var receiver = await CreateReceiver(checkpointer);
        var batch = new CustomBatch(() => new CustomLocation());

        Assert.Null(await LegacyTokenRecoveryFixture.DeliverAndGetHandshakeProgress(batch, serializer, receiver));
        UpdateDeliveryProgress(receiver, batch.SequenceToken);
        await receiver.Shutdown(TimeSpan.FromSeconds(5));

        Assert.Equal("200", checkpointer.FlushedOffset);
    }

    private sealed class CustomBatch(Func<StreamSequenceToken> createToken) : IBatchContainer
    {
        public StreamId StreamId => StreamId.Create("ns", "stream");
        public StreamSequenceToken SequenceToken => createToken();
        public bool ImportRequestContext() => false;

        public IEnumerable<Tuple<T, StreamSequenceToken>> GetEvents<T>()
        {
            if (42 is T item)
            {
                yield return Tuple.Create(item, SequenceToken);
            }
        }
    }

    [Orleans.GenerateSerializer]
    internal sealed class CustomLocation : EventSequenceTokenV2, IEventHubPartitionLocation
    {
        public CustomLocation() : base(2) { }
        public string EventHubOffset => "200";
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
