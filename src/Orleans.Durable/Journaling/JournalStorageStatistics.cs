namespace Orleans.Durable.Journaling;

/// <summary>
/// Describes the append history retained since the most recent journal replacement or deletion.
/// </summary>
/// <param name="AppendCount">The non-negative number of successful storage append batches, independent of logical entry or physical record counts.</param>
/// <param name="AppendedBytes">The non-negative encoded byte count in those batches, excluding replacement snapshots and provider framing.</param>
public readonly record struct JournalStorageStatistics(long AppendCount, long AppendedBytes);
