using System;
using System.Threading;
using System.Threading.Tasks;
using Orleans.Placement;
using Orleans.Providers;
using Orleans.Runtime;

namespace Orleans.Streams
{
    /// <summary>
    /// Persists a stream queue checkpoint using Orleans grain storage.
    /// </summary>
    [PreferLocalPlacement]
    [GrainType("stream.checkpoint")]
    public class StreamCheckpointGrain : Grain, IStreamCheckpointerGrain, IWatermarkStreamCheckpointerGrain
    {
        internal const string StateName = "chk";
        private readonly IPersistentState<StreamCheckpointerGrainState> _state;

        /// <summary>
        /// Initializes a new instance of the <see cref="StreamCheckpointGrain"/> class.
        /// </summary>
        /// <param name="state">The persistent checkpoint state.</param>
        public StreamCheckpointGrain(
            [PersistentState(StateName, ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME)]
            IPersistentState<StreamCheckpointerGrainState> state)
        {
            _state = state;
        }

        /// <inheritdoc />
        public ValueTask<string> Load(CancellationToken cancellationToken)
        {
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<string>(cancellationToken)
                : ValueTask.FromResult(_state.State.Checkpoint);
        }

        ValueTask<StreamCheckpointWatermark> IWatermarkStreamCheckpointerGrain.LoadWithWatermark(
            CancellationToken cancellationToken)
        {
            return cancellationToken.IsCancellationRequested
                ? ValueTask.FromCanceled<StreamCheckpointWatermark>(cancellationToken)
                : ValueTask.FromResult(new StreamCheckpointWatermark(
                    _state.State.Checkpoint,
                    _state.State.SequenceNumber));
        }

        /// <inheritdoc />
        public async ValueTask<string> Update(
            string offset,
            string expectedCheckpoint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var currentSequenceNumber = _state.State.SequenceNumber;
            var nextSequenceNumber = string.Equals(_state.State.Checkpoint, offset, StringComparison.Ordinal)
                ? currentSequenceNumber
                : null;
            var result = await ((IWatermarkStreamCheckpointerGrain)this).UpdateWithWatermark(
                offset,
                nextSequenceNumber,
                expectedCheckpoint,
                currentSequenceNumber,
                cancellationToken);
            return result.Checkpoint;
        }

        async ValueTask<StreamCheckpointWatermark> IWatermarkStreamCheckpointerGrain.UpdateWithWatermark(
            string offset,
            long? sequenceNumber,
            string expectedCheckpoint,
            long? expectedSequenceNumber,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!string.Equals(_state.State.Checkpoint, expectedCheckpoint, StringComparison.Ordinal)
                || _state.State.SequenceNumber != expectedSequenceNumber)
            {
                return new StreamCheckpointWatermark(
                    _state.State.Checkpoint,
                    _state.State.SequenceNumber);
            }

            var previousCheckpoint = _state.State.Checkpoint;
            var previousSequenceNumber = _state.State.SequenceNumber;
            _state.State.Checkpoint = offset;
            _state.State.SequenceNumber = sequenceNumber;
            try
            {
                await _state.WriteStateAsync(cancellationToken);
            }
            catch
            {
                _state.State.Checkpoint = previousCheckpoint;
                _state.State.SequenceNumber = previousSequenceNumber;
                throw;
            }

            return new StreamCheckpointWatermark(offset, sequenceNumber);
        }
    }

    [PreferLocalPlacement]
    [GrainType("stream.checkpoint.configured")]
    internal sealed class ConfiguredStreamCheckpointGrain
        : StreamCheckpointGrain, IConfiguredStreamCheckpointerGrain
    {
        public ConfiguredStreamCheckpointGrain(
            IGrainContext grainContext,
            IPersistentStateFactory persistentStateFactory)
            : base(persistentStateFactory.Create<StreamCheckpointerGrainState>(
                grainContext,
                new CheckpointStateConfiguration(
                    GrainStreamQueueCheckpointer.GetConfiguredStorageProviderName(
                        grainContext.GrainId.Key.AsSpan()))))
        {
        }

        private sealed class CheckpointStateConfiguration(string storageProviderName) : IPersistentStateConfiguration
        {
            public string StateName => StreamCheckpointGrain.StateName;

            public string StorageName => storageProviderName;
        }
    }
}
