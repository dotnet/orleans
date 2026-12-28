using System.Collections.Concurrent;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.CodeGeneration;
using Orleans.Concurrency;
using Orleans.Configuration;
using Orleans.Metadata;
using Orleans.Runtime;
using Orleans.Runtime.Diagnostics;
using Orleans.Serialization.Invocation;
using Orleans.TestingHost;
using Orleans.TestingHost.Diagnostics;
using TestExtensions;
using Xunit;

namespace UnitTests.CancellationTests;

[TestSuite("BVT"), TestProvider("None"), TestArea("Runtime")]
public sealed class StatelessWorkerCancellationTests(StatelessWorkerCancellationTests.Fixture fixture)
    : IClassFixture<StatelessWorkerCancellationTests.Fixture>
{
    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        internal RetryClock Clock { get; } = new();

        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = 1;
            builder.ConfigureClient(client => client.Configure<ClientMessagingOptions>(options =>
                options.WaitForCancellationAcknowledgement = true));
            builder.ConfigureSilo((_, silo) =>
            {
                silo.Services.AddKeyedSingleton<TimeProvider>(TimeProviderNames.Grains, new FakeTimeProvider());
                silo.Services.AddKeyedSingleton<TimeProvider>(TimeProviderNames.Messaging, Clock);
                silo.Services.AddSingleton<StatelessWorkerCancellationProbes>();
                silo.Configure<StatelessWorkerOptions>(options => options.RemoveIdleWorkers = false);
            });
        }
    }

    internal sealed class RetryClock : FakeTimeProvider
    {
        private readonly Channel<TimeSpan> _scheduled = Channel.CreateUnbounded<TimeSpan>();

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (period == Timeout.InfiniteTimeSpan && dueTime == TimeSpan.FromSeconds(1)) _scheduled.Writer.TryWrite(dueTime);
            return timer;
        }

        public Task<TimeSpan> WaitForRetry(CancellationToken token) =>
            _scheduled.Reader.ReadAsync(token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
    }

    [Theory, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationReachesTheSecondWorkerWithoutCancellingTheFirst(bool grainCaller)
    {
        var token = TestContext.Current.CancellationToken;
        var probes = fixture.HostedCluster.Silos[0].ServiceProvider.GetRequiredService<StatelessWorkerCancellationProbes>();
        var worker = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid());
        var firstId = Guid.NewGuid();
        var secondId = Guid.NewGuid();
        var first = probes.Get(firstId);
        var second = probes.Get(secondId);
        using var cancellation = new CancellationTokenSource();
        var firstCall = worker.Wait(firstId, CancellationToken.None);
        Task secondCall = Task.CompletedTask;
        try
        {
            var firstActivation = await first.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            secondCall = grainCaller
                ? fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationCaller>(Guid.NewGuid()).Wait(worker, secondId, cancellation.Token)
                : worker.Wait(secondId, cancellation.Token);
            var secondActivation = await second.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            Assert.NotEqual(firstActivation, secondActivation);

            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => secondCall.WaitAsync(TimeSpan.FromSeconds(30), token));
            // Caller cancellation alone is insufficient: the running grain must receive it.
            Assert.Same(second.Context, await second.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.False(first.Cancelled.Task.IsCompleted);
            Assert.False(firstCall.IsCompleted);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
            await firstCall.WaitAsync(TimeSpan.FromSeconds(30), token);
            await secondCall.WaitAsync(TimeSpan.FromSeconds(30), token)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
        }
    }

    [Theory, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CancellationRetryFindsANewWorker(bool oneWay, bool replaceContext)
    {
        var token = TestContext.Current.CancellationToken;
        var silo = fixture.HostedCluster.Silos[0];
        var reference = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid());
        var context = Assert.IsType<StatelessWorkerGrainContext>(
            silo.ServiceProvider.GetRequiredService<Catalog>().GetOrCreateActivation(reference.GetGrainId(), []));
        var messageId = CorrelationId.GetNext();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var previous = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        var current = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            if (replaceContext)
            {
                // Model a stale match: the first worker cannot cancel and the call moves before the retry.
                await Deliver(previous, () => false);
            }

            var target = oneWay
                ? silo.ServiceProvider.GetRequiredService<IInternalGrainFactory>().GetGrain<IGrainCallCancellationExtension>(reference.GetGrainId())
                : (IGrainCallCancellationExtension)context;
            var cancellation = target.CancelRequestAsync(reference.GetGrainId(), messageId, oneWay ? CancellationToken.None : token).AsTask();
            var delay = await fixture.Clock.WaitForRetry(token);
            if (oneWay)
            {
                await cancellation.WaitAsync(TimeSpan.FromSeconds(10), token);
                Assert.False(fixture.HostedCluster.TryGetGrainContext(reference.GetGrainId(), out _));
            }
            else if (replaceContext)
            {
                using var collector = new DiagnosticEventCollector(StatelessWorkerEvents.ListenerName);
                var terminated = collector.WaitForEventAsync(
                    nameof(StatelessWorkerEvents.ContextTerminated),
                    evt => evt.Payload is StatelessWorkerEvents.ContextTerminated data && ReferenceEquals(data.Context, context),
                    TimeSpan.FromSeconds(10), token);
                previous.SetResult(Response.Completed);
                context.Deactivate(new(DeactivationReasonCode.RuntimeRequested, "Replace worker"), token);
                await terminated;
            }
            else
            {
                // Creating a worker for cancellation would block this barrier.
                await context.Deactivated.WaitAsync(TimeSpan.FromSeconds(10), token);
            }

            await Deliver(current, cancelled.TrySetResult);
            fixture.Clock.Advance(delay);
            await cancellation.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            previous.TrySetResult(Response.Completed);
            current.TrySetResult(Response.Completed);
            if (fixture.HostedCluster.TryGetGrainContext(reference.GetGrainId(), out var owner))
            {
                await Assert.IsType<StatelessWorkerGrainContext>(owner).DisposeAsync();
            }
        }

        Task Deliver(TaskCompletionSource<Response> release, Func<bool> tryCancel)
        {
            var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var request = Substitute.For<IInvokable>();
            request.GetInterfaceType().Returns(typeof(IStatelessWorkerCancellationGrain));
            request.GetInterfaceName().Returns(typeof(IStatelessWorkerCancellationGrain).FullName!);
            request.GetMethodName().Returns(nameof(IStatelessWorkerCancellationGrain.Wait));
            request.GetActivityName().Returns("StatelessWorkerCancellationGrain/Wait");
            request.GetMethod().Returns(typeof(IStatelessWorkerCancellationGrain).GetMethod(nameof(IStatelessWorkerCancellationGrain.Wait))!);
            request.IsCancellable.Returns(true);
            request.Invoke().Returns(_ =>
            {
                started.SetResult();
                return new ValueTask<Response>(release.Task);
            });
            request.TryCancel().Returns(_ => tryCancel());
            var message = silo.ServiceProvider.GetRequiredService<MessageFactory>().CreateMessage(request, InvokeMethodOptions.None);
            message.Id = messageId;
            message.SetInfiniteTimeToLive();
            message.SendingGrain = reference.GetGrainId();
            message.TargetGrain = reference.GetGrainId();
            message.SendingSilo = silo.SiloAddress;
            message.TargetSilo = silo.SiloAddress;
            context.ReceiveMessage(message);
            return started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    [Fact, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    public async Task UnmatchedOneWayCancellationReleasesTheRequestAndEmptyContext()
    {
        var token = TestContext.Current.CancellationToken;
        var silo = fixture.HostedCluster.Silos[0];
        var grainId = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid()).GetGrainId();
        var context = Assert.IsType<StatelessWorkerGrainContext>(
            silo.ServiceProvider.GetRequiredService<Catalog>().GetOrCreateActivation(grainId, []));
        var disposed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = Substitute.For<IInvokable>();
        request.GetArgument(0).Returns(grainId);
        request.GetArgument(1).Returns(CorrelationId.GetNext());
        request.When(r => r.Dispose()).Do(_ => disposed.TrySetResult());
        var message = silo.ServiceProvider.GetRequiredService<MessageFactory>().CreateMessage(
            request, InvokeMethodOptions.OneWay | InvokeMethodOptions.AlwaysInterleave);
        message.InterfaceType = silo.ServiceProvider.GetRequiredService<GrainInterfaceTypeResolver>()
            .GetGrainInterfaceType(typeof(IGrainCallCancellationExtension));
        message.TargetGrain = grainId;
        message.SetInfiniteTimeToLive();

        context.ReceiveMessage(message);
        for (var i = 0; i < 3; i++)
        {
            fixture.Clock.Advance(await fixture.Clock.WaitForRetry(token));
        }

        await disposed.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        request.Received(1).Dispose();
        Assert.Null(message.BodyObject);
        Assert.False(fixture.HostedCluster.TryGetGrainContext(grainId, out _));
    }

    [Fact, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    public async Task ClientCancellationRemovesQueuedCallWhileBothWorkersAreBusy()
    {
        var token = TestContext.Current.CancellationToken;
        var probes = fixture.HostedCluster.Silos[0].ServiceProvider.GetRequiredService<StatelessWorkerCancellationProbes>();
        var worker = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid());
        var queuedId = Guid.NewGuid();
        var queued = probes.Get(queuedId);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = new List<Task>();
        var busy = new List<StatelessWorkerCancellationProbes.Probe>();
        using var cancellation = new CancellationTokenSource();
        try
        {
            for (var i = 0; i < 2; i++)
            {
                var id = Guid.NewGuid();
                var probe = probes.Get(id);
                busy.Add(probe);
                calls.Add(worker.Wait(id, CancellationToken.None));
                await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
                // Observe admission without permitting the queued call to interleave.
                new MayInterleaveConfigurator(new MayInterleaveStaticPredicate(request =>
                {
                    if (request.GetArgument(0) is Guid callId && callId == queuedId) waiting.TrySetResult();
                    return false;
                })).Configure(probe.Context!);
            }

            var call = worker.Wait(queuedId, cancellation.Token);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cancellation.CancelAsync();
            // The client waits for the response from the worker before completing the call.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => call.WaitAsync(TimeSpan.FromSeconds(10), token));
            Assert.All(calls, running => Assert.False(running.IsCompleted));
            Assert.False(queued.Started.Task.IsCompleted);
        }
        finally
        {
            queued.Release.TrySetResult();
            foreach (var probe in busy) probe.Release.TrySetResult();
            await Task.WhenAll(calls).WaitAsync(TimeSpan.FromSeconds(10), token);
        }
    }

    [Fact, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    public async Task QueuedRequestCanBeCancelledWithoutInvokingItsBody()
    {
        var token = TestContext.Current.CancellationToken;
        var silo = fixture.HostedCluster.Silos[0];
        var probes = silo.ServiceProvider.GetRequiredService<StatelessWorkerCancellationProbes>();
        var worker = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid());
        var callId = Guid.NewGuid();
        var probe = probes.Get(callId);
        var call = worker.Wait(callId, CancellationToken.None);
        try
        {
            await probe.Started.Task.WaitAsync(TimeSpan.FromSeconds(30), token);
            var activation = Assert.IsType<ActivationData>(probe.Context);
            // The body cannot be invoked. Cancellation of queued work uses only headers.
            var message = new Message
            {
                Id = CorrelationId.GetNext(),
                Direction = Message.Directions.Request,
                SendingGrain = worker.GetGrainId(),
                TargetGrain = worker.GetGrainId(),
                SendingSilo = silo.SiloAddress,
                TargetSilo = silo.SiloAddress,
                BodyObject = new object()
            };
            message.SetInfiniteTimeToLive();
            activation.ReceiveMessage(message);
            Assert.Equal(1, activation.GetRequestStatus().WaitingCount);
            Assert.True(fixture.HostedCluster.TryGetGrainContext(worker.GetGrainId(), out var context));
            await Assert.IsAssignableFrom<IGrainCallCancellationExtension>(context)
                .CancelRequestAsync(message.SendingGrain, message.Id, token).AsTask().WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.Equal(0, activation.GetRequestStatus().WaitingCount);
            Assert.Null(message.BodyObject);
            Assert.False(probe.Cancelled.Task.IsCompleted);
            Assert.False(call.IsCompleted);
        }
        finally
        {
            probe.Release.TrySetResult();
            await call.WaitAsync(TimeSpan.FromSeconds(30), token);
        }
    }
}

public sealed class StatelessWorkerCancellationProbes
{
    private readonly ConcurrentDictionary<Guid, Probe> _probes = new();
    public Probe Get(Guid id) => _probes.GetOrAdd(id, static _ => new());

    public sealed class Probe
    {
        public IGrainContext? Context { get; set; }
        public TaskCompletionSource<ActivationId> Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<IGrainContext?> Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}

public interface IStatelessWorkerCancellationGrain : IGrainWithGuidKey
{
    Task Wait(Guid callId, CancellationToken cancellationToken);
}

[StatelessWorker(2)]
public sealed class StatelessWorkerCancellationGrain(StatelessWorkerCancellationProbes probes) : Grain, IStatelessWorkerCancellationGrain
{
    public async Task Wait(Guid callId, CancellationToken cancellationToken)
    {
        var probe = probes.Get(callId);
        probe.Context = GrainContext;
        using var registration = cancellationToken.UnsafeRegister(_ => probe.Cancelled.TrySetResult(RuntimeContext.Current), null);
        probe.Started.TrySetResult(GrainContext.ActivationId);
        await Task.WhenAny(probe.Release.Task, probe.Cancelled.Task);
        cancellationToken.ThrowIfCancellationRequested();
    }
}

public interface IStatelessWorkerCancellationCaller : IGrainWithGuidKey
{
    Task Wait(IStatelessWorkerCancellationGrain worker, Guid callId, CancellationToken cancellationToken);
}

public sealed class StatelessWorkerCancellationCaller : Grain, IStatelessWorkerCancellationCaller
{
    public Task Wait(IStatelessWorkerCancellationGrain worker, Guid callId, CancellationToken cancellationToken) => worker.Wait(callId, cancellationToken);
}
