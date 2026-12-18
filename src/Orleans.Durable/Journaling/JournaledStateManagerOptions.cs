using Orleans.Durable.Journaling.Json;

namespace Orleans.Durable.Journaling;

/// <summary>
/// Options to configure the <see cref="IJournaledStateManager"/>.
/// </summary>
public sealed class JournaledStateManagerOptions
{
    /// <summary>
    /// Gets or sets the journal format key used to write journal data.
    /// </summary>
    public string JournalFormatKey { get; set; } = JsonLinesJournalFormat.JournalFormatKey;

    /// <summary>
    /// Gets or sets the successful storage append-batch count at which the next write compacts the journal.
    /// Zero, the default, disables this threshold. The value must be non-negative.
    /// </summary>
    /// <remarks>
    /// A batch can contain multiple logical journal entries or physical storage records.
    /// A successful replacement or deletion resets the count. Either shared threshold or a provider request triggers compaction.
    /// </remarks>
    public long CompactionAppendCountThreshold { get; set; }

    /// <summary>
    /// Gets or sets the encoded appended byte count at which the next write compacts the journal.
    /// Zero, the default, disables this threshold. The value must be non-negative.
    /// </summary>
    /// <remarks>
    /// Snapshot bytes and provider framing are excluded. A successful replacement or deletion resets the count.
    /// Storage providers recover both counters when the journal is read.
    /// </remarks>
    public long CompactionSizeThreshold { get; set; }

    /// <summary>
    /// Specifies the period of time to wait until the manager retires
    /// a <see cref="IStateMachine"/> if it's not registered in the manager anymore.
    /// </summary>
    /// <remarks>
    /// <para>The act of retirement removes this state from the journal.</para>
    /// <para>If the state is reintroduced (within the grace period), then it will not be removed by the manager.</para>
    /// <para>
    /// This value represents the <b>minimum</b> time the fate of the state will be postponed.
    /// The final decision can take longer - usually <see cref="RetirementGracePeriod"/> + [time until next compaction occurs].
    /// </para>
    /// </remarks>
    public TimeSpan RetirementGracePeriod { get; set; } = DEFAULT_RETIREMENT_GRACE_PERIOD;

    /// <summary>
    /// The default value of <see cref="RetirementGracePeriod"/>.
    /// </summary>
    public static readonly TimeSpan DEFAULT_RETIREMENT_GRACE_PERIOD = TimeSpan.FromDays(7);
}
