using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Placement;
using Orleans.Runtime;
using Orleans.Runtime.Diagnostics;
using Orleans.Runtime.Placement;
using Orleans.Streams;
using Orleans.TestingHost;
using Orleans.TestingHost.Diagnostics;
using Xunit;

namespace UnitTests.ActivationsLifeCycleTests;

[TestSuite("BVT"), TestProvider("None"), TestCategory("BVT"), TestCategory("Migration")]
public sealed class MigrationActivationDependencyTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ActivationCanCallAGrainMigratingInALaterBatch(bool streamSubscription)
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var control = new MigrationActivationControl { StreamSubscription = streamSubscription };
        var builder = new InProcessTestClusterBuilder(2);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.Services.AddSingleton(control);
            silo.AddMemoryStreams("Events").AddMemoryGrainStorage("PubSubStore");
            // Recovery deadlines must not break the dependency cycle and make the test pass.
            silo.Configure<SiloMessagingOptions>(options => options.SystemResponseTimeout = TimeSpan.FromMinutes(2));
            silo.Configure<GrainCollectionOptions>(options => options.ActivationTimeout = TimeSpan.FromMinutes(2));
        });
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation);
        await cluster.WaitForClusterManifestToStabilizeAsync().WaitAsync(cancellation);
        var source = cluster.Silos[0];
        var target = cluster.Silos[1];
        var consumer = cluster.Client.GetGrain<IMigrationActivationConsumer>(0);
        var dependency = cluster.Client.GetGrain<IMigrationActivationDependency>(0);
        RequestContext.Set(IPlacementDirector.PlacementHintKey, source.SiloAddress);
        try
        {
            Assert.Equal(source.SiloAddress, await dependency.GetLocation());
            Assert.Equal(source.SiloAddress, await consumer.GetLocation());
        }
        finally
        {
            RequestContext.Clear();
        }

        var dependencyId = streamSubscription
            ? GrainId.Create("pubsubrendezvous", "Events/Updates/test")
            : dependency.GetGrainId();
        Assert.True(cluster.TryGetGrainContext(dependencyId, out var originalDependency));
        Assert.Equal(source.SiloAddress, originalDependency.Address.SiloAddress);
        control.Target = target.SiloAddress;
        using var events = new DiagnosticEventCollector(GrainLifecycleEvents.ListenerName);
        var first = cluster.MigrateAsync(consumer, target.SiloAddress);
        Task second = Task.CompletedTask;
        try
        {
            // The first batch is already at the destination, with OnActivateAsync held.
            await control.ActivationEntered.Task.WaitAsync(Timeout, cancellation);
            var dependencyDeactivating = events.WaitForEventAsync(nameof(GrainLifecycleEvents.Deactivating),
                e => e.Payload is GrainLifecycleEvents.Deactivating d
                    && d.GrainContext.GrainId == dependencyId
                    && d.GrainContext.Address.SiloAddress == source.SiloAddress, Timeout, cancellation);
            second = cluster.MigrateAsync(dependencyId, target.SiloAddress);
            await dependencyDeactivating;

            // Its dependency is now leaving the source. The activation's call can
            // complete only if the pump sends the later migration batch.
            control.ReleaseActivation.TrySetResult();
            await Task.WhenAll(first, second, control.DependencyReturned.Task).WaitAsync(Timeout, cancellation);
            Assert.Equal(target.SiloAddress, await consumer.GetLocation().WaitAsync(Timeout, cancellation));
            Assert.True(cluster.TryGetGrainContext(dependencyId, out var migratedDependency));
            Assert.Equal(target.SiloAddress, migratedDependency.Address.SiloAddress);
            Assert.Equal(2, control.ConsumerActivations);
            Assert.Null(source.ServiceProvider.GetRequiredService<ActivationDirectory>().FindTarget(consumer.GetGrainId()));
            Assert.Null(source.ServiceProvider.GetRequiredService<ActivationDirectory>().FindTarget(dependencyId));
        }
        finally
        {
            // Release the cycle even on the unpatched runtime, so failure does not
            // leave activation or cluster shutdown waiting for a recovery timeout.
            control.Cleanup.Cancel();
            control.ReleaseActivation.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(Timeout, cancellation);
        }
    }
}

public sealed class MigrationActivationControl : IDisposable
{
    public bool StreamSubscription { get; init; }
    public SiloAddress? Target;
    public int ConsumerActivations;
    public TaskCompletionSource ActivationEntered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource ReleaseActivation { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource DependencyReturned { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public CancellationTokenSource Cleanup { get; } = new();
    public void Dispose() => Cleanup.Dispose();
}

public interface IMigrationActivationConsumer : IGrainWithIntegerKey
{
    Task<SiloAddress> GetLocation();
}

[PreferLocalPlacement]
public sealed class MigrationActivationConsumer(MigrationActivationControl control) : Grain, IMigrationActivationConsumer
{
    public Task<SiloAddress> GetLocation() => Task.FromResult(GrainContext.Address.SiloAddress!);

    public override async Task OnActivateAsync(CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref control.ConsumerActivations);
        var migrating = GrainContext.Address.SiloAddress == control.Target;
        if (migrating)
        {
            control.ActivationEntered.TrySetResult();
            await control.ReleaseActivation.Task.WaitAsync(cancellationToken);
        }

        try
        {
            if (control.StreamSubscription)
            {
                await this.GetStreamProvider("Events").GetStream<int>(StreamId.Create("Updates", "test"))
                    .GetAllSubscriptionHandles().WaitAsync(control.Cleanup.Token);
            }
            else
            {
                await GrainFactory.GetGrain<IMigrationActivationDependency>(0).GetLocation().WaitAsync(control.Cleanup.Token);
            }

            if (migrating) control.DependencyReturned.TrySetResult();
        }
        catch (OperationCanceledException) when (control.Cleanup.IsCancellationRequested)
        {
        }
    }
}

public interface IMigrationActivationDependency : IGrainWithIntegerKey
{
    Task<SiloAddress> GetLocation();
}

[PreferLocalPlacement]
public sealed class MigrationActivationDependency : Grain, IMigrationActivationDependency
{
    public Task<SiloAddress> GetLocation() => Task.FromResult(GrainContext.Address.SiloAddress!);
}
