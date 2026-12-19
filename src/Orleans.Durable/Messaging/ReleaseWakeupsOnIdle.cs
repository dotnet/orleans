using System;
using Orleans.Runtime;

namespace Orleans.Durable.Messaging;

/// <summary>
/// Makes each activation of the grain class cancel its messaging wake-ups each time no messaging or durable work
/// remains, so the wake-ups don't run, or reactivate the grain, after its work ends.
/// </summary>
/// <remarks>
/// <para>
/// A <em>wake-up</em> is a durable job, named <c>orleans.messaging.pump</c>, which reactivates the grain if its
/// activation stops while durable work remains. Durable work includes a durable task execution which runs or waits to
/// run, an undelivered outbox message, an inbox message which waits for a retry or its delivery time, and work which a
/// callback registered with <see cref="IInbox.RegisterWakeup"/> reports. By default, a wake-up which is due after the
/// work has ended still runs, finds no work, and completes. If the grain has deactivated by then, the run reactivates
/// it. In traces, such a run shows as an <c>execute durable job</c> span after the work has completed.
/// </para>
/// <para>
/// With this attribute, the activation cancels its wake-ups, best effort, once no work remains. A cancellation replaces
/// the write which the wake-up's last run would make, so it adds no storage writes. Use it when each activation
/// performs a unit of work, such as one workflow, and then is usually idle for longer than its wake-up delay. Don't use
/// it when new work usually arrives before the wake-up is due, or when the grain usually stays active: without it, one
/// wake-up covers the gaps between units of work, whereas with it each gap costs a cancellation and a new schedule. When
/// work arrives often but the code knows when no more work is expected, call
/// <see cref="MessagingGrainExtensions.ReleaseWakeupsOnIdle"/> at that point instead. A grain which has this
/// attribute doesn't need the call.
/// </para>
/// <para>
/// Release requires the built-in journaled state manager. The activation cancels wake-ups only when no work remains
/// and the journal has no tracked changes to capture or writes awaiting acknowledgement. Callbacks that use state
/// whose changes the journal cannot detect before capture must follow the durability guidance in
/// <see cref="IInbox.RegisterWakeup"/>. Work which starts after the release schedules a new wake-up.
/// The cancellation is best effort:
/// </para>
/// <list type="bullet">
/// <item><description>Only the wake-ups which the current activation scheduled or ran are canceled. Wake-ups which an
/// earlier activation left run once and complete.</description></item>
/// <item><description>A wake-up which is running isn't canceled. Its run sees that no work remains and
/// completes.</description></item>
/// <item><description>A wake-up whose cancellation fails, which the activation logs as a warning, runs once and
/// completes.</description></item>
/// </list>
/// </remarks>
/// <example>
/// <code>
/// [ReleaseWakeupsOnIdle]
/// public sealed class PostMatchWorkflowGrain : DurableGrain, IPostMatchWorkflowGrain
/// {
///     public async DurableTask RunAsync(MatchResult result)
///     {
///         // ...
///     }
/// }
/// </code>
/// </example>
[AttributeUsage(AttributeTargets.Class, Inherited = true, AllowMultiple = false)]
public sealed class ReleaseWakeupsOnIdleAttribute : Attribute
{
}

/// <summary>Extension methods for grains which use durable messaging.</summary>
public static class MessagingGrainExtensions
{
    /// <summary>
    /// Requests that the activation cancel its messaging wake-ups, once, the next time no messaging or durable work
    /// remains.
    /// </summary>
    /// <param name="grain">The grain.</param>
    /// <remarks>
    /// <para>
    /// Use this method when work arrives often but the code knows when no more work is expected, such as when a
    /// session closes or an entity is finalized. When each activation performs a unit of work and then is usually idle,
    /// apply <see cref="ReleaseWakeupsOnIdleAttribute"/> to the grain class instead; a grain which has the attribute
    /// doesn't need this call.
    /// </para>
    /// <para>
    /// Like <see cref="Grain.DeactivateOnIdle"/>, the call only records the request; it doesn't cancel anything at
    /// once. If work remains, such as a durable task execution which is still running or an outbox message which is
    /// still being delivered, the activation cancels its wake-ups when that work ends. A durable task execution can
    /// therefore make the call before it returns: the activation releases the wake-ups after the result is delivered.
    /// </para>
    /// <para>
    /// The request applies once. Calls before the activation applies it make one request. After the activation
    /// applies it, later work keeps its wake-ups unless the grain calls this method again. A new activation doesn't keep
    /// the request. The call has no effect on a grain which doesn't use durable messaging.
    /// </para>
    /// <para>
    /// See <see cref="ReleaseWakeupsOnIdleAttribute"/> for what a wake-up is, the guarantees of a release, and to
    /// release the wake-ups each time work ends.
    /// </para>
    /// </remarks>
    /// <example>
    /// <code>
    /// public async DurableTask CloseSessionAsync(SessionSummary summary)
    /// {
    ///     await DurableTask.Run(_ =&gt; Archive(summary)).WithId("archive");
    ///
    ///     // The session receives no more work after it closes.
    ///     this.ReleaseWakeupsOnIdle();
    /// }
    /// </code>
    /// </example>
    public static void ReleaseWakeupsOnIdle(this IGrainBase grain)
    {
        ArgumentNullException.ThrowIfNull(grain);
        grain.GrainContext.GetComponent<MessagingPump>()?.RequestReleaseOnIdle();
    }
}
