#nullable enable
using Microsoft.Extensions.DependencyInjection;
using Orleans.Configuration;
using Orleans.Placement.Repartitioning;
using Orleans.Runtime;
using Orleans.Runtime.Placement.Repartitioning;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.ActivationRepartitioningTests;

[TestSuite("Functional")]
[TestProvider("None")]
[TestCategory("Functional"), TestCategory("ActivationRepartitioning")]
public class ActivationRepartitionerMigrationTests(ActivationRepartitionerMigrationTests.Fixture fixture) : IClassFixture<ActivationRepartitionerMigrationTests.Fixture>
{
    private readonly Fixture _fixture = fixture;

    private InProcessSiloHandle PrimarySilo => (InProcessSiloHandle)_fixture.HostedCluster.Primary!;

    [Fact]
    public async Task FinalizeProtocol_DoesNotAwaitDeactivated_ForNonActivationDataContext()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = PrimarySilo.SiloHost.Services;
        var directory = services.GetRequiredService<ActivationDirectory>();
        var repartitioner = services.GetRequiredService<ActivationRepartitioner>();
        var context = new NonMigratingGrainContext(GrainId.Create("non-migrating", Guid.NewGuid().ToString()));

        directory.RecordNewTarget(context);
        try
        {
            await repartitioner.FinalizeProtocol([context.GrainId], [], SiloAddress.Zero, [])
                .WaitAsync(TimeSpan.FromSeconds(3), cancellationToken);

            Assert.Equal(1, context.MigrateCallCount);
            Assert.False(context.Deactivated.IsCompleted);
        }
        finally
        {
            directory.RemoveTarget(context);
        }
    }

    [Fact]
    public async Task FinalizeProtocol_PreservesActivation_WhenNoAlternativeSiloExists()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var services = PrimarySilo.SiloHost.Services;
        var directory = services.GetRequiredService<ActivationDirectory>();
        var repartitioner = services.GetRequiredService<ActivationRepartitioner>();
        var grain = _fixture.GrainFactory.GetGrain<IRepartitionerMigrationProbe>(Guid.NewGuid());
        var before = await grain.GetAddress().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        var activation = Assert.IsType<ActivationData>(directory.FindTarget(grain.GetGrainId()));

        await repartitioner.FinalizeProtocol([grain.GetGrainId()], [], SiloAddress.Zero, [])
            .WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);

        Assert.Equal(ActivationState.Active, activation.State);
        Assert.False(activation.Deactivated.IsCompleted);
        Assert.Equal(before, await grain.GetAddress().WaitAsync(TimeSpan.FromSeconds(10), cancellationToken));
    }

    public class Fixture : BaseTestClusterFixture
    {
        protected override void ConfigureTestCluster(TestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = 1;
            builder.AddSiloBuilderConfigurator<SiloConfigurator>();
        }

        private class SiloConfigurator : ISiloConfigurator
        {
            public void Configure(ISiloBuilder hostBuilder)
            {
                hostBuilder
                    .Configure<ActivationRepartitionerOptions>(options =>
                    {
                        options.MinRoundPeriod = TimeSpan.FromMinutes(5);
                        options.MaxRoundPeriod = TimeSpan.FromMinutes(6);
                    })
                    .AddActivationRepartitioner();
            }
        }
    }

    internal sealed class NonMigratingGrainContext(GrainId grainId) : IGrainContext
    {
        private readonly TaskCompletionSource _deactivated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public int MigrateCallCount { get; private set; }
        public GrainId GrainId { get; } = grainId;
        public GrainReference GrainReference => throw new NotImplementedException();
        public object? GrainInstance => null;
        public ActivationId ActivationId { get; } = ActivationId.NewId();
        public GrainAddress Address => throw new NotImplementedException();
        public IServiceProvider ActivationServices => throw new NotImplementedException();
        public IGrainLifecycle ObservableLifecycle => throw new NotImplementedException();
        public IWorkItemScheduler Scheduler => throw new NotImplementedException();
        public Task Deactivated => _deactivated.Task;

        public void SetComponent<TComponent>(TComponent? value) where TComponent : class => throw new NotImplementedException();
        public void ReceiveMessage(object message) => throw new NotImplementedException();
        public void Activate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Deactivate(DeactivationReason deactivationReason, CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Rehydrate(IRehydrationContext context) => throw new NotImplementedException();
        public void Migrate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken = default) => MigrateCallCount++;
        public object? GetTarget() => null;
        public object? GetComponent(Type componentType) => null;
        public bool Equals(IGrainContext? other) => ReferenceEquals(this, other);
    }
}

public interface IRepartitionerMigrationProbe : IGrainWithGuidKey
{
    Task<GrainAddress> GetAddress();
}

public sealed class RepartitionerMigrationProbe : Grain, IRepartitionerMigrationProbe
{
    public Task<GrainAddress> GetAddress() => Task.FromResult(GrainContext.Address);
}
