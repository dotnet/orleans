using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Jobs;
using Orleans.Runtime;

namespace Orleans.Durable.Messaging.Tests.Support;

public sealed class DurableJobManagerProbe
{
    private readonly ConcurrentDictionary<(string JobName, GrainId Target), int> _attempts = [];
    private readonly ConcurrentDictionary<(string JobName, GrainId Target), int> _successes = [];
    private readonly ConcurrentDictionary<string, int> _failures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _postScheduleFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string JobName, GrainId Target), int> _duplicates = [];
    private readonly ConcurrentDictionary<string, int> _skips = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ConcurrentQueue<string>> _skippedJobIds = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string JobName, GrainId Target), ConcurrentQueue<DurableJob>> _scheduledJobs = [];
    private readonly ConcurrentDictionary<string, ScheduleBarrier> _scheduleBarriers = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<(string JobName, GrainId Target), ConcurrentQueue<(string JobId, bool Canceled)>> _cancellations = [];
    private readonly ConcurrentDictionary<string, int> _cancelFailures = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, ScheduleBarrier> _cancelBarriers = new(StringComparer.Ordinal);

    /// <summary>Makes the next cancellation of a <paramref name="jobName"/> job fail without canceling it.</summary>
    public void FailNextCancel(string jobName) =>
        _cancelFailures.AddOrUpdate(jobName, 1, static (_, count) => count + 1);

    /// <summary>Holds the next cancellation of a <paramref name="jobName"/> job until the barrier is released.</summary>
    public ScheduleBarrier BlockNextCancel(string jobName)
    {
        var barrier = new ScheduleBarrier();
        if (!_cancelBarriers.TryAdd(jobName, barrier))
        {
            throw new InvalidOperationException($"A cancellation barrier is already armed for '{jobName}'.");
        }

        return barrier;
    }

    /// <summary>Gets the completed cancellations of <paramref name="jobName"/> jobs which target <paramref name="target"/>.</summary>
    public IReadOnlyList<(string JobId, bool Canceled)> GetCancellations(string jobName, GrainId target) =>
        _cancellations.TryGetValue((jobName, target), out var cancellations) ? cancellations.ToArray() : [];

    internal void OnCanceled(DurableJob job, bool canceled) =>
        _cancellations.GetOrAdd((job.Name, job.TargetGrainId), static _ => new()).Enqueue((job.Id, canceled));

    internal bool ShouldFailCancel(string jobName) => TryConsumeFailure(_cancelFailures, jobName);

    internal async Task WaitIfCancelBlockedAsync(string jobName, CancellationToken cancellationToken)
    {
        if (!_cancelBarriers.TryRemove(jobName, out var barrier))
        {
            return;
        }

        barrier.Entered.TrySetResult();
        await barrier.Release.Task.WaitAsync(cancellationToken);
    }

    public void FailNext(string jobName) =>
        _failures.AddOrUpdate(jobName, 1, static (_, count) => count + 1);

    public void FailAfterNext(string jobName) =>
        _postScheduleFailures.AddOrUpdate(jobName, 1, static (_, count) => count + 1);

    /// <summary>Returns the next schedule without storing its job, modeling a job which has already run.</summary>
    public void SkipNext(string jobName) =>
        _skips.AddOrUpdate(jobName, 1, static (_, count) => count + 1);

    public void SkipNext(string jobName, string jobId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobId);
        _skippedJobIds.GetOrAdd(jobName, static _ => new()).Enqueue(jobId);
    }

    public void DuplicateNext(string jobName, GrainId target) =>
        _duplicates.AddOrUpdate((jobName, target), 1, static (_, count) => count + 1);

    public int GetAttemptCount(string jobName, GrainId target) =>
        _attempts.TryGetValue((jobName, target), out var count) ? count : 0;

    public int GetSuccessCount(string jobName, GrainId target) =>
        _successes.TryGetValue((jobName, target), out var count) ? count : 0;

    public IReadOnlyList<DurableJob> GetScheduledJobs(string jobName, GrainId target) =>
        _scheduledJobs.TryGetValue((jobName, target), out var jobs) ? jobs.ToArray() : [];

    public ScheduleBarrier BlockNext(string jobName)
    {
        var barrier = new ScheduleBarrier();
        if (!_scheduleBarriers.TryAdd(jobName, barrier))
        {
            throw new InvalidOperationException($"A scheduling barrier is already armed for '{jobName}'.");
        }

        return barrier;
    }

    internal void OnAttempt(ScheduleJobRequest request) =>
        _attempts.AddOrUpdate((request.JobName, request.Target), 1, static (_, count) => count + 1);

    internal void OnSuccess(ScheduleJobRequest request) =>
        _successes.AddOrUpdate((request.JobName, request.Target), 1, static (_, count) => count + 1);

    internal void OnScheduled(ScheduleJobRequest request, DurableJob job) =>
        _scheduledJobs.GetOrAdd((request.JobName, request.Target), static _ => new()).Enqueue(job);

    internal bool ShouldFail(string jobName)
        => TryConsumeFailure(_failures, jobName);

    internal bool ShouldFailAfterSchedule(string jobName)
        => TryConsumeFailure(_postScheduleFailures, jobName);

    internal bool ShouldSkip(string jobName, out string? jobId)
    {
        if (_skippedJobIds.TryGetValue(jobName, out var jobIds) && jobIds.TryDequeue(out jobId)) return true;
        jobId = null;
        return TryConsumeFailure(_skips, jobName);
    }

    internal bool ShouldDuplicate(ScheduleJobRequest request)
        => TryConsumeFailure(_duplicates, (request.JobName, request.Target));

    internal async Task WaitIfBlockedAsync(string jobName, CancellationToken cancellationToken)
    {
        if (!_scheduleBarriers.TryRemove(jobName, out var barrier))
        {
            return;
        }

        barrier.Entered.TrySetResult();
        await barrier.Release.Task.WaitAsync(cancellationToken);
    }

    private static bool TryConsumeFailure<TKey>(
        ConcurrentDictionary<TKey, int> failures,
        TKey jobName)
        where TKey : notnull
    {
        while (failures.TryGetValue(jobName, out var remaining) && remaining > 0)
        {
            if (failures.TryUpdate(jobName, remaining - 1, remaining))
            {
                return true;
            }
        }

        return false;
    }

    public sealed class ScheduleBarrier : IDisposable
    {
        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task WaitUntilEnteredAsync() => Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        public void Continue() => Release.TrySetResult();

        public void Dispose() => Continue();
    }
}

internal sealed class ControlledDurableJobManager(
    ILocalDurableJobManager inner,
    DurableJobManagerProbe probe) : ILocalDurableJobManager
{
    public async Task<DurableJob> ScheduleJobAsync(
        ScheduleJobRequest request,
        CancellationToken cancellationToken)
    {
        probe.OnAttempt(request);
        if (probe.ShouldFail(request.JobName))
        {
            throw new IOException($"Injected durable job scheduling failure for '{request.JobName}'.");
        }

        await probe.WaitIfBlockedAsync(request.JobName, cancellationToken);
        if (probe.ShouldSkip(request.JobName, out var skippedJobId))
        {
            return new DurableJob
            {
                Id = skippedJobId ?? Guid.NewGuid().ToString("N"),
                Name = request.JobName,
                ShardId = "skipped",
                TargetGrainId = request.Target,
                DueTime = request.DueTime
            };
        }

        var result = await inner.ScheduleJobAsync(request, cancellationToken);
        probe.OnScheduled(request, result);
        if (probe.ShouldDuplicate(request))
        {
            var duplicate = await inner.ScheduleJobAsync(request, cancellationToken);
            probe.OnScheduled(request, duplicate);
        }

        probe.OnSuccess(request);
        if (probe.ShouldFailAfterSchedule(request.JobName))
        {
            throw new IOException(
                $"Injected durable job scheduling response failure for '{request.JobName}'.");
        }

        return result;
    }

    public async Task<bool> CancelAsync(DurableJob job, CancellationToken cancellationToken)
    {
        await probe.WaitIfCancelBlockedAsync(job.Name, cancellationToken);
        if (probe.ShouldFailCancel(job.Name))
        {
            probe.OnCanceled(job, canceled: false);
            throw new IOException($"Injected durable job cancellation failure for '{job.Name}'.");
        }

        var canceled = await inner.CancelAsync(job, cancellationToken);
        probe.OnCanceled(job, canceled);
        return canceled;
    }

    public static void Decorate(IServiceCollection services, DurableJobManagerProbe probe)
    {
        var descriptor = services.Last(service => service.ServiceType == typeof(ILocalDurableJobManager));
        var factory = descriptor.ImplementationFactory
            ?? throw new InvalidOperationException("The durable job manager registration must use an implementation factory.");
        services.Remove(descriptor);
        services.AddSingleton<ILocalDurableJobManager>(
            serviceProvider => new ControlledDurableJobManager(
                (ILocalDurableJobManager)factory(serviceProvider),
                probe));
    }
}
