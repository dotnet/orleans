using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Serialization;
using Orleans.Storage;
using Orleans.Streams;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.StreamingTests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Streaming")]
public class PubSubSubscriberRecoveryTests
{
    private const string Provider = "Memory";

    [Fact]
    public async Task ResumeBeforeProducerRegistrationReplyDeliversPinnedFirstItem()
    {
        await using var scenario = new Scenario();
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnRegisterProducer = async context =>
        {
            await context.Invoke();
            recorded.TrySetResult();
            await release.Task.WaitAsync(scenario.Timeout);
        };
        await scenario.Deploy();
        await scenario.Stream.SubscribeAsync(Ignore);
        var handle = await scenario.GetHandle();

        await scenario.Stream.OnNextAsync(42);
        await recorded.Task.WaitAsync(scenario.Timeout);
        var resumed = await handle.ResumeAsync(scenario.Receive).WaitAsync(scenario.Timeout);
        Assert.Equal(0, scenario.Handshakes);
        release.SetResult();
        Assert.Equal(42, await scenario.Read());
        Assert.Equal(1, scenario.Handshakes);
        await resumed.UnsubscribeAsync();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RemovalOvertakingProducerRegistrationWinsOverSnapshot(bool recoverBeforeRemoval)
    {
        await using var scenario = new Scenario();
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnRegisterProducer = async context =>
        {
            await context.Invoke();
            recorded.TrySetResult();
            await release.Task.WaitAsync(scenario.Timeout);
        };
        await scenario.Deploy();
        var handle = await scenario.Stream.SubscribeAsync(Ignore);
        using var diagnostics = StreamingDiagnosticObserver.Create(scenario.Cluster);
        var registered = diagnostics.WaitForPullingAgentStreamRegisteredAsync(scenario.Id.StreamId, Provider, scenario.Timeout);
        await scenario.Stream.OnNextAsync(42);
        await recorded.Task.WaitAsync(scenario.Timeout);
        if (recoverBeforeRemoval)
        {
            handle = await (await scenario.GetHandle()).ResumeAsync(Ignore);
        }

        await handle.UnsubscribeAsync();
        release.SetResult();
        Assert.Equal(0, (await registered).SubscriberCount);

        // The empty registration must still accept a later subscription on the same producer.
        var attached = diagnostics.WaitForSubscriptionAttachedAsync(scenario.Id.StreamId, Provider, scenario.Timeout);
        var next = await scenario.Stream.SubscribeAsync(scenario.Receive);
        Assert.Equal(next.HandleId, (await attached).SubscriptionId);
        Assert.Equal(1, scenario.Handshakes);
        await next.UnsubscribeAsync();
    }

    [Fact]
    public async Task DeliveryCreatedHandleAttachesLocally()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        var provider = scenario.Cluster.Client.GetStreamProvider(Provider);
        var id = GuidId.GetGuidId(SubscriptionMarker.MarkAsExplicitSubscriptionId(Guid.NewGuid()));
        var factory = new StreamSubscriptionHandlerFactory(provider, scenario.Id.StreamId, Provider, id) { IsDelivery = true };
        var handle = await factory.Create<int>().ResumeAsync(scenario.Receive);
        Assert.Equal(id.Guid, handle.HandleId);
        Assert.Empty(await scenario.Stream.GetAllSubscriptionHandles());
        var applicationFactory = new StreamSubscriptionHandlerFactory(provider, scenario.Id.StreamId, Provider, id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => applicationFactory.Create<int>().ResumeAsync(Ignore));
    }

    [Fact]
    public async Task UnsubscribeThroughAnotherHandleWaitsForAdmittedResume()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        await scenario.WarmProducer();
        var active = await scenario.Stream.SubscribeAsync(Ignore);
        var detached = await scenario.GetHandle();
        var admitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnResume = async context =>
        {
            await context.Invoke();
            admitted.SetResult();
            await release.Task.WaitAsync(scenario.Timeout);
        };

        var resume = detached.ResumeAsync(scenario.Receive);
        await admitted.Task.WaitAsync(scenario.Timeout);
        var removal = active.UnsubscribeAsync();
        Assert.False(removal.IsCompleted);
        release.SetResult();
        await Task.WhenAll(resume, removal).WaitAsync(scenario.Timeout);
        Assert.Empty(await scenario.Stream.GetAllSubscriptionHandles());
        var consumer = Assert.IsType<StreamConsumer<int>>(Assert.IsType<StreamImpl<int>>(scenario.Stream).GetConsumerInterface());
        Assert.Equal(0, await consumer.DiagGetConsumerObserversCount());
    }

    [Fact]
    public async Task TokenlessReplacementPreservesQueuedRewind()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        var retained = new TaskCompletionSource<StreamSequenceToken?>(TaskCreationOptions.RunContinuationsAsynchronously);
        await scenario.Stream.SubscribeAsync((_, token) =>
        {
            retained.TrySetResult(token);
            return Task.CompletedTask;
        });
        await scenario.Stream.OnNextAsync(42);
        var start = await retained.Task.WaitAsync(scenario.Timeout);
        Assert.NotNull(start);
        var first = await scenario.GetHandle();
        var second = await scenario.GetHandle();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnHandshake = async context =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(scenario.Timeout);
            await context.Invoke();
        };

        await first.ResumeAsync(Ignore, start);
        await started.Task.WaitAsync(scenario.Timeout);
        var resumed = await second.ResumeAsync(scenario.Receive);
        release.SetResult();
        Assert.Equal(42, await scenario.Read());
        await resumed.UnsubscribeAsync();
    }

    [Theory]
    [InlineData(false, "even")]
    [InlineData(false, "")]
    [InlineData(true, " ")]
    public async Task ResumeAfterFailedProducerNotificationReplaysRetainedItem(bool loseResponse, string filterData)
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        var retained = new TaskCompletionSource<StreamSequenceToken?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = await scenario.Stream.SubscribeAsync((_, token) =>
        {
            retained.TrySetResult(token);
            return Task.CompletedTask;
        });
        await scenario.Stream.OnNextAsync(0);
        var start = await retained.Task.WaitAsync(scenario.Timeout);
        Assert.NotNull(start);

        using var diagnostics = StreamingDiagnosticObserver.Create(scenario.Cluster);
        var attached = diagnostics.WaitForSubscriptionAttachedAsync(scenario.Stream.StreamId, Provider, scenario.Timeout);
        scenario.OnAdd = async context =>
        {
            if (loseResponse)
            {
                await context.Invoke();
            }

            throw new ApplicationException("Producer notification failed");
        };
        var observer = new GenericAsyncObserver<int>(Ignore, _ => Task.CompletedTask, () => Task.CompletedTask);
        await Assert.ThrowsAsync<ApplicationException>(() => scenario.Stream.SubscribeAsync(observer, token: null, filterData));
        if (loseResponse)
        {
            await attached;
        }

        var handle = Assert.Single(await scenario.Stream.GetAllSubscriptionHandles(), h => h.HandleId != initial.HandleId);
        var json = new JsonGrainStorageSerializer(scenario.Cluster.Client.ServiceProvider.GetRequiredService<OrleansJsonSerializer>());
        var persisted = json.Deserialize<StreamSubscriptionHandle<int>>(json.Serialize(handle));
        Assert.NotNull(persisted);
        await scenario.DeactivateRendezvous();
        string? recoveredFilter = null;
        scenario.OnResume = context =>
        {
            recoveredFilter = (string?)context.Request.GetArgument(3);
            return context.Invoke();
        };
        var resumed = await persisted.ResumeAsync(scenario.Receive, start);
        Assert.Equal(handle.HandleId, resumed.HandleId);
        Assert.Equal(filterData, recoveredFilter);
        Assert.Equal(resumed.HandleId, (await attached).SubscriptionId);
        Assert.Equal(0, await scenario.Read());
        await scenario.Stream.OnNextAsync(42);
        Assert.Equal(42, await scenario.Read());
        await initial.UnsubscribeAsync();
        await resumed.UnsubscribeAsync();
    }

    [Fact]
    public async Task OverlappingFailedResumesLeaveNoObserverAndAllowRetry()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        await scenario.WarmProducer();
        scenario.OnAdd = _ => throw new ApplicationException("Producer notification failed");
        await Assert.ThrowsAsync<ApplicationException>(() => scenario.Stream.SubscribeAsync(Ignore));
        var handle = await scenario.GetHandle();
        var other = await scenario.GetHandle();
        scenario.OnResume = _ => throw new NotSupportedException("Legacy producer");
        await Assert.ThrowsAsync<NotSupportedException>(() => handle.ResumeAsync(Ignore));

        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnResume = async _ =>
        {
            started.TrySetResult();
            await reject.Task.WaitAsync(scenario.Timeout);
            throw Rejection();
        };
        var first = handle.ResumeAsync(Ignore);
        await started.Task.WaitAsync(scenario.Timeout);
        var second = other.ResumeAsync(Ignore);
        reject.SetResult();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => first);
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => second);
        var consumer = Assert.IsType<StreamConsumer<int>>(Assert.IsType<StreamImpl<int>>(scenario.Stream).GetConsumerInterface());
        Assert.Equal(0, await consumer.DiagGetConsumerObserversCount());
        Assert.Equal(1, await scenario.Rendezvous.ProducerCount(scenario.Id, scenario.Timeout));

        scenario.OnResume = null;
        using var diagnostics = StreamingDiagnosticObserver.Create(scenario.Cluster);
        var attached = diagnostics.WaitForSubscriptionAttachedAsync(scenario.Stream.StreamId, Provider, scenario.Timeout);
        var resumed = await handle.ResumeAsync(scenario.Receive);
        Assert.Equal(handle.HandleId, (await attached).SubscriptionId);
        await scenario.Stream.OnNextAsync(42);
        Assert.Equal(42, await scenario.Read());
        await resumed.UnsubscribeAsync();
    }

    [Fact]
    public async Task PublicationDuringFailedResumeReachesPriorObserver()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        await scenario.Stream.SubscribeAsync(scenario.Receive);
        await scenario.Stream.OnNextAsync(42);
        Assert.Equal(42, await scenario.Read());
        await scenario.DeactivateRendezvous();
        var recovered = await scenario.GetHandle();
        var replacing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reject = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var delivering = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scenario.OnResume = async _ =>
        {
            replacing.SetResult();
            await reject.Task.WaitAsync(scenario.Timeout);
            throw Rejection();
        };
        scenario.OnDelivery = context =>
        {
            var delivery = context.Invoke();
            delivering.TrySetResult();
            return delivery;
        };

        var attempt = recovered.ResumeAsync(Ignore);
        await replacing.Task.WaitAsync(scenario.Timeout);
        await scenario.Stream.OnNextAsync(43);
        await delivering.Task.WaitAsync(scenario.Timeout);
        reject.SetResult();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => attempt);
        Assert.Equal(43, await scenario.Read());

        scenario.OnResume = null;
        var replacement = await recovered.ResumeAsync(scenario.Receive);
        await scenario.Stream.OnNextAsync(44);
        Assert.Equal(44, await scenario.Read());
        Assert.Equal(1, scenario.Handshakes);
        await replacement.UnsubscribeAsync();
    }

    [Fact]
    public async Task RejectedUnsubscribePreservesLiveProducerAndStaleHandleCannotRecreateSubscription()
    {
        await using var scenario = new Scenario();
        await scenario.Deploy();
        var active = await scenario.Stream.SubscribeAsync(scenario.Receive);
        await scenario.Stream.OnNextAsync(42);
        Assert.Equal(42, await scenario.Read());
        var stale = await scenario.GetHandle();
        scenario.OnRemove = _ => throw Rejection();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => active.UnsubscribeAsync());
        Assert.Equal(1, await scenario.Rendezvous.ProducerCount(scenario.Id, scenario.Timeout));
        scenario.OnRemove = null;
        await active.UnsubscribeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.ResumeAsync(Ignore));
        Assert.Empty(await scenario.Stream.GetAllSubscriptionHandles());
    }

    private static Task Ignore(int item, StreamSequenceToken? token) => Task.CompletedTask;

    private static OrleansMessageRejectionException Rejection()
        => (OrleansMessageRejectionException)RuntimeHelpers.GetUninitializedObject(typeof(OrleansMessageRejectionException));

    private sealed class Scenario : IAsyncDisposable
    {
        private readonly CancellationTokenSource _timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly Channel<int> _received = Channel.CreateUnbounded<int>();
        private int _handshakes;

        public Scenario()
        {
            var builder = new InProcessTestClusterBuilder(1);
            builder.ConfigureSilo((_, silo) => silo
                .AddMemoryGrainStorage("PubSubStore")
                .AddMemoryStreams<DefaultMemoryMessageBodySerializer>(Provider)
                .AddOutgoingGrainCallFilter(Invoke));
            builder.ConfigureClient(client => client.AddMemoryStreams<DefaultMemoryMessageBodySerializer>(Provider));
            Cluster = builder.Build();
        }

        public Func<IOutgoingGrainCallContext, Task>? OnRegisterProducer { get; set; }
        public Func<IOutgoingGrainCallContext, Task>? OnAdd { get; set; }
        public Func<IOutgoingGrainCallContext, Task>? OnResume { get; set; }
        public Func<IOutgoingGrainCallContext, Task>? OnDelivery { get; set; }
        public Func<IOutgoingGrainCallContext, Task>? OnHandshake { get; set; }
        public Func<IOutgoingGrainCallContext, Task>? OnRemove { get; set; }
        public InProcessTestCluster Cluster { get; }
        public CancellationToken Timeout => _timeout.Token;
        public int Handshakes => Volatile.Read(ref _handshakes);
        public QualifiedStreamId Id { get; } = new(Provider, StreamId.Create("Recovery", Guid.NewGuid()));
        public IAsyncStream<int> Stream { get; private set; } = null!;
        public IPubSubRendezvousGrain Rendezvous => Cluster.Client.GetGrain<IPubSubRendezvousGrain>(Id.ToString());

        public async Task Deploy()
        {
            await Cluster.DeployAsync(Timeout);
            _timeout.CancelAfter(TimeSpan.FromSeconds(15));
            Stream = Cluster.Client.GetStreamProvider(Provider).GetStream<int>(Id.StreamId);
        }

        public async Task WarmProducer()
        {
            using var diagnostics = StreamingDiagnosticObserver.Create(Cluster);
            var registered = diagnostics.WaitForPullingAgentStreamRegisteredAsync(Id.StreamId, Provider, Timeout);
            await Stream.OnNextAsync(0);
            await registered;
        }

        public Task DeactivateRendezvous()
            => Cluster.Client.GetGrain<IManagementGrain>(0).DeactivateGrain(Rendezvous.GetGrainId(), Timeout);
        public async Task<StreamSubscriptionHandle<int>> GetHandle() => Assert.Single(await Stream.GetAllSubscriptionHandles());
        public Task Receive(int item, StreamSequenceToken? token) => _received.Writer.WriteAsync(item, Timeout).AsTask();
        public ValueTask<int> Read() => _received.Reader.ReadAsync(Timeout);

        private Task Invoke(IOutgoingGrainCallContext context)
        {
            var method = context.Request.GetMethodName();
            if (method == nameof(IStreamConsumerExtension.GetSequenceToken))
            {
                Interlocked.Increment(ref _handshakes);
            }

            var filter = method switch
            {
                nameof(IPubSubRendezvousGrain.RegisterProducer) => OnRegisterProducer,
                nameof(IStreamProducerExtension.AddSubscriber) => OnAdd,
                nameof(IStreamProducerExtension.ResumeSubscriber) => OnResume,
                nameof(IStreamConsumerExtension.DeliverBatch) => OnDelivery,
                nameof(IStreamConsumerExtension.GetSequenceToken) => OnHandshake,
                nameof(IStreamProducerExtension.RemoveSubscriber) => OnRemove,
                _ => null
            };
            return filter is null ? context.Invoke() : filter(context);
        }

        public async ValueTask DisposeAsync()
        {
            _timeout.Cancel();
            await Cluster.DisposeAsync();
            _timeout.Dispose();
        }
    }
}
