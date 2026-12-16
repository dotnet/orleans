using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
    private GrainId NewShared() => SourceFactory.GetGrain<IRebalancingTestGrain>(Guid.NewGuid()).GetGrainId();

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
    [InlineData(5)]
    [InlineData(100_000)]
    public async Task Rebalancer_MovesToCompatibleSiloRegardlessOfSingletonLoad(int singletonCount)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cluster = fixture.HostedCluster;
        var compatible = cluster.Silos.Single(s => s.Name == "Silo_1");
        var worker = fixture.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        var before = await worker.GetReport(cancellationToken);
        var services = cluster.GetSiloForAddress(before.Host)!.ServiceProvider;
        var publisher = services.GetRequiredService<DeploymentLoadPublisher>();
        var grain = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());

        // Drive a real migration without creating 100,000 activations to represent the unrelated role.
        foreach (var (silo, count) in new[] { (Source, 100), (compatible, 20), (Peer, singletonCount) })
        {
            var statistics = new SiloRuntimeStatistics(count, count, services.GetRequiredService<IEnvironmentStatisticsProvider>(),
                services.GetRequiredService<IOptions<LoadSheddingOptions>>(), 0, DateTime.UtcNow);
            await publisher.UpdateRuntimeStatistics(silo.SiloAddress, statistics, cancellationToken);
        }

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
        var observe = Source.ServiceProvider.GetRequiredService<ActivationRepartitioner>().GetMessageObserver()!;
        var unsupported = await ActivateOnSource<IRepartitionerMigrationProbe>(g => g.GetAddress());
        var before = await unsupported.GetAddress();
        var shared = await ActivateOnSource<IRebalancingTestGrain>(g => g.Ping());

        await receiver.ResetCounters(cancellationToken);
        foreach (var id in new[] { unsupported.GetGrainId(), shared.GetGrainId() })
        {
            using var message = new Message
            {
                Direction = Message.Directions.Request,
                SendingGrain = id,
                SendingSilo = Source.SiloAddress,
                TargetGrain = NewShared(),
                TargetSilo = Peer.SiloAddress,
            };
            observe(message);
        }

        await receiver.FlushBuffers(cancellationToken);
        var response = await receiver.AcceptExchangeRequest(new(Peer.SiloAddress, [], 0), cancellationToken);

        Assert.Equal(AcceptExchangeResponse.ResponseType.Success, response.Type);
        Assert.Equal(shared.GetGrainId(), Assert.Single(response.GivenGrainIds));
        Assert.Equal(before, await unsupported.GetAddress());
        await shared.Ping();
        Assert.True(fixture.HostedCluster.TryGetGrainContext(shared.GetGrainId(), out var moved));
        Assert.Equal(Peer.SiloAddress, moved.Address.SiloAddress);
    }

    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();
            await HostedCluster.WaitForClusterManifestToStabilizeAsync();
        }

        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = 3;
            builder.Options.UseRealEnvironmentStatistics = true;
            builder.ConfigureSilo((options, silo) =>
            {
                if (options.SiloName == "Silo_2")
                {
                    silo.Services.PostConfigure<GrainTypeOptions>(o => o.Classes.Remove(typeof(RepartitionerMigrationProbe)));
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
                    o.RecoveryPeriod = TimeSpan.FromMilliseconds(1);
                    o.MinRoundPeriod = TimeSpan.FromMinutes(5);
                    o.MaxRoundPeriod = TimeSpan.FromMinutes(6);
                }).AddActivationRepartitioner();
            });
        }
    }
}
