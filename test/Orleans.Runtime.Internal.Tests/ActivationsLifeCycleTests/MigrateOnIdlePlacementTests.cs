using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Orleans.Configuration;
using Orleans.Placement;
using Orleans.Placement.Rebalancing;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.ActivationsLifeCycleTests;

[TestSuite("BVT"), TestProvider("None"), TestCategory("BVT"), TestCategory("Migration")]
public sealed class MigrateOnIdlePlacementTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoAlternativePreservesActivationAndState(bool targetCurrentSilo)
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        using var tracker = MigrationProbeTracker.Create(key);
        var grain = fixture.GrainFactory.GetGrain<IMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(42).WaitAsync(Timeout, token);
        await grain.RequestMigration(targetCurrentSilo ? before.SiloAddress : null)
            .WaitAsync(Timeout, token);
        // Placement already completed without selecting an alternative, so Read runs on the preserved activation.
        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(before, after.Address);
        Assert.Equal(42, after.Value);
        Assert.Equal(0, tracker.DeactivateCount);
        Assert.Equal(0, tracker.DehydrateCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AlternativeTransfersActivationAndState(bool duringDeactivation)
    {
        await using var fixture = new Fixture { SiloCount = 2 };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        var grain = fixture.GrainFactory.GetGrain<IMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(73).WaitAsync(Timeout, token);
        var target = fixture.HostedCluster.Silos.Single(silo => silo.SiloAddress != before.SiloAddress).SiloAddress;
        await grain.RequestMigration(target, duringDeactivation).WaitAsync(Timeout, token);
        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(target, after.Address.SiloAddress);
        Assert.NotEqual(before.ActivationId, after.Address.ActivationId);
        Assert.Equal(73, after.Value);
    }

    [Fact]
    public async Task TryMigrateAsync_NoAlternativeReturnsFalseAndPreservesActivation()
    {
        await using var fixture = new Fixture();
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        using var tracker = MigrationProbeTracker.Create(key);
        var grain = fixture.GrainFactory.GetGrain<IMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(99).WaitAsync(Timeout, token);

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        Assert.False(await activation.TryMigrateAsync(requestContext: null, token).AsTask().WaitAsync(Timeout, token));
        Assert.Equal(ActivationState.Active, activation.State);
        Assert.False(activation.Deactivated.IsCompleted);

        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(before, after.Address);
        Assert.Equal(99, after.Value);
        Assert.Equal(0, tracker.DeactivateCount);
    }

    [Fact]
    public async Task AsyncPlacementDirector_NoAlternativePreservesActivation()
    {
        var gate = new AsyncPlacementGate();
        await using var fixture = new Fixture { PlacementGate = gate };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        using var tracker = MigrationProbeTracker.Create(key);
        var grain = fixture.GrainFactory.GetGrain<IGatedMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(55).WaitAsync(Timeout, token);

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        gate.Arm();
        var migrationTask = activation.TryMigrateAsync(requestContext: null, token).AsTask();
        await gate.PlacementEntered.WaitAsync(Timeout, token);
        Assert.Equal(ActivationState.Active, activation.State);

        gate.Complete(before.SiloAddress!);
        Assert.False(await migrationTask.WaitAsync(Timeout, token));
        Assert.Equal(ActivationState.Active, activation.State);
        Assert.Null(activation.ForwardingAddress);

        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(before, after.Address);
        Assert.Equal(55, after.Value);
        Assert.Equal(0, tracker.DeactivateCount);
    }

    [Fact]
    public async Task AsyncPlacementDirector_ConcurrentDeactivationWinsOverMigration()
    {
        var gate = new AsyncPlacementGate();
        await using var fixture = new Fixture { SiloCount = 2, PlacementGate = gate };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        var grain = fixture.GrainFactory.GetGrain<IGatedMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(66).WaitAsync(Timeout, token);
        var otherSilo = fixture.HostedCluster.Silos.Single(silo => silo.SiloAddress != before.SiloAddress).SiloAddress;

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        gate.Arm();
        var migrationTask = activation.TryMigrateAsync(requestContext: null, token).AsTask();
        await gate.PlacementEntered.WaitAsync(Timeout, token);

        // Deactivate the activation while placement is in flight; deactivation must win.
        activation.Deactivate(new DeactivationReason(DeactivationReasonCode.ApplicationRequested, "concurrent deactivation"), token);
        await activation.Deactivated.WaitAsync(Timeout, token);

        gate.Complete(otherSilo);
        Assert.False(await migrationTask.WaitAsync(Timeout, token));
        Assert.Null(activation.ForwardingAddress);
    }

    [Fact]
    public async Task AsyncPlacementDirector_AlternativeMigratesAndTransfersState()
    {
        var gate = new AsyncPlacementGate();
        await using var fixture = new Fixture { SiloCount = 2, PlacementGate = gate };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        var grain = fixture.GrainFactory.GetGrain<IGatedMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(88).WaitAsync(Timeout, token);
        var otherSilo = fixture.HostedCluster.Silos.Single(silo => silo.SiloAddress != before.SiloAddress).SiloAddress;

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        var deactivated = activation.Deactivated;
        gate.Arm();
        await grain.RequestMigration(target: null).WaitAsync(Timeout, token);
        await gate.PlacementEntered.WaitAsync(Timeout, token);

        gate.Complete(otherSilo);
        await deactivated.WaitAsync(Timeout, token);

        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(otherSilo, after.Address.SiloAddress);
        Assert.NotEqual(before.ActivationId, after.Address.ActivationId);
        Assert.Equal(88, after.Value);
    }

    [Fact]
    public async Task AsyncPlacementDirector_TimeoutPreservesActivationAndIgnoresLateCompletion()
    {
        var gate = new AsyncPlacementGate();
        var grainTime = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var fixture = new Fixture
        {
            SiloCount = 2,
            PlacementGate = gate,
            GrainTimeProvider = grainTime,
            DeactivationTimeout = TimeSpan.FromSeconds(5),
        };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        using var tracker = MigrationProbeTracker.Create(key);
        var grain = fixture.GrainFactory.GetGrain<IGatedMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(101).WaitAsync(Timeout, token);
        var otherSilo = fixture.HostedCluster.Silos.Single(silo => silo.SiloAddress != before.SiloAddress).SiloAddress;

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        gate.Arm();
        var migrationTask = activation.TryMigrateAsync(requestContext: null, token).AsTask();
        await gate.PlacementEntered.WaitAsync(Timeout, token);

        grainTime.Advance(TimeSpan.FromSeconds(6));
        Assert.False(await migrationTask.WaitAsync(Timeout, token));

        // A late placement completion after timeout must not initiate migration.
        gate.Complete(otherSilo);
        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(ActivationState.Active, activation.State);
        Assert.Null(activation.ForwardingAddress);
        Assert.False(activation.Deactivated.IsCompleted);
        Assert.Equal(before, after.Address);
        Assert.Equal(101, after.Value);
        Assert.Equal(0, tracker.DeactivateCount);
    }

    [Fact]
    public async Task AsyncPlacementDirector_CallerCancellationPreservesActivationAndIgnoresLateCompletion()
    {
        var gate = new AsyncPlacementGate();
        await using var fixture = new Fixture { SiloCount = 2, PlacementGate = gate };
        await fixture.InitializeAsync();
        var key = Guid.NewGuid();
        using var tracker = MigrationProbeTracker.Create(key);
        var grain = fixture.GrainFactory.GetGrain<IGatedMigrationPlacementProbe>(key);
        var token = TestContext.Current.CancellationToken;
        var before = await grain.SetValue(102).WaitAsync(Timeout, token);
        var otherSilo = fixture.HostedCluster.Silos.Single(silo => silo.SiloAddress != before.SiloAddress).SiloAddress;

        var activation = FindActivation(fixture.HostedCluster, before.SiloAddress!, grain.GetGrainId());
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        gate.Arm();
        var migrationTask = activation.TryMigrateAsync(requestContext: null, cts.Token).AsTask();
        await gate.PlacementEntered.WaitAsync(Timeout, token);

        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migrationTask.WaitAsync(Timeout, token));

        // A late placement completion after caller cancellation must not initiate migration.
        gate.Complete(otherSilo);
        var after = await grain.Read().WaitAsync(Timeout, token);
        Assert.Equal(ActivationState.Active, activation.State);
        Assert.Null(activation.ForwardingAddress);
        Assert.False(activation.Deactivated.IsCompleted);
        Assert.Equal(before, after.Address);
        Assert.Equal(102, after.Value);
        Assert.Equal(0, tracker.DeactivateCount);
    }

    [Fact]
    public async Task SingleSiloShutdown_WithActivationRebalancerEnabled_DoesNotHang()
    {
        await using var fixture = new Fixture { EnableRebalancer = true };
        await fixture.InitializeAsync();
        var token = TestContext.Current.CancellationToken;

        // Ensure the rebalancer worker activation is created on the single silo before stopping it.
        var rebalancer = fixture.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        await rebalancer.GetReport(token).AsTask().WaitAsync(Timeout, token);

        // Stopping the only silo must not hang waiting on rebalancer migration when no other silo exists.
        await fixture.HostedCluster.StopAllSilosAsync(token).WaitAsync(TimeSpan.FromSeconds(15), token);
    }

    private static ActivationData FindActivation(InProcessTestCluster cluster, SiloAddress siloAddress, GrainId grainId)
    {
        var silo = cluster.Silos.Single(s => s.SiloAddress == siloAddress);
        var directory = silo.ServiceProvider.GetRequiredService<ActivationDirectory>();
        return Assert.IsType<ActivationData>(directory.FindTarget(grainId));
    }

    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        public short SiloCount { get; init; } = 1;
        public AsyncPlacementGate? PlacementGate { get; init; }
        public TimeProvider? GrainTimeProvider { get; init; }
        public TimeSpan? DeactivationTimeout { get; init; }
        public bool EnableRebalancer { get; init; }

        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = SiloCount;
            builder.ConfigureSilo((_, silo) =>
            {
                silo.Services.Configure<GrainCollectionOptions>(options =>
                {
                    options.CollectionAge = TimeSpan.FromHours(1);
                    if (DeactivationTimeout is { } timeout)
                    {
                        options.DeactivationTimeout = timeout;
                    }
                });
                if (GrainTimeProvider is { } timeProvider)
                {
                    silo.Services.AddKeyedSingleton(TimeProviderNames.Grains, timeProvider);
                }
                if (PlacementGate is { } gate)
                {
                    silo.Services.AddSingleton(gate);
                    silo.Services.AddPlacementDirector<GatedPlacementStrategy, GatedPlacementDirector>();
                }
                if (EnableRebalancer)
                {
                    silo.AddActivationRebalancer();
                }
            });
        }
    }
}

public sealed class AsyncPlacementGate
{
    private volatile TaskCompletionSource? _entered;
    private volatile TaskCompletionSource<SiloAddress>? _result;

    public Task PlacementEntered => _entered?.Task ?? throw new InvalidOperationException("Gate was not armed.");

    public void Arm()
    {
        _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        _result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public void Complete(SiloAddress address) => _result!.TrySetResult(address);

    public Task<SiloAddress>? TryWaitForDestination()
    {
        if (_result is not { } result)
        {
            return null;
        }

        _entered!.TrySetResult();
        return result.Task;
    }
}

[Serializable]
[GenerateSerializer]
public sealed class GatedPlacementStrategy : PlacementStrategy;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class GatedPlacementAttribute() : PlacementAttribute(new GatedPlacementStrategy());

public sealed class GatedPlacementDirector(AsyncPlacementGate gate) : IPlacementDirector
{
    public async Task<SiloAddress> OnAddActivation(PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
    {
        if (gate.TryWaitForDestination() is { } pending)
        {
            return await pending;
        }

        var compatible = await context.GetCompatibleSilosAsync(target, TestContext.Current.CancellationToken);
        return compatible[0];
    }
}

public sealed class MigrationProbeTracker(Guid key) : IDisposable
{
    private static readonly ConcurrentDictionary<Guid, MigrationProbeTracker> Trackers = new();
    private int _deactivateCount;
    private int _dehydrateCount;

    public int DeactivateCount => Volatile.Read(ref _deactivateCount);
    public int DehydrateCount => Volatile.Read(ref _dehydrateCount);

    public static MigrationProbeTracker Create(Guid key) => Trackers[key] = new(key);
    public static MigrationProbeTracker? TryGet(Guid key) => Trackers.TryGetValue(key, out var tracker) ? tracker : null;

    public void RecordDeactivate() => Interlocked.Increment(ref _deactivateCount);
    public void RecordDehydrate() => Interlocked.Increment(ref _dehydrateCount);
    public void Dispose() => Trackers.TryRemove(key, out _);
}

public interface IMigrationPlacementProbe : IGrainWithGuidKey
{
    Task<GrainAddress> SetValue(int value);
    Task RequestMigration(SiloAddress? target, bool duringDeactivation = false);
    Task<(GrainAddress Address, int Value)> Read();
}

public interface IGatedMigrationPlacementProbe : IMigrationPlacementProbe;

public class MigrationPlacementProbe : Grain, IMigrationPlacementProbe, IGrainMigrationParticipant
{
    private int _value;
    private SiloAddress? _deactivationTarget;
    public Task<GrainAddress> SetValue(int value)
    {
        _value = value;
        return Task.FromResult(GrainContext.Address);
    }

    public Task RequestMigration(SiloAddress? target, bool duringDeactivation)
    {
        if (duringDeactivation)
        {
            _deactivationTarget = target;
            this.DeactivateOnIdle();
            return Task.CompletedTask;
        }
        if (target is not null) RequestContext.Set(IPlacementDirector.PlacementHintKey, target);
        this.MigrateOnIdle();
        return Task.CompletedTask;
    }

    public Task<(GrainAddress Address, int Value)> Read() => Task.FromResult((GrainContext.Address, _value));

    public void OnDehydrate(IDehydrationContext context)
    {
        MigrationProbeTracker.TryGet(this.GetPrimaryKey())?.RecordDehydrate();
        context.TryAddValue("value", _value);
    }

    public void OnRehydrate(IRehydrationContext context) => context.TryGetValue("value", out _value);
    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        MigrationProbeTracker.TryGet(this.GetPrimaryKey())?.RecordDeactivate();
        if (_deactivationTarget is { } target)
        {
            RequestContext.Set(IPlacementDirector.PlacementHintKey, target);
            this.MigrateOnIdle();
        }
        return Task.CompletedTask;
    }
}

[GatedPlacement]
public sealed class GatedMigrationPlacementProbe : MigrationPlacementProbe, IGatedMigrationPlacementProbe;
