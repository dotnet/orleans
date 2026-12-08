using System.Collections.Generic;
using System.Collections.Immutable;
using NSubstitute;
using Orleans.Runtime;
using Orleans.Runtime.MembershipService;
using Orleans.Runtime.Placement;
using Xunit;

namespace UnitTests.Runtime
{
    [TestSuite("BVT")]
    [TestProvider("None")]
    [TestArea("Placement")]
    [TestCategory("BVT"), TestCategory("Placement")]
    public class LocalPlacementDirectorTests
    {
        [Fact]
        public async Task PreferLocalPlacementDirector_UsesPlacementHintWhenLocalSiloIsCompatible()
        {
            var localSilo = Silo("127.0.0.1:100@1");
            var hintedSilo = Silo("127.0.0.1:101@1");
            var director = new PreferLocalPlacementDirector();
            var placementContext = CreatePlacementContext(localSilo, SiloStatus.Active, localSilo, hintedSilo);
            var target = CreateTarget(hintedSilo);

            var result = await director.OnAddActivation(strategy: null!, target, placementContext);

            Assert.Equal(hintedSilo, result);
        }

        [Fact]
        public async Task StatelessWorkerDirector_UsesPlacementHintWhenLocalSiloIsCompatible()
        {
            var localSilo = Silo("127.0.0.1:100@1");
            var hintedSilo = Silo("127.0.0.1:101@1");
            var director = new StatelessWorkerDirector();
            var placementContext = CreatePlacementContext(localSilo, SiloStatus.Active, localSilo, hintedSilo);
            var target = CreateTarget(hintedSilo);

            var result = await director.OnAddActivation(strategy: null!, target, placementContext);

            Assert.Equal(hintedSilo, result);
        }

        [Fact]
        public async Task PreferLocalPlacementDirector_FallbackQueriesCandidatesOnce()
        {
            var localSilo = Silo("127.0.0.1:100@1");
            var remoteSilo = Silo("127.0.0.1:101@1");
            var context = CreatePlacementContext(localSilo, SiloStatus.Active, remoteSilo);
            var result = await new PreferLocalPlacementDirector().OnAddActivation(null!, CreateTarget(localSilo), context);
            Assert.Equal(remoteSilo, result);
            await context.Received(1).GetCompatibleSilosAsync(Arg.Any<PlacementTarget>(), Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData("random")]
        [InlineData("hash")]
        [InlineData("local")]
        [InlineData("stateless")]
        public async Task PlacementDirector_AwaitsCandidatesBeforeHonoringHint(string strategy)
        {
            var localSilo = Silo("127.0.0.1:100@1");
            var remoteSilo = Silo("127.0.0.1:101@1");
            var context = CreatePlacementContext(localSilo, SiloStatus.Active, localSilo, remoteSilo);
            var completion = new TaskCompletionSource<SiloAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            context.GetCompatibleSilosAsync(Arg.Any<PlacementTarget>(), Arg.Any<CancellationToken>()).Returns(completion.Task);
            IPlacementDirector director = strategy switch
            {
                "random" => new RandomPlacementDirector(),
                "hash" => new HashBasedPlacementDirector(),
                "local" => new PreferLocalPlacementDirector(),
                "stateless" => new StatelessWorkerDirector(),
                _ => throw new InvalidOperationException(),
            };
            var pending = director.OnAddActivation(null!, CreateTarget(remoteSilo), context);
            Assert.False(pending.IsCompleted);
            completion.SetResult([localSilo, remoteSilo]);
            Assert.Equal(remoteSilo, await pending.WaitAsync(TestContext.Current.CancellationToken));
        }

        [Fact]
        public async Task SiloRoleBasedPlacementDirector_ReadsMembershipSnapshotAfterAwaitingCandidates()
        {
            var localSilo = Silo("127.0.0.1:100@1");
            var dyingSilo = Silo("127.0.0.1:101@1");
            var healthySilo = Silo("127.0.0.1:102@1");
            var membershipManager = Substitute.For<IMembershipManager>();
            var initialSnapshot = CreateMembershipSnapshot(1, (dyingSilo, SiloStatus.Active, "worker"), (healthySilo, SiloStatus.Active, "worker"));
            var updatedSnapshot = CreateMembershipSnapshot(2, (dyingSilo, SiloStatus.Dead, "worker"), (healthySilo, SiloStatus.Active, "worker"));
            var currentSnapshot = initialSnapshot;
            membershipManager.CurrentSnapshot.Returns(_ => currentSnapshot);

            var completion = new TaskCompletionSource<SiloAddress[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            var context = CreatePlacementContext(localSilo, SiloStatus.Active, dyingSilo, healthySilo);
            context.GetCompatibleSilosAsync(Arg.Any<PlacementTarget>(), Arg.Any<CancellationToken>()).Returns(completion.Task);

            var director = new SiloRoleBasedPlacementDirector(membershipManager);
            var target = new PlacementTarget(GrainId.Create("role-grain", "worker"), new Dictionary<string, object>(), default, 0);
            var pending = director.OnAddActivation(null!, target, context);
            Assert.False(pending.IsCompleted);

            currentSnapshot = updatedSnapshot;
            completion.SetResult([dyingSilo, healthySilo]);

            var selected = await pending.WaitAsync(TestContext.Current.CancellationToken);
            Assert.Equal(healthySilo, selected);
        }

        private static MembershipTableSnapshot CreateMembershipSnapshot(
            long version,
            params (SiloAddress Address, SiloStatus Status, string RoleName)[] entries)
        {
            var builder = ImmutableDictionary.CreateBuilder<SiloAddress, MembershipEntry>();
            foreach (var (address, status, roleName) in entries)
            {
                builder.Add(address, new MembershipEntry { SiloAddress = address, Status = status, RoleName = roleName });
            }

            return new MembershipTableSnapshot(new MembershipVersion(version), builder.ToImmutable());
        }

        private static IPlacementContext CreatePlacementContext(SiloAddress localSilo, SiloStatus localSiloStatus, params SiloAddress[] compatibleSilos)
        {
            var placementContext = Substitute.For<IPlacementContext>();
            placementContext.LocalSilo.Returns(localSilo);
            placementContext.LocalSiloStatus.Returns(localSiloStatus);
            placementContext.GetCompatibleSilosAsync(Arg.Any<PlacementTarget>(), Arg.Any<CancellationToken>()).Returns(compatibleSilos);
            return placementContext;
        }

        private static PlacementTarget CreateTarget(SiloAddress placementHint) =>
            new(
                GrainId.Create("test", "grain-1"),
                new Dictionary<string, object> { [IPlacementDirector.PlacementHintKey] = placementHint },
                default,
                0);

        private static SiloAddress Silo(string value) => SiloAddress.FromParsableString(value);
    }
}
