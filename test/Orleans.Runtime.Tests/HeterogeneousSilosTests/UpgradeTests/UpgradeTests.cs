using Orleans.Versions.Compatibility;
using Orleans.Versions.Selector;
using TestVersionGrainInterfaces;
using TestVersionGrains;
using Xunit;

namespace Tester.HeterogeneousSilosTests.UpgradeTests
{
    /// <summary>
    /// Tests for minimum version selector strategy ensuring v1 grains are always activated.
    /// </summary>
    [TestSuite("SlowBVT")]
    [TestProvider("None")]
    [TestArea("Runtime")]
    [TestCategory("Versioning"), TestCategory("ExcludeXAML"), TestCategory("SlowBVT")]
    public class MinimumVersionTests : UpgradeTestsBase
    {
        protected override Type VersionSelectorStrategy => typeof(MinimumVersion);
        protected override Type CompatibilityStrategy => typeof(BackwardCompatible);

        [Fact]
        public Task AlwaysCreateActivationWithMinimumVersion()
        {
            // Even after v2 silo is deployed, we should only activate v1 grains
            return Step1_StartV1Silo_Step2_StartV2Silo_Step3_StopV2Silo(step2Version: 1);
        }
    }

    /// <summary>
    /// Tests for latest version selector strategy with backward compatibility and grain upgrades.
    /// </summary>
    [TestSuite("SlowBVT")]
    [TestProvider("None")]
    [TestArea("Runtime")]
    [TestCategory("Versioning"), TestCategory("ExcludeXAML"), TestCategory("SlowBVT")]
    public class LatestVersionTests : UpgradeTestsBase
    {
        protected override Type VersionSelectorStrategy => typeof(LatestVersion);
        protected override Type CompatibilityStrategy => typeof(BackwardCompatible);

        [Fact]
        public Task AlwaysCreateActivationWithLatestVersion()
        {
            // After v2 is deployed, we should always activate v2 grains
            return Step1_StartV1Silo_Step2_StartV2Silo_Step3_StopV2Silo(step2Version: 2);
        }

        [Fact]
        public Task UpgradeProxyCallNoPendingRequest()
        {
            // v2 -> v1 call should provoke grain activation upgrade.
            // The grain is inactive when receiving the message
            return ProxyCallNoPendingRequest(expectedVersion: 2);
        }

        [Fact]
        public Task UpgradeProxyCallWithPendingRequest()
        {
            // v2 -> v1 call should provoke grain activation upgrade
            // The grain is already processing a request when receiving the message
            return ProxyCallWithPendingRequest(expectedVersion: 2);
        }
    }

    /// <summary>
    /// Tests for all versions compatible strategy preventing automatic grain upgrades.
    /// </summary>
    [TestSuite("SlowBVT")]
    [TestProvider("None")]
    [TestArea("Runtime")]
    [TestCategory("Versioning"), TestCategory("ExcludeXAML"), TestCategory("SlowBVT")]
    public class AllVersionsCompatibleTests : UpgradeTestsBase
    {
        protected override Type VersionSelectorStrategy => typeof(LatestVersion);
        protected override Type CompatibilityStrategy => typeof(AllVersionsCompatible);

        [Fact]
        public Task DoNotUpgradeProxyCallNoPendingRequest()
        {
            // v2 -> v1 call should provoke grain activation upgrade because they are compatible
            // The grain is inactive when receiving the message
            return ProxyCallNoPendingRequest(expectedVersion: 1);
        }

        [Fact]
        public Task DoNotUpgradeProxyCallWithPendingRequest()
        {
            // v2 -> v1 call should provoke grain activation upgrade because they are compatible
            // The grain is already processing a request when receiving the message
            return ProxyCallWithPendingRequest(expectedVersion: 1);
        }
    }

    /// <summary>
    /// Tests requests for methods introduced during rolling upgrades, which an old silo cannot decode.
    /// </summary>
    [TestSuite("SlowBVT")]
    [TestProvider("None")]
    [TestArea("Runtime")]
    [TestCategory("Versioning"), TestCategory("ExcludeXAML"), TestCategory("SlowBVT")]
    public class IncompatibleRequestUpgradeTests : UpgradeTestsBase
    {
        private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

        protected override Type VersionSelectorStrategy => typeof(LatestVersion);
        protected override Type CompatibilityStrategy => typeof(BackwardCompatible);
        protected override bool WaitForCancellationAcknowledgement => true;

        private async Task<(IVersionUpgradeTestGrain Target, IVersionUpgradeTestGrain Caller)> StartV1AndV2Async(Type? targetGrainClass = null)
        {
            await StartSiloV1();

            var target = targetGrainClass is null
                ? Client.GetGrain<IVersionUpgradeTestGrain>(0)
                : Client.GetGrain<IVersionUpgradeTestGrain>(0, targetGrainClass.FullName);
            Assert.Equal(1, await target.GetVersion());

            await StartSiloV2();

            var caller = Client.GetGrain<IVersionUpgradeTestGrain>(1);
            Assert.Equal(2, await caller.GetVersion());
            return (target, caller);
        }

        private static async Task WaitForWaitingRequestAsync(IVersionUpgradeTestGrain target, CancellationToken cancellationToken)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TestTimeout);
            while (await target.GetWaitingCount() == 0)
            {
                await Task.Delay(50, timeout.Token);
            }
        }

        [Fact]
        public async Task IncompatibleOldSiloForwardsVersion2Request()
        {
            var ct = TestContext.Current.CancellationToken;
            var (target, caller) = await StartV1AndV2Async(typeof(MayInterleaveVersionUpgradeTestGrain));

            Assert.Equal(2, await caller.ProxyCallVersion2Method(target).WaitAsync(TestTimeout, ct));
            Assert.Equal(2, await target.GetVersion().WaitAsync(TestTimeout, ct));
        }

        /// <summary>
        /// A version 2 request queued behind a running request on a version 1 activation must not be decoded:
        /// neither the interleaving check nor cancellation of the waiting request may read its body.
        /// The activation stays busy until the call completes, so the request is guaranteed to wait in its queue.
        /// </summary>
        [Fact]
        public async Task IncompatibleRequestQueuedOnBusyOldActivationAcknowledgesCancellation()
        {
            var ct = TestContext.Current.CancellationToken;
            var (target, caller) = await StartV1AndV2Async(typeof(MayInterleaveVersionUpgradeTestGrain));

            using var targetBarrier = new UpgradeBarrier(Client);
            using var cancellation = new CancellationTokenSource();
            var blockingCall = target.WaitForRelease(targetBarrier.Observer);
            await targetBarrier.Entered.WaitAsync(TestTimeout, ct);

            var call = caller.ProxyCallCancellableVersion2Method(target, cancellation.Token);
            await WaitForWaitingRequestAsync(target, ct);

            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TestTimeout, ct));
            Assert.Equal(0, await target.GetWaitingCount().WaitAsync(TestTimeout, ct));

            targetBarrier.Release();
            await blockingCall.WaitAsync(TestTimeout, ct);
            Assert.Equal(1, await target.GetVersion().WaitAsync(TestTimeout, ct));
        }

        [Theory]
        [InlineData(typeof(VersionUpgradeTestGrain), false)]
        [InlineData(typeof(VersionUpgradeTestGrain), true)]
        [InlineData(typeof(MayInterleaveVersionUpgradeTestGrain), false)]
        [InlineData(typeof(MayInterleaveVersionUpgradeTestGrain), true)]
        [InlineData(typeof(ReentrantVersionUpgradeTestGrain), false)]
        [InlineData(typeof(ReentrantVersionUpgradeTestGrain), true)]
        public async Task IncompatibleRequestQueuedOnBusyOldActivationIsForwarded(Type grainClass, bool oneWay)
        {
            var ct = TestContext.Current.CancellationToken;
            var (target, caller) = await StartV1AndV2Async(grainClass);

            using var targetBarrier = new UpgradeBarrier(Client);
            using var deliveryBarrier = new UpgradeBarrier(Client);
            var blockingCall = target.WaitForRelease(targetBarrier.Observer);
            await targetBarrier.Entered.WaitAsync(TestTimeout, ct);

            if (grainClass == typeof(ReentrantVersionUpgradeTestGrain))
            {
                Assert.Equal(1, await target.GetVersion().WaitAsync(TestTimeout, ct));
            }

            Task<int>? call = null;
            if (oneWay)
            {
                await caller.ProxyCallVersion2OneWayMethod(target, deliveryBarrier.Observer).WaitAsync(TestTimeout, ct);
            }
            else
            {
                call = caller.ProxyCallVersion2Method(target);
            }

            await WaitForWaitingRequestAsync(target, ct);

            targetBarrier.Release();
            await blockingCall.WaitAsync(TestTimeout, ct);

            if (oneWay)
            {
                await deliveryBarrier.Entered.WaitAsync(TestTimeout, ct);
                deliveryBarrier.Release();
            }
            else
            {
                Assert.Equal(2, await call!.WaitAsync(TestTimeout, ct));
            }

            Assert.Equal(2, await target.GetVersion().WaitAsync(TestTimeout, ct));
        }

        [Fact]
        public async Task IncompatibleOldSiloForwardsVersion2OneWayRequest()
        {
            var ct = TestContext.Current.CancellationToken;
            var (target, caller) = await StartV1AndV2Async(typeof(MayInterleaveVersionUpgradeTestGrain));

            using var deliveryBarrier = new UpgradeBarrier(Client);
            await caller.ProxyCallVersion2OneWayMethod(target, deliveryBarrier.Observer).WaitAsync(TestTimeout, ct);
            await deliveryBarrier.Entered.WaitAsync(TestTimeout, ct);
            deliveryBarrier.Release();
            Assert.Equal(2, await target.GetVersion().WaitAsync(TestTimeout, ct));
        }

        private sealed class UpgradeBarrier : IVersionUpgradeTestObserver, IDisposable
        {
            private readonly IClusterClient _client;
            private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
            private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);

            public UpgradeBarrier(IClusterClient client)
            {
                _client = client;
                Observer = client.CreateObjectReference<IVersionUpgradeTestObserver>(this);
            }

            public IVersionUpgradeTestObserver Observer { get; }

            public Task Entered => _entered.Task;

            public Task WaitForRelease()
            {
                _entered.TrySetResult();
                return _release.Task;
            }

            public void Release() => _release.TrySetResult();

            public void Dispose()
            {
                Release();
                _client.DeleteObjectReference<IVersionUpgradeTestObserver>(Observer);
            }
        }
    }

    /// <summary>
    /// Tests for random compatible version selection strategy distributing activations across versions.
    /// </summary>
    [TestSuite("SlowBVT")]
    [TestProvider("None")]
    [TestArea("Runtime")]
    [TestCategory("Versioning"), TestCategory("ExcludeXAML"), TestCategory("SlowBVT")]
    public class RandomCompatibleVersionTests : UpgradeTestsBase
    {
        protected override Type VersionSelectorStrategy => typeof(AllCompatibleVersions);
        protected override Type CompatibilityStrategy => typeof(AllVersionsCompatible);

        [Fact]
        public async Task CreateActivationWithBothVersion()
        {
            const float numberOfGrains = 300;

            await StartSiloV1();
            await StartSiloV2();

            var versionCounter = new int[2];

            // We should create v1 and v2 activations

            for (var i = 0; i < numberOfGrains; i++)
            {
                var v = await Client.GetGrain<IVersionUpgradeTestGrain>(i).GetVersion();
                versionCounter[v - 1]++;
            }

            // 99.95% chance of success
            Assert.InRange(versionCounter[0] / numberOfGrains, 0.35, 0.65);
            Assert.InRange(versionCounter[1] / numberOfGrains, 0.35, 0.65);
        }
    }
}
