using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Streams;

namespace Orleans.Providers.Streams.Common
{
    internal class CacheBucket
    {
        // For backpressure detection we maintain a histogram of 10 buckets.
        // Every bucket records how many items are in the cache in that bucket
        // and how many cursors are poinmting to an item in that bucket.
        // We update the NumCurrentItems when we add and remove cache item (potentially opening or removing a bucket)
        // We update NumCurrentCursors every time we move a cursor
        // If the first (most outdated bucket) has at least one cursor pointing to it, we say we are under back pressure (in a full cache).
        internal int NumCurrentItems { get; private set; }
        internal int NumCurrentCursors { get; private set; }

        internal void UpdateNumItems(int val)
        {
            NumCurrentItems = NumCurrentItems + val;
        }
        internal void UpdateNumCursors(int val)
        {
            NumCurrentCursors = NumCurrentCursors + val;
        }
    }

    internal class SimpleQueueCacheItem
    {
        internal IBatchContainer Batch = null!; // Always set via object initializer immediately after construction.
        internal bool DeliveryFailure;
        internal StreamSequenceToken SequenceToken = null!; // Always set via object initializer immediately after construction.
        internal CacheBucket CacheBucket = null!; // Always set via object initializer immediately after construction.
    }

    /// <summary>
    /// A queue cache that keeps items in memory.
    /// </summary>
    public partial class SimpleQueueCache : IQueueCache, IQueueCacheRegistrationPinning
    {
        private readonly LinkedList<SimpleQueueCacheItem> cachedMessages;
        private readonly int maxCacheSize;
        private readonly ILogger logger;
        private readonly List<CacheBucket> cacheCursorHistogram; // for backpressure detection
        private readonly Func<SimpleQueueCache, StreamId, SimpleQueueCacheCursor>? cursorFactory;
        private const int NUM_CACHE_HISTOGRAM_BUCKETS = 10;
        private readonly int CACHE_HISTOGRAM_MAX_BUCKET_SIZE;

        /// <summary>
        /// Gets the number of items in the cache.
        /// </summary>
        public int Size => cachedMessages.Count;

        /// <inheritdoc />
        public int GetMaxAddCount()
        {
            return CACHE_HISTOGRAM_MAX_BUCKET_SIZE;
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="SimpleQueueCache"/> class.
        /// </summary>
        /// <param name="cacheSize">Size of the cache.</param>
        /// <param name="logger">The logger.</param>
        public SimpleQueueCache(int cacheSize, ILogger logger)
            : this(cacheSize, logger, cursorFactory: null)
        {
        }

        // Allows tests to observe cursor ownership without exposing a public factory hook.
        internal SimpleQueueCache(
            int cacheSize,
            ILogger logger,
            Func<SimpleQueueCache, StreamId, SimpleQueueCacheCursor>? cursorFactory)
        {
            cachedMessages = new LinkedList<SimpleQueueCacheItem>();
            maxCacheSize = cacheSize;

            this.logger = logger;
            this.cursorFactory = cursorFactory;
            cacheCursorHistogram = new List<CacheBucket>();
            CACHE_HISTOGRAM_MAX_BUCKET_SIZE = Math.Max(cacheSize / NUM_CACHE_HISTOGRAM_BUCKETS, 1); // we have 10 buckets
        }

        /// <inheritdoc />
        public virtual bool IsUnderPressure()
        {
            // Small caches can fill before all ten buckets are in use.
            return cacheCursorHistogram.Count >= NUM_CACHE_HISTOGRAM_BUCKETS || Size >= maxCacheSize;
        }


        /// <inheritdoc />
        public virtual bool TryPurgeFromCache([MaybeNullWhen(false)] out IList<IBatchContainer> purgedItems)
        {
            purgedItems = null;
            if (cachedMessages.Count == 0) return false; // empty cache
            if (cacheCursorHistogram.Count == 0) return false;  // no cursors yet - zero consumers basically yet.
            if (cacheCursorHistogram[0].NumCurrentCursors > 0) return false; // consumers are still active in the oldest bucket - fast path

            var allItems = new List<IBatchContainer>();
            while (cacheCursorHistogram.Count > 0 && cacheCursorHistogram[0].NumCurrentCursors == 0)
            {
                List<IBatchContainer> items = DrainBucket(cacheCursorHistogram[0]);
                allItems.AddRange(items);
                cacheCursorHistogram.RemoveAt(0); // remove the last bucket
            }
            purgedItems = allItems;

            LogDebugTryPurgeFromCache(allItems.Count);

            return true;
        }

        private List<IBatchContainer> DrainBucket(CacheBucket bucket)
        {
            var itemsToRelease = new List<IBatchContainer>(bucket.NumCurrentItems);
            // walk all items in the cache starting from last
            // and remove from the cache the oness that reside in the given bucket until we jump to a next bucket
            while (bucket.NumCurrentItems > 0)
            {
                SimpleQueueCacheItem item = cachedMessages.Last!.Value; // bucket.NumCurrentItems > 0 implies the list is non-empty.
                if (item.CacheBucket.Equals(bucket))
                {
                    if (!item.DeliveryFailure)
                    {
                        itemsToRelease.Add(item.Batch);
                    }
                    bucket.UpdateNumItems(-1);
                    cachedMessages.RemoveLast();
                }
                else
                {
                    // this item already points into the next bucket, so stop.
                    break;
                }
            }
            return itemsToRelease;
        }

        /// <inheritdoc />
        public virtual void AddToCache(IList<IBatchContainer> msgs)
        {
            if (msgs == null) throw new ArgumentNullException(nameof(msgs));

            LogDebugAddToCache(msgs.Count);
            foreach (var message in msgs)
            {
                Add(message, message.SequenceToken);
            }
        }

        /// <inheritdoc />
        /// <exception cref="QueueCacheMissException">
        /// The requested token is older than the messages retained by the cache.
        /// </exception>
        [Obsolete("Use IQueueCache.TryGetCacheCursor instead.")]
        public virtual IQueueCacheCursor GetCacheCursor(StreamId streamId, StreamSequenceToken? token)
        {
            if (TryGetCacheMiss(token, out var cacheMiss))
            {
                throw cacheMiss.ToException();
            }

            SimpleQueueCacheCursor? cursor = CreateCursor(streamId);
            try
            {
                if (InitializeCursor(cursor, token) is { } racedCacheMiss)
                {
                    throw racedCacheMiss.ToException();
                }

                var result = cursor;
                cursor = null;
                return result;
            }
            finally
            {
                cursor?.Dispose();
            }
        }

        // Derived caches can override cursor, eviction, and backpressure behavior independently.
        bool IQueueCacheRegistrationPinning.SupportsRegistrationPinning => GetType() == typeof(SimpleQueueCache);

        QueueCacheCursorResult<IDisposable> IQueueCacheRegistrationPinning.TryAcquireRegistrationPin(
            StreamId streamId,
            StreamSequenceToken token)
        {
            var result = ((IQueueCache)this).TryGetCacheCursor(streamId, token);
            return result.Kind switch
            {
                QueueCacheCursorResultKind.Success => QueueCacheCursorResult<IDisposable>.FromCursor(result.Cursor!),
                QueueCacheCursorResultKind.CacheMiss => QueueCacheCursorResult<IDisposable>.FromCacheMiss(result.CacheMiss!.Value),
                QueueCacheCursorResultKind.NotSupported => QueueCacheCursorResult<IDisposable>.NotSupported,
                _ => throw new InvalidOperationException("The cursor result is not initialized."),
            };
        }

        QueueCacheCursorResult<IQueueCacheCursor> IQueueCache.TryGetCacheCursor(
            StreamId streamId,
            StreamSequenceToken? token)
        {
            if (GetType() != typeof(SimpleQueueCache))
            {
                try
                {
#pragma warning disable CS0618 // Required for compatibility with derived caches which override the legacy method.
                    return QueueCacheCursorResult<IQueueCacheCursor>.FromCursor(GetCacheCursor(streamId, token));
#pragma warning restore CS0618
                }
                catch (QueueCacheMissException exception)
                {
                    return QueueCacheCursorResult<IQueueCacheCursor>.FromCacheMiss(
                        new(exception.Requested, exception.Low, exception.High));
                }
            }

            if (TryGetCacheMiss(token, out var cacheMiss))
            {
                return QueueCacheCursorResult<IQueueCacheCursor>.FromCacheMiss(cacheMiss);
            }

            SimpleQueueCacheCursor? cursor = CreateCursor(streamId);
            try
            {
                if (InitializeCursor(cursor, token) is { } racedCacheMiss)
                {
                    return QueueCacheCursorResult<IQueueCacheCursor>.FromCacheMiss(racedCacheMiss);
                }

                var result = QueueCacheCursorResult<IQueueCacheCursor>.FromCursor(cursor);
                cursor = null;
                return result;
            }
            finally
            {
                cursor?.Dispose();
            }
        }

        QueueCacheCursorResult<IQueueCacheCursor> IQueueCache.TryGetCacheCursorAtPosition(
            StreamId streamId,
            StreamSubscriptionStartPosition startPosition)
        {
            if (startPosition == StreamSubscriptionStartPosition.Latest)
            {
                var result = ((IQueueCache)this).TryGetCacheCursor(streamId, null);
                if (result.Kind != QueueCacheCursorResultKind.Success)
                {
                    return result;
                }

                var latestCursor = result.Cursor!;
                var retainCursor = false;
                try
                {
                    var moveResult = latestCursor.MoveNextWithResult();
                    if (moveResult.CacheMiss is { } cacheMiss)
                    {
                        return QueueCacheCursorResult<IQueueCacheCursor>.FromCacheMiss(cacheMiss);
                    }

                    if (moveResult.Kind is not QueueCacheCursorMoveResultKind.Success and not QueueCacheCursorMoveResultKind.NoData)
                    {
                        throw new InvalidOperationException("The cursor move result is not initialized.");
                    }

                    retainCursor = true;
                    return result;
                }
                finally
                {
                    if (!retainCursor)
                    {
                        latestCursor.Dispose();
                    }
                }
            }

            if (startPosition != StreamSubscriptionStartPosition.EarliestAvailable)
            {
                throw new ArgumentOutOfRangeException(nameof(startPosition), startPosition, "The subscription start position is not defined.");
            }

            SimpleQueueCacheCursor? cursor = CreateCursor(streamId);
            try
            {
                InitializeCursorAtEarliestAvailable(cursor);
                var result = QueueCacheCursorResult<IQueueCacheCursor>.FromCursor(cursor);
                cursor = null;
                return result;
            }
            finally
            {
                cursor?.Dispose();
            }
        }

        private SimpleQueueCacheCursor CreateCursor(StreamId streamId)
            => cursorFactory is { } factory ? factory(this, streamId) : new(this, streamId, logger);

        private void InitializeCursorAtEarliestAvailable(SimpleQueueCacheCursor cursor)
        {
            for (var node = cachedMessages.Last; node is not null; node = node.Previous)
            {
                if (cursor.IsInStream(node.Value.Batch))
                {
                    cursor.WaitingForEarliestAvailable = false;
                    SetCursor(cursor, node);
                    return;
                }
            }

            UnsetCursor(cursor, null);
            cursor.WaitingForEarliestAvailable = true;
        }

        internal QueueCacheMissInfo? InitializeCursor(SimpleQueueCacheCursor cursor, StreamSequenceToken? sequenceToken)
        {
            LogDebugInitializeCursor(cursor, sequenceToken);

            // Nothing in cache, unset token, and wait for more data.
            if (cachedMessages.Count == 0)
            {
                UnsetCursor(cursor, sequenceToken);
                return null;
            }

            // if no token is provided, set token to item at end of cache
            sequenceToken = sequenceToken ?? cachedMessages.First?.Value?.SequenceToken!; // cachedMessages.Count > 0 here (checked above), so First/Value/SequenceToken are guaranteed non-null.

            // If sequenceToken is too new to be in cache, unset token, and wait for more data.
            if (EventSequenceTokenCompatibility.Compare(sequenceToken, cachedMessages.First!.Value.SequenceToken) > 0) // cachedMessages.Count > 0 here (checked above), so First is guaranteed non-null.
            {
                UnsetCursor(cursor, sequenceToken);
                return null;
            }

            LinkedListNode<SimpleQueueCacheItem> lastMessage = cachedMessages.Last!; // cachedMessages.Count > 0 here (checked above), so Last is guaranteed non-null.
            // Check to see if offset is too old to be in cache
            if (EventSequenceTokenCompatibility.Compare(sequenceToken, lastMessage.Value.SequenceToken) < 0)
            {
                return CreateCacheMissInfo(sequenceToken);
            }

            // Now the requested sequenceToken is set and is also within the limits of the cache.

            // Find first message at or below offset
            // Events are ordered from newest to oldest, so iterate from start of list until we hit a node at a previous offset, or the end.
            LinkedListNode<SimpleQueueCacheItem>? node = cachedMessages.First;
            while (node != null && EventSequenceTokenCompatibility.Compare(node.Value.SequenceToken, sequenceToken) > 0)
            {
                // did we get to the end?
                if (node.Next == null) // node is the last message
                    break;

                // if sequenceId is between the two, take the higher
                if (EventSequenceTokenCompatibility.Compare(node.Next.Value.SequenceToken, sequenceToken) < 0)
                    break;

                node = node.Next;
            }

            // return cursor from start.
            SetCursor(cursor, node!); // Guaranteed non-null: node starts as First (non-null since Count > 0) and is only ever reassigned to node.Next after a non-null check.
            return null;
        }

        internal void RefreshCursor(SimpleQueueCacheCursor cursor, StreamSequenceToken? sequenceToken)
        {
            LogDebugRefreshCursor(cursor, sequenceToken);

            // set if unset
            if (!cursor.IsSet)
            {
                if (cursor.WaitingForEarliestAvailable)
                {
                    InitializeCursorAtEarliestAvailable(cursor);
                    return;
                }

                var token = cursor.SequenceToken ?? sequenceToken;
                if (InitializeCursor(cursor, token) is { } cacheMiss)
                {
                    throw cacheMiss.ToException();
                }
            }
        }

        private bool TryGetCacheMiss(StreamSequenceToken? sequenceToken, out QueueCacheMissInfo cacheMiss)
        {
            if (sequenceToken is null
                || cachedMessages.Count == 0
                || EventSequenceTokenCompatibility.Compare(sequenceToken, cachedMessages.Last!.Value.SequenceToken) >= 0)
            {
                cacheMiss = default;
                return false;
            }

            cacheMiss = CreateCacheMissInfo(sequenceToken);
            return true;
        }

        private QueueCacheMissInfo CreateCacheMissInfo(StreamSequenceToken requestedToken)
            => new(requestedToken, cachedMessages.Last!.Value.SequenceToken, cachedMessages.First!.Value.SequenceToken);

        /// <summary>
        /// Acquires the next message in the cache at the provided cursor
        /// </summary>
        /// <param name="cursor"></param>
        /// <param name="batch"></param>
        /// <returns></returns>
        internal bool TryGetNextMessage(SimpleQueueCacheCursor cursor, out IBatchContainer? batch)
        {
            LogDebugTryGetNextMessage(cursor);

            batch = null;
            if (!cursor.IsSet) return false;

            // If we are at the end of the cache unset cursor and move offset one forward
            if (cursor.Element == cachedMessages.First)
            {
                UnsetCursor(cursor, null);
            }
            else // Advance to next:
            {
                AdvanceCursor(cursor, cursor.Element!.Previous!); // cursor.IsSet is true, so Element is non-null; Element != First, so it has a Previous node.
            }

            batch = cursor.Element?.Value.Batch;
            return (batch != null);
        }

        private void AdvanceCursor(SimpleQueueCacheCursor cursor, LinkedListNode<SimpleQueueCacheItem> item)
        {
            LogDebugUpdateCursor(cursor, item.Value.Batch);

            cursor.Element!.Value.CacheBucket.UpdateNumCursors(-1); // remove from prev bucket; cursor.Element is non-null here (see caller).
            cursor.Set(item);
            cursor.Element!.Value.CacheBucket.UpdateNumCursors(1);  // add to next bucket
        }

        internal void SetCursor(SimpleQueueCacheCursor cursor, LinkedListNode<SimpleQueueCacheItem> item)
        {
            LogDebugSetCursor(cursor, item.Value.Batch);

            cursor.Set(item);
            cursor.Element!.Value.CacheBucket.UpdateNumCursors(1);  // add to next bucket; cursor.Set(item) above guarantees Element is non-null.
        }

        internal void UnsetCursor(SimpleQueueCacheCursor cursor, StreamSequenceToken? token)
        {
            LogDebugUnsetCursor(cursor);

            if (cursor.IsSet)
            {
                cursor.Element!.Value.CacheBucket.UpdateNumCursors(-1); // cursor.IsSet is true, so Element is non-null.
            }
            cursor.UnSet(token);
        }

        private void Add(IBatchContainer batch, StreamSequenceToken sequenceToken)
        {
            if (batch == null) throw new ArgumentNullException(nameof(batch));
            // this should never happen, but just in case
            if (Size >= maxCacheSize) throw new CacheFullException();

            CacheBucket cacheBucket;
            if (cacheCursorHistogram.Count == 0)
            {
                cacheBucket = new CacheBucket();
                cacheCursorHistogram.Add(cacheBucket);
            }
            else
            {
                cacheBucket = cacheCursorHistogram[cacheCursorHistogram.Count - 1]; // last one
            }

            if (cacheBucket.NumCurrentItems == CACHE_HISTOGRAM_MAX_BUCKET_SIZE) // last bucket is full, open a new one
            {
                cacheBucket = new CacheBucket();
                cacheCursorHistogram.Add(cacheBucket);
            }

            // Add message to linked list
            var item = new SimpleQueueCacheItem
            {
                Batch = batch,
                SequenceToken = sequenceToken,
                CacheBucket = cacheBucket
            };

            cachedMessages.AddFirst(new LinkedListNode<SimpleQueueCacheItem>(item));
            cacheBucket.UpdateNumItems(1);
        }

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "TryPurgeFromCache: purged {PurgedItemsCount} items from cache."
        )]
        private partial void LogDebugTryPurgeFromCache(int purgedItemsCount);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "AddToCache: added {ItemCount} items to cache."
        )]
        private partial void LogDebugAddToCache(int itemCount);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "InitializeCursor: {Cursor} to sequenceToken {SequenceToken}"
        )]
        private partial void LogDebugInitializeCursor(SimpleQueueCacheCursor cursor, StreamSequenceToken? sequenceToken);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "RefreshCursor: {RefreshCursor} to sequenceToken {SequenceToken}"
        )]
        private partial void LogDebugRefreshCursor(SimpleQueueCacheCursor refreshCursor, StreamSequenceToken? sequenceToken);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "TryGetNextMessage: {Cursor}"
        )]
        private partial void LogDebugTryGetNextMessage(SimpleQueueCacheCursor cursor);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "UpdateCursor: {Cursor} to item {Item}"
        )]
        private partial void LogDebugUpdateCursor(SimpleQueueCacheCursor cursor, IBatchContainer item);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "SetCursor: {Cursor} to item {Item}"
        )]
        private partial void LogDebugSetCursor(SimpleQueueCacheCursor cursor, IBatchContainer item);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "UnsetCursor: {Cursor}"
        )]
        private partial void LogDebugUnsetCursor(SimpleQueueCacheCursor cursor);
    }
}
