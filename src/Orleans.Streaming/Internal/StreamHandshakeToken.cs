using System;

namespace Orleans.Streams
{
    [Serializable]
    [GenerateSerializer]
    internal abstract class StreamHandshakeToken : IEquatable<StreamHandshakeToken?>
    {
        [Id(0)]
        public StreamSequenceToken? Token { get; private set; }

        public static StreamHandshakeToken? CreateStartToken(StreamSequenceToken? token)
        {
            if (token == null) return default;
            return new StartToken { Token = token };
        }

        public static StreamHandshakeToken CreateStartPositionToken(StreamSubscriptionStartPosition startPosition)
        {
            startPosition.Validate();
            return new StartPositionToken(startPosition);
        }

        public static StreamHandshakeToken? CreateDeliveyToken(StreamSequenceToken? token)
        {
            if (token == null) return default;
            return new DeliveryToken { Token = token };
        }

        private string? PartitionId => (Token as IStreamPartition)?.PartitionId;

        public bool Equals(StreamHandshakeToken? other)
            => HasSamePosition(other) && PartitionId == other?.PartitionId;

        // A legacy peer can echo the position without the partition. This compatibility
        // rule is deliberately separate from equality, which must be transitive.
        public bool Matches(StreamHandshakeToken? other)
            => HasSamePosition(other) && !IStreamPartition.AreDifferent(PartitionId, other?.Token);

        private bool HasSamePosition(StreamHandshakeToken? other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            if (other.GetType() != GetType()) return false;
            if (this is StartPositionToken startPositionToken && other is StartPositionToken otherStartPositionToken)
                return startPositionToken.StartPosition == otherStartPositionToken.StartPosition;
            return Equals(Token, other.Token);
        }

        public override bool Equals(object? obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            if (obj.GetType() != GetType()) return false;
            return Equals((StreamHandshakeToken)obj);
        }

        public override int GetHashCode() => this is StartPositionToken startPositionToken
            ? HashCode.Combine(GetType(), startPositionToken.StartPosition)
            : HashCode.Combine(GetType(), Token, PartitionId);
    }

    [Serializable]
    [GenerateSerializer]
    internal sealed class StartToken : StreamHandshakeToken { }

    [Serializable]
    [GenerateSerializer]
    internal sealed class StartPositionToken : StreamHandshakeToken
    {
        [Id(1)]
        private StreamSubscriptionStartPosition? startPosition;

        public StreamSubscriptionStartPosition StartPosition
            => startPosition ?? StreamSubscriptionStartPosition.EarliestAvailable;

        public StartPositionToken()
        {
        }

        public StartPositionToken(StreamSubscriptionStartPosition startPosition)
        {
            startPosition.Validate();
            this.startPosition = startPosition;
        }
    }

    [Serializable]
    [GenerateSerializer]
    internal sealed class DeliveryToken : StreamHandshakeToken { }
}
