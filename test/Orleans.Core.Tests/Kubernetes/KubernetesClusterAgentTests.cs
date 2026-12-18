using System.Collections.Immutable;
using System.IO.Pipelines;
using System.Net;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using k8s;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans.Configuration;
using Orleans.Hosting.Kubernetes;
using Orleans.Runtime;
using TestExtensions;
using Xunit;

namespace NonSilo.Tests.Kubernetes;

[TestCategory("BVT")]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Hosting")]
public class KubernetesClusterAgentTests
{
    private static readonly SiloAddress LocalSilo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1000), 1);
    private static readonly SiloAddress OtherSilo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 2000), 1);

    [Fact]
    public async Task ChosenSiloKeepsMonitoringAcrossMembershipUpdates()
    {
        await using var fixture = new Fixture();
        foreach (var status in new[] { SiloStatus.Joining, SiloStatus.Active, SiloStatus.Dead })
        {
            await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, status));
            Assert.True(fixture.Accessor.IsMonitoringEnabled);
            Assert.Equal(status == SiloStatus.Joining ? 1 : 0, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);
            if (status == SiloStatus.Joining)
            {
                Assert.True(await fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(0, TestContext.Current.CancellationToken));
            }
        }
    }

    [Fact]
    public async Task ChosenSiloDeletesPodWhenPeerDiesAfterBecomingActive()
    {
        await using var fixture = new Fixture(deleteDefunctPods: true);
        await fixture.Publish((LocalSilo, SiloStatus.Active));
        await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Joining));
        await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
        Assert.Empty(fixture.DeletedPods);

        await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Dead));

        Assert.Equal("/api/v1/namespaces/test/pods/other", Assert.Single(fixture.DeletedPods));
        Assert.True(fixture.Accessor.IsMonitoringEnabled);
    }

    [Fact]
    public async Task MonitoringPausesWhenDeselectedAndResumesWhenChosen()
    {
        await using var fixture = new Fixture(OtherSilo, maxAgents: 1);
        await fixture.Publish((OtherSilo, SiloStatus.Active));
        Assert.True(fixture.Accessor.IsMonitoringEnabled);
        Assert.True(await fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(0, TestContext.Current.CancellationToken));

        await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
        Assert.False(fixture.Accessor.IsMonitoringEnabled);
        Assert.Equal(0, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var resumed = fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(cancellation.Token);
        try
        {
            await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
            Assert.False(fixture.Accessor.IsMonitoringEnabled);
            Assert.False(resumed.IsCompleted);

            await fixture.Publish((LocalSilo, SiloStatus.Dead), (OtherSilo, SiloStatus.Active));
            await resumed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(fixture.Accessor.IsMonitoringEnabled);
            Assert.Equal(0, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);
        }
        finally
        {
            await cancellation.CancelAsync();
        }
    }

    [Fact]
    public async Task RepeatedElectionsCoalescePendingWakeUpSignals()
    {
        await using var fixture = new Fixture(OtherSilo, maxAgents: 1);
        await fixture.Publish((OtherSilo, SiloStatus.Active));
        for (var i = 0; i < 3; i++)
        {
            var preferredSilo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1000 + i), 1);
            await fixture.Publish((preferredSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
            Assert.False(fixture.Accessor.IsMonitoringEnabled);
            Assert.Equal(1, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);

            await fixture.Publish((preferredSilo, SiloStatus.Dead), (OtherSilo, SiloStatus.Active));
            Assert.True(fixture.Accessor.IsMonitoringEnabled);
            Assert.Equal(1, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);
        }

        Assert.True(await fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(0, TestContext.Current.CancellationToken));
        Assert.False(await fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(0, TestContext.Current.CancellationToken));
        var nextPreferredSilo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 1003), 1);
        await fixture.Publish((nextPreferredSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
        await fixture.Publish((nextPreferredSilo, SiloStatus.Dead), (OtherSilo, SiloStatus.Active));
        Assert.True(fixture.Accessor.IsMonitoringEnabled);
        Assert.True(await fixture.Accessor.PauseMonitoringSemaphore.WaitAsync(0, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(0, SiloStatus.Active, false)]
    [InlineData(1, SiloStatus.Active, false)]
    [InlineData(2, SiloStatus.Active, true)]
    [InlineData(2, SiloStatus.Joining, false)]
    [InlineData(2, SiloStatus.ShuttingDown, false)]
    [InlineData(2, SiloStatus.Dead, false)]
    public async Task OnlyChosenActiveSilosMonitor(int maxAgents, SiloStatus localStatus, bool expected)
    {
        await using var fixture = new Fixture(OtherSilo, maxAgents);
        await fixture.Publish((OtherSilo, localStatus), (LocalSilo, SiloStatus.Active));
        Assert.Equal(expected, fixture.Accessor.IsMonitoringEnabled);
        Assert.Equal(expected ? 1 : 0, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);
    }

    [Fact]
    public async Task ShutdownWakesPausedPodMonitor()
    {
        await using var fixture = new Fixture();
        var monitor = fixture.Accessor.MonitorKubernetesPods();
        Assert.False(monitor.IsCompleted);

        await fixture.Agent.OnStop(TestContext.Current.CancellationToken);
        await monitor.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.False(fixture.Accessor.IsMonitoringEnabled);
        Assert.Equal(0, fixture.Accessor.PauseMonitoringSemaphore.CurrentCount);
    }

    [Fact]
    public async Task StartupPublishesMonitoringTaskBeforeReturning()
    {
        await using var fixture = new Fixture(startDirectMonitor: false);
        var startupContext = new AsyncLocal<object> { Value = new object() };
        object? monitorContext = startupContext.Value;
        fixture.MonitoringStarted = () => monitorContext = startupContext.Value;

        await fixture.Accessor.Start(TestContext.Current.CancellationToken);

        var monitoring = Assert.IsAssignableFrom<Task>(fixture.Accessor.MonitoringTask);
        await fixture.Publish((LocalSilo, SiloStatus.Active));
        await fixture.WatchStarted.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Null(monitorContext);
        Assert.False(monitoring.IsCompleted);
        await fixture.Agent.OnStop(TestContext.Current.CancellationToken);
        Assert.True(monitoring.IsCompletedSuccessfully);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ShutdownCancelsInlineThenObservesMonitoringDrain(bool deadlineExpired, bool releasePodsLast)
    {
        await using var fixture = new Fixture(startDirectMonitor: false);
        await fixture.Accessor.Start(TestContext.Current.CancellationToken);
        var membership = new MonitorDrain();
        var pods = new MonitorDrain();
        fixture.MembershipDrain = membership;
        var callbackCount = 0;
        var callbackThread = 0;
        var monitoringDuringCancellation = false;
        fixture.CancellationCallback = () =>
        {
            callbackCount++;
            callbackThread = Environment.CurrentManagedThreadId;
            monitoringDuringCancellation = fixture.Accessor.IsMonitoringEnabled;
        };
        try
        {
            await fixture.Publish((LocalSilo, SiloStatus.Active), (OtherSilo, SiloStatus.Active));
            await fixture.DeleteOtherPod(pods);

            var callingThread = Environment.CurrentManagedThreadId;
            var stop = fixture.Agent.OnStop(deadlineExpired
                ? new CancellationToken(canceled: true)
                : TestContext.Current.CancellationToken);

            Assert.Equal(1, callbackCount);
            Assert.Equal(callingThread, callbackThread);
            Assert.True(monitoringDuringCancellation);
            Assert.False(fixture.Accessor.IsMonitoringEnabled);
            await membership.Started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

            if (deadlineExpired)
            {
                await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
                stop = fixture.Agent.OnStop(TestContext.Current.CancellationToken);
            }

            var (first, last) = releasePodsLast ? (membership, pods) : (pods, membership);
            await first.ReleaseAsync();
            Assert.False(fixture.Accessor.MonitoringTask.IsCompleted);
            Assert.False(stop.IsCompleted);

            await last.ReleaseAsync();
            await stop.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            Assert.True(fixture.Accessor.MonitoringTask.IsCompletedSuccessfully);
            Assert.Equal(1, callbackCount);
        }
        finally
        {
            membership.Release();
            pods.Release();
        }
    }

    private sealed class MonitorDrain
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        // Let the monitor resume inline before the test checks the join.
        private readonly TaskCompletionSource _release = new();
        private readonly TaskCompletionSource _drained = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public async Task WaitAsync()
        {
            _started.SetResult();
            await _release.Task;
            _drained.SetResult();
        }

        public void Release() => _release.TrySetResult();

        public Task ReleaseAsync()
        {
            Release();
            return _drained.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }
    }

    private sealed class Fixture : IAsyncDisposable
    {
        private readonly Channel<(ClusterMembershipSnapshot Snapshot, TaskCompletionSource Processed)> _updates =
            Channel.CreateUnbounded<(ClusterMembershipSnapshot, TaskCompletionSource)>();
        private readonly Task _monitor;
        private readonly IClusterMembershipService _membership = Substitute.For<IClusterMembershipService>();
        private readonly PodHandler _handler = new();
        private long _version;

        public KubernetesClusterAgent Agent { get; }
        public KubernetesClusterAgent.TestAccessor Accessor { get; }
        public List<string> DeletedPods => _handler.DeletedPods;
        public Task WatchStarted => _handler.WatchStarted.Task;
        public Action? MonitoringStarted { get; set; }
        public Action? CancellationCallback { get; set; }
        public MonitorDrain? MembershipDrain { get; set; }

        public Fixture(SiloAddress? localSilo = null, int maxAgents = 2, bool deleteDefunctPods = false, bool startDirectMonitor = true)
        {
            _membership.CurrentSnapshot.Returns(Snapshot());
            _membership.MembershipUpdates.Returns(GetMembershipUpdates());
            var localDetails = Substitute.For<ILocalSiloDetails>();
            localDetails.SiloAddress.Returns(localSilo ?? LocalSilo);
            var options = Substitute.For<IOptionsMonitor<KubernetesHostingOptions>>();
            options.CurrentValue.Returns(new KubernetesHostingOptions
            {
                GetClientConfiguration = () => new KubernetesClientConfiguration { Host = "http://localhost" },
                MaxAgents = maxAgents,
                DeleteDefunctSiloPods = deleteDefunctPods,
                Namespace = "test",
                PodName = "local",
            });
            Agent = new KubernetesClusterAgent(
                _membership,
                NullLogger<KubernetesClusterAgent>.Instance,
                options,
                Options.Create(new ClusterOptions()),
                localDetails,
                [_handler]);
            Accessor = new KubernetesClusterAgent.TestAccessor(Agent);
            _monitor = startDirectMonitor ? Accessor.MonitorOrleansClustering() : Task.CompletedTask;
        }

        public async Task DeleteOtherPod(MonitorDrain drain)
        {
            // Hold the pod monitor in its own work, since canceling the watch can detach the HTTP request.
            _membership.TryKill(OtherSilo).Returns(async _ =>
            {
                await drain.WaitAsync();
                return true;
            });
            await _handler.Watch.Writer.WriteAsync(
                "{\"type\":\"DELETED\",\"object\":{\"metadata\":{\"name\":\"other\"}}}\n"u8.ToArray(),
                TestContext.Current.CancellationToken);
            await drain.Started.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        public async Task Publish(params (SiloAddress Silo, SiloStatus Status)[] members)
        {
            var snapshot = Snapshot(members);
            _membership.CurrentSnapshot.Returns(snapshot);
            var processed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Assert.True(_updates.Writer.TryWrite((snapshot, processed)));
            await processed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        }

        private ClusterMembershipSnapshot Snapshot(params (SiloAddress Silo, SiloStatus Status)[] members) =>
            new(members.ToImmutableDictionary(
                member => member.Silo,
                member => new ClusterMember(member.Silo, member.Status, member.Silo.Equals(LocalSilo) ? "local" : "other")),
                new MembershipVersion(++_version));

        private async IAsyncEnumerable<ClusterMembershipSnapshot> GetMembershipUpdates(
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            MonitoringStarted?.Invoke();
            using var registration = cancellationToken.Register(() => CancellationCallback?.Invoke());
            try
            {
                await foreach (var (snapshot, processed) in _updates.Reader.ReadAllAsync(cancellationToken))
                {
                    yield return snapshot;
                    processed.SetResult();
                }
            }
            finally
            {
                if (MembershipDrain is { } drain)
                {
                    await drain.WaitAsync();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await Agent.OnStop(TestContext.Current.CancellationToken);
            await _monitor.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
            await _handler.Watch.Writer.CompleteAsync();
            _handler.Dispose();
        }
    }

    private sealed class PodHandler : DelegatingHandler
    {
        public List<string> DeletedPods { get; } = [];
        public TaskCompletionSource WatchStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Pipe Watch { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Get)
            {
                if (request.RequestUri!.Query.Contains("watch=true", StringComparison.OrdinalIgnoreCase))
                {
                    WatchStarted.SetResult();
                    return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        RequestMessage = request,
                        Content = new StreamContent(Watch.Reader.AsStream())
                    });
                }

                var content = request.RequestUri.AbsolutePath.EndsWith("/pods", StringComparison.Ordinal)
                    ? """{"items":[]}"""
                    : """{"metadata":{"name":"local","labels":{}}}""";
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent(content) });
            }

            if (request.Method == HttpMethod.Patch)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = new StringContent("{}") });
            }

            Assert.Equal(HttpMethod.Delete, request.Method);
            DeletedPods.Add(request.RequestUri!.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }
}
