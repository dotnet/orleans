using System.ComponentModel;
using System.Diagnostics;

namespace Orleans.Diagnostics;

/// <summary>
/// Provides names for Orleans <see cref="ActivitySource"/> instances.
/// </summary>
public static class ActivitySources
{
    /// <summary>
    /// Spans triggered from application level code
    /// </summary>
    public const string ApplicationGrainActivitySourceName = "Microsoft.Orleans.Application";
    /// <summary>
    /// Spans triggered from Orleans runtime code
    /// </summary>
    public const string RuntimeActivitySourceName = "Microsoft.Orleans.Runtime";
    /// <summary>
    /// Spans tied to lifecycle operations such as activation, migration, and deactivation.
    /// </summary>
    public const string LifecycleActivitySourceName = "Microsoft.Orleans.Lifecycle";
    /// <summary>
    /// Spans tied to persistent storage operations.
    /// </summary>
    public const string StorageActivitySourceName = "Microsoft.Orleans.Storage";
    /// <summary>
    /// Spans tied to durable jobs, durable tasks, and durable messaging, including grain calls to interfaces in
    /// <c>Orleans.Durable.*</c> namespaces.
    /// </summary>
    /// <remarks>
    /// One source covers the durable features because a single durable operation crosses all of them. Orleans adds
    /// trace context to a grain call only when its source has a listener, so separate sources could break a trace
    /// when only some of them are enabled.
    /// </remarks>
    public const string DurableActivitySourceName = "Microsoft.Orleans.Durable";
    /// <summary>
    /// Spans tied to durable job scheduling and execution.
    /// </summary>
    [Obsolete($"Durable jobs spans are emitted by {nameof(DurableActivitySourceName)}. This constant now has the same value.")]
    [EditorBrowsable(EditorBrowsableState.Never)]
    public const string DurableJobsActivitySourceName = DurableActivitySourceName;
    /// <summary>
    /// A wildcard name to match all Orleans activity sources.
    /// </summary>
    public const string AllActivitySourceName = "Microsoft.Orleans.*";

    internal static readonly ActivitySource ApplicationGrainSource = new(ApplicationGrainActivitySourceName, "1.3.0");
    internal static readonly ActivitySource RuntimeGrainSource = new(RuntimeActivitySourceName, "2.2.0");
    internal static readonly ActivitySource LifecycleGrainSource = new(LifecycleActivitySourceName, "1.2.0");
    internal static readonly ActivitySource StorageGrainSource = new(StorageActivitySourceName, "1.2.0");
    internal static readonly ActivitySource DurableSource = new(DurableActivitySourceName, "1.0.0");
}
