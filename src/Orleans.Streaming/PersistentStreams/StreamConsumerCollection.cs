using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Orleans.Streams
{
    [Serializable]
    [GenerateSerializer]
    internal sealed class StreamConsumerCollection
    {
        [Id(0)]
        private readonly Dictionary<GuidId, StreamConsumerData> queueData; // map of consumers for one stream: from Guid ConsumerId to StreamConsumerData
        [Id(1)]
        private DateTime lastActivityTime;

        [Id(2)]
        public bool StreamRegistered { get; private set; }

        // Not serialized - runtime-only in-flight registration tracking.
        [NonSerialized]
        public Task? RegistrationTask;

        [NonSerialized]
        private Dictionary<GuidId, PubSubSubscriptionState?>? _pendingSubscriptions;

        public StreamConsumerCollection(DateTime now)
        {
            queueData = new Dictionary<GuidId, StreamConsumerData>();
            lastActivityTime = now;
        }

        public void QueueRecovery(PubSubSubscriptionState subscription)
        {
            System.Diagnostics.Debug.Assert(!StreamRegistered);
            _pendingSubscriptions ??= [];
            _pendingSubscriptions[subscription.SubscriptionId] = subscription;
        }

        public ISet<PubSubSubscriptionState> CompleteRegistration(ISet<PubSubSubscriptionState> snapshot)
        {
            StreamRegistered = true;
            if (_pendingSubscriptions is not { } pending)
            {
                return snapshot;
            }

            // Notifications which overtook the reply are newer than the snapshot, including removals.
            foreach (var subscription in snapshot)
            {
                pending.TryAdd(subscription.SubscriptionId, subscription);
            }

            _pendingSubscriptions = null;
            return pending.Values.OfType<PubSubSubscriptionState>().ToHashSet();
        }

        public StreamConsumerData AddConsumer(GuidId subscriptionId, QualifiedStreamId streamId, IStreamConsumerExtension streamConsumer, string? filterData, DateTime now)
        {
            var consumerData = new StreamConsumerData(subscriptionId, streamId, streamConsumer, filterData);
            queueData.Add(subscriptionId, consumerData);
            lastActivityTime = now;
            return consumerData;
        }

        public bool RemoveConsumer(GuidId subscriptionId, ILogger logger)
        {
            if (!StreamRegistered)
            {
                _pendingSubscriptions ??= [];
                _pendingSubscriptions[subscriptionId] = null;
            }

            if (!queueData.Remove(subscriptionId, out var consumer)) return false;

            consumer.HandshakeRequestId++;
            consumer.HandshakeGeneration++;
            consumer.SafeDisposeCursor(logger);
            return true;
        }

        public bool Contains(GuidId subscriptionId)
        {
            return queueData.ContainsKey(subscriptionId);
        }

        public bool TryGetConsumer(GuidId subscriptionId, [MaybeNullWhen(false)] out StreamConsumerData data)
        {
            return queueData.TryGetValue(subscriptionId, out data);
        }

        public IEnumerable<StreamConsumerData> AllConsumers()
        {
            return queueData.Values;
        }

        public void DisposeAll(ILogger logger)
        {
            foreach (StreamConsumerData consumer in queueData.Values)
            {
                consumer.SafeDisposeCursor(logger);
            }
            queueData.Clear();
        }

        public int Count
        {
            get { return queueData.Count; }
        }

        public void RefreshActivity(DateTime now)
        {
            lastActivityTime = now;
        }

        public bool IsInactive(DateTime now, TimeSpan inactivityPeriod)
        {
            // Consider stream inactive (with all its consumers) from the pulling agent perspective if:
            // 1) There were no new events received for that stream in the last inactivityPeriod
            // 2) All consumer for that stream are currently inactive (that is, all cursors are inactive) - 
            //    meaning there is nothing for those consumers in the adapter cache.
            // 3) Consumer handshakes have completed and their positions are reconciled.
            if (now - lastActivityTime < inactivityPeriod) return false;
            return !queueData.Values.Any(data => data.PendingHandshakes != 0 || data.HasUnresolvedHandshake
                || data.State.Equals(StreamConsumerDataState.Active));
        }
    }
}
