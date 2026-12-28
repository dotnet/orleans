using System.Globalization;
using Microsoft.Extensions.Logging.Abstractions;
using Orleans.Providers.Streams.Common;
using Orleans.Runtime;
using Orleans.Streams;
using Xunit;

#pragma warning disable CS0618 // This suite verifies compatibility of the legacy cursor APIs alongside their replacements.

namespace UnitTests.OrleansRuntime.Streams
{
    [TestSuite("BVT")]
    [TestProvider("None")]
    [TestArea("Streaming")]
    public class PooledQueueCacheTests
    {
        private const int PooledBufferCount = 8;
        private const int PooledBufferSize = 1 << 10; // 1K
        private const int MessageSize = 1 << 7; // 128
        private const int MessagesPerBuffer = 8;
        private const string TestStreamNamespace = "blarg";

        private class TestQueueMessage
        {
            private static readonly byte[] FixedMessage = new byte[MessageSize];
            public StreamId StreamId;
            public long SequenceNumber;
            public byte[] Data { get; init; } = FixedMessage;
            public DateTime EnqueueTimeUtc = DateTime.UtcNow;
        }

        private sealed class MutatingSequenceToken : StreamSequenceToken
        {
            private readonly long _sequenceNumber;
            private readonly int _mutationRead;
            private readonly Action _mutation;
            private int _sequenceReads;

            public MutatingSequenceToken(long sequenceNumber, int mutationRead, Action mutation)
            {
                _sequenceNumber = sequenceNumber;
                _mutationRead = mutationRead;
                _mutation = mutation;
            }

            public override long SequenceNumber
            {
                get
                {
                    if (Interlocked.Increment(ref _sequenceReads) == _mutationRead)
                    {
                        _mutation();
                    }

                    return _sequenceNumber;
                }
                protected set => throw new NotSupportedException();
            }

            public override int EventIndex
            {
                get => 0;
                protected set => throw new NotSupportedException();
            }

            public override int CompareTo(StreamSequenceToken? other)
                => other is null
                    ? 1
                    : _sequenceNumber != other.SequenceNumber
                        ? _sequenceNumber.CompareTo(other.SequenceNumber)
                        : EventIndex.CompareTo(other.EventIndex);

            public override bool Equals(StreamSequenceToken? other)
                => other is not null
                    && _sequenceNumber == other.SequenceNumber
                    && EventIndex == other.EventIndex;
        }

        [GenerateSerializer]
        public class TestBatchContainer : IBatchContainer
        {
            [Id(0)]
            public StreamId StreamId { get; set; }

            [Id(1)]
            public StreamSequenceToken SequenceToken { get; set; } = null!;

            [Id(2)]
            public byte[] Data { get; set; } = null!;

            public IEnumerable<Tuple<T, StreamSequenceToken>> GetEvents<T>()
            {
                throw new NotImplementedException();
            }

            public bool ImportRequestContext()
            {
                throw new NotImplementedException();
            }
        }

        private class TestCacheDataAdapter : ICacheDataAdapter
        {
            public IBatchContainer GetBatchContainer(ref CachedMessage cachedMessage)
            {
                //Deserialize payload
                int readOffset = 0;
                ArraySegment<byte> payload = SegmentBuilder.ReadNextBytes(cachedMessage.Segment, ref readOffset);

                return new TestBatchContainer
                {
                    StreamId = cachedMessage.StreamId,
                    SequenceToken = GetSequenceToken(ref cachedMessage),
                    Data = payload.ToArray()
                };
            }

            public StreamSequenceToken GetSequenceToken(ref CachedMessage cachedMessage)
            {
                return new EventSequenceTokenV2(cachedMessage.SequenceNumber);
            }

        }

        private class CachedMessageConverter
        {
            private readonly IObjectPool<FixedSizeBuffer> bufferPool;
            private readonly IEvictionStrategy evictionStrategy;
            private FixedSizeBuffer currentBuffer = null!;


            public CachedMessageConverter(IObjectPool<FixedSizeBuffer> bufferPool, IEvictionStrategy evictionStrategy)
            {
                this.bufferPool = bufferPool;
                this.evictionStrategy = evictionStrategy;
            }

            public CachedMessage ToCachedMessage(TestQueueMessage queueMessage, DateTime dequeueTimeUtc)
            {
                StreamPosition streamPosition = GetStreamPosition(queueMessage);
                return new CachedMessage
                {
                    StreamId = streamPosition.StreamId,
                    SequenceNumber = queueMessage.SequenceNumber,
                    EnqueueTimeUtc = queueMessage.EnqueueTimeUtc,
                    DequeueTimeUtc = dequeueTimeUtc,
                    Segment = SerializeMessageIntoPooledSegment(queueMessage),
                };
            }

            private StreamPosition GetStreamPosition(TestQueueMessage queueMessage)
            {
                StreamSequenceToken sequenceToken = new EventSequenceTokenV2(queueMessage.SequenceNumber);
                return new StreamPosition(queueMessage.StreamId, sequenceToken);
            }

            private ArraySegment<byte> SerializeMessageIntoPooledSegment(TestQueueMessage queueMessage)
            {
                // serialize payload
                int size = SegmentBuilder.CalculateAppendSize(queueMessage.Data);

                // get segment from current block
                ArraySegment<byte> segment;
                if (currentBuffer == null || !currentBuffer.TryGetSegment(size, out segment))
                {
                    // no block or block full, get new block and try again
                    var newBuffer = bufferPool.Allocate();
                    // if this fails with a clean block, then requested size is too big; return the
                    // unused block to the pool and fail rather than leaking a block that is never committed.
                    if (!newBuffer.TryGetSegment(size, out segment))
                    {
                        newBuffer.Dispose();
                        string errmsg = string.Format(CultureInfo.InvariantCulture,
                            "Message size is too big. MessageSize: {0}", size);
                        throw new ArgumentOutOfRangeException(nameof(queueMessage), errmsg);
                    }
                    currentBuffer = newBuffer;
                    //call EvictionStrategy's OnBlockAllocated method
                    this.evictionStrategy.OnBlockAllocated(currentBuffer);
                }
                // encode namespace, offset, partitionkey, properties and payload into segment
                int writeOffset = 0;
                SegmentBuilder.Append(segment, ref writeOffset, queueMessage.Data);
                return segment;
            }
        }

        /// <summary>
        /// Fill the cache with 2 streams.
        /// Get valid cursor to start of each stream.
        /// Walk each cursor until there is no more data on each stream.
        /// Alternate adding messages to cache and walking cursors.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void GoldenPathTest()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            RunGoldenPath(cache, converter, 111);
        }

        /// <summary>
        /// Run normal golden path test, then purge the cache, and then run another golden path test.  
        /// Goal is to make sure cache cleans up correctly when all data is purged.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void CacheDrainTest()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            int startSequenceNuber = 222;
            startSequenceNuber = RunGoldenPath(cache, converter, startSequenceNuber);
            RunGoldenPath(cache, converter, startSequenceNuber);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void EarliestAvailableCursorStartsAtOldestRetainedMessageForStream()
        {
            var (cache, converter) = CreateCache();
            var targetStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var otherStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = targetStream, SequenceNumber = 1 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = otherStream, SequenceNumber = 2 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = targetStream, SequenceNumber = 3 }, now),
            ], now);

            var result = cache.TryGetCursorAtPosition(targetStream, StreamSubscriptionStartPosition.EarliestAvailable);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;

            Assert.True(cache.TryGetNextMessage(cursor, out var first));
            Assert.Equal(1, first.SequenceToken.SequenceNumber);
            Assert.True(cache.TryGetNextMessage(cursor, out var second));
            Assert.Equal(3, second.SequenceToken.SequenceNumber);
            Assert.False(cache.TryGetNextMessage(cursor, out _));
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void GetCursorPreservesLegacyCursorBehavior()
        {
            var (cache, converter) = CreateCache();
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 1 }, now),
            ], now);

            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(1));

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(1, message.SequenceToken.SequenceNumber);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void EarliestAvailableCursorWaitsForFirstFutureMessageWhenStreamIsNotRetained()
        {
            var (cache, converter) = CreateCache();
            var targetStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var otherStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = otherStream, SequenceNumber = 100 }, now),
            ], now);
            var result = cache.TryGetCursorAtPosition(targetStream, StreamSubscriptionStartPosition.EarliestAvailable);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;

            Assert.False(cache.TryGetNextMessage(cursor, out _));

            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = otherStream, SequenceNumber = 101 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = targetStream, SequenceNumber = 1 }, now),
            ], now);

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(1, message.SequenceToken.SequenceNumber);
            Assert.False(cache.TryGetNextMessage(cursor, out _));
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void EarliestAvailableCursorCreatedOnEmptyCacheWaitsForFirstMatchingMessage()
        {
            var (cache, converter) = CreateCache();
            var targetStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var otherStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var result = cache.TryGetCursorAtPosition(targetStream, StreamSubscriptionStartPosition.EarliestAvailable);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;
            var now = DateTime.UtcNow;

            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = otherStream, SequenceNumber = 1 }, now),
            ], now);
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = targetStream, SequenceNumber = 2 }, now),
            ], now);

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(2, message.SequenceToken.SequenceNumber);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void EarliestAvailableCursorRecoversWhenInitialMessageIsPurged()
        {
            var (cache, converter) = CreateCache();
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 1 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 2 }, now),
            ], now);
            var result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.EarliestAvailable);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;

            cache.RemoveOldestMessage();

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(2, message.SequenceToken.SequenceNumber);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void EarliestAvailableWaitingCursorSurvivesAnchorPurge()
        {
            var (cache, converter) = CreateCache();
            var targetStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var otherStream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = otherStream, SequenceNumber = 100 }, now),
            ], now);
            var result = cache.TryGetCursorAtPosition(targetStream, StreamSubscriptionStartPosition.EarliestAvailable);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            cache.RemoveOldestMessage();
            Assert.False(cache.TryGetNextMessage(cursor, out _));
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = targetStream, SequenceNumber = 1 }, now),
            ], now);

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(1, message.SequenceToken.SequenceNumber);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void LatestCursorDoesNotDeliverRetainedMessage()
        {
            var (cache, converter) = CreateCache();
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 1 }, now),
            ], now);

            var result = cache.TryGetCursorAtPosition(stream, StreamSubscriptionStartPosition.Latest);
            Assert.Equal(QueueCacheCursorResultKind.Success, result.Kind);
            Assert.NotNull(result.Cursor);
            var cursor = result.Cursor;

            Assert.False(cache.TryGetNextMessage(cursor, out _));
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 2 }, now),
            ], now);
            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(2, message.SequenceToken.SequenceNumber);
        }

        /// <summary>
        /// Regression test for https://github.com/dotnet/orleans/issues/10263.
        /// A batch is encoded into pooled buffers before it is committed to the cache. When such a
        /// batch spans more than one <see cref="FixedSizeBuffer"/> while the cache is empty, the
        /// eviction strategy must not recycle a buffer that still holds in-flight (uncommitted)
        /// segments from that same batch. Previously it did: the buffer was returned to the LIFO
        /// pool, the next allocation in the same batch popped it straight back and overwrote the
        /// earlier messages from offset 0, silently corrupting their payloads (surfacing later as an
        /// ArgumentOutOfRangeException while decoding). This test writes distinct payloads and
        /// asserts every one survives a multi-buffer batch added to an empty cache.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void MultiBufferBatchFromEmptyCacheKeepsPayloadsIntact()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            const int startSequenceNumber = 42;
            // Enough messages to span several buffers within a single batch.
            const int messageCount = MessagesPerBuffer * 5;
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());

            var messages = Enumerable.Range(0, messageCount)
                .Select(i => new TestQueueMessage
                {
                    StreamId = stream,
                    SequenceNumber = startSequenceNumber + i,
                    Data = CreatePayload(i),
                })
                .ToList();

            // Encode the whole batch into pooled buffers first, then commit - the same order the real
            // EventHub/Memory/Generator caches use, and the order that triggers the corruption.
            var utcNow = DateTime.UtcNow;
            var cachedMessages = messages.Select(m => converter.ToCachedMessage(m, utcNow)).ToList();
            cache.Add(cachedMessages, utcNow);

            // Read every message back and assert its payload is exactly what we wrote.
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(startSequenceNumber));
            for (int i = 0; i < messageCount; i++)
            {
                Assert.True(cache.TryGetNextMessage(cursor, out var batch), $"Missing message at index {i}");
                var container = Assert.IsType<TestBatchContainer>(batch);
                Assert.Equal(startSequenceNumber + i, container.SequenceToken.SequenceNumber);
                Assert.Equal(CreatePayload(i), container.Data);
            }
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            static byte[] CreatePayload(int index)
            {
                var payload = new byte[MessageSize];
                // Distinct, index-dependent pattern so any cross-message overwrite is detectable.
                for (int j = 0; j < payload.Length; j++)
                {
                    payload[j] = (byte)((index + j) & 0xFF);
                }
                return payload;
            }
        }

        /// <summary>
        /// A message too large to ever fit in a pooled buffer must fail without leaking buffers. The
        /// failed allocation must return its block to the pool so repeated oversized (poison)
        /// messages reuse a single block instead of growing the retained set without bound.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void OversizedMessageDoesNotLeakBuffers()
        {
            int buffersCreated = 0;
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() =>
            {
                buffersCreated++;
                return new FixedSizeBuffer(PooledBufferSize);
            });
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            // A payload larger than a whole buffer can never be encoded into a single segment.
            var oversized = new TestQueueMessage
            {
                StreamId = stream,
                SequenceNumber = 1,
                Data = new byte[PooledBufferSize * 2],
            };

            for (int i = 0; i < 5; i++)
            {
                Assert.Throws<ArgumentOutOfRangeException>(() => converter.ToCachedMessage(oversized, DateTime.UtcNow));
            }

            // Every failed attempt returns its block to the pool, so only a single block is ever
            // created and then reused. Before the fix each attempt leaked a block (buffersCreated == 5).
            Assert.Equal(1, buffersCreated);
        }

        private static (PooledQueueCache Cache, CachedMessageConverter Converter) CreateCache()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(
                NullLogger.Instance,
                new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)),
                null,
                null)
            {
                PurgeObservable = cache,
            };
            return (cache, new CachedMessageConverter(bufferPool, evictionStrategy));
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void AvoidCacheMissNotEmptyCache()
        {
            AvoidCacheMiss(false);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void AvoidCacheMissEmptyCache()
        {
            AvoidCacheMiss(true);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void RefreshIdleCursorStartsAtProvidedTokenAfterPurge()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            // Disable purge metadata to reproduce a cursor outliving both cached data and its token metadata.
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());

            AddMessage(1);
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(1));
            Assert.True(cache.TryGetNextMessage(cursor, out _));
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            cache.RemoveOldestMessage();
            AddMessage(2);
            var newEventToken = new EventSequenceTokenV2(2);

            cache.Refresh(cursor, newEventToken);

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(newEventToken, message.SequenceToken);
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            void AddMessage(long sequenceNumber)
            {
                var now = DateTime.UtcNow;
                var message = new TestQueueMessage
                {
                    StreamId = stream,
                    SequenceNumber = sequenceNumber,
                };
                cache.Add([converter.ToCachedMessage(message, now)], now);
            }
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void RefreshDoesNotRepositionActiveCursor()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 1 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 2 }, now),
            ], now);
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(1));

            cache.Refresh(cursor, new EventSequenceTokenV2(2));

            Assert.True(cache.TryGetNextMessage(cursor, out var firstMessage));
            Assert.Equal(1, firstMessage.SequenceToken.SequenceNumber);
            Assert.True(cache.TryGetNextMessage(cursor, out var secondMessage));
            Assert.Equal(2, secondMessage.SequenceToken.SequenceNumber);
            Assert.False(cache.TryGetNextMessage(cursor, out _));
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void RefreshDoesNotRewindCursorHoldingFutureToken()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());

            // Position an unset cursor on a token that is still in the future relative to the cache.
            AddMessage(1);
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(5));

            // A refresh with an older token must not rewind the cursor behind its requested start.
            cache.Refresh(cursor, new EventSequenceTokenV2(2));

            AddMessage(2);
            AddMessage(3);
            AddMessage(4);
            AddMessage(5);

            Assert.True(cache.TryGetNextMessage(cursor, out var message));
            Assert.Equal(5, message.SequenceToken.SequenceNumber);
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            void AddMessage(long sequenceNumber)
            {
                var now = DateTime.UtcNow;
                var message = new TestQueueMessage
                {
                    StreamId = stream,
                    SequenceNumber = sequenceNumber,
                };
                cache.Add([converter.ToCachedMessage(message, now)], now);
            }
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void AvoidCacheMissMultipleStreamsActive()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null, TimeSpan.FromSeconds(30));
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var seqNumber = 123;
            var streamKey = Guid.NewGuid();
            var stream = StreamId.Create(TestStreamNamespace, streamKey);

            // Enqueue a message for our stream
            var firstSequenceNumber = EnqueueMessage(streamKey);

            // Enqueue a few other messages for other streams
            EnqueueMessage(Guid.NewGuid());
            EnqueueMessage(Guid.NewGuid());

            // Consume the first event and see that the cursor has moved to last seen event (not matching our streamIdentity)
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(firstSequenceNumber));
            Assert.True(cache.TryGetNextMessage(cursor, out var firstContainer));
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            // Remove multiple events, including the one that the cursor is currently pointing to
            cache.RemoveOldestMessage();
            cache.RemoveOldestMessage();
            cache.RemoveOldestMessage();

            // Enqueue another message for stream
            var lastSequenceNumber = EnqueueMessage(streamKey);

            // Should be able to consume the event just pushed
            Assert.True(cache.TryGetNextMessage(cursor, out var lastContainer));
            Assert.Equal(stream, lastContainer.StreamId);
            Assert.Equal(lastSequenceNumber, lastContainer.SequenceToken.SequenceNumber);

            long EnqueueMessage(Guid streamId)
            {
                var now = DateTime.UtcNow;
                var msg = new TestQueueMessage
                {
                    StreamId = StreamId.Create(TestStreamNamespace, streamId),
                    SequenceNumber = seqNumber,
                };
                cache.Add(new List<CachedMessage>() { converter.ToCachedMessage(msg, now) }, now);
                seqNumber++;
                return msg.SequenceNumber;
            }
        }

        private void AvoidCacheMiss(bool emptyCache)
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null, TimeSpan.FromSeconds(30));
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var seqNumber = 123;
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());

            // Enqueue a message for stream
            var firstSequenceNumber = EnqueueMessage(stream);

            // Consume first event
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(firstSequenceNumber));
            Assert.True(cache.TryGetNextMessage(cursor, out var firstContainer));
            Assert.Equal(stream, firstContainer.StreamId);
            Assert.Equal(firstSequenceNumber, firstContainer.SequenceToken.SequenceNumber);

            // Remove first message, that was consumed
            cache.RemoveOldestMessage();

            if (!emptyCache)
            {
                // Enqueue something not related to the stream
                // so the cache isn't empty
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
                EnqueueMessage(StreamId.Create(TestStreamNamespace, Guid.NewGuid()));
            }

            // Enqueue another message for stream
            var lastSequenceNumber = EnqueueMessage(stream);

            // Should be able to consume the event just pushed
            Assert.True(cache.TryGetNextMessage(cursor, out var lastContainer));
            Assert.Equal(stream, lastContainer.StreamId);
            Assert.Equal(lastSequenceNumber, lastContainer.SequenceToken.SequenceNumber);

            long EnqueueMessage(StreamId streamId)
            {
                var now = DateTime.UtcNow;
                var msg = new TestQueueMessage
                {
                    StreamId = streamId,
                    SequenceNumber = seqNumber,
                };
                cache.Add(new List<CachedMessage>() { converter.ToCachedMessage(msg, now) }, now);
                seqNumber++;
                return msg.SequenceNumber;
            }
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void SimpleCacheMiss()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null, TimeSpan.FromSeconds(10));
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var seqNumber = 123;
            var streamKey = Guid.NewGuid();
            var stream = StreamId.Create(TestStreamNamespace, streamKey);

            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(seqNumber));
            // Start by enqueuing a message for stream, followed bu another one destined for another one
            EnqueueMessage(streamKey);
            EnqueueMessage(Guid.NewGuid());
            // Consume the stream, should be fine
            Assert.True(cache.TryGetNextMessage(cursor, out _));
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            // Enqueue a new batch
            // First and last messages destined for stream, following messages
            // destined for other streams
            EnqueueMessage(streamKey);
            for (var idx = 0; idx < 20; idx++)
            {
                EnqueueMessage(Guid.NewGuid());
            }

            // Remove first three messages from the cache
            cache.RemoveOldestMessage(); // Destined for stream, consumed
            cache.RemoveOldestMessage(); // Not destined for stream
            cache.RemoveOldestMessage(); // Destined for stream, not consumed

            // Enqueue a new message for stream
            EnqueueMessage(streamKey);

            var result = cache.TryGetNextMessageWithResult(cursor, out _);
            Assert.Equal(QueueCacheCursorMoveResultKind.CacheMiss, result.Kind);
            var cacheMiss = Assert.NotNull(result.CacheMiss);
            Assert.NotNull(cacheMiss.Requested);
            Assert.NotNull(cacheMiss.Low);
            Assert.NotNull(cacheMiss.High);

            // Preserve the legacy API behavior for existing cache implementations.
            Assert.Throws<QueueCacheMissException>(() => cache.TryGetNextMessage(cursor, out _));

            long EnqueueMessage(Guid streamId)
            {
                var now = DateTime.UtcNow;
                var msg = new TestQueueMessage
                {
                    StreamId = StreamId.Create(TestStreamNamespace, streamId),
                    SequenceNumber = seqNumber,
                };
                cache.Add(new List<CachedMessage>() { converter.ToCachedMessage(msg, now) }, now);
                seqNumber++;
                return msg.SequenceNumber;
            }
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void TryGetCursorReportsCacheMiss()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null, TimeSpan.FromSeconds(10));
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);
            var streamId = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            var message = new TestQueueMessage
            {
                StreamId = streamId,
                SequenceNumber = 2,
            };
            cache.Add([converter.ToCachedMessage(message, now)], now);

            var requestedToken = new EventSequenceTokenV2(1);
            var result = cache.TryGetCursor(streamId, requestedToken);

            Assert.Equal(QueueCacheCursorResultKind.CacheMiss, result.Kind);
            Assert.Null(result.Cursor);
            var cacheMiss = Assert.NotNull(result.CacheMiss);
            Assert.Same(requestedToken, cacheMiss.RequestedToken);
            Assert.Equal(message.SequenceNumber, cacheMiss.LowToken!.SequenceNumber);
            Assert.Equal(message.SequenceNumber, cacheMiss.HighToken!.SequenceNumber);
            Assert.Equal(requestedToken.ToString(), cacheMiss.Requested);
            var exception = Assert.Throws<QueueCacheMissException>(() => cache.GetCursor(streamId, requestedToken));
            Assert.Equal(cacheMiss.Requested, exception.Requested);
            Assert.Equal(cacheMiss.Low, exception.Low);
            Assert.Equal(cacheMiss.High, exception.High);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void TryGetCursorPreservesCacheMissWhenCacheMutatesAfterPreflight()
        {
            var (cache, converter) = CreateCache();
            var streamId = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;
            cache.Add(
            [
                converter.ToCachedMessage(new TestQueueMessage { StreamId = streamId, SequenceNumber = 1 }, now),
                converter.ToCachedMessage(new TestQueueMessage { StreamId = streamId, SequenceNumber = 2 }, now),
            ], now);
            var requestedToken = new MutatingSequenceToken(1, 3, cache.RemoveOldestMessage);

            var result = cache.TryGetCursor(streamId, requestedToken);

            Assert.Equal(QueueCacheCursorResultKind.CacheMiss, result.Kind);
            Assert.Null(result.Cursor);
            var cacheMiss = Assert.NotNull(result.CacheMiss);
            Assert.Same(requestedToken, cacheMiss.RequestedToken);
            Assert.Equal(2, cacheMiss.LowToken!.SequenceNumber);
            Assert.Equal(2, cacheMiss.HighToken!.SequenceNumber);
        }

        /// <summary>
        /// Sequence number gaps can exceed int.MaxValue: MemoryStreamQueueGrain seeds its counter
        /// with DateTime.UtcNow.Ticks on every activation, so a queue grain deactivation moves the
        /// numbering far ahead in a single step. Compare must not truncate the difference to 32 bits.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void CompareHandlesSequenceNumberGapsLargerThanIntMaxValue()
        {
            // Gaps chosen so that the truncated 32 bit difference has the wrong sign or is zero.
            var olderMessage = new CachedMessage { SequenceNumber = 100 };
            Assert.True(olderMessage.Compare(new EventSequenceTokenV2(100L + int.MaxValue + 2)) < 0);
            Assert.True(olderMessage.Compare(new EventSequenceTokenV2(100 + (1L << 32))) < 0);

            var newerMessage = new CachedMessage { SequenceNumber = 100L + int.MaxValue + 2 };
            Assert.True(newerMessage.Compare(new EventSequenceTokenV2(100)) > 0);

            // Equal sequence numbers still compare by event index.
            var message = new CachedMessage { SequenceNumber = 100, EventIndex = 1 };
            Assert.True(message.Compare(new EventSequenceTokenV2(100, 0)) > 0);
            Assert.True(message.Compare(new EventSequenceTokenV2(100, 2)) < 0);
            Assert.Equal(0, message.Compare(new EventSequenceTokenV2(100, 1)));
        }

        /// <summary>
        /// An idle cursor must see messages published after a sequence number jump larger than
        /// int.MaxValue (e.g. the queue grain was deactivated and re-seeded its counter from
        /// DateTime.UtcNow.Ticks). With an overflowing compare the new message looks older than
        /// the cursor and delivery silently stalls.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void IdleCursorContinuesAfterLargeSequenceNumberJump()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            const long firstEpochSequenceNumber = 1000;
            // Larger than int.MaxValue, chosen so the truncated 32 bit difference flips sign.
            const long secondEpochSequenceNumber = firstEpochSequenceNumber + 5 + (3L << 30);

            // Add messages from the first epoch and consume them all, leaving the cursor idle.
            for (var i = 0; i < 5; i++)
            {
                EnqueueMessage(firstEpochSequenceNumber + i);
            }
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(firstEpochSequenceNumber));
            for (var i = 0; i < 5; i++)
            {
                Assert.True(cache.TryGetNextMessage(cursor, out _));
            }
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            // The queue grain is reactivated and its numbering jumps far ahead of the previous epoch.
            EnqueueMessage(secondEpochSequenceNumber);

            // The idle cursor should pick up the new message.
            Assert.True(cache.TryGetNextMessage(cursor, out var container));
            Assert.Equal(secondEpochSequenceNumber, container.SequenceToken.SequenceNumber);

            void EnqueueMessage(long sequenceNumber)
            {
                var now = DateTime.UtcNow;
                var msg = new TestQueueMessage
                {
                    StreamId = stream,
                    SequenceNumber = sequenceNumber,
                };
                cache.Add(new List<CachedMessage>() { converter.ToCachedMessage(msg, now) }, now);
            }
        }

        /// <summary>
        /// A cursor placed at a token that sits after a sequence number jump larger than int.MaxValue
        /// must start at that token. With an overflowing compare the token looks older than the oldest
        /// cached message; because purge metadata exists, the cursor is then silently rewound to the
        /// oldest cached message and the entire cache is re-delivered.
        /// </summary>
        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void CursorNotRewoundToOldestMessageAfterLargeSequenceNumberJump()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null, TimeSpan.FromSeconds(30));
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, new TimePurgePredicate(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(1)), null, null);
            evictionStrategy.PurgeObservable = cache;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            const long firstEpochSequenceNumber = 1000;
            // Larger than int.MaxValue, chosen so the truncated 32 bit difference flips sign.
            const long secondEpochSequenceNumber = firstEpochSequenceNumber + 1 + int.MaxValue + 3L;

            // Add messages from the first epoch.
            for (var i = 0; i < 5; i++)
            {
                EnqueueMessage(firstEpochSequenceNumber + i);
            }

            // Evict the oldest message so that purge metadata is recorded for the stream.
            cache.RemoveOldestMessage();

            // The queue grain is reactivated and its numbering jumps far ahead of the previous epoch.
            EnqueueMessage(secondEpochSequenceNumber);

            // A cursor for the new message must deliver that message only, not the whole cache.
            var cursor = cache.GetCursor(stream, new EventSequenceTokenV2(secondEpochSequenceNumber));
            Assert.True(cache.TryGetNextMessage(cursor, out var container));
            Assert.Equal(secondEpochSequenceNumber, container.SequenceToken.SequenceNumber);
            Assert.False(cache.TryGetNextMessage(cursor, out _));

            void EnqueueMessage(long sequenceNumber)
            {
                var now = DateTime.UtcNow;
                var msg = new TestQueueMessage
                {
                    StreamId = stream,
                    SequenceNumber = sequenceNumber,
                };
                cache.Add(new List<CachedMessage>() { converter.ToCachedMessage(msg, now) }, now);
            }
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void RegistrationPin_BlocksPurgeAtPinAndResumesAfterOutOfOrderDisposal()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var predicate = new ToggleableTimePurgePredicate();
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, predicate, null, null)
            {
                PurgeObservable = cache,
            };
            CachedMessage? lastPurged = null;
            evictionStrategy.OnPurged = (purged, _) => lastPurged = purged;
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);

            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;

            // Pinning an empty cache pins the next added position and disposes cleanly.
            var emptyPinResult = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(1));
            Assert.Equal(QueueCacheCursorResultKind.Success, emptyPinResult.Kind);
            emptyPinResult.Cursor!.Dispose();
            emptyPinResult.Cursor.Dispose();

            for (long seq = 0; seq < 5; seq++)
            {
                var msg = new TestQueueMessage { StreamId = stream, SequenceNumber = seq };
                cache.Add([converter.ToCachedMessage(msg, now)], now);
            }

            var pin1Result = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(2));
            var pin2Result = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(3));
            Assert.Equal(QueueCacheCursorResultKind.Success, pin1Result.Kind);
            Assert.Equal(QueueCacheCursorResultKind.Success, pin2Result.Kind);
            var pin1 = pin1Result.Cursor!;
            var pin2 = pin2Result.Cursor!;

            // Before eviction threshold, purge does nothing and backpressure is not engaged.
            evictionStrategy.PerformPurge(now);
            Assert.Equal(5, cache.ItemCount);
            Assert.False(cache.IsEvictionBlockedByPin);
            Assert.Null(lastPurged);

            // Once eviction threshold is crossed, older unpinned messages (0, 1) purge and eviction stops at pin1 (2).
            predicate.ShouldPurge = true;
            evictionStrategy.PerformPurge(now);
            Assert.Equal(3, cache.ItemCount);
            Assert.Equal(1, lastPurged!.Value.SequenceNumber);
            Assert.Equal(2, cache.Oldest!.Value.SequenceNumber);
            Assert.True(cache.IsOldestMessagePinned);
            Assert.True(cache.IsEvictionBlockedByPin);

            // Releasing the newer pin2 does not unblock pin1 at position 2.
            pin2.Dispose();
            Assert.True(cache.IsOldestMessagePinned);
            Assert.True(cache.IsEvictionBlockedByPin);

            // Releasing pin1 immediately clears backpressure and lets the next purge drain the rest.
            pin1.Dispose();
            pin1.Dispose(); // Idempotent disposal.
            Assert.False(cache.IsOldestMessagePinned);
            Assert.False(cache.IsEvictionBlockedByPin);

            evictionStrategy.PerformPurge(now);
            Assert.Equal(0, cache.ItemCount);
            Assert.Equal(4, lastPurged.Value.SequenceNumber);
            Assert.False(cache.IsEvictionBlockedByPin);
        }

        [Fact, TestCategory("BVT"), TestCategory("Streaming")]
        public void RegistrationPin_PrunesDisposedPinsImmediatelyAcrossOverlappingRegistrations()
        {
            var bufferPool = new ObjectPool<FixedSizeBuffer>(() => new FixedSizeBuffer(PooledBufferSize));
            var dataAdapter = new TestCacheDataAdapter();
            var cache = new PooledQueueCache(dataAdapter, NullLogger.Instance, null, null);
            var predicate = new ToggleableTimePurgePredicate();
            var evictionStrategy = new ChronologicalEvictionStrategy(NullLogger.Instance, predicate, null, null)
            {
                PurgeObservable = cache,
            };
            var converter = new CachedMessageConverter(bufferPool, evictionStrategy);
            var stream = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var now = DateTime.UtcNow;

            // Continuously overlapping registrations without purging must not accumulate disposed pin entries.
            cache.Add([converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = 0 }, now)], now);
            var activePin = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(0)).Cursor!;
            for (long seq = 1; seq <= 200; seq++)
            {
                cache.Add([converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = seq }, now)], now);
                var nextPin = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(seq)).Cursor!;
                activePin.Dispose();
                activePin = nextPin;
                Assert.Equal(1, cache.RegistrationPinEntryCount);
            }

            // Completed newer registrations behind a long-blocked oldest pin must also be removed immediately.
            for (long seq = 201; seq <= 400; seq++)
            {
                cache.Add([converter.ToCachedMessage(new TestQueueMessage { StreamId = stream, SequenceNumber = seq }, now)], now);
                using var transientPin = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(seq)).Cursor!;
                Assert.Equal(2, cache.RegistrationPinEntryCount);
            }

            Assert.Equal(1, cache.RegistrationPinEntryCount);

            // Duplicate pins on the same position remain active until every handle is disposed.
            var duplicatePin = cache.TryAcquireRegistrationPin(stream, new EventSequenceTokenV2(200)).Cursor!;
            Assert.Equal(1, cache.RegistrationPinEntryCount);
            activePin.Dispose();
            Assert.Equal(1, cache.RegistrationPinEntryCount);
            duplicatePin.Dispose();
            Assert.Equal(0, cache.RegistrationPinEntryCount);
        }

        private sealed class ToggleableTimePurgePredicate()
            : TimePurgePredicate(TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(10))
        {
            public bool ShouldPurge { get; set; }

            public override bool ShouldPurgeFromTime(TimeSpan timeInCache, TimeSpan relativeAge) => ShouldPurge;
        }

        private int RunGoldenPath(PooledQueueCache cache, CachedMessageConverter converter, int startOfCache)
        {
            int sequenceNumber = startOfCache;
            IBatchContainer? batch;

            var stream1 = StreamId.Create(TestStreamNamespace, Guid.NewGuid());
            var stream2 = StreamId.Create(TestStreamNamespace, Guid.NewGuid());

            // now add messages into cache newer than cursor
            // Adding enough to fill the pool
            List<TestQueueMessage> messages = Enumerable.Range(0, MessagesPerBuffer * PooledBufferCount)
                .Select(i => new TestQueueMessage
                {
                    StreamId = i % 2 == 0 ? stream1 : stream2,
                    SequenceNumber = sequenceNumber + i
                })
                .ToList();
            DateTime utcNow = DateTime.UtcNow;
            List<CachedMessage> cachedMessages = messages
                .Select(m => converter.ToCachedMessage(m, utcNow))
                .ToList();
            cache.Add(cachedMessages, utcNow);
            sequenceNumber += MessagesPerBuffer * PooledBufferCount;

            // get cursor for stream1, walk all the events in the stream using the cursor
            object stream1Cursor = cache.GetCursor(stream1, new EventSequenceTokenV2(startOfCache));
            int stream1EventCount = 0;
            while (cache.TryGetNextMessage(stream1Cursor, out batch))
            {
                Assert.NotNull(stream1Cursor);
                Assert.NotNull(batch);
                Assert.Equal(stream1, batch.StreamId);
                Assert.NotNull(batch.SequenceToken);
                stream1EventCount++;
            }
            Assert.Equal((sequenceNumber - startOfCache) / 2, stream1EventCount);

            // get cursor for stream2, walk all the events in the stream using the cursor
            object stream2Cursor = cache.GetCursor(stream2, new EventSequenceTokenV2(startOfCache));
            int stream2EventCount = 0;
            while (cache.TryGetNextMessage(stream2Cursor, out batch))
            {
                Assert.NotNull(stream2Cursor);
                Assert.NotNull(batch);
                Assert.Equal(stream2, batch.StreamId);
                Assert.NotNull(batch.SequenceToken);
                stream2EventCount++;
            }
            Assert.Equal((sequenceNumber - startOfCache) / 2, stream2EventCount);

            // Add a blocks worth of events to the cache, then walk each cursor.  Do this enough times to fill the cache twice.
            for (int j = 0; j < PooledBufferCount * 2; j++)
            {
                List<TestQueueMessage> moreMessages = Enumerable.Range(0, MessagesPerBuffer)
                .Select(i => new TestQueueMessage
                {
                    StreamId = i % 2 == 0 ? stream1 : stream2,
                    SequenceNumber = sequenceNumber + i
                })
                .ToList();
                utcNow = DateTime.UtcNow;
                List<CachedMessage> moreCachedMessages = moreMessages
                    .Select(m => converter.ToCachedMessage(m, utcNow))
                    .ToList();
                cache.Add(moreCachedMessages, utcNow);
                sequenceNumber += MessagesPerBuffer;

                // walk all the events in the stream using the cursor
                while (cache.TryGetNextMessage(stream1Cursor, out batch))
                {
                    Assert.NotNull(stream1Cursor);
                    Assert.NotNull(batch);
                    Assert.Equal(stream1, batch.StreamId);
                    Assert.NotNull(batch.SequenceToken);
                    stream1EventCount++;
                }
                Assert.Equal((sequenceNumber - startOfCache) / 2, stream1EventCount);

                // walk all the events in the stream using the cursor
                while (cache.TryGetNextMessage(stream2Cursor, out batch))
                {
                    Assert.NotNull(stream2Cursor);
                    Assert.NotNull(batch);
                    Assert.Equal(stream2, batch.StreamId);
                    Assert.NotNull(batch.SequenceToken);
                    stream2EventCount++;
                }
                Assert.Equal((sequenceNumber - startOfCache) / 2, stream2EventCount);
            }
            return sequenceNumber;
        }
    }
}

#pragma warning restore CS0618
