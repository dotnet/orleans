using System;
using Orleans.Runtime;

namespace Orleans.Streams;

/// <summary>
/// Implemented by <see cref="IQueueCache"/> types whose registration pins prevent cache eviction
/// and exert cache backpressure before a pinned batch can be purged.
/// </summary>
internal interface IQueueCacheRegistrationPinning
{
    /// <summary>
    /// Gets a value indicating whether this cache instance enforces eviction-protecting registration pins.
    /// </summary>
    bool SupportsRegistrationPinning => true;

    /// <summary>
    /// Acquires an eviction-protecting pin for a cold stream's initial cached batch.
    /// Disposing the returned handle releases the pin.
    /// </summary>
    QueueCacheCursorResult<IDisposable> TryAcquireRegistrationPin(StreamId streamId, StreamSequenceToken token);
}
