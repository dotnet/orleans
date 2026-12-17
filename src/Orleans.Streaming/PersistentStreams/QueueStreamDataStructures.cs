using System;
using Microsoft.Extensions.Logging;
using Orleans.Runtime;

namespace Orleans.Streams
{
    internal enum StreamHandshakeState : byte
    {
        Resolved,
        Pending,
        RefreshRequested,
        Unresolved
    }

    [Serializable]
    internal enum StreamConsumerDataState
    {
        Active, // Indicates that events are activly being delivered to this consumer.
        Inactive, // Indicates that events are not activly being delivered to this consumers.  If adapter produces any events on this consumers stream, the agent will need begin delivering events
    }

    [Serializable]
    [GenerateSerializer]
    internal sealed class StreamConsumerData
    {
        [Id(0)]
        public GuidId SubscriptionId;
        [Id(1)]
        public QualifiedStreamId StreamId;
        [Id(2)]
        public IStreamConsumerExtension StreamConsumer;
        [Id(3)]
        public StreamConsumerDataState State = StreamConsumerDataState.Inactive;
        [Id(4)]
        public IQueueCacheCursor? Cursor;
        [Id(5)]
        public StreamHandshakeToken? LastToken;
        [Id(6)]
        public string? FilterData;

        [NonSerialized]
        public bool IsRegistered = false;
        [NonSerialized]
        public StreamSequenceToken? PendingStartToken;
        [NonSerialized]
        public IBatchContainer? PendingBatch;
        [NonSerialized]
        public bool StartPositionIsProviderDefault;

        /// <summary>
        /// The sequence token of the last batch processed (delivered or filtered) by this subscription.
        /// Used by the pulling agent's periodic scan to compute the delivery-based checkpoint watermark.
        /// </summary>
        [NonSerialized]
        public StreamSequenceToken? LastProcessedToken;

        [NonSerialized]
        public int PendingHandshakes;
        [NonSerialized]
        public long HandshakeGeneration;
        [NonSerialized]
        public StreamHandshakeState HandshakeState;
        public bool HasUnresolvedHandshake => HandshakeState != StreamHandshakeState.Resolved;
        [NonSerialized]
        public long HandshakeRequestId;

        public StreamConsumerData(GuidId subscriptionId, QualifiedStreamId streamId, IStreamConsumerExtension streamConsumer, string? filterData)
        {
            SubscriptionId = subscriptionId;
            StreamId = streamId;
            StreamConsumer = streamConsumer;
            FilterData = filterData;
        }

        internal void SafeDisposeCursor(ILogger logger)
        {
            PendingBatch = null;
            if (Cursor is { } cursor)
            {
                Cursor = null;
                // kill cursor activity and ensure it does not start again on this consumer data.
                try
                {
                    cursor.Dispose();
                }
                catch (Exception ex)
                {
                    string? caller = null;
                    try
                    {
                        caller = $"Cursor.Dispose on stream {StreamId}, StreamConsumer {StreamConsumer} has thrown exception.";
                    }
                    catch { }
                    Utils.LogIgnoredException(logger, ex, caller);
                }
            }
        }
    }
}
