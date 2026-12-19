using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Concurrency;
using Orleans.Durable.Jobs;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging.Tests.Support;
using Orleans.Runtime;
using Xunit;

namespace Orleans.Durable.Messaging.Tests.Functional;

/// <summary>
/// The pump keeps the wake-ups it owns, so a superseded owned wake-up still covers later work, and a grain which opts in
/// cancels its wake-ups once no work remains, so they don't run, and reactivate it, after its work ends.
/// </summary>
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Messaging")]
public sealed class WakeupReleaseTests() : MessagingBehaviorTestBase(new WakeupReleaseFixture())
{
    private static readonly TimeSpan WorkDelay = TimeSpan.FromSeconds(3);
    private ManualJobClock JobClock => ((WakeupReleaseFixture)Fixture).JobClock;

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task SupersededWakeup_StillCoversALaterWakeup()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);

        await grain.AddWorkAsync(TimeSpan.FromMinutes(20));
        await grain.AddWorkAsync(TimeSpan.FromMinutes(10));
        Assert.Equal(2, ScheduledCount(grain));
        Assert.Equal(2, await KnownWakeupsAsync(grain, pump));

        // Both known wake-ups are due within the hour, so this write schedules nothing.
        await grain.AddWorkAsync(TimeSpan.FromHours(1));
        Assert.Equal(2, ScheduledCount(grain));

        // The 10-minute wake-up runs, and the remaining work next needs a wake-up within the hour. The superseded 20-minute
        // wake-up covers that, so the run completes rather than rescheduling.
        var run = await Fixture.RunPumpAsync(grain);
        Assert.Equal(DurableJobRunStatus.Completed, run.Status);
        Assert.Equal(2, ScheduledCount(grain));
        var remaining = Assert.Single(await KnownWakeupIdsAsync(grain, pump));
        Assert.Equal(Fixture.JobManagerProbe.GetScheduledJobs(MessagingPump.JobName, grain.GetGrainId())[0].Id, remaining);

        await grain.CompleteWorkAsync();
    }

    [Fact]
    public async Task WithoutRelease_WakeupRunsAfterWorkEnds_AndReactivatesTheGrain()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        Assert.Equal(1, await KnownWakeupsAsync(grain, pump));
        Assert.Empty(Cancellations(grain));

        await DeactivateAsync(grain);

        // The wake-up runs although no work remains, which reactivates the grain.
        JobClock.Advance(WorkDelay);
        await WaitForActivationsAsync(grain, 2);
    }

    [Fact]
    public async Task Attribute_CancelsTheScheduledWakeupOnceWorkEnds()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        await grain.AddWorkAsync(WorkDelay);
        await Fixture.RunDuplicatePumpAsync(grain);
        Assert.Empty(Cancellations(grain));
        Assert.Equal(1, await KnownWakeupsAsync(grain, pump));

        await grain.CompleteWorkAsync();

        var cancellation = Assert.Single(await WaitForCancellationsAsync(grain, 1));
        Assert.True(cancellation.Canceled);
        Assert.Equal(ScheduledJobId(grain, 0), cancellation.JobId);
        Assert.Equal(0, await KnownWakeupsAsync(grain, pump));
    }

    [Fact]
    public async Task ReleaseRequest_WaitsForWorkToEnd_AndAppliesOnce()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        await grain.AddWorkAsync(WorkDelay);

        // Work remains, so the request is deferred.
        await grain.RequestReleaseAsync();
        await Fixture.RunDuplicatePumpAsync(grain);
        Assert.Empty(Cancellations(grain));
        Assert.Equal(1, await KnownWakeupsAsync(grain, pump));

        await grain.CompleteWorkAsync();
        var cancellation = Assert.Single(await WaitForCancellationsAsync(grain, 1));
        Assert.True(cancellation.Canceled);
        Assert.Equal(0, await KnownWakeupsAsync(grain, pump));

        // The request applied once, so the next unit of work keeps its wake-up after it ends.
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        await Fixture.RunDuplicatePumpAsync(grain);
        Assert.Single(Cancellations(grain));
        Assert.Equal(1, await KnownWakeupsAsync(grain, pump));
    }

    [Fact]
    public async Task ReleaseRequest_OnAnIdleGrain_ReleasesAtOnce()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        Assert.Equal(1, await KnownWakeupsAsync(grain, pump));

        // No later work would reach the pump's idle point, so the request signals it.
        await grain.RequestReleaseAsync();

        Assert.True(Assert.Single(await WaitForCancellationsAsync(grain, 1)).Canceled);
        Assert.Equal(0, await KnownWakeupsAsync(grain, pump));
    }

    [Fact]
    public async Task Attribute_ReleasesEachTimeWorkEnds()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        await ActivateAsync(grain);

        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        await WaitForCancellationsAsync(grain, 1);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        var cancellations = await WaitForCancellationsAsync(grain, 2);

        Assert.All(cancellations, static cancellation => Assert.True(cancellation.Canceled));
        Assert.Equal([ScheduledJobId(grain, 0), ScheduledJobId(grain, 1)], cancellations.Select(static c => c.JobId));
    }

    [Fact]
    public async Task WorkWhichArrivesDuringARelease_KeepsItsOwnWakeup()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        using var cancel = Fixture.JobManagerProbe.BlockNextCancel(MessagingPump.JobName);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        await cancel.WaitUntilEnteredAsync();

        // The released wake-up no longer counts, so new work schedules its own rather than relying on one being canceled.
        await grain.AddWorkAsync(WorkDelay);
        Assert.Equal(2, ScheduledCount(grain));
        Assert.Equal([ScheduledJobId(grain, 1)], await KnownWakeupIdsAsync(grain, pump));

        cancel.Continue();
        var cancellation = Assert.Single(await WaitForCancellationsAsync(grain, 1));
        Assert.Equal(ScheduledJobId(grain, 0), cancellation.JobId);
        Assert.Equal([ScheduledJobId(grain, 1)], await KnownWakeupIdsAsync(grain, pump));

        // The new work's wake-up survives, so the work isn't stranded when the grain deactivates.
        await DeactivateAsync(grain);
        JobClock.Advance(WorkDelay);
        await WaitForActivationsAsync(grain, 2);
        Assert.Equal(1, await grain.GetPendingAsync());
        await grain.CompleteWorkAsync();
    }

    [Fact]
    public async Task ReleasedWakeup_DoesNotRescheduleWhileFreshWakeupIsScheduling()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        using var cancel = Fixture.JobManagerProbe.BlockNextCancel(MessagingPump.JobName);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();
        await cancel.WaitUntilEnteredAsync();
        var releasedJobId = ScheduledJobId(grain, 0);

        using var scheduling = Fixture.JobManagerProbe.BlockNext(MessagingPump.JobName);
        var addingWork = grain.AddWorkAsync(WorkDelay);
        await scheduling.WaitUntilEnteredAsync();

        var run = Fixture.RunPumpAsync(grain, releasedJobId);
        Assert.True(await Fixture.OnGrainAsync(grain, () => InboxTestAccess.IsWakeupRunning(pump, releasedJobId)));

        // The released job invalidates the earlier in-flight schedule, establishes a fresh one, and then completes.
        Assert.Equal(DurableJobRunStatus.Completed, (await run.WaitAsync(TimeSpan.FromSeconds(30), Token)).Status);
        scheduling.Continue();
        await addingWork;
        cancel.Continue();

        var cancellation = Assert.Single(await WaitForCancellationsAsync(grain, 1));
        Assert.Equal((releasedJobId, true), cancellation);
        var freshJobId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));
        Assert.NotEqual(releasedJobId, freshJobId);

        await DeactivateAsync(grain);
        JobClock.Advance(WorkDelay);
        await WaitForActivationsAsync(grain, 2);
        Assert.Equal(1, await grain.GetPendingAsync());
        await grain.CompleteWorkAsync();
    }

    [Fact]
    public async Task CompletedUnownedJob_DoesNotBecomeCoverageWhenItsScheduleAcknowledgementArrivesLate()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        await grain.AddWorkAsync(TimeSpan.FromMinutes(10));
        var existingWakeupId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));
        var existingWakeupDueTime = Assert.IsType<DateTimeOffset>(await Fixture.OnGrainAsync(grain, () => pump.NextWakeupDueTime));
        var lateJobId = Guid.NewGuid().ToString("N");

        Fixture.JobManagerProbe.SkipNext(MessagingPump.JobName, lateJobId);
        using var scheduling = Fixture.JobManagerProbe.BlockNext(MessagingPump.JobName);
        var schedulingJob = await Fixture.OnGrainAsync(
            grain,
            () => pump.EnsureWakeupAsync(existingWakeupDueTime - TimeSpan.FromMinutes(5), Token).AsTask());
        await scheduling.WaitUntilEnteredAsync();

        Assert.Equal(DurableJobRunStatus.Completed, (await Fixture.RunPumpAsync(grain, lateJobId)).Status);

        scheduling.Continue();
        await schedulingJob;

        var attemptsBeforeEarlierWork = Fixture.JobManagerProbe.GetAttemptCount(MessagingPump.JobName, grain.GetGrainId());
        await grain.AddWorkAsync(TimeSpan.FromMinutes(7));

        Assert.Equal(attemptsBeforeEarlierWork + 1, Fixture.JobManagerProbe.GetAttemptCount(MessagingPump.JobName, grain.GetGrainId()));
        Assert.DoesNotContain(lateJobId, await KnownWakeupIdsAsync(grain, pump));
        Assert.Contains(existingWakeupId, await KnownWakeupIdsAsync(grain, pump));
        await grain.CompleteWorkAsync();
    }

    [Fact]
    public async Task FailedScheduleWhoseCallerCanceled_IsNotReusedByALaterWakeup()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        var dueTime = JobClock.GetUtcNow() + TimeSpan.FromMinutes(10);
        var scheduling = await StartScheduleWhichCallerCancelsAsync(grain, pump, dueTime, fail: true);
        await Assert.ThrowsAsync<IOException>(() => scheduling);

        // The failed schedule must not answer a later request: that request schedules a wake-up of its own.
        var ensuring = await Fixture.OnGrainAsync(grain, () => pump.EnsureWakeupAsync(dueTime, Token).AsTask());
        await ensuring;
        Assert.Single(await KnownWakeupIdsAsync(grain, pump));
    }

    [Fact]
    public async Task ReleasedSchedule_IsCanceledOnlyOnce()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);

        // A first write makes the journal durable, so a release can proceed.
        await grain.AddWorkAsync(WorkDelay);
        var firstJobId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));
        await grain.CompleteWorkAsync();
        await grain.RequestReleaseAsync();
        Assert.Equal((firstJobId, true), Assert.Single(await WaitForCancellationsAsync(grain, 1)));

        var scheduling = await StartScheduleWhichCallerCancelsAsync(grain, pump, JobClock.GetUtcNow() + TimeSpan.FromMinutes(10), fail: false);
        var staleJobId = (await (Task<DurableJob>)scheduling).Id;

        await grain.RequestReleaseAsync();
        Assert.Equal((staleJobId, true), (await WaitForCancellationsAsync(grain, 2))[1]);

        // Releases are chained, so the cancellation of later work's wake-up follows any repeated cancellation.
        await grain.RequestReleaseAsync();
        await grain.AddWorkAsync(WorkDelay);
        var laterJobId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));
        await grain.CompleteWorkAsync();
        await grain.RequestReleaseAsync();

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!Cancellations(grain).Any(cancellation => cancellation.JobId == laterJobId))
        {
            Assert.True(DateTime.UtcNow < deadline, "The later wake-up wasn't canceled.");
            await Task.Delay(10, Token);
        }

        Assert.Equal([(firstJobId, true), (staleJobId, true), (laterJobId, true)], Cancellations(grain));
    }

    /// <summary>
    /// Starts a wake-up schedule whose caller cancels its wait before the schedule completes, and returns the schedule
    /// once it completes.
    /// </summary>
    private async Task<Task> StartScheduleWhichCallerCancelsAsync(IReleaseWorkGrain grain, MessagingPump pump, DateTimeOffset dueTime, bool fail)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);
        if (fail) Fixture.JobManagerProbe.FailAfterNext(MessagingPump.JobName);
        using var barrier = Fixture.JobManagerProbe.BlockNext(MessagingPump.JobName);
        var ensuring = await Fixture.OnGrainAsync(grain, () => pump.EnsureWakeupAsync(dueTime, caller.Token).AsTask());
        await barrier.WaitUntilEnteredAsync();
        var scheduling = Assert.IsAssignableFrom<Task>(await Fixture.OnGrainAsync(grain, () => InboxTestAccess.Scheduling(pump)));

        caller.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ensuring);
        barrier.Continue();
        await scheduling.WaitAsync(TimeSpan.FromSeconds(30), Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        return scheduling;
    }

    [Fact]
    public async Task FailedCancellation_LeavesTheWakeupToRunAndComplete()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        Fixture.JobManagerProbe.FailNextCancel(MessagingPump.JobName);
        await grain.AddWorkAsync(WorkDelay);
        await grain.CompleteWorkAsync();

        Assert.False(Assert.Single(await WaitForCancellationsAsync(grain, 1)).Canceled);
        Assert.Equal(0, await KnownWakeupsAsync(grain, pump));

        // The wake-up runs, as it does without a release, finds no work, and completes.
        await DeactivateAsync(grain);
        JobClock.Advance(WorkDelay);
        await WaitForActivationsAsync(grain, 2);
        Assert.Equal(0, await grain.GetPendingAsync());
    }

    [Fact]
    public async Task Release_DoesNotCancelWakeupsWhileWorkRemains()
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        await ActivateAsync(grain);
        await grain.AddWorkAsync(WorkDelay);

        await DeactivateAsync(grain);
        Assert.Empty(Cancellations(grain));

        JobClock.Advance(WorkDelay);
        await WaitForActivationsAsync(grain, 2);
        Assert.Equal(1, await grain.GetPendingAsync());
        await grain.CompleteWorkAsync();
        Assert.True(Assert.Single(await WaitForCancellationsAsync(grain, 1)).Canceled);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Release_WaitsForTheWriteThatClearsRegisteredWork(bool failWrite)
    {
        var grain = NewGrain<IAttributedReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        var context = Fixture.GetGrainContext(grain);
        await grain.AddWorkAsync(TimeSpan.FromMinutes(10));
        var jobId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));

        using var write = Fixture.Storage.BlockWrite(JournalId.FromGrainId(grain.GetGrainId()));
        var completingWork = grain.CompleteWorkAsync();
        await write.WaitUntilEnteredAsync();
        await grain.RequestReleaseAsync();
        await Fixture.RunDuplicatePumpAsync(grain);

        Assert.Equal([jobId], await KnownWakeupIdsAsync(grain, pump));
        Assert.Empty(Cancellations(grain));

        if (failWrite)
        {
            write.Fail();
            await Assert.ThrowsAsync<IOException>(() => completingWork);
            await context.Deactivated.WaitAsync(TimeSpan.FromSeconds(30), Token);
            Assert.Empty(Cancellations(grain));
            Assert.Equal(1, await grain.GetPendingAsync());
        }
        else
        {
            write.Release();
            await completingWork;
            Assert.Equal((jobId, true), Assert.Single(await WaitForCancellationsAsync(grain, 1)));
        }
    }

    [Fact]
    public async Task Release_WaitsForRegisteredWorkToBeCaptured()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        var context = Fixture.GetGrainContext(grain);
        var pending = context.ActivationServices.GetRequiredKeyedService<IDurableValue<int>>("release-pending");
        await grain.AddWorkAsync(TimeSpan.FromMinutes(10));
        var jobId = Assert.Single(await KnownWakeupIdsAsync(grain, pump));

        await Fixture.OnGrainAsync(grain, () =>
        {
            pending.Value = 0;
            pump.RequestReleaseOnIdle();
        });
        await Fixture.RunDuplicatePumpAsync(grain);

        Assert.Equal([jobId], await KnownWakeupIdsAsync(grain, pump));
        Assert.Empty(Cancellations(grain));

        await grain.CompleteWorkAsync();
        Assert.Equal((jobId, true), Assert.Single(await WaitForCancellationsAsync(grain, 1)));
    }

    [Fact]
    public async Task Release_ThrowingWakeupCallback_FencesTheActivationAndKeepsTheWakeup()
    {
        var grain = NewGrain<IExplicitReleaseWorkGrain>();
        var pump = await ActivateAsync(grain);
        var context = Fixture.GetGrainContext(grain);
        var inbox = Fixture.GetInbox(grain);
        await grain.AddWorkAsync(TimeSpan.FromMinutes(10));
        Assert.Single(await KnownWakeupIdsAsync(grain, pump));

        var callbackRan = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await Fixture.OnGrainAsync(grain, () =>
        {
            inbox.RegisterWakeup(() =>
            {
                callbackRan.TrySetResult();
                throw new InvalidOperationException("Wake-up callback failed during the idle check.");
            });
            pump.RequestReleaseOnIdle();
        });

        await callbackRan.Task.WaitAsync(TimeSpan.FromSeconds(30), Token);
        await context.Deactivated.WaitAsync(TimeSpan.FromSeconds(10), Token);
        Assert.True(pump.IsFailed);
        Assert.Empty(Cancellations(grain));
        Assert.Equal(1, await grain.GetPendingAsync());
    }

    private T NewGrain<T>() where T : IReleaseWorkGrain => Fixture.Client.GetGrain<T>(Guid.NewGuid());

    private async Task<MessagingPump> ActivateAsync(IReleaseWorkGrain grain)
    {
        await grain.GetPendingAsync();
        return Fixture.GetPump(grain);
    }

    private Task<int> KnownWakeupsAsync(IAddressable grain, MessagingPump pump) =>
        Fixture.OnGrainAsync(grain, () => pump.KnownWakeupCount);

    private Task<string[]> KnownWakeupIdsAsync(IAddressable grain, MessagingPump pump) =>
        Fixture.OnGrainAsync(grain, () => InboxTestAccess.KnownWakeupIds(pump));

    private int ScheduledCount(IAddressable grain) =>
        Fixture.JobManagerProbe.GetScheduledJobs(MessagingPump.JobName, grain.GetGrainId()).Count;

    private string ScheduledJobId(IAddressable grain, int index) =>
        Fixture.JobManagerProbe.GetScheduledJobs(MessagingPump.JobName, grain.GetGrainId())[index].Id;

    private IReadOnlyList<(string JobId, bool Canceled)> Cancellations(IAddressable grain) =>
        Fixture.JobManagerProbe.GetCancellations(MessagingPump.JobName, grain.GetGrainId());

    private async Task<IReadOnlyList<(string JobId, bool Canceled)>> WaitForCancellationsAsync(IAddressable grain, int expected)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (true)
        {
            var cancellations = Cancellations(grain);
            if (cancellations.Count >= expected) return cancellations;
            if (DateTime.UtcNow > deadline)
            {
                throw new TimeoutException($"Expected {expected} wake-up cancellations for '{grain.GetGrainId()}', observed {cancellations.Count}.");
            }

            await Task.Delay(10, Token);
        }
    }

    private async Task DeactivateAsync(IReleaseWorkGrain grain)
    {
        var context = Fixture.GetGrainContext(grain);
        await grain.DeactivateAsync();
        await context.Deactivated.WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    private static Task WaitForActivationsAsync(IAddressable grain, int expected) =>
        ReleaseWorkGrainBase.WaitForActivationsAsync(grain.GetGrainId(), expected).WaitAsync(TimeSpan.FromSeconds(30), Token);

    private sealed class WakeupReleaseFixture() : MessagingClusterFixture(receiverOnly: false)
    {
        public ManualJobClock JobClock { get; } = new(DateTimeOffset.UtcNow);

        protected override void ConfigureServices(IServiceCollection services) =>
            services.AddKeyedSingleton<TimeProvider>(DurableJobTimeProviderNames.DurableJobs, JobClock);
    }
}

public interface IReleaseWorkGrain : IGrainWithGuidKey
{
    Task AddWorkAsync(TimeSpan wakeupDelay);
    Task CompleteWorkAsync();
    Task RequestReleaseAsync();
    Task<int> GetPendingAsync();
    Task DeactivateAsync();
}

public interface IExplicitReleaseWorkGrain : IReleaseWorkGrain;

public interface IAttributedReleaseWorkGrain : IReleaseWorkGrain;

/// <summary>Holds pending work in journaled state and reports it through a registered wake-up.</summary>
public abstract class ReleaseWorkGrainBase : Grain, IReleaseWorkGrain
{
    private static readonly ConcurrentDictionary<GrainId, ActivationLog> Activations = new();
    private readonly IJournaledStateManager _manager;
    private readonly IDurableValue<int> _pending;
    private readonly IDurableValue<long> _wakeupDelayTicks;

    protected ReleaseWorkGrainBase(
        IJournaledStateManager manager,
        IInbox inbox,
        IDurableValue<int> pending,
        IDurableValue<long> wakeupDelayTicks)
    {
        _manager = manager;
        _pending = pending;
        _wakeupDelayTicks = wakeupDelayTicks;
        inbox.RegisterWakeup(() => _pending.Value > 0 ? TimeSpan.FromTicks(_wakeupDelayTicks.Value) : null);
    }

    /// <summary>Completes once the grain has activated at least <paramref name="expected"/> times.</summary>
    internal static async Task WaitForActivationsAsync(GrainId grainId, int expected)
    {
        var log = Activations.GetOrAdd(grainId, static _ => new());
        while (true)
        {
            Task activated;
            lock (log)
            {
                if (log.Count >= expected) return;
                activated = log.Activated.Task;
            }

            await activated;
        }
    }

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        var log = Activations.GetOrAdd(this.GetGrainId(), static _ => new());
        TaskCompletionSource activated;
        lock (log)
        {
            log.Count++;
            activated = log.Activated;
            log.Activated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        activated.SetResult();
        return Task.CompletedTask;
    }

    public async Task AddWorkAsync(TimeSpan wakeupDelay)
    {
        _pending.Value++;
        _wakeupDelayTicks.Value = wakeupDelay.Ticks;
        await _manager.WriteStateAsync(CancellationToken.None);
    }

    public async Task CompleteWorkAsync()
    {
        _pending.Value = 0;
        await _manager.WriteStateAsync(CancellationToken.None);
    }

    public Task RequestReleaseAsync()
    {
        this.ReleaseWakeupsOnIdle();
        return Task.CompletedTask;
    }

    public Task<int> GetPendingAsync() => Task.FromResult(_pending.Value);

    public Task DeactivateAsync()
    {
        DeactivateOnIdle();
        return Task.CompletedTask;
    }

    private sealed class ActivationLog
    {
        public int Count;
        public TaskCompletionSource Activated = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public sealed class ExplicitReleaseWorkGrain(
    IJournaledStateManager manager,
    IInbox inbox,
    [FromKeyedServices("release-pending")] IDurableValue<int> pending,
    [FromKeyedServices("release-wakeup-delay")] IDurableValue<long> wakeupDelayTicks)
    : ReleaseWorkGrainBase(manager, inbox, pending, wakeupDelayTicks), IExplicitReleaseWorkGrain;

[ReleaseWakeupsOnIdle]
[Reentrant]
public sealed class AttributedReleaseWorkGrain(
    IJournaledStateManager manager,
    IInbox inbox,
    [FromKeyedServices("release-pending")] IDurableValue<int> pending,
    [FromKeyedServices("release-wakeup-delay")] IDurableValue<long> wakeupDelayTicks)
    : ReleaseWorkGrainBase(manager, inbox, pending, wakeupDelayTicks), IAttributedReleaseWorkGrain;
