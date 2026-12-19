using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Jobs;
using Orleans.Durable.Messaging;
using Orleans.Durable.Tasks;
using Xunit;

namespace Microsoft.Orleans.DurableTasks.IntegrationTests;

/// <summary>Runs wake-up release coverage with task state stored in the default JSON journal format.</summary>
[Collection(DurableTaskRecoveryCollection.Name)]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("DurableTasks")]
public sealed class JsonDurableTaskWakeupReleaseTests() : DurableTaskWakeupReleaseTests(DurableTaskRecoveryFixture.Json);

/// <summary>Runs wake-up release coverage with task state stored in the Orleans binary journal format.</summary>
[Collection(DurableTaskRecoveryCollection.Name)]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("DurableTasks")]
public sealed class OrleansBinaryDurableTaskWakeupReleaseTests() : DurableTaskWakeupReleaseTests(DurableTaskRecoveryFixture.OrleansBinary);

/// <summary>
/// A workflow runs two short steps, a longer step, and a final step, as the issue's scenario does. Its runnable wake-ups
/// are due after it completes, so they outlive it unless the grain releases them once its work ends.
/// </summary>
public abstract class DurableTaskWakeupReleaseTests : IAsyncLifetime
{
    private readonly DurableTaskRecoveryFixture _fixture;
    private readonly ConcurrentQueue<DurableJob> _scheduled = new();
    private readonly ConcurrentQueue<(DurableJob Job, bool Canceled)> _cancellations = new();

    protected DurableTaskWakeupReleaseTests(string journalFormatKey)
    {
        _fixture = new(journalFormatKey, silo => silo.Services.AddSingleton<ILocalDurableJobManager>(services =>
            new ObservedJobManager(services.GetRequiredService<LocalDurableJobManager>(), _scheduled, _cancellations)), freezeJobClock: true);
    }

    public ValueTask InitializeAsync() => _fixture.InitializeAsync();

    public ValueTask DisposeAsync() => _fixture.DisposeAsync();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutRelease_AWakeupRunsAfterTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IBaselineReleaseWorkflowGrain>(Guid.NewGuid());

        await RunWorkflowAsync(grain);

        // This is the issue's symptom: a wake-up which the workflow scheduled runs although no work remains.
        Assert.True(await grain.GetKnownWakeupsAsync() > 0);
        await DeactivateAsync(grain);
        AdvancePastWakeups(GetScheduledWakeups(grain.GetGrainId()));
        await WaitUntilAsync(() => ReleaseWorkflowActivations.GetCount(grain.GetGrainId()) >= 2, "the baseline wake-up to reactivate the grain");
    }

    [Fact]
    public async Task Attribute_ReleasesWakeupsOnceTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IAttributedReleaseWorkflowGrain>(Guid.NewGuid());
        await RunWorkflowAsync(grain);
        await AssertReleasedAsync(grain);
    }

    [Fact]
    public async Task ExplicitRequest_ReleasesWakeupsOnceTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IExplicitReleaseWorkflowGrain>(Guid.NewGuid());
        await RunWorkflowAsync(grain);
        await AssertReleasedAsync(grain);
    }

    [Fact]
    public async Task Release_DoesNotCancelTheWakeupOfAWorkflowWhichIsStillDelayed()
    {
        var grain = _fixture.Client.GetGrain<IAttributedReleaseWorkflowGrain>(Guid.NewGuid());
        var grainId = grain.GetGrainId();
        var scheduled = await grain.DelayAsync(Value).WithId("delayed").ScheduleAsync(Token);

        // The delay and its resume become durable in one write. Deactivating before then would make the next activation
        // schedule the delay again, from a later time.
        await WaitUntilAsync(grain.IsResumeDurableAsync, "the delayed workflow's resume to be durable");

        // The delay's resume is pending work, so the release waits; the deactivated grain must still be woken to resume.
        Assert.False(await scheduled.IsCompletedAsync(new PollingOptions { PollTimeout = TimeSpan.Zero }, Token));
        await DeactivateAsync(grain);

        // Durable Tasks stamps the delay from the system clock, and the frozen Durable Jobs clock started when the fixture
        // was created. Move the job clock past the delay however long the test took to reach it.
        _fixture.JobClock.Advance(TimeProvider.System.GetUtcNow() - _fixture.JobClock.GetUtcNow() + TimeSpan.FromSeconds(10));
        var response = await scheduled.GetResponseAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(DurableTaskStatus.CompletedSuccessfully, response.Status);
        Assert.Equal(Value + 1, response.GetResult<int>());
        Assert.True(ReleaseWorkflowActivations.GetCount(grainId) >= 2);
        await WaitUntilKnownWakeupsAsync(grain, 0);
    }

    private const int Value = 5;

    private async Task RunWorkflowAsync(IReleaseWorkflowGrain grain)
    {
        var scheduled = await grain.RunAsync(Value).WithId("workflow").ScheduleAsync(Token);
        var response = await scheduled.GetResponseAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(DurableTaskStatus.CompletedSuccessfully, response.Status);
        Assert.Equal(((Value + 1) * 2) + 3, response.GetResult<int>());
    }

    private async Task AssertReleasedAsync(IReleaseWorkflowGrain grain)
    {
        var grainId = grain.GetGrainId();
        await WaitUntilKnownWakeupsAsync(grain, 0);
        await DeactivateAsync(grain);

        // Deactivation waits for outstanding cancellations. The clock has not reached any of these jobs' due times.
        var jobs = GetScheduledWakeups(grainId);
        Assert.NotEmpty(jobs);
        Assert.All(jobs, job => Assert.Contains(_cancellations, entry => entry.Job.Id == job.Id && entry.Canceled));
        AdvancePastWakeups(jobs);
    }

    private DurableJob[] GetScheduledWakeups(GrainId grainId) =>
        _scheduled.Where(job => job.Name == MessagingPump.JobName && job.TargetGrainId == grainId).ToArray();

    private void AdvancePastWakeups(DurableJob[] jobs)
    {
        var now = _fixture.JobClock.GetUtcNow();
        Assert.NotEmpty(jobs);
        Assert.All(jobs, job => Assert.True(job.DueTime > now));
        _fixture.JobClock.Advance(jobs.Max(job => job.DueTime) - now + TimeSpan.FromTicks(1));
    }

    private async Task WaitUntilKnownWakeupsAsync(IReleaseWorkflowGrain grain, int expected) =>
        await WaitUntilAsync(async () => await grain.GetKnownWakeupsAsync() == expected, $"{expected} known wake-ups");

    private async Task DeactivateAsync(IReleaseWorkflowGrain grain)
    {
        Assert.True(_fixture.Cluster.TryGetGrainContext(grain.GetGrainId(), out var activation));
        await grain.RequestDeactivationAsync();
        await activation.Deactivated.WaitAsync(TimeSpan.FromSeconds(30), Token);
    }

    private static Task WaitUntilAsync(Func<bool> condition, string description) =>
        WaitUntilAsync(() => Task.FromResult(condition()), description);

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, string description)
    {
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(30);
        while (!await condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Timed out waiting for {description}.");
            await Task.Delay(20, Token);
        }
    }

    private sealed class ObservedJobManager(
        ILocalDurableJobManager inner,
        ConcurrentQueue<DurableJob> scheduled,
        ConcurrentQueue<(DurableJob Job, bool Canceled)> cancellations) : ILocalDurableJobManager
    {
        public async Task<DurableJob> ScheduleJobAsync(ScheduleJobRequest request, CancellationToken cancellationToken)
        {
            var job = await inner.ScheduleJobAsync(request, cancellationToken);
            scheduled.Enqueue(job);
            return job;
        }

        public async Task<bool> CancelAsync(DurableJob job, CancellationToken requestCancellationToken)
        {
            var canceled = await inner.CancelAsync(job, requestCancellationToken);
            cancellations.Enqueue((job, canceled));
            return canceled;
        }
    }
}

public interface IReleaseWorkflowGrain : IGrainWithGuidKey
{
    DurableTask<int> RunAsync(int value);
    DurableTask<int> DelayAsync(int value);
    Task<int> GetKnownWakeupsAsync();
    Task<bool> IsResumeDurableAsync();
    Task RequestDeactivationAsync();
}

public interface IBaselineReleaseWorkflowGrain : IReleaseWorkflowGrain;

public interface IAttributedReleaseWorkflowGrain : IReleaseWorkflowGrain;

public interface IExplicitReleaseWorkflowGrain : IReleaseWorkflowGrain;

internal static class ReleaseWorkflowActivations
{
    private static readonly ConcurrentDictionary<GrainId, int> Activations = new();

    public static void Record(GrainId grainId) => Activations.AddOrUpdate(grainId, 1, static (_, count) => count + 1);

    public static int GetCount(GrainId grainId) => Activations.GetValueOrDefault(grainId);

    public static Task LongStepAsync(CancellationToken cancellationToken) =>
        Task.Delay(TimeSpan.FromMilliseconds(300), cancellationToken);
}

public abstract class ReleaseWorkflowGrainBase : DurableGrain
{
    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        ReleaseWorkflowActivations.Record(this.GetGrainId());
        return base.OnActivateAsync(cancellationToken);
    }

    public Task<int> GetKnownWakeupsAsync() =>
        Task.FromResult(((IGrainBase)this).GrainContext.GetComponent<MessagingPump>()?.KnownWakeupCount ?? 0);

    public Task<bool> IsResumeDurableAsync()
    {
        var context = ((IGrainBase)this).GrainContext;
        return Task.FromResult(
            context.GetComponent<IMessagingExtension>() is Inbox { Count: > 0 }
            && context.GetComponent<MessagingPump>()?.StateManager is JournaledStateManager { IsStateDurable: true });
    }

    public Task RequestDeactivationAsync()
    {
        DeactivateOnIdle();
        return Task.CompletedTask;
    }
}

public sealed class BaselineReleaseWorkflowGrain : ReleaseWorkflowGrainBase, IBaselineReleaseWorkflowGrain
{
    public async DurableTask<int> RunAsync(int value)
    {
        var first = await DurableTask.Run(_ => value + 1).WithId("first");
        var second = await DurableTask.Run(_ => first * 2).WithId("second");
        await DurableTask.Run(ReleaseWorkflowActivations.LongStepAsync).WithId("long");
        return await DurableTask.Run(_ => second + 3).WithId("last");
    }

    public async DurableTask<int> DelayAsync(int value)
    {
        await DurableTask.Delay(TimeSpan.FromSeconds(2)).WithId("wait");
        return value + 1;
    }
}

[ReleaseWakeupsOnIdle]
public sealed class AttributedReleaseWorkflowGrain : ReleaseWorkflowGrainBase, IAttributedReleaseWorkflowGrain
{
    public async DurableTask<int> RunAsync(int value)
    {
        var first = await DurableTask.Run(_ => value + 1).WithId("first");
        var second = await DurableTask.Run(_ => first * 2).WithId("second");
        await DurableTask.Run(ReleaseWorkflowActivations.LongStepAsync).WithId("long");
        return await DurableTask.Run(_ => second + 3).WithId("last");
    }

    public async DurableTask<int> DelayAsync(int value)
    {
        var result = await DurableTask.Run(_ => value + 1).WithId("start");
        await DurableTask.Delay(TimeSpan.FromSeconds(2)).WithId("wait");
        return result;
    }
}

public sealed class ExplicitReleaseWorkflowGrain : ReleaseWorkflowGrainBase, IExplicitReleaseWorkflowGrain
{
    public async DurableTask<int> RunAsync(int value)
    {
        var first = await DurableTask.Run(_ => value + 1).WithId("first");
        var second = await DurableTask.Run(_ => first * 2).WithId("second");
        await DurableTask.Run(ReleaseWorkflowActivations.LongStepAsync).WithId("long");
        var result = await DurableTask.Run(_ => second + 3).WithId("last");

        // The release waits until the result is delivered and no other work remains.
        this.ReleaseWakeupsOnIdle();
        return result;
    }

    public async DurableTask<int> DelayAsync(int value)
    {
        await DurableTask.Delay(TimeSpan.FromSeconds(2)).WithId("wait");
        return value + 1;
    }
}
