using System.Collections.Concurrent;
using System.Diagnostics;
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
/// <remarks>
/// The fixture's <see cref="DurableTaskOptions.RunnableExecutionWakeupDelay"/> is one second, and the longer step runs
/// for less than that.
/// </remarks>
public abstract class DurableTaskWakeupReleaseTests(string journalFormatKey) : IAsyncLifetime
{
    private const string PumpJobName = "orleans.messaging.pump";
    private static readonly TimeSpan Quiet = TimeSpan.FromSeconds(4);
    private readonly DurableTaskRecoveryFixture _fixture = new(journalFormatKey);
    private readonly PumpRunListener _runs = new();

    public ValueTask InitializeAsync() => _fixture.InitializeAsync();

    public async ValueTask DisposeAsync()
    {
        _runs.Dispose();
        await _fixture.DisposeAsync();
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task WithoutRelease_AWakeupRunsAfterTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IBaselineReleaseWorkflowGrain>(Guid.NewGuid());

        var completedAt = await RunWorkflowAsync(grain);

        // This is the issue's symptom: a wake-up which the workflow scheduled runs although no work remains.
        var known = await grain.GetKnownWakeupsAsync();
        await WaitUntilAsync(
            () => _runs.CountStartedAfter(grain.GetGrainId(), completedAt) > 0,
            $"a pump run after completion (known: {known}, all runs: {_runs.Describe()}, grain: {grain.GetGrainId()})");
    }

    [Fact]
    public async Task Attribute_ReleasesWakeupsOnceTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IAttributedReleaseWorkflowGrain>(Guid.NewGuid());
        await AssertReleasedAsync(grain, await RunWorkflowAsync(grain));
    }

    [Fact]
    public async Task ExplicitRequest_ReleasesWakeupsOnceTheWorkflowCompletes()
    {
        var grain = _fixture.Client.GetGrain<IExplicitReleaseWorkflowGrain>(Guid.NewGuid());
        await AssertReleasedAsync(grain, await RunWorkflowAsync(grain));
    }

    [Fact]
    public async Task Release_DoesNotCancelTheWakeupOfAWorkflowWhichIsStillDelayed()
    {
        var grain = _fixture.Client.GetGrain<IAttributedReleaseWorkflowGrain>(Guid.NewGuid());
        var grainId = grain.GetGrainId();
        var scheduled = await grain.DelayAsync(Value).WithId("delayed").ScheduleAsync(Token);
        await WaitUntilAsync(() => ReleaseWorkflowActivations.GetStarted(grainId) > 0, "the delayed workflow to start");

        // The delay's resume is pending work, so the release waits; the deactivated grain must still be woken to resume.
        Assert.False(await scheduled.IsCompletedAsync(new PollingOptions { PollTimeout = TimeSpan.Zero }, Token));
        await DeactivateAsync(grain);
        var response = await scheduled.GetResponseAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);

        Assert.Equal(DurableTaskStatus.CompletedSuccessfully, response.Status);
        Assert.Equal(Value + 1, response.GetResult<int>());
        Assert.True(ReleaseWorkflowActivations.GetCount(grainId) >= 2);
        await WaitUntilKnownWakeupsAsync(grain, 0);
    }

    private const int Value = 5;

    private async Task<DateTimeOffset> RunWorkflowAsync(IReleaseWorkflowGrain grain)
    {
        var scheduled = await grain.RunAsync(Value).WithId("workflow").ScheduleAsync(Token);
        var response = await scheduled.GetResponseAsync(Token).WaitAsync(TimeSpan.FromSeconds(30), Token);
        Assert.Equal(DurableTaskStatus.CompletedSuccessfully, response.Status);
        Assert.Equal(((Value + 1) * 2) + 3, response.GetResult<int>());
        return DateTimeOffset.UtcNow;
    }

    private async Task AssertReleasedAsync(IReleaseWorkflowGrain grain, DateTimeOffset completedAt)
    {
        var grainId = grain.GetGrainId();
        await WaitUntilKnownWakeupsAsync(grain, 0);
        await DeactivateAsync(grain);
        await Task.Delay(Quiet, Token);

        // The workflow's wake-ups were due after it completed; released, none of them runs or reactivates the grain.
        Assert.Equal(0, _runs.CountStartedAfter(grainId, completedAt));
        Assert.Equal(1, ReleaseWorkflowActivations.GetCount(grainId));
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

    /// <summary>Records the start of each messaging pump job run, per target grain.</summary>
    private sealed class PumpRunListener : IDisposable
    {
        private readonly ConcurrentDictionary<string, ConcurrentQueue<DateTimeOffset>> _starts = new(StringComparer.Ordinal);
        private readonly ActivityListener _listener;

        public PumpRunListener()
        {
            _listener = new()
            {
                ShouldListenTo = static source => source.Name == "Microsoft.Orleans.DurableJobs",
                Sample = static (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
                // Durable Jobs tags the span after it starts, so the run is recorded, by its start time, once the span stops.
                ActivityStopped = OnStopped,
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public int CountStartedAfter(GrainId grainId, DateTimeOffset time) =>
            _starts.TryGetValue(grainId.ToString(), out var starts) ? starts.Count(start => start > time) : 0;

        public string Describe() => string.Join("; ", _starts.Select(static pair => $"{pair.Key}={pair.Value.Count}"));

        private void OnStopped(Activity activity)
        {
            if (activity.OperationName != "execute durable job"
                || activity.GetTagItem("orleans.durable_job.name") as string != PumpJobName
                || activity.GetTagItem("orleans.durable_job.target_grain_id") is not string target)
            {
                return;
            }

            _starts.GetOrAdd(target, static _ => new()).Enqueue(new DateTimeOffset(activity.StartTimeUtc));
        }

        public void Dispose() => _listener.Dispose();
    }
}

public interface IReleaseWorkflowGrain : IGrainWithGuidKey
{
    DurableTask<int> RunAsync(int value);
    DurableTask<int> DelayAsync(int value);
    Task<int> GetKnownWakeupsAsync();
    Task RequestDeactivationAsync();
}

public interface IBaselineReleaseWorkflowGrain : IReleaseWorkflowGrain;

public interface IAttributedReleaseWorkflowGrain : IReleaseWorkflowGrain;

public interface IExplicitReleaseWorkflowGrain : IReleaseWorkflowGrain;

internal static class ReleaseWorkflowActivations
{
    private static readonly ConcurrentDictionary<GrainId, int> Activations = new();
    private static readonly ConcurrentDictionary<GrainId, int> Started = new();

    public static void Record(GrainId grainId) => Activations.AddOrUpdate(grainId, 1, static (_, count) => count + 1);

    public static int GetCount(GrainId grainId) => Activations.GetValueOrDefault(grainId);

    public static void RecordStarted(GrainId grainId) => Started.AddOrUpdate(grainId, 1, static (_, count) => count + 1);

    public static int GetStarted(GrainId grainId) => Started.GetValueOrDefault(grainId);

    /// <summary>
    /// Runs for less than the fixture's runnable-execution wake-up delay, as a step in a real workflow runs for less than
    /// the default 30 seconds, so the execution's wake-ups come due after the workflow completes.
    /// </summary>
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
        await DurableTask.Run(_ => ReleaseWorkflowActivations.RecordStarted(this.GetGrainId())).WithId("start");
        await DurableTask.Delay(TimeSpan.FromSeconds(2)).WithId("wait");
        return value + 1;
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
