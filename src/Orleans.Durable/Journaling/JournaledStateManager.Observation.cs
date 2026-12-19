using System.Diagnostics;

namespace Orleans.Durable.Journaling;

internal partial class JournaledStateManager
{
    private JournaledStateObservers? _observers;

    // Write versions number captured journal writes. Version zero precedes this manager's first write.
    // Each write captures every state, and writes are captured and acknowledged one at a time, so at most one captured
    // version awaits acknowledgement.
    private long _capturedWriteVersion;
    private long _committedWriteVersion;

    // Whether a deletion is queued or in flight.
    private bool _isDeleting;

    /// <summary>
    /// Gets this manager's observer hub, or <see langword="null"/> when no state has been watched.
    /// </summary>
    internal JournaledStateObservers? Observers => _observers;

    /// <summary>
    /// Gets the version of the most recently captured write.
    /// </summary>
    internal long CapturedWriteVersion => _capturedWriteVersion;

    /// <summary>
    /// Gets the version of the most recently acknowledged write.
    /// </summary>
    internal long CommittedWriteVersion => _committedWriteVersion;

    /// <summary>
    /// Gets the version of the write which will capture changes staged now.
    /// </summary>
    internal long StagingWriteVersion => _capturedWriteVersion + 1;

    /// <summary>
    /// Gets whether the journal is ready and has no staged entries, tracked uncaptured changes, or writes awaiting
    /// acknowledgement.
    /// </summary>
    internal bool IsStateDurable
    {
        get
        {
            lock (_lock)
            {
                // Storage keeps the deleted state until its deletion completes, and keeps it if the deletion fails.
                if (_state is not ManagerState.Ready
                    || _isDeleting
                    || _capturedWriteVersion != _committedWriteVersion
                    || _journalWriter.HasActiveEntry
                    || _journalWriter.CommittedLength != 0)
                {
                    return false;
                }

                foreach (var state in _states.Values)
                {
                    if (state is IDeferredJournalState { HasUncapturedChanges: true }) return false;
                }

                return true;
            }
        }
    }

    /// <summary>
    /// Gets the observer hub, creating it for the first watcher.
    /// </summary>
    /// <remarks>Watching requires a recovered manager, so that the first snapshot reflects recovered state.</remarks>
    /// <exception cref="InvalidOperationException">The manager is not initialized, or a failed operation fenced it.</exception>
    internal JournaledStateObservers GetOrCreateObservers()
    {
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);
            ThrowIfStateOperationsUnavailable();
            return _observers ??= new JournaledStateObservers(this, _committedWriteVersion);
        }
    }

    // Called under the manager lock after every state's pending entries were captured. Returns the write's version.
    private long OnWriteCaptured()
    {
        Debug.Assert(_capturedWriteVersion == _committedWriteVersion, "Each captured write is acknowledged before the next capture.");
        return ++_capturedWriteVersion;
    }

    // Called under the manager lock after every state has observed the write's acknowledgement.
    private void OnWriteAcknowledged(long writeVersion)
    {
        Debug.Assert(writeVersion > 0 && writeVersion == _capturedWriteVersion);
        _committedWriteVersion = writeVersion;
        _observers?.OnWriteCommitted(writeVersion);
    }

    private void CompleteObservers(Exception? failure) => _observers?.Complete(failure);
}

/// <summary>Reports changes which a state holds outside the journal buffer until capture.</summary>
internal interface IDeferredJournalState
{
    bool HasUncapturedChanges { get; }
}
