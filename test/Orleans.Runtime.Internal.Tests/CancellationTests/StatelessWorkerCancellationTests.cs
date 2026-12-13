using System.Collections.Concurrent;
using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orleans.CodeGeneration;
using Orleans.Concurrency;
using Orleans.Configuration;
using Orleans.Runtime;
using Orleans.Serialization.Invocation;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.CancellationTests;

[TestSuite("BVT"), TestProvider("None"), TestArea("Runtime")]
public sealed class StatelessWorkerCancellationTests(StatelessWorkerCancellationTests.Fixture fixture)
    : IClassFixture<StatelessWorkerCancellationTests.Fixture>
{
    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = 1;
            builder.ConfigureSilo((_, silo) =>
            {
                silo.Services.AddSingleton<StatelessWorkerCancellationProbes>();
                silo.Configure<StatelessWorkerOptions>(options => options.RemoveIdleWorkers = false);
            });
        }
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
            await second.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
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

    [Fact, TestCategory("BVT"), TestCategory("Cancellation"), TestCategory("StatelessWorker")]
    public async Task CancellationBeforeDeliveryFindsANewWorkerWithoutCreatingOneForTheCancellation()
    {
        var token = TestContext.Current.CancellationToken;
        var silo = fixture.HostedCluster.Silos[0];
        var reference = fixture.GrainFactory.GetGrain<IStatelessWorkerCancellationGrain>(Guid.NewGuid());
        var context = Assert.IsType<StatelessWorkerGrainContext>(
            silo.ServiceProvider.GetRequiredService<Catalog>().GetOrCreateActivation(reference.GetGrainId(), []));
        var request = Substitute.For<IInvokable>();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<Response>(TaskCreationOptions.RunContinuationsAsynchronously);
        request.GetInterfaceType().Returns(typeof(IStatelessWorkerCancellationGrain));
        request.GetInterfaceName().Returns(typeof(IStatelessWorkerCancellationGrain).FullName!);
        request.GetMethodName().Returns(nameof(IStatelessWorkerCancellationGrain.Wait));
        request.GetActivityName().Returns("StatelessWorkerCancellationGrain/Wait");
        request.GetMethod().Returns(typeof(IStatelessWorkerCancellationGrain).GetMethod(nameof(IStatelessWorkerCancellationGrain.Wait))!);
        request.IsCancellable.Returns(true);
        request.Invoke().Returns(_ =>
        {
            started.TrySetResult();
            return new ValueTask<Response>(release.Task);
        });
        request.TryCancel().Returns(_ =>
        {
            cancelled.TrySetResult();
            return true;
        });
        var message = silo.ServiceProvider.GetRequiredService<MessageFactory>().CreateMessage(request, InvokeMethodOptions.None);
        message.SetInfiniteTimeToLive();
        message.SendingGrain = reference.GetGrainId();
        message.TargetGrain = reference.GetGrainId();
        message.SendingSilo = silo.SiloAddress;
        message.TargetSilo = silo.SiloAddress;
        var cancellation = ((IGrainCallCancellationExtension)context).CancelRequestAsync(message.SendingGrain, message.Id, token).AsTask();
        try
        {
            // This barrier is queued after the first cancellation scan. With no workers,
            // it completes immediately; creating a worker for cancellation would block it.
            await context.Deactivated.WaitAsync(TimeSpan.FromSeconds(10), token);
            Assert.False(cancellation.IsCompleted);
            context.ReceiveMessage(message);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cancellation.WaitAsync(TimeSpan.FromSeconds(10), token);
            await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10), token);
        }
        finally
        {
            release.TrySetResult(Response.FromResult<object?>(null));
            await context.DisposeAsync();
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
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
        probe.Started.TrySetResult(GrainContext.ActivationId);
        try
        {
            await probe.Release.Task.WaitAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            probe.Cancelled.TrySetResult();
            throw;
        }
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
