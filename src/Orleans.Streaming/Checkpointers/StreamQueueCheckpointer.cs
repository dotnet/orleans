using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orleans.Streams;

internal interface IWatermarkStreamCheckpointStore : IStreamCheckpointStore
{
    ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber, DateTimeOffset? EnqueuedTimeUtc)> LoadWithWatermark(
        CancellationToken cancellationToken);

    ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber, DateTimeOffset? EnqueuedTimeUtc)> UpdateWithWatermark(
        string checkpoint,
        long? sequenceNumber,
        DateTimeOffset? enqueuedTimeUtc,
        string expectedVersion,
        CancellationToken cancellationToken);
}

/// <summary>
/// Coalesces and persists stream queue checkpoints using an <see cref="IStreamCheckpointStore"/>.
/// </summary>
public sealed class StreamQueueCheckpointer : IStreamQueueCheckpointer<string>
{
    private readonly IStreamCheckpointStore _store;
    private readonly StreamQueueCheckpointerOptions _options;
    private readonly object _lock = new();

    private string _latestCheckpoint = string.Empty;
    private long? _latestSequenceNumber;
    private DateTimeOffset? _latestEnqueuedTimeUtc;
    private StreamCheckpointStoreState _persistedState = new(string.Empty, string.Empty);
    private long? _persistedSequenceNumber;
    private DateTimeOffset? _persistedEnqueuedTimeUtc;
    private bool _persistsWatermark;
    private Task _inProgressSave = Task.CompletedTask;
    private DateTime? _throttleSavesUntilUtc;

    /// <summary>
    /// Initializes a new instance of the <see cref="StreamQueueCheckpointer"/> class.
    /// </summary>
    /// <param name="store">The checkpoint store.</param>
    /// <param name="options">The checkpointer options.</param>
    public StreamQueueCheckpointer(IStreamCheckpointStore store, StreamQueueCheckpointerOptions options)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(options);
        if (options.PersistInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options),
                options.PersistInterval,
                $"{nameof(StreamQueueCheckpointerOptions.PersistInterval)} must be greater than zero.");
        }

        _store = store;
        _options = options;
    }

    /// <inheritdoc />
    public bool CheckpointExists
    {
        get
        {
            lock (_lock)
            {
                return !string.IsNullOrEmpty(_latestCheckpoint);
            }
        }
    }

    /// <inheritdoc />
    [Obsolete("Use the overload which accepts a CancellationToken.")]
    public Task<string> Load() => Load(CancellationToken.None);

    /// <inheritdoc />
    public async Task<string> Load(CancellationToken cancellationToken)
    {
        StreamCheckpointStoreState state;
        long? sequenceNumber = null;
        DateTimeOffset? enqueuedTimeUtc = null;
        if (_store is IWatermarkStreamCheckpointStore watermarkStore)
        {
            (state, sequenceNumber, enqueuedTimeUtc) = await watermarkStore.LoadWithWatermark(cancellationToken);
        }
        else
        {
            state = await _store.Load(cancellationToken);
        }

        lock (_lock)
        {
            _latestCheckpoint = state.Checkpoint;
            _latestSequenceNumber = sequenceNumber;
            _latestEnqueuedTimeUtc = enqueuedTimeUtc;
            _persistedState = state;
            _persistedSequenceNumber = sequenceNumber;
            _persistedEnqueuedTimeUtc = enqueuedTimeUtc;
            _persistsWatermark = _store is IWatermarkStreamCheckpointStore;
        }

        return state.Checkpoint;
    }

    /// <inheritdoc />
    [Obsolete("Use the overload which accepts a CancellationToken.")]
    public void Update(string offset, DateTime utcNow)
        => Update(offset, utcNow, CancellationToken.None);

    /// <inheritdoc />
    public void Update(string offset, DateTime utcNow, CancellationToken cancellationToken)
        => Update(offset, sequenceNumber: null, enqueuedTimeUtc: null, utcNow, cancellationToken);

    /// <inheritdoc />
    public void Update(
        string offset,
        long? sequenceNumber,
        DateTimeOffset? enqueuedTimeUtc,
        DateTime utcNow,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(offset);
        cancellationToken.ThrowIfCancellationRequested();

        lock (_lock)
        {
            if (string.Equals(_latestCheckpoint, offset, StringComparison.Ordinal))
            {
                _latestSequenceNumber ??= sequenceNumber;
                _latestEnqueuedTimeUtc ??= enqueuedTimeUtc;

                if ((string.Equals(_persistedState.Checkpoint, offset, StringComparison.Ordinal)
                        && (!_persistsWatermark
                            || (_persistedSequenceNumber == _latestSequenceNumber
                                && _persistedEnqueuedTimeUtc == _latestEnqueuedTimeUtc)))
                    || !_inProgressSave.IsCompleted
                    || (_throttleSavesUntilUtc.HasValue && _throttleSavesUntilUtc.Value > utcNow))
                {
                    return;
                }

                _throttleSavesUntilUtc = utcNow + _options.PersistInterval;
                _inProgressSave = Save(offset, _latestSequenceNumber, _latestEnqueuedTimeUtc, cancellationToken);
                _inProgressSave.Ignore();
                return;
            }

            if ((_options.CheckpointComparer is not null || sequenceNumber.HasValue || _latestSequenceNumber.HasValue)
                && !string.IsNullOrEmpty(_latestCheckpoint)
                && StreamCheckpointWatermarkComparer.Compare(
                    offset,
                    sequenceNumber,
                    enqueuedTimeUtc,
                    _latestCheckpoint,
                    _latestSequenceNumber,
                    _latestEnqueuedTimeUtc,
                    _options.CheckpointComparer) <= 0)
            {
                return;
            }

            _latestCheckpoint = offset;
            _latestSequenceNumber = sequenceNumber;
            _latestEnqueuedTimeUtc = enqueuedTimeUtc;
            if (_throttleSavesUntilUtc.HasValue
                && (_throttleSavesUntilUtc.Value > utcNow || !_inProgressSave.IsCompleted))
            {
                return;
            }

            _throttleSavesUntilUtc = utcNow + _options.PersistInterval;
            _inProgressSave = Save(offset, sequenceNumber, enqueuedTimeUtc, cancellationToken);
            _inProgressSave.Ignore();
        }
    }

    /// <inheritdoc />
    public async Task FlushAsync(CancellationToken cancellationToken)
    {
        var retryingSave = false;
        while (true)
        {
            Task inProgressSave;
            lock (_lock)
            {
                inProgressSave = _inProgressSave;
            }

            if (retryingSave)
            {
                await inProgressSave.WaitAsync(cancellationToken);
            }
            else
            {
                try
                {
                    await inProgressSave.WaitAsync(cancellationToken);
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                }

                cancellationToken.ThrowIfCancellationRequested();
            }

            lock (_lock)
            {
                if (!ReferenceEquals(inProgressSave, _inProgressSave))
                {
                    retryingSave = false;
                    continue;
                }

                if (string.Equals(_persistedState.Checkpoint, _latestCheckpoint, StringComparison.Ordinal)
                    && (!_persistsWatermark
                        || (_persistedSequenceNumber == _latestSequenceNumber
                            && _persistedEnqueuedTimeUtc == _latestEnqueuedTimeUtc)))
                {
                    return;
                }

                _inProgressSave = Save(_latestCheckpoint, _latestSequenceNumber, _latestEnqueuedTimeUtc, cancellationToken);
                retryingSave = true;
            }
        }
    }

    private async Task Save(
        string checkpoint,
        long? sequenceNumber,
        DateTimeOffset? enqueuedTimeUtc,
        CancellationToken cancellationToken)
    {
        string expectedVersion;
        lock (_lock)
        {
            expectedVersion = _persistedState.Version;
        }

        while (true)
        {
            StreamCheckpointStoreState persistedState;
            long? persistedSequenceNumber = null;
            DateTimeOffset? persistedEnqueuedTimeUtc = null;
            if (_store is IWatermarkStreamCheckpointStore watermarkStore)
            {
                (persistedState, persistedSequenceNumber, persistedEnqueuedTimeUtc) =
                    await watermarkStore.UpdateWithWatermark(
                        checkpoint,
                        sequenceNumber,
                        enqueuedTimeUtc,
                        expectedVersion,
                        cancellationToken);
            }
            else
            {
                persistedState = await _store.Update(checkpoint, expectedVersion, cancellationToken);
            }

            lock (_lock)
            {
                _persistedState = persistedState;
                _persistedSequenceNumber = persistedSequenceNumber;
                _persistedEnqueuedTimeUtc = persistedEnqueuedTimeUtc;
                if (string.Equals(persistedState.Checkpoint, checkpoint, StringComparison.Ordinal))
                {
                    if ((sequenceNumber.HasValue && !persistedSequenceNumber.HasValue)
                        || (enqueuedTimeUtc.HasValue && !persistedEnqueuedTimeUtc.HasValue))
                    {
                        _persistsWatermark = false;
                    }

                    return;
                }

                if (_options.CheckpointComparer is not { } comparer
                    && !sequenceNumber.HasValue
                    && !persistedSequenceNumber.HasValue)
                {
                    _latestCheckpoint = persistedState.Checkpoint;
                    _latestSequenceNumber = persistedSequenceNumber;
                    _latestEnqueuedTimeUtc = persistedEnqueuedTimeUtc;
                    return;
                }

                if (StreamCheckpointWatermarkComparer.Compare(
                    _latestCheckpoint,
                    _latestSequenceNumber,
                    _latestEnqueuedTimeUtc,
                    persistedState.Checkpoint,
                    persistedSequenceNumber,
                    persistedEnqueuedTimeUtc,
                    _options.CheckpointComparer) <= 0)
                {
                    _latestCheckpoint = persistedState.Checkpoint;
                    _latestSequenceNumber = persistedSequenceNumber;
                    _latestEnqueuedTimeUtc = persistedEnqueuedTimeUtc;
                }

                if (StreamCheckpointWatermarkComparer.Compare(
                    checkpoint,
                    sequenceNumber,
                    enqueuedTimeUtc,
                    persistedState.Checkpoint,
                    persistedSequenceNumber,
                    persistedEnqueuedTimeUtc,
                    _options.CheckpointComparer) <= 0)
                {
                    return;
                }

                expectedVersion = persistedState.Version;
            }
        }
    }
}
