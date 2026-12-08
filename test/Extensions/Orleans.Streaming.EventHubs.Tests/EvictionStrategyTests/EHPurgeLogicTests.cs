using Orleans.Providers.Streams.Common;
using Orleans.Streaming.EventHubs;
using Orleans.Streams;
using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Configuration;
using Xunit;
using Orleans.Streaming.EventHubs.Testing;
using Azure.Messaging.EventHubs;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Statistics;
using System.Globalization;

namespace ServiceBus.Tests.EvictionStrategyTests
{
    /// <summary>
    /// Tests for EventHub cache purge logic and eviction strategy behavior under pressure conditions.
    /// </summary>
    [TestCategory("EventHub"), TestCategory("Streaming")]
    [TestSuite("BVT")]
    [TestProvider("EventHub")]
    [TestArea("Streaming")]
    public class EHPurgeLogicTests
    {
        private readonly CachePressureInjectionMonitor cachePressureInjectionMonitor;
        private readonly PurgeDecisionInjectionPredicate purgePredicate;
        private readonly Serializer serializer;
        private EventHubAdapterReceiver receiver1 = null!;
        private EventHubAdapterReceiver receiver2 = null!;
        private readonly ObjectPool<FixedSizeBuffer> bufferPool;
        private readonly TimeSpan timeOut = TimeSpan.FromSeconds(30);
        private readonly EventHubPartitionSettings ehSettings;
        private readonly OrleansInstruments instruments;
        private IEnvironmentStatisticsProvider environmentStatisticsProvider;
        private ConcurrentBag<EventHubQueueCacheForTesting> cacheList = null!;
        private List<EHEvictionStrategyForTesting> evictionStrategyList = null!;

        public EHPurgeLogicTests()
        {
            //an mock eh settings
            this.ehSettings = new EventHubPartitionSettings
            {
                Hub = new EventHubOptions(),
                Partition = "MockPartition",
                ReceiverOptions = new EventHubReceiverOptions()
            };

            //set up cache pressure monitor and purge predicate
            this.environmentStatisticsProvider = new EnvironmentStatisticsProvider();
            this.cachePressureInjectionMonitor = new CachePressureInjectionMonitor();
            this.purgePredicate = new PurgeDecisionInjectionPredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(30));

            // set up serialization env
            var serviceProvider = new ServiceCollection()
                .AddMetrics()
                .AddSingleton<OrleansInstruments>()
                .AddSerializer()
                .BuildServiceProvider();
            this.serializer = serviceProvider.GetRequiredService<Serializer>();
            this.instruments = serviceProvider.GetRequiredService<OrleansInstruments>();

            //set up buffer pool, small buffer size make it easy for cache to allocate multiple buffers
            var oneKB = 1024;
            this.bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(oneKB));
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_WontPurge_WhenUnderPressure()
        {
            InitForTesting();
            var tasks = new List<Task>();
            //add items into cache, make sure will allocate multiple buffers from the pool
            int itemAddToCache = 100;
            foreach (var cache in this.cacheList)
                tasks.Add(AddDataIntoCache(cache, itemAddToCache, TestContext.Current.CancellationToken));
            await Task.WhenAll(tasks);

            //set cachePressureMonitor to be underPressure
            this.cachePressureInjectionMonitor.isUnderPressure = true;
            //set purgePredicate to be ShouldPurge
            this.purgePredicate.ShouldPurge = true;
            this.receiver1.TryPurgeFromCache(out _);
            this.receiver2.TryPurgeFromCache(out _);

            //Assert
            int expectedItemCountInCacheList = itemAddToCache + itemAddToCache;
            Assert.Equal(expectedItemCountInCacheList, GetItemCountInAllCache(this.cacheList));
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_WontPurge_WhenTimePurgePredicateSaysDontPurge()
        {
            InitForTesting();
            var tasks = new List<Task>();
            //add items into cache
            int itemAddToCache = 100;
            foreach (var cache in this.cacheList)
                tasks.Add(AddDataIntoCache(cache, itemAddToCache, TestContext.Current.CancellationToken));
            await Task.WhenAll(tasks);

            //set cachePressureMonitor to be underPressure
            this.cachePressureInjectionMonitor.isUnderPressure = false;
            //set purgePredicate to be ShouldPurge
            this.purgePredicate.ShouldPurge = false;

            //perform purge
            this.receiver1.TryPurgeFromCache(out _);
            this.receiver2.TryPurgeFromCache(out _);

            //Assert
            int expectedItemCountInCacheList = itemAddToCache + itemAddToCache;
            Assert.Equal(expectedItemCountInCacheList, GetItemCountInAllCache(this.cacheList));
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_WillPurge_WhenTimePurgePredicateSaysPurge_And_NotUnderPressure()
        {
            InitForTesting();
            var tasks = new List<Task>();
            //add items into cache
            int itemAddToCache = 100;
            foreach (var cache in this.cacheList)
                tasks.Add(AddDataIntoCache(cache, itemAddToCache, TestContext.Current.CancellationToken));
            await Task.WhenAll(tasks);

            //set cachePressureMonitor to be underPressure
            this.cachePressureInjectionMonitor.isUnderPressure = false;
            //set purgePredicate to be ShouldPurge
            this.purgePredicate.ShouldPurge = true;

            //perform purge
            this.receiver1.TryPurgeFromCache(out _);
            this.receiver2.TryPurgeFromCache(out _);

            //Assert
            int expectedItemCountInCaches = 0;
            //items got purged
            Assert.Equal(expectedItemCountInCaches, GetItemCountInAllCache(this.cacheList));
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_EvictionStrategy_Behavior()
        {
            InitForTesting();
            var tasks = new List<Task>();
            //add items into cache
            int itemAddToCache = 100;
            foreach (var cache in this.cacheList)
                tasks.Add(AddDataIntoCache(cache, itemAddToCache, TestContext.Current.CancellationToken));
            await Task.WhenAll(tasks);

            //set up condition so that purge will be performed
            this.cachePressureInjectionMonitor.isUnderPressure = false;
            this.purgePredicate.ShouldPurge = true;

            //Each cache should each have buffers allocated
            this.evictionStrategyList.ForEach(strategy => Assert.True(strategy.InUseBuffers.Count > 0));

            //perform purge

            //after purge, inUseBuffers should be purged and return to the pool
            var expectedPurgedBuffers = new List<FixedSizeBuffer>();
            this.evictionStrategyList.ForEach(strategy =>
            {
                var purgedBufferList = strategy.InUseBuffers.ToArray<FixedSizeBuffer>();
                for (int i = 0; i < purgedBufferList.Count(); i++)
                    expectedPurgedBuffers.Add(purgedBufferList[i]);
            });

            IList<IBatchContainer>? ignore;
            this.receiver1.TryPurgeFromCache(out ignore);
            this.receiver2.TryPurgeFromCache(out ignore);

            //Each cache should have all buffers purged
            this.evictionStrategyList.ForEach(strategy => Assert.Empty(strategy.InUseBuffers));
            var oldBuffersInCaches = new List<FixedSizeBuffer>();
            this.evictionStrategyList.ForEach(strategy =>
            {
                foreach (var inUseBuffer in strategy.InUseBuffers)
                    oldBuffersInCaches.Add(inUseBuffer);
            });
            //add items into cache again
            itemAddToCache = 100;
            foreach (var cache in this.cacheList)
                tasks.Add(AddDataIntoCache(cache, itemAddToCache, TestContext.Current.CancellationToken));
            await Task.WhenAll(tasks);
            //block pool should have purged buffers returned by now, and used those to allocate buffer for new item
            var newBufferAllocated = new List<FixedSizeBuffer>();
            this.evictionStrategyList.ForEach(strategy =>
            {
                foreach (var inUseBuffer in strategy.InUseBuffers)
                    newBufferAllocated.Add(inUseBuffer);
            });
            //remove old buffer in cache, to get newly allocated buffers after purge
            newBufferAllocated.RemoveAll(buffer => oldBuffersInCaches.Contains(buffer));
            //purged buffer should return to the pool after purge, and used to allocate new buffer
            expectedPurgedBuffers.ForEach(buffer => Assert.Contains(buffer, newBufferAllocated));
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_RegistrationPin_ProtectsBatchAndCheckpointAcrossPurge()
        {
            var checkpointer = new RecordingCheckpointer();
            var monitorDimensions = new EventHubReceiverMonitorDimensions
            {
                EventHubPartition = this.ehSettings.Partition,
                EventHubPath = this.ehSettings.Hub.EventHubName,
            };

            EventHubQueueCacheForTesting? createdCache = null;
            var receiver = new EventHubAdapterReceiver(
                this.ehSettings,
                (partition, cp, loggerFactory) =>
                {
                    var cacheLogger = loggerFactory.CreateLogger($"{typeof(EventHubQueueCacheForTesting)}.{partition}");
                    var evictionStrategy = new EHEvictionStrategyForTesting(cacheLogger, null, null, this.purgePredicate);
                    createdCache = new EventHubQueueCacheForTesting(
                        this.bufferPool,
                        new OffsetTrackingEventHubDataAdapter(this.serializer),
                        evictionStrategy,
                        cp,
                        cacheLogger);
                    createdCache.AddCachePressureMonitor(this.cachePressureInjectionMonitor);
                    return createdCache;
                },
                _ => Task.FromResult<IStreamQueueCheckpointer<string>>(checkpointer),
                NullLoggerFactory.Instance,
                new DefaultEventHubReceiverMonitor(monitorDimensions, this.instruments),
                new LoadSheddingOptions(),
                this.environmentStatisticsProvider,
                (_, _, _) => new NoOpEventHubReceiver());

            await receiver.Initialize(this.timeOut);
            Assert.NotNull(createdCache);
            Assert.True(receiver.SupportsRegistrationPinning);

            var now = DateTime.UtcNow;
            var events = new List<EventData>
            {
                EventHubsModelFactory.EventData(new BinaryData([1]), offsetString: "100", sequenceNumber: 0, enqueuedTime: now),
                EventHubsModelFactory.EventData(new BinaryData([2]), offsetString: "101", sequenceNumber: 1, enqueuedTime: now),
                EventHubsModelFactory.EventData(new BinaryData([3]), offsetString: "102", sequenceNumber: 2, enqueuedTime: now),
                EventHubsModelFactory.EventData(new BinaryData([4]), offsetString: "103", sequenceNumber: 3, enqueuedTime: now),
            };
            var positions = createdCache.Add(events, now);
            var pinnedPosition = positions[2];

            var pinResult = receiver.TryAcquireRegistrationPin(pinnedPosition.StreamId, pinnedPosition.SequenceToken);
            Assert.Equal(QueueCacheCursorResultKind.Success, pinResult.Kind);
            var pin = pinResult.Cursor!;

            // Before purge threshold, no eviction or backpressure occurs.
            this.cachePressureInjectionMonitor.isUnderPressure = false;
            this.purgePredicate.ShouldPurge = false;
            receiver.TryPurgeFromCache(out _);
            Assert.Equal(4, createdCache.ItemCount);
            Assert.False(receiver.IsUnderPressure());
            Assert.True(receiver.GetMaxAddCount() > 0);
            Assert.Empty(checkpointer.UpdatedOffsets);

            // Once purge threshold is crossed, only messages strictly before the pin purge and checkpoint;
            // the pinned batch remains cached and backpressure pauses further reads.
            this.purgePredicate.ShouldPurge = true;
            receiver.TryPurgeFromCache(out _);
            Assert.Equal(2, createdCache.ItemCount);
            Assert.Equal(["101"], checkpointer.UpdatedOffsets);
            Assert.True(receiver.IsUnderPressure());
            Assert.Equal(0, receiver.GetMaxAddCount());

            var cursorResult = ((IQueueCache)receiver).TryGetCacheCursor(pinnedPosition.StreamId, pinnedPosition.SequenceToken);
            Assert.Equal(QueueCacheCursorResultKind.Success, cursorResult.Kind);
            using (var cursor = cursorResult.Cursor!)
            {
                Assert.Equal(QueueCacheCursorMoveResultKind.Success, cursor.MoveNextWithResult().Kind);
                Assert.Equal(pinnedPosition.SequenceToken.SequenceNumber, cursor.GetCurrent(out _)!.SequenceToken.SequenceNumber);
            }

            // Releasing the registration pin clears backpressure immediately and allows subsequent purge and checkpointing.
            pin.Dispose();
            Assert.False(receiver.IsUnderPressure());
            Assert.True(receiver.GetMaxAddCount() > 0);

            receiver.TryPurgeFromCache(out _);
            Assert.Equal(0, createdCache.ItemCount);
            Assert.Equal(["101", "103"], checkpointer.UpdatedOffsets);
        }

        [Fact, TestCategory("BVT")]
        public async Task EventHubQueueCache_CustomEvictionStrategy_DoesNotAdvertiseRegistrationPinning()
        {
            var monitorDimensions = new EventHubReceiverMonitorDimensions
            {
                EventHubPartition = this.ehSettings.Partition,
                EventHubPath = this.ehSettings.Hub.EventHubName,
            };

            var receiver = new EventHubAdapterReceiver(
                this.ehSettings,
                (partition, cp, loggerFactory) =>
                {
                    var cacheLogger = loggerFactory.CreateLogger($"{typeof(EventHubQueueCacheForTesting)}.{partition}");
                    return new EventHubQueueCacheForTesting(
                        this.bufferPool,
                        new OffsetTrackingEventHubDataAdapter(this.serializer),
                        new CustomEvictionStrategy(),
                        cp,
                        cacheLogger);
                },
                this.CheckPointerFactory,
                NullLoggerFactory.Instance,
                new DefaultEventHubReceiverMonitor(monitorDimensions, this.instruments),
                new LoadSheddingOptions(),
                this.environmentStatisticsProvider,
                (_, _, _) => new NoOpEventHubReceiver());

            await receiver.Initialize(this.timeOut);
            Assert.False(receiver.SupportsRegistrationPinning);
        }

        private sealed class OffsetTrackingEventHubDataAdapter(Serializer serializer) : EventHubDataAdapter(serializer)
        {
            public override StreamPosition GetStreamPosition(string partition, EventData queueMessage)
            {
                var streamId = StreamId.Create("EmptySpace", Guid.NewGuid());
                var token = new EventHubSequenceTokenV2(queueMessage.OffsetString, queueMessage.SequenceNumber, 0);
                return new StreamPosition(streamId, token);
            }
        }

        private sealed class RecordingCheckpointer : IStreamQueueCheckpointer<string>
        {
            public List<string> UpdatedOffsets { get; } = [];
            public bool CheckpointExists => UpdatedOffsets.Count > 0;

            public Task<string> Load() => Task.FromResult(EventHubConstants.StartOfStream);

            public void Update(string offset, DateTime utcNow) => UpdatedOffsets.Add(offset);
        }

        private sealed class CustomEvictionStrategy : IEvictionStrategy
        {
            public IPurgeObservable PurgeObservable { set { } }
            public Action<CachedMessage?, CachedMessage?>? OnPurged { get; set; }
            public void PerformPurge(DateTime utcNow) { }
            public void OnBlockAllocated(FixedSizeBuffer newBlock) { }
        }

        private sealed class NoOpEventHubReceiver : IEventHubReceiver
        {
            [Obsolete("Legacy interface member.")]
            public Task<IEnumerable<EventData>> ReceiveAsync(int maxCount, TimeSpan waitTime)
                => Task.FromResult<IEnumerable<EventData>>([]);

            [Obsolete("Legacy interface member.")]
            public Task CloseAsync() => Task.CompletedTask;
        }

        private void InitForTesting()
        {
            this.cacheList = new ConcurrentBag<EventHubQueueCacheForTesting>();
            this.evictionStrategyList = new List<EHEvictionStrategyForTesting>();
            var monitorDimensions = new EventHubReceiverMonitorDimensions
            {
                EventHubPartition = this.ehSettings.Partition,
                EventHubPath = this.ehSettings.Hub.EventHubName,
            };

            this.receiver1 = new EventHubAdapterReceiver(this.ehSettings, this.CacheFactory, this.CheckPointerFactory, NullLoggerFactory.Instance,
                new DefaultEventHubReceiverMonitor(monitorDimensions, this.instruments), new LoadSheddingOptions(), environmentStatisticsProvider);
            this.receiver2 = new EventHubAdapterReceiver(this.ehSettings, this.CacheFactory, this.CheckPointerFactory, NullLoggerFactory.Instance,
                new DefaultEventHubReceiverMonitor(monitorDimensions, this.instruments), new LoadSheddingOptions(), environmentStatisticsProvider);
            this.receiver1.Initialize(this.timeOut);
            this.receiver2.Initialize(this.timeOut);
        }

        private int GetItemCountInAllCache(ConcurrentBag<EventHubQueueCacheForTesting> caches)
        {
            int itemCount = 0;
            foreach (var cache in caches)
            {
                itemCount += cache.ItemCount;
            }
            return itemCount;
        }

        private static async Task AddDataIntoCache(
            EventHubQueueCacheForTesting cache,
            int count,
            CancellationToken cancellationToken)
        {
            await Task.Delay(10, cancellationToken);
            List<EventData> messages = Enumerable.Range(0, count)
                .Select(i => MakeEventData(i))
                .ToList();
            cache.Add(messages, DateTime.UtcNow);
        }

        private static EventData MakeEventData(long sequenceNumber)
        {
            var now = DateTime.UtcNow;
            var eventData = EventHubsModelFactory.EventData(
                eventBody: new BinaryData([12, 23]),
                offsetString: now.Ticks.ToString(CultureInfo.InvariantCulture),
                sequenceNumber: sequenceNumber,
                enqueuedTime: now);
            return eventData;
        }

        private Task<IStreamQueueCheckpointer<string>> CheckPointerFactory(string partition)
        {
            return Task.FromResult<IStreamQueueCheckpointer<string>>(NoOpCheckpointer.Instance);
        }

        private IEventHubQueueCache CacheFactory(string partition, IStreamQueueCheckpointer<string> checkpointer, ILoggerFactory loggerFactory)
        {
            var cacheLogger = loggerFactory.CreateLogger($"{typeof(EventHubQueueCacheForTesting)}.{partition}");
            var evictionStrategy = new EHEvictionStrategyForTesting(cacheLogger, null, null, this.purgePredicate);
            this.evictionStrategyList.Add(evictionStrategy);
            var cache = new EventHubQueueCacheForTesting(
                this.bufferPool,
                new MockEventHubCacheAdaptor(this.serializer),
                evictionStrategy,
                checkpointer,
                cacheLogger);
            cache.AddCachePressureMonitor(this.cachePressureInjectionMonitor);
            this.cacheList.Add(cache);
            return cache;
        }
    }
}
