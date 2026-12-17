using System;

namespace Orleans.Streams
{
    /// <summary>
    /// Stores a persistent stream queue checkpoint.
    /// </summary>
    [Serializable]
    [GenerateSerializer]
    public class StreamCheckpointerGrainState
    {
        /// <summary>
        /// Gets or sets the persisted checkpoint.
        /// </summary>
        [Id(0)]
        public string Checkpoint { get; set; } = string.Empty;

        /// <summary>
        /// Gets or sets the persisted sequence number watermark.
        /// </summary>
        [Id(1)]
        public long? SequenceNumber { get; set; }

        /// <summary>
        /// Gets or sets the persisted UTC enqueue timestamp watermark.
        /// </summary>
        [Id(2)]
        public DateTimeOffset? EnqueuedTimeUtc { get; set; }
    }
}
