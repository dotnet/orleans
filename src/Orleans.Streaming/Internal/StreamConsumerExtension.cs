using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Streams.Core;

namespace Orleans.Streams
{
    internal interface IStreamSubscriptionHandle
    {
        Task<StreamHandshakeToken?> DeliverItem(object item, StreamSequenceToken currentToken, StreamHandshakeToken? handshakeToken);
        Task<StreamHandshakeToken?> DeliverBatch(IBatchContainer item, StreamHandshakeToken? handshakeToken);
        Task CompleteStream();
        Task ErrorInStream(Exception exc);
        StreamHandshakeToken? GetSequenceToken();
    }

    /// <summary>
    /// The extension multiplexes all stream related messages to this grain between different streams and their stream observers.
    ///
    /// On the silo, we have one extension object per activation and this extension multiplexes all streams on this activation
    ///     (streams of all types and ids: different stream ids and different stream providers).
    /// On the client, we have one extension per stream (we bind an extension for every StreamConsumer, therefore every stream has its own extension).
    /// </summary>
    [Serializable]
    [GenerateSerializer]
    internal sealed partial class StreamConsumerExtension : IStreamConsumerExtension
    {
        [Id(0)]
        private readonly IStreamProviderRuntime providerRuntime;
        [Id(1)]
        private readonly ConcurrentDictionary<GuidId, IStreamSubscriptionHandle> allStreamObservers = new(); // map to different ObserversCollection<T> of different Ts.
        [Id(2)]
        private readonly ILogger logger;
        [NonSerialized]
        private readonly string clusterId;
        private const int MAXIMUM_ITEM_STRING_LOG_LENGTH = 128;
        [NonSerialized]
        private readonly IGrainContext? _grainContext;
        [NonSerialized]
        private readonly SiloAddress? _siloAddress;
        [NonSerialized]
        private Dictionary<GuidId, TaskCompletionSource>? _recoveries;

        private IStreamSubscriptionObserver? StreamSubscriptionObserver =>
            _grainContext?.GrainInstance as IStreamSubscriptionObserver;

        private bool IsStatelessWorker => _grainContext is ActivationData { IsStatelessWorker: true };

        internal StreamConsumerExtension(IStreamProviderRuntime providerRt, IGrainContext? grainContext = null)
        {
            _grainContext = grainContext;
            providerRuntime = providerRt;
            logger = providerRt.ServiceProvider.GetRequiredService<ILogger<StreamConsumerExtension>>();
            clusterId = providerRt.ServiceProvider.GetRequiredService<IOptions<ClusterOptions>>().Value.ClusterId;
            _siloAddress = providerRt.ServiceProvider.GetService<ILocalSiloDetails>()?.SiloAddress;
        }

        // Serialize recovery only for the same subscription. A provisional observer must never
        // become another attempt's rollback target, even across independently deserialized handles.
        internal async ValueTask<ObserverRecovery> BeginRecovery(GuidId subscriptionId)
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            TaskCompletionSource? previous;
            lock (allStreamObservers)
            {
                _recoveries ??= [];
                _recoveries.TryGetValue(subscriptionId, out previous);
                _recoveries[subscriptionId] = completion;
            }

            if (previous is not null)
            {
                await previous.Task;
            }

            return new ObserverRecovery(this, subscriptionId, completion);
        }

        internal sealed class ObserverRecovery(StreamConsumerExtension owner, GuidId subscriptionId, TaskCompletionSource completion) : IDisposable
        {
            private IStreamSubscriptionHandle? _previous;
            private IStreamSubscriptionHandle? _provisional;

            internal void Capture(IStreamSubscriptionHandle handle)
            {
                owner.allStreamObservers.TryGetValue(subscriptionId, out _previous);
                _provisional = handle;
            }

            internal void Commit() => _provisional = null;

            public void Dispose()
            {
                var observers = owner.allStreamObservers;
                lock (observers)
                {
                    // Handles compare equal by subscription id. Restore only if this attempt still owns the slot.
                    if (_provisional is not null && observers.TryGetValue(subscriptionId, out var current)
                        && ReferenceEquals(current, _provisional))
                    {
                        if (_previous is null)
                        {
                            observers.TryRemove(subscriptionId, out _);
                        }
                        else
                        {
                            observers[subscriptionId] = _previous;
                        }
                    }

                    if (owner._recoveries![subscriptionId] == completion)
                    {
                        owner._recoveries.Remove(subscriptionId);
                    }
                }

                completion.SetResult();
            }
        }

        internal StreamSubscriptionHandleImpl<T> SetObserver<T>(
            GuidId subscriptionId,
            StreamImpl<T> stream,
            IAsyncObserver<T>? observer,
            IAsyncBatchObserver<T>? batchObserver,
            StreamSequenceToken? token,
            StreamSubscriptionStartPosition? startPosition,
            string? filterData,
            StreamSubscriptionHandleImpl<T>.SharedHandshakeState? handshakeState = null,
            ObserverRecovery? recovery = null)
        {
            if (null == stream) throw new ArgumentNullException(nameof(stream));
            startPosition?.Validate();
            if (IsStatelessWorker && token is not null)
            {
                throw new InvalidOperationException("Stateless worker stream subscriptions use provider-managed live delivery and require a null sequence token.");
            }
            if (IsStatelessWorker && startPosition is not null and not StreamSubscriptionStartPosition.Latest)
            {
                throw new InvalidOperationException("Stateless worker stream subscriptions use provider-managed live delivery and require the latest start position.");
            }
            if (SubscriptionMarker.IsImplicitSubscription(subscriptionId.Guid)
                && startPosition is not null and not StreamSubscriptionStartPosition.Latest)
            {
                throw new InvalidOperationException("Implicit stream subscriptions use the latest start position.");
            }

            try
            {
                LogDebugAddObserver(providerRuntime.ExecutingEntityIdentity(), stream.InternalStreamId);

                var handle = new StreamSubscriptionHandleImpl<T>(
                    subscriptionId,
                    observer,
                    batchObserver,
                    stream,
                    token,
                    startPosition,
                    filterData,
                    disableHandshake: IsStatelessWorker,
                    handshakeState: handshakeState,
                    siloAddress: _siloAddress,
                    clusterId: clusterId);
                lock (allStreamObservers)
                {
                    recovery?.Capture(handle);
                    allStreamObservers[subscriptionId] = handle;
                }

                return handle;
            }
            catch (Exception exc)
            {
                LogErrorAddObserver(providerRuntime.ExecutingEntityIdentity(), stream.InternalStreamId, exc);
                throw;
            }
        }

        public bool RemoveObserver(GuidId subscriptionId)
        {
            lock (allStreamObservers)
            {
                return allStreamObservers.TryRemove(subscriptionId, out _);
            }
        }

        public Task<StreamHandshakeToken?> DeliverImmutable(GuidId subscriptionId, QualifiedStreamId streamId, object item, StreamSequenceToken currentToken, StreamHandshakeToken? handshakeToken, CancellationToken cancellationToken)
        {
            return DeliverMutable(subscriptionId, streamId, item, currentToken, handshakeToken, cancellationToken);
        }

        public async Task<StreamHandshakeToken?> DeliverMutable(GuidId subscriptionId, QualifiedStreamId streamId, object item, StreamSequenceToken currentToken, StreamHandshakeToken? handshakeToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogTraceDeliverItem(new(item), subscriptionId);
            if (allStreamObservers.TryGetValue(subscriptionId, out var observer))
            {
                return await observer.DeliverItem(item, currentToken, handshakeToken);
            }
            else if (StreamSubscriptionObserver is { } streamSubscriptionObserver)
            {
                var streamProvider = this.providerRuntime.ServiceProvider.GetKeyedService<IStreamProvider>(streamId.ProviderName);
                if (streamProvider != null)
                {
                    var subscriptionHandlerFactory = new StreamSubscriptionHandlerFactory(streamProvider, streamId, streamId.ProviderName, subscriptionId);
                    await streamSubscriptionObserver.OnSubscribed(subscriptionHandlerFactory);
                    //check if an observer were attached after handling the new subscription, deliver on it if attached
                    if (allStreamObservers.TryGetValue(subscriptionId, out observer))
                    {
                        return await observer.DeliverItem(item, currentToken, handshakeToken);
                    }
                }
            }

            LogWarningNoStreamForItem(
                providerRuntime.ExecutingEntityIdentity(),
                subscriptionId);

            // We got an item when we don't think we're the subscriber. This is a normal race condition.
            // We can drop the item on the floor, or pass it to the rendezvous, or ...
            return default;
        }

        public async Task<StreamHandshakeToken?> DeliverBatch(GuidId subscriptionId, QualifiedStreamId streamId, IBatchContainer batch, StreamHandshakeToken? handshakeToken, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogTraceDeliverBatch(batch, subscriptionId);

            if (allStreamObservers.TryGetValue(subscriptionId, out var observer))
            {
                return await observer.DeliverBatch(batch, handshakeToken);
            }
            else if (StreamSubscriptionObserver is { } streamSubscriptionObserver)
            {
                var streamProvider = this.providerRuntime.ServiceProvider.GetKeyedService<IStreamProvider>(streamId.ProviderName);
                if (streamProvider != null)
                {
                    var subscriptionHandlerFactory = new StreamSubscriptionHandlerFactory(streamProvider, streamId, streamId.ProviderName, subscriptionId);
                    await streamSubscriptionObserver.OnSubscribed(subscriptionHandlerFactory);
                    // check if an observer were attached after handling the new subscription, deliver on it if attached
                    if (allStreamObservers.TryGetValue(subscriptionId, out observer))
                    {
                        return await observer.DeliverBatch(batch, handshakeToken);
                    }
                }
            }

            LogWarningNoStreamForBatch(
                providerRuntime.ExecutingEntityIdentity(),
                subscriptionId);

            // We got an item when we don't think we're the subscriber. This is a normal race condition.
            // We can drop the item on the floor, or pass it to the rendezvous, or ...
            return default;
        }

        public Task CompleteStream(GuidId subscriptionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogTraceCompleteStream(subscriptionId);

            if (allStreamObservers.TryGetValue(subscriptionId, out var observer))
                return observer.CompleteStream();

            LogWarningNoStreamForComplete(
                providerRuntime.ExecutingEntityIdentity(),
                subscriptionId);

            // We got an item when we don't think we're the subscriber. This is a normal race condition.
            // We can drop the item on the floor, or pass it to the rendezvous, or ...
            return Task.CompletedTask;
        }

        public Task ErrorInStream(GuidId subscriptionId, Exception exc, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            LogTraceErrorInStream(subscriptionId, exc);

            if (allStreamObservers.TryGetValue(subscriptionId, out var observer))
                return observer.ErrorInStream(exc);

            LogWarningNoStreamForError(
                providerRuntime.ExecutingEntityIdentity(),
                subscriptionId,
                exc);

            // We got an item when we don't think we're the subscriber. This is a normal race condition.
            // We can drop the item on the floor, or pass it to the rendezvous, or ...
            return Task.CompletedTask;
        }

        public Task<StreamHandshakeToken?> GetSequenceToken(GuidId subscriptionId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(allStreamObservers.TryGetValue(subscriptionId, out var observer) ? observer.GetSequenceToken() : null);
        }

        internal int DiagCountStreamObservers<T>(QualifiedStreamId streamId)
        {
            return allStreamObservers.Count(o => o.Value is StreamSubscriptionHandleImpl<T> i && i.SameStreamId(streamId));
        }

        internal List<StreamSubscriptionHandleImpl<T>> GetAllStreamHandles<T>()
        {
            var ls = new List<StreamSubscriptionHandleImpl<T>>();
            foreach (var o in allStreamObservers)
            {
                if (o.Value is StreamSubscriptionHandleImpl<T> i) ls.Add(i);
            }
            return ls;
        }

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "{Grain} AddObserver for stream {StreamId}")]
        private partial void LogDebugAddObserver(string grain, StreamId streamId);

        [LoggerMessage(
            Level = LogLevel.Error,
            EventId = (int)ErrorCode.StreamProvider_AddObserverException,
            Message = "{Grain} StreamConsumerExtension.AddObserver({StreamId}) caught exception."
        )]
        private partial void LogErrorAddObserver(string grain, StreamId streamId, Exception exception);

        private struct ItemWithMaxLength(object item)
        {
            public override string ToString()
            {
                var itemString = item.ToString()!;
                return (itemString.Length > MAXIMUM_ITEM_STRING_LOG_LENGTH) ? itemString[..MAXIMUM_ITEM_STRING_LOG_LENGTH] + "..." : itemString;
            }
        }

        [LoggerMessage(
            Level = LogLevel.Trace,
            Message = "DeliverItem {Item} for subscription {Subscription}")]
        private partial void LogTraceDeliverItem(ItemWithMaxLength item, GuidId subscription);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)ErrorCode.StreamProvider_NoStreamForItem,
            Message = "{Grain} got an item for subscription {Subscription}, but I don't have any subscriber for that stream. Dropping on the floor.")]
        private partial void LogWarningNoStreamForItem(string grain, GuidId subscription);

        [LoggerMessage(
            Level = LogLevel.Trace,
            Message = "DeliverBatch {Batch} for subscription {Subscription}")]
        private partial void LogTraceDeliverBatch(IBatchContainer batch, GuidId subscription);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)ErrorCode.StreamProvider_NoStreamForBatch,
            Message = "{Grain} got an item for subscription {Subscription}, but I don't have any subscriber for that stream. Dropping on the floor.")]
        private partial void LogWarningNoStreamForBatch(string grain, GuidId subscription);

        [LoggerMessage(
            Level = LogLevel.Trace,
            Message = "CompleteStream for subscription {SubscriptionId}")]
        private partial void LogTraceCompleteStream(GuidId subscriptionId);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)ErrorCode.StreamProvider_NoStreamForItem,
            Message = "{Grain} got a Complete for subscription {Subscription}, but I don't have any subscriber for that stream. Dropping on the floor.")]
        private partial void LogWarningNoStreamForComplete(string grain, GuidId subscription);

        [LoggerMessage(
            Level = LogLevel.Trace,
            Message = "Error in stream for subscription {Subscription}")]
        private partial void LogTraceErrorInStream(GuidId subscription, Exception exception);

        [LoggerMessage(
            Level = LogLevel.Warning,
            EventId = (int)ErrorCode.StreamProvider_NoStreamForItem,
            Message = "{Grain} got an error for subscription {Subscription}, but I don't have any subscriber for that stream. Dropping on the floor.")]
        private partial void LogWarningNoStreamForError(string grain, GuidId subscription, Exception exception);
    }
}
