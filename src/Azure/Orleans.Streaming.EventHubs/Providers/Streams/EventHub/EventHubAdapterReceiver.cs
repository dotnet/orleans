using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Providers.Streams.Common;
using Orleans.Runtime;
using Orleans.Streams;
using Orleans.Streaming.EventHubs.Testing;
using Azure.Messaging.EventHubs;
using Orleans.Statistics;

namespace Orleans.Streaming.EventHubs
{
    /// <summary>
    /// Event Hub Partition settings
    /// </summary>
    public class EventHubPartitionSettings
    {
        /// <summary>
        /// Eventhub settings
        /// </summary>
        public EventHubOptions Hub { get; set; } = null!;

        /// <summary>
        /// Gets or sets the options which control receiving events from the partition.
        /// </summary>
        public EventHubReceiverOptions ReceiverOptions { get; set; } = null!;

        /// <summary>
        /// Partition name
        /// </summary>
        public string Partition { get; set; } = null!;
    }

    internal partial class EventHubAdapterReceiver : IQueueAdapterReceiver, IQueueCache, IStreamPartition
    {
        string IStreamPartition.PartitionId => settings.Partition;

        public const int MaxMessagesPerRead = 1000;
        private static readonly TimeSpan ReceiveTimeout = TimeSpan.FromSeconds(5);

        private readonly EventHubPartitionSettings settings;
        private readonly Func<string, IStreamQueueCheckpointer<string>, ILoggerFactory, IEventHubQueueCache> cacheFactory;
        private readonly Func<string, CancellationToken, Task<IStreamQueueCheckpointer<string>>> checkpointerFactory;
        private readonly ILoggerFactory loggerFactory;
        private readonly ILogger logger;
        private readonly IQueueAdapterReceiverMonitor monitor;
        private readonly LoadSheddingOptions loadSheddingOptions;
        private readonly IEnvironmentStatisticsProvider environmentStatisticsProvider;
        private IEventHubQueueCache? cache;

        private IEventHubReceiver? receiver;

        private readonly Func<EventHubPartitionSettings, string, ILogger, IEventHubReceiver> eventHubReceiverFactory;

        private IStreamQueueCheckpointer<string>? checkpointer;
        private AggregatedQueueFlowController flowController = null!;

        // Receiver life cycle
        private int receiverState = ReceiverShutdown;

        private const int ReceiverShutdown = 0;
        private const int ReceiverRunning = 1;

        public int GetMaxAddCount()
        {
            return this.flowController.GetMaxAddCount();
        }

        public EventHubAdapterReceiver(EventHubPartitionSettings settings,
            Func<string, IStreamQueueCheckpointer<string>, ILoggerFactory, IEventHubQueueCache> cacheFactory,
            Func<string, Task<IStreamQueueCheckpointer<string>>> checkpointerFactory,
            ILoggerFactory loggerFactory,
            IQueueAdapterReceiverMonitor monitor,
            LoadSheddingOptions loadSheddingOptions,
            IEnvironmentStatisticsProvider environmentStatisticsProvider,
            Func<EventHubPartitionSettings, string, ILogger, IEventHubReceiver>? eventHubReceiverFactory = null)
            : this(
                settings,
                cacheFactory,
                (partition, _) => checkpointerFactory(partition),
                loggerFactory,
                monitor,
                loadSheddingOptions,
                environmentStatisticsProvider,
                eventHubReceiverFactory)
        {
        }

        public EventHubAdapterReceiver(EventHubPartitionSettings settings,
            Func<string, IStreamQueueCheckpointer<string>, ILoggerFactory, IEventHubQueueCache> cacheFactory,
            Func<string, CancellationToken, Task<IStreamQueueCheckpointer<string>>> checkpointerFactory,
            ILoggerFactory loggerFactory,
            IQueueAdapterReceiverMonitor monitor,
            LoadSheddingOptions loadSheddingOptions,
            IEnvironmentStatisticsProvider environmentStatisticsProvider,
            Func<EventHubPartitionSettings, string, ILogger, IEventHubReceiver>? eventHubReceiverFactory = null)
        {
            this.settings = settings ?? throw new ArgumentNullException(nameof(settings));
            this.cacheFactory = cacheFactory ?? throw new ArgumentNullException(nameof(cacheFactory));
            this.checkpointerFactory = checkpointerFactory ?? throw new ArgumentNullException(nameof(checkpointerFactory));
            this.loggerFactory = loggerFactory ?? throw new ArgumentNullException(nameof(loggerFactory));
            this.logger = this.loggerFactory.CreateLogger<EventHubAdapterReceiver>();
            this.monitor = monitor ?? throw new ArgumentNullException(nameof(monitor));
            this.loadSheddingOptions = loadSheddingOptions ?? throw new ArgumentNullException(nameof(loadSheddingOptions));
            this.environmentStatisticsProvider = environmentStatisticsProvider;
            this.eventHubReceiverFactory = eventHubReceiverFactory == null ? EventHubAdapterReceiver.CreateReceiver : eventHubReceiverFactory;
        }

        public async Task Initialize(TimeSpan timeout)
        {
            LogInfoInitializingEventHubPartition(this.settings.Hub.EventHubName, this.settings.Partition);

            // if receiver was already running, do nothing
            if (ReceiverRunning == Interlocked.Exchange(ref this.receiverState, ReceiverRunning))
            {
                return;
            }

            using var cancellation = new CancellationTokenSource(timeout);
            await Initialize(cancellation.Token);
        }

        /// <summary>
        /// Initialization of EventHub receiver is performed at adapter receiver initialization, but if it fails,
        ///  it will be retried when messages are requested
        /// </summary>
        /// <returns></returns>
        private async Task Initialize(CancellationToken cancellationToken)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                this.checkpointer = await this.checkpointerFactory(
                    this.settings.Partition,
                    cancellationToken);
                if (this.cache != null)
                {
                    this.cache.Dispose();
                    this.cache = null;
                }
                this.cache = this.cacheFactory(this.settings.Partition, this.checkpointer, this.loggerFactory);
                this.flowController = new AggregatedQueueFlowController(MaxMessagesPerRead) { this.cache, LoadShedQueueFlowController.CreateAsPercentOfLoadSheddingLimit(this.loadSheddingOptions, environmentStatisticsProvider) };
                string offset = await this.checkpointer.Load(cancellationToken);
                if (!this.checkpointer.CheckpointExists)
                {
                    offset = EventHubConstants.StartOfStream;
                }

                this.receiver = this.eventHubReceiverFactory(this.settings, offset, this.logger);
                watch.Stop();
                this.monitor?.TrackInitialization(true, watch.Elapsed, null);
            }
            catch (Exception ex)
            {
                watch.Stop();
                this.monitor?.TrackInitialization(false, watch.Elapsed, ex);
                throw;
            }
        }

        [Obsolete("Use the overload which accepts a CancellationToken.")]
        public Task<IList<IBatchContainer>> GetQueueMessagesAsync(int maxCount)
            => GetQueueMessagesAsync(maxCount, CancellationToken.None);

        public async Task<IList<IBatchContainer>> GetQueueMessagesAsync(
            int maxCount,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (this.receiverState == ReceiverShutdown || maxCount <= 0)
            {
                return new List<IBatchContainer>();
            }

            // if receiver initialization failed, retry
            if (this.receiver == null)
            {
                LogWarningRetryingInitializationOfEventHubPartition(this.settings.Hub.EventHubName, this.settings.Partition);
                await Initialize(cancellationToken);
                if (this.receiver == null)
                {
                    // should not get here, should throw instead, but just incase.
                    return new List<IBatchContainer>();
                }
            }
            var watch = Stopwatch.StartNew();
            List<EventData>? messages;
            try
            {

                // Receivers built against older Orleans versions can still return null.
                messages = (await this.receiver.ReceiveAsync(
                    maxCount,
                    ReceiveTimeout,
                    cancellationToken))?.ToList();
                watch.Stop();

                this.monitor?.TrackRead(true, watch.Elapsed, null);
            }
            catch (Exception ex)
            {
                watch.Stop();
                this.monitor?.TrackRead(false, watch.Elapsed, ex);
                LogWarningFailedToReadFromEventHubPartition(this.settings.Hub.EventHubName, this.settings.Partition, ex);
                throw;
            }

            var batches = new List<IBatchContainer>();
            if (messages is null || messages.Count == 0)
            {
                this.monitor?.TrackMessagesReceived(0, null, null);
                return batches;
            }

            // monitor message age
            var dequeueTimeUtc = DateTime.UtcNow;

            DateTime oldestMessageEnqueueTime = messages[0].EnqueuedTime.UtcDateTime;
            DateTime newestMessageEnqueueTime = messages[messages.Count - 1].EnqueuedTime.UtcDateTime;

            this.monitor?.TrackMessagesReceived(messages.Count, oldestMessageEnqueueTime, newestMessageEnqueueTime);

            List<StreamPosition> messageStreamPositions = this.cache!.Add(messages, dequeueTimeUtc);
            foreach (var streamPosition in messageStreamPositions)
            {
                batches.Add(new StreamActivityNotificationBatch(streamPosition, settings.Partition));
            }
            return batches;
        }

        public void AddToCache(IList<IBatchContainer> messages)
        {
            // do nothing, we add data directly into cache.  No need for agent involvement
        }

        public bool TryPurgeFromCache([MaybeNullWhen(false)] out IList<IBatchContainer> purgedItems)
        {
            purgedItems = null;

            //if not under pressure, signal the cache to do a time based purge
            //if under pressure, which means consuming speed is less than producing speed, then shouldn't purge, and don't read more message into the cache
            if (!this.IsUnderPressure())
                this.cache!.SignalPurge();

            return false;
        }

        [Obsolete("Use IQueueCache.TryGetCacheCursor instead.")]
        public IQueueCacheCursor GetCacheCursor(StreamId streamId, StreamSequenceToken? token)
        {
            return new Cursor(this.cache!, settings.Partition, streamId, token);
        }

        QueueCacheCursorResult<IQueueCacheCursor> IQueueCache.TryGetCacheCursor(
            StreamId streamId,
            StreamSequenceToken? token)
        {
            return WrapCursorResult(this.cache!.TryGetCursor(streamId, token));
        }

        QueueCacheCursorResult<IQueueCacheCursor> IQueueCache.TryGetCacheCursorAtPosition(
            StreamId streamId,
            StreamSubscriptionStartPosition startPosition)
        {
            return WrapCursorResult(this.cache!.TryGetCursorAtPosition(streamId, startPosition));
        }

        private QueueCacheCursorResult<IQueueCacheCursor> WrapCursorResult(QueueCacheCursorResult<object> result)
            => result.Kind switch
            {
#pragma warning disable CA2000 // The successful result transfers this cursor to the caller for disposal.
                QueueCacheCursorResultKind.Success => QueueCacheCursorResult<IQueueCacheCursor>.FromCursor(new Cursor(this.cache!, settings.Partition, result.Cursor!)),
#pragma warning restore CA2000
                QueueCacheCursorResultKind.CacheMiss => QueueCacheCursorResult<IQueueCacheCursor>.FromCacheMiss(result.CacheMiss!.Value),
                QueueCacheCursorResultKind.NotSupported => QueueCacheCursorResult<IQueueCacheCursor>.NotSupported,
                _ => throw new InvalidOperationException("The cursor result is not initialized."),
            };

        public bool IsUnderPressure()
        {
            return this.GetMaxAddCount() <= 0;
        }

        public Task MessagesDeliveredAsync(IList<IBatchContainer> messages)
        {
            return Task.CompletedTask;
        }

        public void UpdateDeliveryProgress(StreamSequenceToken? earliestSubscriptionToken, DateTime utcNow)
        {
            // Locally delivered custom tokens can lack a partition. The pulling agent verifies
            // consumer acknowledgments before combining them with local progress.
            if (earliestSubscriptionToken is IEventHubPartitionLocation location
                && !IStreamPartition.AreDifferent(settings.Partition, earliestSubscriptionToken)
                && long.TryParse(location.EventHubOffset, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            {
                this.checkpointer?.Update(location.EventHubOffset, utcNow, CancellationToken.None);
            }
        }

        public async Task Shutdown(TimeSpan timeout)
        {
            var watch = Stopwatch.StartNew();
            try
            {
                // if receiver was already shutdown, do nothing
                if (ReceiverShutdown == Interlocked.Exchange(ref this.receiverState, ReceiverShutdown))
                {
                    return;
                }

                LogInfoStoppingReadingFromEventHubPartition(this.settings.Hub.EventHubName, this.settings.Partition);

                var shutdownExceptions = new List<Exception>();

                try
                {
                    // Flush the checkpoint before disposing the cache or closing the receiver,
                    // so the latest processed offset is persisted and not replayed on restart.
                    if (this.checkpointer != null)
                    {
                        using var flushCancellation = timeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(timeout);
                        await this.checkpointer.FlushAsync(flushCancellation?.Token ?? CancellationToken.None);
                    }
                }
                catch (Exception ex)
                {
                    shutdownExceptions.Add(ex);
                }

                // clear cache and receiver
                IEventHubQueueCache? localCache = Interlocked.Exchange(ref this.cache, null);

                var localReceiver = Interlocked.Exchange(ref this.receiver, null);

                // start closing receiver
                Task closeTask = Task.CompletedTask;
                using var closeCancellation = timeout == Timeout.InfiniteTimeSpan ? null : new CancellationTokenSource(timeout);
                var closeCancellationToken = closeCancellation?.Token ?? CancellationToken.None;
                try
                {
                    if (localReceiver != null)
                    {
                        closeTask = localReceiver.CloseAsync(closeCancellationToken);
                    }
                }
                catch (Exception ex)
                {
                    shutdownExceptions.Add(ex);
                }

                // dispose of cache
                try
                {
                    localCache?.Dispose();
                }
                catch (Exception ex)
                {
                    shutdownExceptions.Add(ex);
                }

                // finish return receiver closing task
                try
                {
                    await closeTask.WaitAsync(closeCancellationToken);
                }
                catch (Exception ex)
                {
                    shutdownExceptions.Add(ex);
                }

                ThrowIfAny(shutdownExceptions);

                watch.Stop();
                this.monitor?.TrackShutdown(true, watch.Elapsed, null);
            }
            catch (Exception ex)
            {
                watch.Stop();
                this.monitor?.TrackShutdown(false, watch.Elapsed, ex);
                throw;
            }

            static void ThrowIfAny(List<Exception> exceptions)
            {
                if (exceptions.Count == 1)
                {
                    ExceptionDispatchInfo.Capture(exceptions[0]).Throw();
                }

                if (exceptions.Count > 1)
                {
                    throw new AggregateException(exceptions);
                }
            }
        }

        private static IEventHubReceiver CreateReceiver(EventHubPartitionSettings partitionSettings, string offset, ILogger logger)
        {
            return new EventHubReceiverProxy(partitionSettings, offset, logger);
        }

        /// <summary>
        /// For test purpose. ConfigureDataGeneratorForStream will configure a data generator for the stream
        /// </summary>
        /// <param name="streamId"></param>
        internal void ConfigureDataGeneratorForStream(StreamId streamId)
        {
            (this.receiver as EventHubPartitionGeneratorReceiver)?.ConfigureDataGeneratorForStream(streamId);
        }

        internal void StopProducingOnStream(StreamId streamId)
        {
            (this.receiver as EventHubPartitionGeneratorReceiver)?.StopProducingOnStream(streamId);
        }

        [GenerateSerializer]
        internal class StreamActivityNotificationBatch : IBatchContainer, IStreamPartition
        {
            [Id(0)]
            public StreamPosition Position { get; }

            [Id(1)]
            public string PartitionId { get; }

            public StreamId StreamId => this.Position.StreamId;
            public StreamSequenceToken SequenceToken => this.Position.SequenceToken;

            public StreamActivityNotificationBatch(StreamPosition position, string partitionId)
            {
                // Decorators can forward only the token. Preserve the adapter's original
                // position when qualifying a token it may share with its cache.
                this.Position = position.SequenceToken is EventHubSequenceToken { PartitionId: null } token
                    ? new StreamPosition(position.StreamId, token.WithPartition(partitionId))
                    : position;
                PartitionId = partitionId;
            }

            public IEnumerable<Tuple<T, StreamSequenceToken>> GetEvents<T>() { throw new NotSupportedException(); }
            public bool ImportRequestContext() { throw new NotSupportedException(); }
        }

        private class Cursor(IEventHubQueueCache cache, string partition, object cursor) : IQueueCacheCursor
        {
            private IBatchContainer? current;

            public Cursor(IEventHubQueueCache cache, string partition, StreamId streamId, StreamSequenceToken? token)
#pragma warning disable CS0618 // Preserve the exact legacy exception and cursor behavior.
                : this(cache, partition, cache.GetCursor(streamId, token))
#pragma warning restore CS0618
            {
            }

            public void Dispose()
            {
            }

            public IBatchContainer? GetCurrent(out Exception? exception)
            {
                exception = null;
                return this.current;
            }

            [Obsolete("Use MoveNextWithResult instead.")]
            public bool MoveNext()
            {
#pragma warning disable CS0618 // Preserve the exact legacy exception and cursor behavior.
                if (!cache.TryGetNextMessage(cursor, out var next))
#pragma warning restore CS0618
                {
                    this.current = null;
                    return false;
                }

                SetCurrent(next);
                return true;
            }

            public QueueCacheCursorMoveResult MoveNextWithResult()
            {
                var result = cache.TryGetNextMessageWithResult(cursor, out var next);
                SetCurrent(result.Kind == QueueCacheCursorMoveResultKind.Success ? next : null);
                return result;
            }

            private void SetCurrent(IBatchContainer? batch)
            {
                // The cache reconstructs a batch separately from the stream activity notification.
                // Qualify its stored token before the batch is delivered to a consumer.
                if (batch is EventHubBatchContainer eventHubBatch)
                {
                    eventHubBatch.SetPartition(partition);
                }

                current = batch;
            }

            public void Refresh(StreamSequenceToken? token)
            {
                cache.Refresh(cursor, token);
            }

            public void RecordDeliveryFailure()
            {
            }
        }

        [LoggerMessage(
            Level = LogLevel.Information,
            Message = "Initializing EventHub partition {EventHubName}-{Partition}."
        )]
        private partial void LogInfoInitializingEventHubPartition(string eventHubName, string partition);

        [LoggerMessage(
            Level = LogLevel.Information,
            Message = "Stopping reading from EventHub partition {EventHubName}-{Partition}"
        )]
        private partial void LogInfoStoppingReadingFromEventHubPartition(string eventHubName, string partition);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)OrleansEventHubErrorCode.FailedPartitionRead,
            Message = "Retrying initialization of EventHub partition {EventHubName}-{Partition}."
        )]
        private partial void LogWarningRetryingInitializationOfEventHubPartition(string eventHubName, string partition);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)OrleansEventHubErrorCode.FailedPartitionRead,
            Message = "Failed to read from EventHub partition {EventHubName}-{Partition}"
        )]
        private partial void LogWarningFailedToReadFromEventHubPartition(string eventHubName, string partition, Exception exception);
    }
}
