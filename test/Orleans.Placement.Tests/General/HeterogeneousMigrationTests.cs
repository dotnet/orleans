using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Orleans.Configuration;
using Orleans.Placement.Rebalancing;
using Orleans.Placement.Repartitioning;
using Orleans.Runtime;
using Orleans.Runtime.Placement;
using Orleans.Runtime.Placement.Repartitioning;
using Orleans.Statistics;
using Orleans.TestingHost;
using TestExtensions;
using UnitTests.ActivationRebalancingTests;
using UnitTests.ActivationRepartitioningTests;
using Xunit;
using NonMigratingGrainContext = UnitTests.ActivationRepartitioningTests.ActivationRepartitionerMigrationTests.NonMigratingGrainContext;

namespace UnitTests;

[TestSuite("Functional")]
[TestProvider("None")]
[TestArea("Placement")]
public sealed class HeterogeneousMigrationTests(HeterogeneousMigrationTests.Fixture fixture) : IClassFixture<HeterogeneousMigrationTests.Fixture>, IAsyncDisposable
{
    private readonly List<GrainId> _activated = [];
    private InProcessSiloHandle Source => fixture.HostedCluster.Silos.Single(s => s.Name == "Silo_0");
    private InProcessSiloHandle Peer => fixture.HostedCluster.Silos.Single(s => s.Name == "Silo_2");
    private IGrainFactory SourceFactory => Source.ServiceProvider.GetRequiredService<IGrainFactory>();
    private GrainId NewUnsupportedOnPeer() => SourceFactory.GetGrain<IRepartitionerMigrationProbe>(Guid.NewGuid()).GetGrainId();
    private GrainId NewPeerOnly() => Peer.ServiceProvider.GetRequiredService<IGrainFactory>()
        .GetGrain<DefaultToleranceTests.IC>(Guid.NewGuid().ToString()).GetGrainId();
    private GrainId NewShared() => SourceFactory.GetGrain<IRebalancingTestGrain>(Guid.NewGuid()).GetGrainId();

    private void RecordCalls(GrainId from, GrainId to, SiloAddress target, int count = 1)
    {
        var observe = Source.ServiceProvider.GetRequiredService<ActivationRepartitioner>().GetMessageObserver()!;
        using var message = new Message
        {
            Direction = Message.Directions.Request,
            SendingGrain = from,
            SendingSilo = Source.SiloAddress,
            TargetGrain = to,
            TargetSilo = target,
        };
        for (var i = 0; i < count; i++)
        {
            observe(message);
        }
    }

    private sealed class EqualMemory : IEnvironmentStatisticsProvider
    {
        public EnvironmentStatistics GetEnvironmentStatistics() => new(10, 10, 100, 100, 900, 900, 1000);
    }

    private static async Task PublishCounts(InProcessTestCluster cluster, SiloAddress host, params int[] counts)
    {
        var services = cluster.GetSiloForAddress(host)!.ServiceProvider;
        var publisher = services.GetRequiredService<DeploymentLoadPublisher>();
        var options = services.GetRequiredService<IOptions<LoadSheddingOptions>>();
        var memory = new EqualMemory();
        foreach (var (silo, count) in cluster.Silos.OrderBy(s => s.Name).Zip(counts))
        {
            var statistics = new SiloRuntimeStatistics(count, count, memory, options, 0, DateTime.UtcNow);
            await publisher.UpdateRuntimeStatistics(silo.SiloAddress, statistics, TestContext.Current.CancellationToken);
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var id in _activated)
        {
            await fixture.HostedCluster.DeactivateAsync(id);
        }
    }

    private async Task<T> ActivateOnSource<T>(Func<T, Task> activate) where T : IGrainWithGuidKey
    {
        var grain = SourceFactory.GetGrain<T>(Guid.NewGuid());
        _activated.Add(grain.GetGrainId());
        RequestContext.Set(IPlacementDirector.PlacementHintKey, Source.SiloAddress);
        try
        {
            await activate(grain);
            Assert.True(fixture.HostedCluster.TryGetGrainContext(grain.GetGrainId(), out var context));
            Assert.Equal(Source.SiloAddress, context.Address.SiloAddress);
            return grain;
        }
        finally
        {
            RequestContext.Remove(IPlacementDirector.PlacementHintKey);
        }
    }

    [Theory]
    [InlineData(100, 5)]
    [InlineData(100, 100_000)]
    [InlineData(10_000_000, 5)] // Initial normalized entropy is below the default quantum.
    public async Task Rebalancer_MovesToCompatibleSiloRegardlessOfSingletonLoad(int sourceCount, int singletonCount)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cluster = fixture.HostedCluster;
        var compatible = cluster.Silos.Single(s => s.Name == "Silo_1");
        var worker = fixture.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        var before = await worker.GetReport(cancellationToken);
        var grain = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());

        // Drive a real migration without creating the entire reported population.
        await PublishCounts(cluster, before.Host, sourceCount, 20, singletonCount);

        using var events = RebalancerDiagnosticObserver.Create(cluster);
        var cycle = events.WaitForCycleAsync();
        var deactivated = cluster.WaitForDeactivationAsync(grain.GetGrainId());
        try
        {
            await worker.ResumeRebalancing(cancellationToken);
            await cycle.WaitAsync(cancellationToken);
            var report = await worker.GetReport(cancellationToken);

            var recipient = Assert.Single(report.Statistics, s => s.AcquiredActivations > 0);
            Assert.Equal(compatible.SiloAddress, recipient.SiloAddress);
            Assert.Equal(before.Statistics.SingleOrDefault(s => s.SiloAddress == compatible.SiloAddress).AcquiredActivations + 1, recipient.AcquiredActivations);
            await deactivated.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            Assert.Equal(compatible.SiloAddress, (await grain.GetAddress()).SiloAddress);
        }
        finally
        {
            await worker.SuspendRebalancing(null, cancellationToken);
        }
    }

    [Fact]
    public async Task Rebalancer_ContinuesAllUnbalancedGroupsWhileAnyMakesProgress()
    {
        var clock = new FakeTimeProvider(DateTimeOffset.UtcNow);
        await using var groups = new Fixture { SiloCount = 4, Clock = clock };
        await groups.InitializeAsync();
        var worker = groups.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        var cancellationToken = TestContext.Current.CancellationToken;
        var host = (await worker.GetReport(cancellationToken)).Host;
        using var events = RebalancerDiagnosticObserver.Create(groups.HostedCluster);

        await PublishCounts(groups.HostedCluster, host, 100_000, 20_000, 1000, 200);
        await CheckCycle(2, false, startSession: true);
        // A single move in the larger group is below the entropy quantum.
        await PublishCounts(groups.HostedCluster, host, 99_999, 20_001, 999, 201);
        await CheckCycle(2, false);
        await CheckCycle(0, false);
        await PublishCounts(groups.HostedCluster, host, 60_000, 60_000, 800, 400);
        await CheckCycle(1, false);
        await PublishCounts(groups.HostedCluster, host, 60_000, 60_000, 600, 600);
        await CheckCycle(0, true);

        async Task CheckCycle(int requested, bool completed, bool startSession = false)
        {
            var cycle = events.WaitForCycleAsync();
            if (startSession)
            {
                await worker.ResumeRebalancing(cancellationToken);
            }
            else
            {
                clock.Advance(ActivationRebalancerOptions.DEFAULT_SESSION_CYCLE_PERIOD);
            }

            var result = await cycle.WaitAsync(cancellationToken);
            await worker.GetReport(cancellationToken);
            Assert.Equal(requested, result.ActivationsMigrated);
            Assert.Equal(completed, result.SessionCompleted);
            events.Clear();
        }
    }

    [Fact]
    public async Task Rebalancer_CompletesWithoutRequestsForSingletonGroups()
    {
        await using var groups = new Fixture { SiloCount = 2 };
        await groups.InitializeAsync();
        var worker = groups.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        var cancellationToken = TestContext.Current.CancellationToken;
        var host = (await worker.GetReport(cancellationToken)).Host;
        await PublishCounts(groups.HostedCluster, host, 100, 20);
        using var events = RebalancerDiagnosticObserver.Create(groups.HostedCluster);
        var cycle = events.WaitForCycleAsync();
        await worker.ResumeRebalancing(cancellationToken);
        var result = await cycle.WaitAsync(cancellationToken);
        Assert.True(result.SessionCompleted);
        Assert.Equal(0, result.ActivationsMigrated);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(4, 2)]
    public async Task MigrateRandomActivations_RequestsUpToCountSupportedActivations(int count, int expected)
    {
        var control = Source.ServiceProvider.GetRequiredService<SiloControl>();
        var directory = Source.ServiceProvider.GetRequiredService<ActivationDirectory>();
        var unsupported = new NonMigratingGrainContext(NewUnsupportedOnPeer());
        var first = new NonMigratingGrainContext(NewShared());
        var second = new NonMigratingGrainContext(NewShared());
        directory.RecordNewTarget(unsupported);
        directory.RecordNewTarget(first);
        directory.RecordNewTarget(second);
        try
        {
            await control.MigrateRandomActivations(Peer.SiloAddress, count, TestContext.Current.CancellationToken);

            Assert.Equal(0, unsupported.MigrateCallCount);
            Assert.Equal(expected, first.MigrateCallCount + second.MigrateCallCount);
        }
        finally
        {
            directory.RemoveTarget(unsupported);
            directory.RemoveTarget(first);
            directory.RemoveTarget(second);
        }
    }

    [Fact]
    public async Task AcceptExchangeRequest_AcceptsOnlyTypesHostedLocally()
    {
        var receiver = IActivationRepartitionerSystemTarget.GetReference(fixture.GrainFactory, Peer.SiloAddress);
        var shared = NewShared();
        var response = await receiver.AcceptExchangeRequest(new(Source.SiloAddress,
            [new() { Id = NewUnsupportedOnPeer(), AccumulatedTransferScore = 10 }, new() { Id = shared, AccumulatedTransferScore = 1 }],
            activationCountSnapshot: 100), TestContext.Current.CancellationToken);

        Assert.Equal(AcceptExchangeResponse.ResponseType.Success, response.Type);
        Assert.Equal(shared, Assert.Single(response.AcceptedGrainIds));
    }

    [Fact]
    public async Task AcceptExchangeRequest_GivesOnlyTypesHostedByPeer()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var receiver = IActivationRepartitionerSystemTarget.GetReference(fixture.GrainFactory, Source.SiloAddress);
        var unsupported = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());
        var before = await unsupported.GetAddress();
        var shared = await ActivateOnSource<IRebalancingTestGrain>(g => g.Ping());

        await receiver.ResetCounters(cancellationToken);
        RecordCalls(unsupported.GetGrainId(), NewShared(), Peer.SiloAddress);
        RecordCalls(shared.GetGrainId(), NewShared(), Peer.SiloAddress);

        await receiver.FlushBuffers(cancellationToken);
        var response = await receiver.AcceptExchangeRequest(new(Peer.SiloAddress, [], 0), cancellationToken);

        Assert.Equal(AcceptExchangeResponse.ResponseType.Success, response.Type);
        Assert.Equal(shared.GetGrainId(), Assert.Single(response.GivenGrainIds));
        Assert.Equal(before, await unsupported.GetAddress());
        await shared.Ping();
        Assert.True(fixture.HostedCluster.TryGetGrainContext(shared.GetGrainId(), out var moved));
        Assert.Equal(Peer.SiloAddress, moved.Address.SiloAddress);
    }

    [Fact]
    public async Task IncompatibleEdges_FreeCapacityForLessFrequentCompatibleMoves()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = IActivationRepartitionerSystemTarget.GetReference(fixture.GrainFactory, Source.SiloAddress);
        var unsupported = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());
        var before = await unsupported.GetAddress();
        var shared = await ActivateOnSource<IRebalancingTestGrain>(g => g.Ping());
        await source.ResetCounters(ct);
        for (var i = 0; i < Fixture.EdgeCapacity; i++)
        {
            RecordCalls(unsupported.GetGrainId(), NewPeerOnly(), Peer.SiloAddress, 10);
        }

        await source.FlushBuffers(ct);
        Assert.Equal(Fixture.EdgeCapacity, (await source.GetGrainCallFrequencies(ct)).Length);
        await source.TriggerExchangeRequest(ct);

        RecordCalls(shared.GetGrainId(), NewPeerOnly(), Peer.SiloAddress, 9);
        await source.FlushBuffers(ct);
        var response = await source.AcceptExchangeRequest(new(Peer.SiloAddress, [], 0), ct);
        Assert.Equal(shared.GetGrainId(), Assert.Single(response.GivenGrainIds));
        Assert.Equal(before, await unsupported.GetAddress());
        await shared.Ping();
        Assert.True(fixture.HostedCluster.TryGetGrainContext(shared.GetGrainId(), out var moved));
        Assert.Equal(Peer.SiloAddress, moved.Address.SiloAddress);
    }

    [Fact]
    public async Task PruningOnePeer_PreservesLocalCostAndAnotherPeersBenefit()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = IActivationRepartitionerSystemTarget.GetReference(fixture.GrainFactory, Source.SiloAddress);
        var compatible = fixture.HostedCluster.Silos.Single(s => s.Name == "Silo_1").SiloAddress;
        var activation = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());
        var before = await activation.GetAddress();
        var grain = activation.GetGrainId();
        var remote = NewShared();
        var local = NewShared();
        await source.ResetCounters(ct);
        RecordCalls(grain, NewPeerOnly(), Peer.SiloAddress, 10);
        RecordCalls(grain, local, Source.SiloAddress, 3);
        RecordCalls(grain, remote, compatible, 2);
        await source.FlushBuffers(ct);

        await source.TriggerExchangeRequest(ct);
        Assert.Equal(before, await activation.GetAddress());
        var remaining = await source.GetGrainCallFrequencies(ct);
        Assert.Equal(2, remaining.Length);
        Assert.Contains(remaining, pair => pair.Item1.Target.Id == local && pair.Item2 == 3);
        Assert.Contains(remaining, pair => pair.Item1.Target.Id == remote && pair.Item2 == 2);

        RecordCalls(grain, remote, compatible, 2);
        await source.FlushBuffers(ct);
        var second = await source.AcceptExchangeRequest(new(compatible, [], 0), ct);
        Assert.Equal(grain, Assert.Single(second.GivenGrainIds));
        Assert.Equal(compatible, (await activation.GetAddress()).SiloAddress);
    }

    [Fact]
    public async Task PruningPreservesReverseMovesAndUnknownPeers()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = IActivationRepartitionerSystemTarget.GetReference(fixture.GrainFactory, Source.SiloAddress);
        var grain = NewUnsupportedOnPeer();
        var shared = NewShared();
        var unknown = NewPeerOnly();
        await source.ResetCounters(ct);
        RecordCalls(grain, NewPeerOnly(), Peer.SiloAddress);
        RecordCalls(grain, shared, Peer.SiloAddress);
        RecordCalls(grain, unknown, SiloAddress.Zero);
        await source.FlushBuffers(ct);
        await source.TriggerExchangeRequest(ct);
        var remaining = await source.GetGrainCallFrequencies(ct);
        Assert.Equal(2, remaining.Length);
        Assert.Contains(remaining, pair => pair.Item1.Target.Id == shared);
        Assert.Contains(remaining, pair => pair.Item1.Target.Id == unknown);
    }

    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        public const int EdgeCapacity = 3;
        public short SiloCount { get; init; } = 3;
        public FakeTimeProvider? Clock { get; init; }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await HostedCluster.WaitForClusterManifestToStabilizeAsync();
        }

        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = SiloCount;
            builder.ConfigureSilo((options, silo) =>
            {
                if (Clock is { } clock)
                {
                    silo.Services.AddKeyedSingleton<TimeProvider>(TimeProviderNames.Grains, clock);
                }

                if (options.SiloName is "Silo_2" or "Silo_3" || (SiloCount == 2 && options.SiloName == "Silo_1"))
                {
                    silo.Services.PostConfigure<GrainTypeOptions>(o => o.Classes.Remove(typeof(RepartitionerMigrationProbe)));
                }
                else
                {
                    silo.Services.PostConfigure<GrainTypeOptions>(o => o.Classes.Remove(typeof(DefaultToleranceTests.C)));
                }

                silo.Configure<DeploymentLoadPublisherOptions>(o => o.DeploymentLoadPublisherRefreshTime = TimeSpan.Zero)
                    .Configure<ActivationRebalancerOptions>(o =>
                    {
                        o.RebalancerDueTime = TimeSpan.FromMinutes(5);
                        o.ActivationMigrationCountLimit = 1;
                    })
                    .AddActivationRebalancer();
                silo.Configure<ActivationRepartitionerOptions>(o =>
                {
                    o.MaxEdgeCount = EdgeCapacity;
                    o.RecoveryPeriod = TimeSpan.Zero;
                    o.MinRoundPeriod = TimeSpan.FromMinutes(5);
                    o.MaxRoundPeriod = TimeSpan.FromMinutes(6);
                }).AddActivationRepartitioner();
                silo.Services.AddSingleton<IRepartitionerMessageFilter, TestMessageFilter>();
            });
        }
    }
}
