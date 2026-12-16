using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Placement.Rebalancing;
using Orleans.Placement.Repartitioning;
using Orleans.Runtime;
using Orleans.Runtime.Placement.Repartitioning;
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
public sealed class HeterogeneousMigrationTests(HeterogeneousMigrationTests.Fixture fixture) : IClassFixture<HeterogeneousMigrationTests.Fixture>, IDisposable
{
    private readonly List<(ActivationDirectory Directory, NonMigratingGrainContext Context)> _contexts = [];
    private InProcessSiloHandle Source => fixture.HostedCluster.Silos.Single(s => s.Name == "Silo_0");
    private InProcessSiloHandle Peer => fixture.HostedCluster.Silos.Single(s => s.Name == "Silo_2");
    private IGrainFactory SourceFactory => Source.ServiceProvider.GetRequiredService<IGrainFactory>();
    private GrainId NewUnsupportedOnPeer() => SourceFactory.GetGrain<IRepartitionerMigrationProbe>(Guid.NewGuid()).GetGrainId();
    private GrainId NewShared() => SourceFactory.GetGrain<IRebalancingTestGrain>(Guid.NewGuid()).GetGrainId();

    private NonMigratingGrainContext Register(InProcessSiloHandle silo, GrainId id)
    {
        var directory = silo.ServiceProvider.GetRequiredService<ActivationDirectory>();
        var context = new NonMigratingGrainContext(id);
        directory.RecordNewTarget(context);
        _contexts.Add((directory, context));
        return context;
    }

    public void Dispose()
    {
        foreach (var (directory, context) in _contexts)
        {
            directory.RemoveTarget(context);
        }
    }

    [Fact]
    public async Task Rebalancer_PairsWithCompatibleSiloInsteadOfLightestSilo()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cluster = fixture.HostedCluster;
        var compatible = cluster.Silos.Single(s => s.Name == "Silo_1");
        var worker = fixture.GrainFactory.GetGrain<IActivationRebalancerWorker>(0);
        var host = (await worker.GetReport(cancellationToken)).Host;
        foreach (var (silo, count) in new[] { (Source, 100), (compatible, 20), (Peer, 5) })
        {
            for (var i = 0; i < count; i++)
            {
                Register(silo, silo == Peer ? NewShared() : NewUnsupportedOnPeer());
            }
        }

        await cluster.GetSiloForAddress(host)!.ServiceProvider.GetRequiredService<SiloControl>().ForceRuntimeStatisticsCollection(cancellationToken);
        using var events = RebalancerDiagnosticObserver.Create(cluster);
        var cycle = events.WaitForCycleAsync();
        try
        {
            await worker.ResumeRebalancing(cancellationToken);
            await cycle.WaitAsync(cancellationToken);
            var report = await worker.GetReport(cancellationToken);

            var recipient = Assert.Single(report.Statistics, s => s.AcquiredActivations > 0);
            Assert.Equal(compatible.SiloAddress, recipient.SiloAddress);
            Assert.Equal(recipient.AcquiredActivations, (ulong)_contexts.Sum(c => c.Context.MigrateCallCount));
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
        var unsupported = Register(Source, NewUnsupportedOnPeer());
        var first = Register(Source, NewShared());
        var second = Register(Source, NewShared());

        await control.MigrateRandomActivations(Peer.SiloAddress, count, TestContext.Current.CancellationToken);

        Assert.Equal(0, unsupported.MigrateCallCount);
        Assert.Equal(expected, first.MigrateCallCount + second.MigrateCallCount);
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
        var shared = NewShared();
        foreach (var id in new[] { NewUnsupportedOnPeer(), shared })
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
        Assert.Equal(shared, Assert.Single(response.GivenGrainIds));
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

                silo.Configure<ActivationRebalancerOptions>(o => o.RebalancerDueTime = TimeSpan.FromMinutes(5))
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
