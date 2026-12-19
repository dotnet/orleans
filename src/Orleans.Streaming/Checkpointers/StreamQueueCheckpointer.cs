using System;
using System.Threading;
using System.Threading.Tasks;

namespace Orleans.Streams;

internal interface IWatermarkStreamCheckpointStore : IStreamCheckpointStore
{
    bool SupportsWatermark { get; }

    ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber)> LoadWithWatermark(
        CancellationToken cancellationToken);

    ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber)> UpdateWithWatermark(
        string checkpoint,
        long? sequenceNumber,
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
    private StreamCheckpointStoreState _persistedState = new(string.Empty, string.Empty);
    private long? _persistedSequenceNumber;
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
        if (_store is IWatermarkStreamCheckpointStore watermarkStore)
        {
            (state, sequenceNumber) = await watermarkStore.LoadWithWatermark(cancellationToken);
        }
        else
        {
            state = await _store.Load(cancellationToken);
        }

        lock (_lock)
        {
            _latestCheckpoint = state.Checkpoint;
            _latestSequenceNumber = sequenceNumber;
            _persistedState = state;
            _persistedSequenceNumber = sequenceNumber;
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
        => Update(offset, sequenceNumber: null, utcNow, cancellationToken);

    /// <inheritdoc />
    public void Update(
        string offset,
        long? sequenceNumber,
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

                if ((string.Equals(_persistedState.Checkpoint, offset, StringComparison.Ordinal)
                        && (!_persistsWatermark || _persistedSequenceNumber == _latestSequenceNumber))
                    || !_inProgressSave.IsCompleted
                    || (_throttleSavesUntilUtc.HasValue && _throttleSavesUntilUtc.Value > utcNow))
                {
                    return;
                }

                _throttleSavesUntilUtc = utcNow + _options.PersistInterval;
                _inProgressSave = Save(offset, _latestSequenceNumber, cancellationToken);
                _inProgressSave.Ignore();
                return;
            }

            if ((_options.CheckpointComparer is not null || sequenceNumber.HasValue || _latestSequenceNumber.HasValue)
                && !string.IsNullOrEmpty(_latestCheckpoint)
                && StreamCheckpointWatermarkComparer.Compare(
                    offset,
                    sequenceNumber,
                    _latestCheckpoint,
                    _latestSequenceNumber,
                    _options.CheckpointComparer) <= 0)
            {
                return;
            }

            _latestCheckpoint = offset;
            _latestSequenceNumber = sequenceNumber;
            if (_throttleSavesUntilUtc.HasValue
                && (_throttleSavesUntilUtc.Value > utcNow || !_inProgressSave.IsCompleted))
            {
                return;
            }

            _throttleSavesUntilUtc = utcNow + _options.PersistInterval;
            _inProgressSave = Save(offset, sequenceNumber, cancellationToken);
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
                    && (!_persistsWatermark || _persistedSequenceNumber == _latestSequenceNumber))
                {
                    return;
                }

                _inProgressSave = Save(_latestCheckpoint, _latestSequenceNumber, cancellationToken);
                retryingSave = true;
            }
        }
    }

    private async Task Save(
        string checkpoint,
        long? sequenceNumber,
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
            if (_store is IWatermarkStreamCheckpointStore watermarkStore)
            {
                (persistedState, persistedSequenceNumber) =
                    await watermarkStore.UpdateWithWatermark(
                        checkpoint,
                        sequenceNumber,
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
                if (_store is IWatermarkStreamCheckpointStore ws && !ws.SupportsWatermark)
                {
                    _persistsWatermark = false;
                }

                _persistedSequenceNumber = _persistsWatermark ? persistedSequenceNumber : null;

                if (string.Equals(persistedState.Checkpoint, checkpoint, StringComparison.Ordinal))
                {
                    if (!_persistsWatermark)
                    {
                        _persistedSequenceNumber = sequenceNumber;
                        return;
                    }

                    if (persistedSequenceNumber == sequenceNumber)
                    {
                        return;
                    }
                }

                var effectiveLatestSequenceNumber = _persistsWatermark ? _latestSequenceNumber : null;
                var effectiveCandidateSequenceNumber = _persistsWatermark ? sequenceNumber : null;
                var effectivePersistedSequenceNumber = _persistsWatermark ? persistedSequenceNumber : null;

                if (_options.CheckpointComparer is not { } comparer
                    && !effectiveCandidateSequenceNumber.HasValue
                    && !effectivePersistedSequenceNumber.HasValue)
                {
                    _latestCheckpoint = persistedState.Checkpoint;
                    _latestSequenceNumber = effectivePersistedSequenceNumber;
                    return;
                }

                if (StreamCheckpointWatermarkComparer.Compare(
                    _latestCheckpoint,
                    effectiveLatestSequenceNumber,
                    persistedState.Checkpoint,
                    effectivePersistedSequenceNumber,
                    _options.CheckpointComparer) <= 0)
                {
                    _latestCheckpoint = persistedState.Checkpoint;
                    _latestSequenceNumber = effectivePersistedSequenceNumber;
                }

                if (StreamCheckpointWatermarkComparer.Compare(
                    checkpoint,
                    effectiveCandidateSequenceNumber,
                    persistedState.Checkpoint,
                    effectivePersistedSequenceNumber,
                    _options.CheckpointComparer) <= 0)
                {
                    return;
                }

                expectedVersion = persistedState.Version;
            }
        }
    }
}
