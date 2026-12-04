
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;
using Orleans.Streams;

namespace Orleans.Providers.Streams.Common
{
    /// <summary>
    /// The PooledQueueCache is a cache that is intended to serve as a message cache in an IQueueCache.
    /// It is capable of storing large numbers of messages (gigs worth of messages) for extended periods
    ///   of time (minutes to indefinite), while incurring a minimal performance hit due to garbage collection.
    /// This pooled cache allocates memory and never releases it. It keeps freed resources available in pools 
    ///   that remain in application use through the life of the service. This means these objects go to gen2,
    ///   are compacted, and then stay there. This is relatively cheap, as the only cost they now incur is
    ///   the cost of checking to see if they should be freed in each collection cycle. Since this cache uses
    ///   small numbers of large objects with relatively simple object graphs, they are less costly to check
    ///   then large numbers of smaller objects with more complex object graphs.
    /// For performance reasons this cache is designed to more closely align with queue specific data.  This is,
    ///   in part, why, unlike the SimpleQueueCache, this cache does not implement IQueueCache.  It is intended
    ///   to be used in queue specific implementations of IQueueCache.
    /// </summary>
    public class PooledQueueCache : IPurgeObservable
    {
        // linked list of message bocks.  First is newest.
        private readonly LinkedList<CachedMessageBlock> messageBlocks;
        private readonly CachedMessagePool pool;
        private readonly ICacheDataAdapter cacheDataAdapter;
        private readonly ILogger logger;
        private readonly ICacheMonitor? cacheMonitor;
        private readonly TimeSpan purgeMetadataInterval;
        private readonly PeriodicAction? periodicMonitoring;
        private readonly PeriodicAction? periodicMetadaPurging;

        private readonly Dictionary<StreamId, (DateTime TimeStamp, StreamSequenceToken Token)> lastPurgedToken = new Dictionary<StreamId, (DateTime TimeStamp, StreamSequenceToken Token)>();
        private long _headPosition;
        private long _tailPosition;
        private SortedDictionary<long, int>? _registrationPins;
        private long _earliestRegistrationPinPosition;
        private bool _evictionBlockedByPin;

        /// <summary>
        /// Gets the cached message most recently added.
        /// </summary>
        public CachedMessage? Newest
        {
            get
            {
                if (IsEmpty)
                    return null;
                return messageBlocks.First!.Value.NewestMessage; // messageBlocks.Count != 0 here (checked above via IsEmpty).
            }
        }

        /// <summary>
        /// Gets the oldest message in cache.
        /// </summary>
        public CachedMessage? Oldest
        {
            get
            {
                if (IsEmpty)
                    return null;
                return messageBlocks.Last!.Value.OldestMessage; // messageBlocks.Count != 0 here (checked above via IsEmpty).
            }
        }

        /// <summary>
        /// Gets the cached message count.
        /// </summary>
        public int ItemCount { get; private set; }

        /// <summary>
        /// Pooled queue cache is a cache of message that obtains resource from a pool
        /// </summary>
        /// <param name="cacheDataAdapter">The cache data adapter.</param>
        /// <param name="logger">The logger.</param>
        /// <param name="cacheMonitor">The cache monitor.</param>
        /// <param name="cacheMonitorWriteInterval">The cache monitor write interval. Only triggered for active caches.</param>
        /// <param name="purgeMetadataInterval">The interval after which to purge cache metadata.</param>
        public PooledQueueCache(
            ICacheDataAdapter cacheDataAdapter,
            ILogger logger,
            ICacheMonitor? cacheMonitor,
            TimeSpan? cacheMonitorWriteInterval,
            TimeSpan? purgeMetadataInterval = null)
        {
            this.cacheDataAdapter = cacheDataAdapter ?? throw new ArgumentNullException(nameof(cacheDataAdapter));
            this.logger = logger ?? throw new ArgumentNullException(nameof(logger));
            this.ItemCount = 0;
            pool = new CachedMessagePool(cacheDataAdapter);
            messageBlocks = new LinkedList<CachedMessageBlock>();
            this.cacheMonitor = cacheMonitor;
            if (this.cacheMonitor != null && cacheMonitorWriteInterval.HasValue)
            {
                this.periodicMonitoring = new PeriodicAction(cacheMonitorWriteInterval.Value, this.ReportCacheMessageStatistics);
            }

            if (purgeMetadataInterval.HasValue)
            {
                this.purgeMetadataInterval = purgeMetadataInterval.Value;
                this.periodicMetadaPurging = new PeriodicAction(purgeMetadataInterval.Value.Divide(5), this.PurgeMetadata);
            }
        }

        /// <summary>
        /// Indicates whether the cache is empty
        /// </summary>
        public bool IsEmpty => messageBlocks.Count == 0 || (messageBlocks.Count == 1 && messageBlocks.First!.Value.IsEmpty); // messageBlocks.Count == 1 implies First is non-null.

        /// <summary>
        /// Gets a value indicating whether the oldest cached message is protected by an active registration pin.
        /// </summary>
        internal bool IsOldestMessagePinned
            => !IsEmpty
                && _registrationPins is { Count: > 0 }
                && _headPosition >= _earliestRegistrationPinPosition;

        /// <summary>
        /// Gets a value indicating whether cache eviction has reached an active registration pin and must apply backpressure.
        /// </summary>
        internal bool IsEvictionBlockedByPin => _evictionBlockedByPin && IsOldestMessagePinned;

        internal int RegistrationPinEntryCount => _registrationPins?.Count ?? 0;

        internal void SetEvictionBlockedByPin(bool blocked)
        {
            _evictionBlockedByPin = blocked;
        }

        internal QueueCacheCursorResult<IDisposable> TryAcquireRegistrationPin(
            StreamId streamId,
            StreamSequenceToken token)
        {
            ArgumentNullException.ThrowIfNull(token);

            if (TryGetCacheMiss(streamId, token, out var cacheMiss))
            {
                return QueueCacheCursorResult<IDisposable>.FromCacheMiss(cacheMiss);
            }

            long pinPosition;
            if (IsEmpty)
            {
                pinPosition = _tailPosition;
            }
            else
            {
                var cursor = new Cursor(streamId);
                if (SetCursor(cursor, token) is { } racedCacheMiss)
                {
                    return QueueCacheCursorResult<IDisposable>.FromCacheMiss(racedCacheMiss);
                }

                if (cursor.State == CursorStates.Set)
                {
                    var block = cursor.CurrentBlock!;
                    var index = cursor.Index;
                    StepBackToEarliestMatchingMessage(ref block, ref index, token);
                    pinPosition = block.Value.BasePosition + index;
                }
                else
                {
                    Debug.Assert(cursor.State == CursorStates.Unset);
                    pinPosition = _tailPosition;
                }
            }

            var pin = new RegistrationPin(this, pinPosition);
            _registrationPins ??= new SortedDictionary<long, int>();
            if (_registrationPins.Count == 0 || pinPosition < _earliestRegistrationPinPosition)
            {
                _earliestRegistrationPinPosition = pinPosition;
            }

            _registrationPins[pinPosition] = _registrationPins.TryGetValue(pinPosition, out var existingCount)
                ? existingCount + 1
                : 1;
            return QueueCacheCursorResult<IDisposable>.FromCursor(pin);
        }

        private void StepBackToEarliestMatchingMessage(
            ref LinkedListNode<CachedMessageBlock> block,
            ref int index,
            StreamSequenceToken token)
        {
            while (true)
            {
                LinkedListNode<CachedMessageBlock> prevBlock;
                int prevIndex;
                if (index > block.Value.OldestMessageIndex)
                {
                    prevBlock = block;
                    prevIndex = index - 1;
                }
                else if (block.Next is { } olderBlock && !olderBlock.Value.IsEmpty)
                {
                    prevBlock = olderBlock;
                    prevIndex = olderBlock.Value.NewestMessageIndex;
                }
                else
                {
                    return;
                }

                CachedMessage prevMessage = prevBlock.Value[prevIndex];
                if (cacheDataAdapter.Compare(ref prevMessage, token) < 0)
                {
                    return;
                }

                block = prevBlock;
                index = prevIndex;
            }
        }

        private void ReleaseRegistrationPin(RegistrationPin pin)
        {
            if (pin.IsDisposed)
            {
                return;
            }

            pin.IsDisposed = true;
            if (_registrationPins is null || !_registrationPins.TryGetValue(pin.Position, out var count))
            {
                Debug.Fail("Active registration pin was not tracked in _registrationPins.");
                return;
            }

            if (count > 1)
            {
                _registrationPins[pin.Position] = count - 1;
                return;
            }

            _registrationPins.Remove(pin.Position);
            if (_registrationPins.Count == 0)
            {
                _evictionBlockedByPin = false;
                return;
            }

            if (pin.Position == _earliestRegistrationPinPosition)
            {
                using var enumerator = _registrationPins.GetEnumerator();
                var hasNext = enumerator.MoveNext();
                Debug.Assert(hasNext);
                _earliestRegistrationPinPosition = enumerator.Current.Key;
            }

            if (_evictionBlockedByPin && !IsOldestMessagePinned)
            {
                _evictionBlockedByPin = false;
            }
        }

        /// <summary>
        /// Acquires a cursor to enumerate through the messages in the cache at the provided sequenceToken, 
        ///   filtered on the specified stream.
        /// </summary>
        /// <param name="streamId">stream identity</param>
        /// <param name="sequenceToken"></param>
        /// <returns>The acquired cache cursor.</returns>
        /// <exception cref="QueueCacheMissException">
        /// The requested token is older than the messages retained by the cache.
        /// </exception>
        [Obsolete("Use TryGetCursor instead.")]
        public object GetCursor(StreamId streamId, StreamSequenceToken? sequenceToken)
        {
            var result = TryGetCursor(streamId, sequenceToken);
            if (result.CacheMiss is { } cacheMiss)
            {
                throw cacheMiss.ToException();
            }

            return result.Cursor!;
        }

        /// <summary>
        /// Attempts to acquire a cursor at the provided sequence token.
        /// </summary>
        /// <param name="streamId">The stream identifier.</param>
        /// <param name="sequenceToken">The sequence token.</param>
        /// <returns>
        /// A successful result containing the acquired cursor, or a cache-miss result containing the
        /// unavailable position and current cache bounds.
        /// </returns>
        public QueueCacheCursorResult<object> TryGetCursor(StreamId streamId, StreamSequenceToken? sequenceToken)
        {
            if (TryGetCacheMiss(streamId, sequenceToken, out var cacheMiss))
            {
                return QueueCacheCursorResult<object>.FromCacheMiss(cacheMiss);
            }

            var cursor = new Cursor(streamId);
            if (SetCursor(cursor, sequenceToken) is { } racedCacheMiss)
            {
                return QueueCacheCursorResult<object>.FromCacheMiss(racedCacheMiss);
            }

            return QueueCacheCursorResult<object>.FromCursor(cursor);
        }

        /// <summary>
        /// Attempts to acquire a cursor at the specified subscription start position.
        /// </summary>
        /// <param name="streamId">The stream identifier.</param>
        /// <param name="startPosition">The initial subscription position.</param>
        /// <returns>A successful result containing the acquired cursor.</returns>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="startPosition"/> is not defined.</exception>
        public QueueCacheCursorResult<object> TryGetCursorAtPosition(
            StreamId streamId,
            StreamSubscriptionStartPosition startPosition)
        {
            if (startPosition == StreamSubscriptionStartPosition.Latest)
            {
                return TryGetCursor(streamId, null);
            }

            if (startPosition != StreamSubscriptionStartPosition.EarliestAvailable)
            {
                throw new ArgumentOutOfRangeException(nameof(startPosition), startPosition, "The subscription start position is not defined.");
            }

            var result = new Cursor(streamId);
            SetCursorAtEarliestAvailable(result);
            return QueueCacheCursorResult<object>.FromCursor(result);
        }

        /// <summary>
        /// Repositions an idle or unset cursor at the provided sequence token.
        /// </summary>
        /// <param name="cursorObj">The cursor to refresh.</param>
        /// <param name="sequenceToken">The sequence token to position the cursor at.</param>
        public void Refresh(object cursorObj, StreamSequenceToken? sequenceToken)
        {
            ArgumentNullException.ThrowIfNull(cursorObj);

            if (cursorObj is not Cursor cursor)
            {
                throw new ArgumentOutOfRangeException(nameof(cursorObj), "Cursor is bad");
            }

            if (cursor.IsEarliestAvailable)
            {
                return;
            }

            // Only reposition idle or unset cursors. An active (Set) cursor is mid-enumeration and must not be moved.
            // A null token has no reposition target, so leave the cursor untouched and let the normal idle wake-up
            // path handle it, rather than repositioning to the newest event (which would skip data).
            if (sequenceToken is null || cursor.State == CursorStates.Set)
            {
                return;
            }

            // Refresh only ever moves a cursor forward. If the cursor is already positioned at or ahead of the
            // requested token (for example an unset cursor waiting on a future token), leave it in place so we do
            // not rewind it and re-deliver events the consumer has already requested to start after.
            if (cursor.SequenceToken is not null && EventSequenceTokenCompatibility.Compare(cursor.SequenceToken, sequenceToken) >= 0)
            {
                return;
            }

            cursor.State = CursorStates.Unset;
            if (SetCursor(cursor, sequenceToken) is { } cacheMiss)
            {
                throw cacheMiss.ToException();
            }
        }

        private void ReportCacheMessageStatistics()
        {
            if (this.IsEmpty)
            {
                this.cacheMonitor!.ReportMessageStatistics(null, null, null, this.ItemCount); // Only invoked via periodicMonitoring, which is only created when cacheMonitor is non-null.
            }
            else
            {
                var newestMessage = this.Newest!.Value; // Not empty (checked above), so Newest is non-null.
                var oldestMessage = this.Oldest!.Value; // Not empty (checked above), so Oldest is non-null.
                var newestMessageEnqueueTime = newestMessage.EnqueueTimeUtc;
                var oldestMessageEnqueueTime = oldestMessage.EnqueueTimeUtc;
                var oldestMessageDequeueTime = oldestMessage.DequeueTimeUtc;
                this.cacheMonitor!.ReportMessageStatistics(oldestMessageEnqueueTime, oldestMessageDequeueTime, newestMessageEnqueueTime, this.ItemCount); // Only invoked via periodicMonitoring, which is only created when cacheMonitor is non-null.
            }
        }

        private void PurgeMetadata()
        {
            var now = DateTime.UtcNow;

            // Get all keys older than this.purgeMetadataInterval
            foreach (var kvp in this.lastPurgedToken)
            {
                if (kvp.Value.TimeStamp + this.purgeMetadataInterval < now)
                {
                    lastPurgedToken.Remove(kvp.Key);
                }
            }
        }

        private void TrackAndPurgeMetadata(CachedMessage messageToRemove)
        {
            // If tracking of evicted message metadata is disabled, do nothing
            if (this.periodicMetadaPurging == null)
                return;

            var now = DateTime.UtcNow;
            var streamId = messageToRemove.StreamId;
            var token = this.cacheDataAdapter.GetSequenceToken(ref messageToRemove);
            this.lastPurgedToken[streamId] = (now, token);

            this.periodicMetadaPurging.TryAction(now);
        }

        private QueueCacheMissInfo? SetCursor(Cursor cursor, StreamSequenceToken? sequenceToken)
        {
            // If nothing in cache, unset token and wait for more data.
            if (IsEmpty)
            {
                cursor.State = CursorStates.Unset;
                cursor.SequenceToken = sequenceToken;
                return null;
            }

            LinkedListNode<CachedMessageBlock> newestBlock = messageBlocks.First!; // messageBlocks.Count != 0 (checked above).

            // if sequenceToken is null, iterate from newest message in cache
            if (sequenceToken == null)
            {
                cursor.State = CursorStates.Idle;
                cursor.CurrentBlock = newestBlock;
                cursor.Index = newestBlock.Value.NewestMessageIndex;
                cursor.SequenceToken = newestBlock.Value.GetNewestSequenceToken(cacheDataAdapter);
                return null;
            }

            // If sequenceToken is too new to be in cache, unset token, and wait for more data.
            CachedMessage newestMessage = newestBlock.Value.NewestMessage;
            if (cacheDataAdapter.Compare(ref newestMessage, sequenceToken) < 0)
            {
                cursor.State = CursorStates.Unset;
                cursor.SequenceToken = sequenceToken;
                return null;
            }

            // Check to see if sequenceToken is too old to be in cache
            var oldestBlock = messageBlocks.Last!; // messageBlocks.Count != 0 (checked above).
            var oldestMessage = oldestBlock.Value.OldestMessage;
            if (cacheDataAdapter.Compare(ref oldestMessage, sequenceToken) > 0)
            {
                // Check if we missed an event since we last purged the cache
                if (this.lastPurgedToken.TryGetValue(cursor.StreamId, out var entry) && EventSequenceTokenCompatibility.Compare(sequenceToken, entry.Token) >= 0)
                {
                    // If the token is more recent than the last purged token, then we didn't lose anything. Start from the oldest message in cache
                    cursor.State = CursorStates.Set;
                    cursor.CurrentBlock = oldestBlock;
                    cursor.Index = oldestBlock.Value.OldestMessageIndex;
                    cursor.SequenceToken = oldestBlock.Value.GetOldestSequenceToken(cacheDataAdapter);
                    return null;
                }
                else
                {
                    return CreateCacheMissInfo(sequenceToken);
                }
            }

            // Find block containing sequence number, starting from the newest and working back to oldest
            LinkedListNode<CachedMessageBlock>? node = messageBlocks.First;
            while (true)
            {
                CachedMessage oldestMessageInBlock = node!.Value.OldestMessage; // Loop invariant: node is non-null while the search has not exhausted the cache (guaranteed by the bounds checks above).
                if (cacheDataAdapter.Compare(ref oldestMessageInBlock, sequenceToken) <= 0)
                {
                    break;
                }
                node = node.Next;
            }

            // return cursor from start.
            cursor.CurrentBlock = node;
            cursor.Index = node!.Value.GetIndexOfFirstMessageLessThanOrEqualTo(sequenceToken, cacheDataAdapter); // See loop invariant above.
            // if cursor has been idle, move to next message after message specified by sequenceToken  
            if (cursor.State == CursorStates.Idle)
            {
                // if there are more messages in this block, move to next message
                if (!cursor.IsNewestInBlock)
                {
                    cursor.Index++;
                }
                // if this is the newest message in this block, move to oldest message in newer block
                else if (node.Previous != null)
                {
                    cursor.CurrentBlock = node.Previous;
                    cursor.Index = cursor.CurrentBlock!.Value.OldestMessageIndex; // Just assigned to node.Previous, which is non-null here.
                }
                else
                {
                    cursor.State = CursorStates.Idle;
                    return null;
                }
            }
            cursor.SequenceToken = cursor.CurrentBlock!.Value.GetSequenceToken(cursor.Index, cacheDataAdapter); // CurrentBlock was set to a valid block above in every path that reaches this point.
            cursor.State = CursorStates.Set;
            return null;
        }

        private bool TryGetCacheMiss(
            StreamId streamId,
            StreamSequenceToken? sequenceToken,
            out QueueCacheMissInfo cacheMiss)
        {
            if (sequenceToken is null || IsEmpty)
            {
                cacheMiss = default;
                return false;
            }

            var newestBlock = messageBlocks.First!;
            var newestMessage = newestBlock.Value.NewestMessage;
            if (newestMessage.Compare(sequenceToken) < 0)
            {
                cacheMiss = default;
                return false;
            }

            var oldestMessage = messageBlocks.Last!.Value.OldestMessage;
            if (oldestMessage.Compare(sequenceToken) <= 0
                || lastPurgedToken.TryGetValue(streamId, out var entry)
                    && EventSequenceTokenCompatibility.Compare(sequenceToken, entry.Token) >= 0)
            {
                cacheMiss = default;
                return false;
            }

            cacheMiss = CreateCacheMissInfo(sequenceToken);
            return true;
        }

        private void SetCursorAtEarliestAvailable(Cursor cursor)
        {
            for (var node = messageBlocks.Last; node is not null; node = node.Previous)
            {
                if (node.Value.TryFindFirstMessage(cursor.StreamId, cacheDataAdapter, out var index))
                {
                    cursor.State = CursorStates.EarliestAvailableSet;
                    cursor.CurrentBlock = node;
                    cursor.Index = index;
                    cursor.SequenceToken = node.Value.GetSequenceToken(index, cacheDataAdapter);
                    cursor.BlockGeneration = node.Value.Generation;
                    return;
                }
            }

            SetWaitingAtCurrentEnd(cursor);
        }

        private void SetWaitingAtCurrentEnd(Cursor cursor)
        {
            cursor.State = CursorStates.EarliestAvailableWaiting;
            cursor.SequenceToken = null;
            cursor.CurrentBlock = messageBlocks.First;
            cursor.BlockGeneration = cursor.CurrentBlock?.Value.Generation ?? 0;
            cursor.Index = cursor.CurrentBlock?.Value.WriteIndex ?? 0;
        }

        private static void SetWaitingAfter(Cursor cursor, LinkedListNode<CachedMessageBlock> block, int index)
        {
            cursor.State = CursorStates.EarliestAvailableWaiting;
            cursor.SequenceToken = null;
            cursor.CurrentBlock = block;
            cursor.BlockGeneration = block.Value.Generation;
            cursor.Index = index + 1;
        }

        private bool TrySetCursorAtFirstMatchingMessageAfterAnchor(Cursor cursor)
        {
            LinkedListNode<CachedMessageBlock>? node;
            int startIndex;
            if (cursor.CurrentBlock is { } anchor
                && anchor.List == messageBlocks
                && anchor.Value.Generation == cursor.BlockGeneration)
            {
                node = anchor;
                startIndex = Math.Max(cursor.Index, anchor.Value.OldestMessageIndex);
            }
            else
            {
                node = messageBlocks.Last;
                startIndex = node?.Value.OldestMessageIndex ?? 0;
            }

            while (node is not null)
            {
                if (!node.Value.IsEmpty
                    && startIndex < node.Value.WriteIndex
                    && node.Value.TryFindNextMessage(startIndex, cursor.StreamId, cacheDataAdapter, out var index))
                {
                    cursor.State = CursorStates.EarliestAvailableSet;
                    cursor.CurrentBlock = node;
                    cursor.Index = index;
                    cursor.SequenceToken = node.Value.GetSequenceToken(index, cacheDataAdapter);
                    cursor.BlockGeneration = node.Value.Generation;
                    return true;
                }

                node = node.Previous;
                startIndex = node?.Value.OldestMessageIndex ?? 0;
            }

            SetWaitingAtCurrentEnd(cursor);
            return false;
        }

        /// <summary>
        /// Acquires the next message in the cache at the provided cursor
        /// </summary>
        /// <param name="cursorObj"></param>
        /// <param name="message"></param>
        /// <returns><see langword="true"/> when a message was returned; otherwise, <see langword="false"/>.</returns>
        /// <exception cref="ArgumentNullException"><paramref name="cursorObj"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="cursorObj"/> is not a cache cursor.</exception>
        /// <exception cref="QueueCacheMissException">
        /// The cursor position is older than the messages retained by the cache.
        /// </exception>
        [Obsolete("Use TryGetNextMessageWithResult instead.")]
        public bool TryGetNextMessage(object cursorObj, [NotNullWhen(true)] out IBatchContainer? message)
        {
            var result = TryGetNextMessageWithResult(cursorObj, out message);
            if (result.CacheMiss is { } cacheMiss)
            {
                throw cacheMiss.ToException();
            }

            return result.Kind == QueueCacheCursorMoveResultKind.Success;
        }

        /// <summary>
        /// Attempts to acquire the next message in the cache at the provided cursor.
        /// </summary>
        /// <param name="cursorObj">The cache cursor.</param>
        /// <param name="message">The next message when one is available.</param>
        /// <returns>
        /// A successful result with a non-null <paramref name="message"/>, <see cref="QueueCacheCursorMoveResultKind.NoData"/>
        /// with a null message, or a cache-miss result with a null message.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="cursorObj"/> is <see langword="null"/>.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="cursorObj"/> is not a cache cursor.</exception>
        public QueueCacheCursorMoveResult TryGetNextMessageWithResult(object cursorObj, out IBatchContainer? message)
        {
            message = null;

            if (cursorObj == null)
            {
                throw new ArgumentNullException(nameof(cursorObj));
            }

            var cursor = cursorObj as Cursor;
            if (cursor == null)
            {
                throw new ArgumentOutOfRangeException(nameof(cursorObj), "Cursor is bad");
            }

            if (cursor.State == CursorStates.EarliestAvailableSet
                && (cursor.CurrentBlock?.List != messageBlocks
                    || !cursor.CurrentBlock.Value.Contains(cursor.Index, cursor.BlockGeneration)))
            {
                if (cursor.CurrentBlock is { } currentBlock
                    && currentBlock.List == messageBlocks
                    && currentBlock.Value.Generation == cursor.BlockGeneration)
                {
                    SetWaitingAfter(cursor, currentBlock, cursor.Index);
                }
                else
                {
                    cursor.CurrentBlock = null;
                    cursor.BlockGeneration = 0;
                    cursor.Index = 0;
                    cursor.State = CursorStates.EarliestAvailableWaiting;
                }
            }

            if (cursor.State == CursorStates.EarliestAvailableWaiting
                && !TrySetCursorAtFirstMatchingMessageAfterAnchor(cursor))
            {
                return QueueCacheCursorMoveResult.NoData;
            }

            if (cursor.State is not CursorStates.Set and not CursorStates.EarliestAvailableSet)
            {
                if (SetCursor(cursor, cursor.SequenceToken) is { } cacheMiss)
                {
                    return QueueCacheCursorMoveResult.FromCacheMiss(cacheMiss);
                }

                if (cursor.State != CursorStates.Set)
                {
                    return QueueCacheCursorMoveResult.NoData;
                }
            }

            // has this message been purged
            CachedMessage oldestMessage = messageBlocks.Last!.Value.OldestMessage; // Cursor is Set, so the cache is non-empty.
            if (cursor.State == CursorStates.Set
                && cacheDataAdapter.Compare(ref oldestMessage, cursor.SequenceToken!) > 0) // Cursor is Set, so SequenceToken is guaranteed non-null.
            {
                return QueueCacheCursorMoveResult.FromCacheMiss(CreateCacheMissInfo(cursor.SequenceToken!));
            }

            // Iterate forward (in time) in the cache until we find a message on the stream or run out of cached messages.
            // Note that we get the message from the current cursor location, then move it forward.  This means that if we return true, the cursor
            //   will point to the next message after the one we're returning.
            while (cursor.State is CursorStates.Set or CursorStates.EarliestAvailableSet)
            {
                CachedMessage currentMessage = cursor.Message;

                // Have we caught up to the newest event, if so set cursor to idle.
                if (cursor.CurrentBlock == messageBlocks.First && cursor.IsNewestInBlock)
                {
                    if (cursor.State == CursorStates.EarliestAvailableSet)
                    {
                        SetWaitingAfter(cursor, cursor.CurrentBlock!, cursor.Index);
                    }
                    else
                    {
                        cursor.State = CursorStates.Idle;
                        cursor.SequenceToken = messageBlocks.First!.Value.GetNewestSequenceToken(cacheDataAdapter); // Just compared equal to cursor.CurrentBlock, which is non-null while cursor.State is Set.
                    }
                }
                else // move to next
                {
                    int index;
                    if (cursor.IsNewestInBlock)
                    {
                        // cursor.CurrentBlock is non-null while cursor.State is Set. It is not messageBlocks.First here (checked above),
                        // so it is not the newest block in the cache, and therefore has a non-null Previous.
                        cursor.CurrentBlock = cursor.CurrentBlock!.Previous;
                        cursor.CurrentBlock!.Value.TryFindFirstMessage(cursor.StreamId, this.cacheDataAdapter, out index);
                    }
                    else
                    {
                        cursor.CurrentBlock!.Value.TryFindNextMessage(cursor.Index + 1, cursor.StreamId, this.cacheDataAdapter, out index); // Non-null while cursor.State is Set.
                    }
                    cursor.Index = index;
                    if (cursor.State == CursorStates.EarliestAvailableSet)
                    {
                        cursor.BlockGeneration = cursor.CurrentBlock!.Value.Generation;
                    }
                }

                // check if this message is in the cursor's stream
                if (currentMessage.CompareStreamId(cursor.StreamId))
                {
                    message = cacheDataAdapter.GetBatchContainer(ref currentMessage);
                    cursor.SequenceToken = cursor.IsEarliestAvailable
                        ? cacheDataAdapter.GetSequenceToken(ref currentMessage)
                        : cursor.CurrentBlock!.Value.GetSequenceToken(cursor.Index, cacheDataAdapter); // Non-null while cursor.State is Set.
                    return QueueCacheCursorMoveResult.Success;
                }
            }

            return QueueCacheCursorMoveResult.NoData;
        }

        private QueueCacheMissInfo CreateCacheMissInfo(StreamSequenceToken requestedToken)
            => new(
                requestedToken,
                messageBlocks.Last!.Value.GetOldestSequenceToken(cacheDataAdapter),
                messageBlocks.First!.Value.GetNewestSequenceToken(cacheDataAdapter));

        /// <summary>
        /// Add a list of queue message to the cache 
        /// </summary>
        /// <param name="messages"></param>
        /// <param name="dequeueTime"></param>
        /// <returns></returns>
        public void Add(List<CachedMessage> messages, DateTime dequeueTime)
        {
            foreach (var message in messages)
            {
                this.Add(message);
            }
            this.cacheMonitor?.TrackMessagesAdded(messages.Count);
            periodicMonitoring?.TryAction(dequeueTime);
        }

        private void Add(CachedMessage message)
        {
            // allocate message from pool
            CachedMessageBlock block = pool.AllocateMessage(message);

            // If new block, add message block to linked list
            if (block != messageBlocks.FirstOrDefault())
            {
                block.BasePosition = _tailPosition;
                messageBlocks.AddFirst(block.Node);
            }

            Debug.Assert(block.BasePosition + block.NewestMessageIndex == _tailPosition);
            _tailPosition++;
            ItemCount++;
            Debug.Assert(_tailPosition - _headPosition == ItemCount);
        }

        /// <summary>
        /// Remove oldest message in the cache, remove oldest block too if the block is empty
        /// </summary>
        public void RemoveOldestMessage()
        {
            CachedMessageBlock lastCachedMessageBlock = this.messageBlocks.Last!.Value; // Only called when the cache is non-empty.
            Debug.Assert(lastCachedMessageBlock.BasePosition + lastCachedMessageBlock.OldestMessageIndex == _headPosition);

            TrackAndPurgeMetadata(lastCachedMessageBlock.OldestMessage);

            lastCachedMessageBlock.Remove();
            _headPosition++;
            this.ItemCount--;
            Debug.Assert(_tailPosition - _headPosition == ItemCount);
            // if block is currently empty, but all capacity has been exausted, remove
            if (lastCachedMessageBlock.IsEmpty && !lastCachedMessageBlock.HasCapacity)
            {
                lastCachedMessageBlock.Dispose();
                this.messageBlocks.RemoveLast();
            }
        }

        private sealed class RegistrationPin(PooledQueueCache cache, long position) : IDisposable
        {
            public long Position { get; } = position;
            public bool IsDisposed;

            public void Dispose() => cache.ReleaseRegistrationPin(this);
        }

        private enum CursorStates
        {
            Unset, // Not yet set, or points to some data in the future.
            Set, // Points to a message in the cache
            Idle, // Has iterated over all relevant events in the cache and is waiting for more data on the stream.
            EarliestAvailableSet, // Points to a message selected by insertion order for an earliest-available subscription.
            EarliestAvailableWaiting, // Waits after a physical cache position for the next matching stream message.
        }

        private class Cursor
        {
            public readonly StreamId StreamId;

            public Cursor(StreamId streamId)
            {
                StreamId = streamId;
                State = CursorStates.Unset;
            }

            public CursorStates State;

            // current sequence token; null while Unset (no sequence token has been established yet)
            public StreamSequenceToken? SequenceToken;
            public long BlockGeneration;

            // reference into cache; non-null while State is Set
            public LinkedListNode<CachedMessageBlock>? CurrentBlock;
            public int Index;

            // utilities
            public bool IsEarliestAvailable => State is CursorStates.EarliestAvailableSet or CursorStates.EarliestAvailableWaiting;
            public bool IsNewestInBlock => Index == CurrentBlock!.Value.NewestMessageIndex; // Only accessed while State is Set, at which point CurrentBlock is non-null.
            public CachedMessage Message => CurrentBlock!.Value[Index]; // Only accessed while State is Set, at which point CurrentBlock is non-null.
        }
    }
}
