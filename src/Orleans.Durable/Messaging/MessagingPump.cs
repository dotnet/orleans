using System;
using System.Collections.Generic;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans.Durable.Jobs;
using Orleans.Concurrency;
using Orleans.Durable.Journaling;
using Orleans.Runtime;

namespace Orleans.Durable.Messaging;

/// <summary>
/// Drives inbox processing and outbox delivery for one activation.
/// </summary>
/// <remarks>
/// A single loop runs on the activation scheduler and services both queues whenever it is signaled.
/// Durable jobs keep waking the grain while either queue holds work which the activation can perform, or a callback
/// registered with <see cref="IInbox.RegisterWakeup"/> reports work; inbox messages wait for a handler without a wake-up.
/// Work staged with an earlier due time than every known wake-up schedules an earlier one. The activation keeps each
/// wake-up which it owns in memory until its run completes or a release cancels it; a run which reschedules keeps its
/// entry with the new due time. A superseded job which is due later therefore still counts as a wake-up: a run
/// completes, rather than rescheduling, when another known job is due by its next wake-up. A job which the activation
/// no longer owns, including one released before it ran, never reschedules itself; if work remains, the pump ensures a
/// fresh known wake-up before that run completes.
/// Wake-ups may be early, late, or duplicated: every pass derives the work to perform from current state. Jobs from
/// earlier activations aren't known, so they run once and complete unless current work requires a fresh known wake-up.
/// A grain which opts in with <see cref="ReleaseWakeupsOnIdleAttribute"/> or
/// <see cref="MessagingGrainExtensions.ReleaseWakeupsOnIdle"/> cancels its known wake-ups, best effort, once no work
/// remains, so they don't run, and reactivate the grain, after its work has ended.
/// The wake-up is crash insurance for work which the live loop performs as soon as it is signaled, so work which is
/// already due needs a wake-up within <see cref="RecheckDelay"/>, and a write schedules a job only when no tracked or
/// scheduling job is due by then. A running job re-arms itself once per run, so a busy grain performs no job operation
/// per write. The job retries indefinitely when an activation fails (see <see cref="GetRetryTime"/>), and every
/// activation re-arms it from recovered state, so committed work always keeps a wake-up.
/// Wake-up bookkeeping runs on the activation scheduler: journal writes prepare on it and serialize with job runs.
/// The loop keeps the activation alive while a pass runs over queued work and while outbox deliveries are in flight.
/// Work which only becomes due later relies on the durable job, so the activation can be collected while it waits.
/// </remarks>
internal sealed partial class MessagingPump : IDurableJobFeatureHandler, ILifecycleObserver
{
    internal const string JobName = "orleans.messaging.pump";
    internal static readonly TimeSpan RecheckDelay = TimeSpan.FromSeconds(1);

    // The public attribute exposes the runtime's internal, sealed strategy type.
    private static readonly Type StatelessWorkerPlacementType = new StatelessWorkerAttribute().PlacementStrategy.GetType();
    private readonly SingleWaiterAutoResetEvent _signal = new() { RunContinuationsAsynchronously = true };
    private readonly CancellationTokenSource _shutdown = new();
    private Inbox? _inbox;
    private Outbox? _outbox;
    private Task? _loop;
    private TaskCompletionSource? _nextPass;
    private Task<DurableJob>? _scheduling;
    private DateTimeOffset _schedulingDueTime;
    private bool _keepingAlive;

    // The jobs which this activation owns and which haven't completed or been released, with their due times.
    private readonly Dictionary<string, KnownWakeup> _wakeups = new(StringComparer.Ordinal);

    // Jobs whose runs are in progress. A release doesn't cancel them: each run completes or reschedules itself.
    private readonly HashSet<string> _runningJobs = new(StringComparer.Ordinal);

    // Advances when an idle decision invalidates earlier schedules, an owned job completes, or wake-ups are released.
    // A schedule requested in an earlier epoch may no longer guarantee a wake-up.
    private int _wakeupEpoch;
    private int _schedulingEpoch;

    // Release-on-idle: requested once by ReleaseWakeupsOnIdle, or always for a grain class with the attribute.
    private bool _releaseRequested;
    private bool? _releaseAlways;
    private Task? _releasing;

    public MessagingPump(IGrainContext grainContext, IJournaledStateManager stateManager, IDurableJobHandlerRegistry jobHandlers, MessagingShared shared)
    {
        // Messaging requires one activation per grain identity, so every activation of a stateless worker fails.
        if (grainContext.GetComponent<PlacementStrategy>()?.GetType() == StatelessWorkerPlacementType)
        {
            throw new InvalidOperationException(
                $"Messaging requires one activation per grain identity, but grain type '{grainContext.GrainId.Type}' is a stateless worker.");
        }

        GrainContext = grainContext;
        StateManager = stateManager;
        Shared = shared;
        GrainTypeTag = shared.GetGrainTypeTag(grainContext.GrainId.Type);
        grainContext.SetComponent(this);
        jobHandlers.Register(this);
        grainContext.ObservableLifecycle.Subscribe(nameof(MessagingPump), GrainLifecycleStage.Activate, this);

        // Wake-ups for due work fire up to RecheckDelay later, so the loop starts once activation completes and performs
        // recovered and newly staged work without waiting for one.
        grainContext.ObservableLifecycle.Subscribe(nameof(MessagingPump), GrainLifecycleStage.Last, _ =>
        {
            EnsureStarted();
            return Task.CompletedTask;
        }, static _ => Task.CompletedTask);

        // Recovery reports depth during SetupState, so releasing it there covers activations which fail before Activate.
        grainContext.ObservableLifecycle.Subscribe(nameof(MessagingPump), GrainLifecycleStage.SetupState, static _ => Task.CompletedTask, _ =>
        {
            _inbox?.ReleaseDepth();
            _outbox?.ReleaseDepth();
            return Task.CompletedTask;
        });
    }

    public IGrainContext GrainContext { get; }

    public IJournaledStateManager StateManager { get; }

    public MessagingShared Shared { get; }

    /// <summary>Gets the metric tag for this activation's grain type.</summary>
    public string GrainTypeTag { get; }

    /// <summary>Gets the token which is canceled when messaging stops for this activation.</summary>
    public CancellationToken ShutdownToken => _shutdown.Token;

    internal void Register(Inbox inbox) => _inbox = inbox;

    internal void Register(Outbox outbox) => _outbox = outbox;

    internal Inbox Inbox => _inbox ?? throw new InvalidOperationException("The messaging inbox has not been registered.");


    public bool CanHandle(string jobName) => string.Equals(jobName, JobName, StringComparison.Ordinal);

    /// <summary>Requests a processing pass.</summary>
    public void Signal()
    {
        if (!_shutdown.IsCancellationRequested) _signal.Signal();
    }

    /// <summary>Requests a processing pass and ensures a durable wake-up for work which has become processable.</summary>
    public void RequestWakeup()
    {
        if (_shutdown.IsCancellationRequested) return;
        _signal.Signal();
        RepairWakeupAsync().Ignore();
    }

    /// <summary>Starts the loop once activation completes, when the activation services grain calls.</summary>
    public void EnsureStarted()
    {
        if (_loop is null && !_shutdown.IsCancellationRequested)
        {
            _loop = RunAsync();
        }
    }

    /// <summary>
    /// Ensures a durable job will wake this grain no later than <paramref name="dueTime"/>, or within
    /// <see cref="RecheckDelay"/> for work which is due sooner, on the Durable Jobs clock.
    /// </summary>
    public async ValueTask EnsureWakeupAsync(DateTimeOffset dueTime, CancellationToken cancellationToken)
    {
        // The live loop performs work as soon as it is due, so any tracked or scheduling wake-up within RecheckDelay
        // covers it should the activation fail.
        var earliest = MessagingTime.AddClamped(Shared.JobTimeProvider.GetUtcNow(), RecheckDelay);
        if (dueTime < earliest) dueTime = earliest;
        if (HasWakeupBy(dueTime)) return;
        // A schedule which completed after its caller stopped waiting is no cover: it may have failed, and its job wasn't
        // recorded.
        if (_scheduling is not { IsCompleted: false } || _schedulingEpoch != _wakeupEpoch || _schedulingDueTime > dueTime)
        {
            _schedulingEpoch = _wakeupEpoch;
            _schedulingDueTime = dueTime;
            _scheduling = Shared.JobManager.ScheduleJobAsync(new ScheduleJobRequest
            {
                Target = GrainContext.GrainId,
                JobName = JobName,
                DueTime = _schedulingDueTime
            }, _shutdown.Token);
        }

        var scheduling = _scheduling;
        var epoch = _schedulingEpoch;
        try
        {
            var job = await scheduling.WaitAsync(cancellationToken).ConfigureAwait(true);
            if (epoch == _wakeupEpoch && !_wakeups.ContainsKey(job.Id))
            {
                _wakeups[job.Id] = new(job, job.DueTime);
            }
        }
        finally
        {
            if (scheduling.IsCompleted && ReferenceEquals(_scheduling, scheduling)) _scheduling = null;
        }
    }

    public async ValueTask<DurableJobRunResult> ExecuteJobAsync(IJobRunContext context, CancellationToken cancellationToken)
    {
        // A running job keeps rescheduling itself until both queues and every registered wake-up report no work, or
        // until another known job wakes the grain no later than it would.
        var job = context.Job;
        var jobId = job.Id;
        _runningJobs.Add(jobId);
        try
        {
            EnsureStarted();
            var pass = _nextPass ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
            _signal.Signal();
            try
            {
                await pass.Task.WaitAsync(cancellationToken).ConfigureAwait(true);
                // A failed pass can leave only staged removals; its job must survive the activation's failure.
                _shutdown.Token.ThrowIfCancellationRequested();
            }
            catch
            {
                // Durable Jobs retries the failed run (see GetRetryTime), which wakes a recovered activation.
                CompleteWakeup(jobId);
                throw;
            }

            var now = Shared.JobTimeProvider.GetUtcNow();
            if (GetNextWakeupDelay(now) is not { } delay)
            {
                // Even an unowned run invalidates schedules which started before this idle decision. They may belong to
                // staged work, which the journal preparation loop will schedule again before it captures that work.
                if (!_wakeups.ContainsKey(jobId)) _wakeupEpoch++;
                CompleteWakeup(jobId);
                return DurableJobRunResult.Completed;
            }

            var next = MessagingTime.AddClamped(now, delay > TimeSpan.Zero ? delay : RecheckDelay);
            if (!_wakeups.ContainsKey(jobId))
            {
                // This job was released before it ran, so it no longer owns the right to reschedule itself. A fresh
                // known wake-up must cover the remaining work before this run completes. Invalidate schedules which
                // started before this decision so a late acknowledgement can't make this completed job count as cover.
                _wakeupEpoch++;
                await EnsureWakeupAsync(next, cancellationToken).ConfigureAwait(true);
                CompleteWakeup(jobId);
                return DurableJobRunResult.Completed;
            }

            if (HasWakeupBy(next, except: jobId))
            {
                // Another known job wakes the grain first, and its run reschedules for any remaining work.
                CompleteWakeup(jobId);
                return DurableJobRunResult.Completed;
            }

            _wakeups[jobId] = new(job, next);
            return DurableJobRunResult.RescheduleAt(next);
        }
        finally
        {
            _runningJobs.Remove(jobId);
        }
    }

    /// <summary>Gets the ID of the known wake-up which is due first, if any.</summary>
    internal string? NextWakeupJobId
    {
        get
        {
            string? id = null;
            var dueTime = DateTimeOffset.MaxValue;
            foreach (var (key, wakeup) in _wakeups)
            {
                if (wakeup.DueTime < dueTime)
                {
                    id = key;
                    dueTime = wakeup.DueTime;
                }
            }

            return id;
        }
    }

    /// <summary>Gets the number of wake-ups which this activation knows about.</summary>
    internal int KnownWakeupCount => _wakeups.Count;

    /// <summary>Gets the IDs of the wake-ups which this activation knows about.</summary>
    internal string[] KnownWakeupIds => [.. _wakeups.Keys];

    /// <summary>Gets the due time of the known wake-up which is due first, if any.</summary>
    internal DateTimeOffset? NextWakeupDueTime => _wakeups.Count == 0 ? null : _wakeups.Values.Min(static wakeup => wakeup.DueTime);

    private bool HasWakeupBy(DateTimeOffset dueTime, string? except = null)
    {
        foreach (var (id, wakeup) in _wakeups)
        {
            if (wakeup.DueTime <= dueTime && !string.Equals(id, except, StringComparison.Ordinal)) return true;
        }

        return false;
    }

    private void CompleteWakeup(string jobId)
    {
        if (_wakeups.Remove(jobId)) _wakeupEpoch++;
    }

    /// <summary>
    /// Requests that this activation cancel its known wake-ups the next time no work remains. See
    /// <see cref="MessagingGrainExtensions.ReleaseWakeupsOnIdle"/>.
    /// </summary>
    internal void RequestReleaseOnIdle()
    {
        if (_shutdown.IsCancellationRequested) return;
        _releaseRequested = true;

        // The grain may already be idle, in which case no other signal would reach the idle point.
        EnsureStarted();
        _signal.Signal();
    }

    private bool IsReleaseRequested()
    {
        if (_releaseRequested) return true;
        if (_releaseAlways is { } always) return always;
        if (GrainContext.GrainInstance is not { } grain) return false;
        _releaseAlways = grain.GetType().IsDefined(typeof(ReleaseWakeupsOnIdleAttribute), inherit: true);
        return _releaseAlways.Value;
    }

    /// <summary>Cancels the known wake-ups, best effort, when release is requested and no work remains.</summary>
    private void TryReleaseWakeups()
    {
        if (_shutdown.IsCancellationRequested || !IsReleaseRequested()) return;
        if (GetNextWakeupDelay(Shared.JobTimeProvider.GetUtcNow()) is not null) return;
        // Wake-up sources can see staged removals. Keep crash coverage until the journal acknowledges them and
        // signals another pass.
        if (StateManager is not JournaledStateManager { IsStateDurable: true }) return;

        _releaseRequested = false;
        List<DurableJob>? jobs = null;
        foreach (var (id, wakeup) in _wakeups)
        {
            // A running job stays known until its run ends; the run completes once it observes that no work remains.
            if (_runningJobs.Contains(id)) continue;
            (jobs ??= []).Add(wakeup.Job);
        }

        if (jobs is not null)
        {
            foreach (var job in jobs) _wakeups.Remove(job.Id);
        }

        // A schedule in flight belongs to work which has since ended, so it no longer counts as a wake-up: new work
        // schedules its own. Its job is released once it is known. Only the latest schedule is tracked: an earlier
        // schedule which it replaced while both were in flight isn't canceled, and its job runs once and completes.
        // That needs a narrow race and costs only that run, so tracking every in-flight schedule isn't worthwhile.
        _wakeupEpoch++;
        var scheduling = _scheduling;
        _scheduling = null;
        if (jobs is null && scheduling is null) return;

        var previous = _releasing;
        _releasing = CancelWakeupsAsync(previous, jobs, scheduling);
    }

    private async Task CancelWakeupsAsync(Task? previous, List<DurableJob>? jobs, Task<DurableJob>? scheduling)
    {
        if (previous is not null)
        {
            await previous.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        if (scheduling is not null)
        {
            try
            {
                var scheduled = await scheduling.ConfigureAwait(true);
                (jobs ??= []).Add(scheduled);
            }
            catch
            {
                // The schedule failed, so it has no job to cancel.
            }
        }

        if (jobs is null) return;
        var cancellations = new Task[jobs.Count];
        for (var index = 0; index < jobs.Count; index++)
        {
            cancellations[index] = CancelWakeupAsync(jobs[index]);
        }

        await Task.WhenAll(cancellations).ConfigureAwait(true);
    }

    private async Task CancelWakeupAsync(DurableJob job)
    {
        try
        {
            // A wake-up which isn't canceled runs, finds no work, and completes, so a failed cancellation is harmless.
            await Shared.JobManager.CancelAsync(job, CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception)
        {
            LogReleaseFailed(Shared.PumpLogger, exception, job.Id, GrainContext.GrainId);
        }
    }

    private readonly record struct KnownWakeup(DurableJob Job, DateTimeOffset DueTime);

    // The delay until the inbox, the outbox, or a registered wake-up next holds work, or null when none does.
    private TimeSpan? GetNextWakeupDelay(DateTimeOffset now) =>
        (Inbox.GetNextWakeupDelay(now), _outbox?.GetNextWakeupDelay(now)) switch
        {
            ({ } inbox, { } outbox) => inbox < outbox ? inbox : outbox,
            (var inbox, var outbox) => inbox ?? outbox
        };

    private async Task RepairWakeupAsync()
    {
        try
        {
            await EnsureWakeupAsync(Shared.JobTimeProvider.GetUtcNow(), CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception exception) when (!_shutdown.IsCancellationRequested)
        {
            // Recovery re-establishes the wake-up for remaining work.
            Fail(exception, "Scheduling the messaging wake-up failed.");
        }
    }

    private async Task RunAsync()
    {
        // Callers start the loop from grain calls and job executions; queue the first pass to the activation
        // scheduler so it never runs on, and nests within, the caller's stack.
        await Task.Yield();
        var cancellationToken = _shutdown.Token;
        while (!cancellationToken.IsCancellationRequested)
        {
            SetKeepAlive(Inbox.Count > 0 || _outbox?.Count > 0);
            var pass = _nextPass;
            _nextPass = null;
            var progress = false;
            try
            {
                progress = await Inbox.ProcessReadyAsync(cancellationToken).ConfigureAwait(true);
                if (_outbox is { } outbox) progress |= await outbox.AdvanceAsync(cancellationToken).ConfigureAwait(true);
                if (!progress)
                {
                    SetKeepAlive(_outbox?.IsDelivering == true);
                    TryReleaseWakeups();
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
            }
            catch (Exception exception)
            {
                // Expected failures are handled within the pass, so an escaping exception leaves state inconsistent with the journal.
                progress = false;
                LogPassFailed(Shared.PumpLogger, exception, GrainContext.GrainId);
                Fail(exception, "Messaging processing pass failed.");
            }

            pass?.TrySetResult();
            if (!progress)
            {
                await _signal.WaitAsync().ConfigureAwait(true);
            }
        }

        SetKeepAlive(false);
        _nextPass?.TrySetCanceled(cancellationToken);
    }

    private void SetKeepAlive(bool keepAlive)
    {
        if (keepAlive == _keepingAlive || GrainContext is not IActivationKeepAlive activation) return;
        _keepingAlive = keepAlive;
        if (keepAlive)
        {
            activation.AcquireKeepAlive();
        }
        else
        {
            activation.ReleaseKeepAlive();
        }
    }

    public async Task OnStart(CancellationToken cancellationToken)
    {
        if (_outbox is { } outbox) await outbox.StartAsync(cancellationToken).ConfigureAwait(true);
        await Inbox.StartAsync(cancellationToken).ConfigureAwait(true);

        // Recovered work keeps a wake-up at its real due time, even if the job which woke this activation completes.
        var now = Shared.JobTimeProvider.GetUtcNow();
        if (GetNextWakeupDelay(now) is { } delay)
        {
            await EnsureWakeupAsync(MessagingTime.AddClamped(now, delay), cancellationToken).ConfigureAwait(true);
        }
    }

    /// <summary>
    /// Returns when Durable Jobs retries a pump job whose run failed, which it does indefinitely with backoff on the
    /// Durable Jobs clock.
    /// </summary>
    /// <remarks>
    /// The job is the grain's only durable wake-up for committed work, so giving up after a bounded number of attempts
    /// would strand that work after a long outage until an unrelated call reactivated the grain.
    /// </remarks>
    internal static DateTimeOffset GetRetryTime(IJobRunContext context, DateTimeOffset now, TimeSpan initialInterval) =>
        MessagingTime.AddClamped(now, MessagingTime.GetBackoff(initialInterval, context.DequeueCount));

    public async Task OnStop(CancellationToken cancellationToken)
    {
        var scheduling = _scheduling;
        Stop();

        // Grain calls finish before deactivation stops the lifecycle, so the loop and outbox deliveries own every remaining write.
        if (_loop is { } loop)
        {
            await loop.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        if (scheduling is not null)
        {
            await ((Task)scheduling).ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        // A release cancels wake-ups so that they don't reactivate the grain after it deactivates, so let it finish.
        if (_releasing is { } releasing)
        {
            await releasing.WaitAsync(cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
        }

        if (_outbox is { } outbox) await outbox.StopAsync().ConfigureAwait(true);

        // The loop and the outbox's deliveries have ended, so no attempt is in progress unless messaging failed.
        await Inbox.RecordCleanStopAsync().ConfigureAwait(true);
    }

    /// <summary>Stops processing for this activation.</summary>
    internal void Stop()
    {
        if (_shutdown.IsCancellationRequested) return;
        try
        {
            _shutdown.Cancel();
        }
        catch (AggregateException exception)
        {
            LogCancellationFailed(Shared.PumpLogger, exception);
        }
        finally
        {
            _signal.Signal();
        }
    }

    /// <summary>Gets whether messaging failed, so the activation's uncommitted changes must not commit.</summary>
    internal bool IsFailed { get; private set; }

    /// <summary>Stops messaging and deactivates the grain after an unrecoverable failure.</summary>
    /// <remarks>
    /// In-memory state may no longer match what the activation may commit, so every later journal write fails and the
    /// next activation recovers from the journal.
    /// </remarks>
    internal void Fail(Exception exception, string description)
    {
        IsFailed = true;
        if (_shutdown.IsCancellationRequested) return;
        Stop();
        try
        {
            GrainContext.Deactivate(new DeactivationReason(DeactivationReasonCode.ApplicationError, exception, description));
        }
        catch (Exception deactivationException)
        {
            LogDeactivationFailed(Shared.PumpLogger, deactivationException);
        }
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Messaging processing pass failed for grain {GrainId}")]
    private static partial void LogPassFailed(ILogger logger, Exception exception, GrainId grainId);

    [LoggerMessage(Level = LogLevel.Error, Message = "Requesting deactivation after a messaging failure failed.")]
    private static partial void LogDeactivationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "A messaging cancellation callback failed during shutdown.")]
    private static partial void LogCancellationFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Canceling messaging wake-up job {JobId} for grain {GrainId} failed. The job runs and completes instead.")]
    private static partial void LogReleaseFailed(ILogger logger, Exception exception, string jobId, GrainId grainId);
}
