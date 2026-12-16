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
    [Fact]
    public async Task ResumeBeforeProducerRegistrationReplyDeliversPinnedFirstItem()
    {
        const string provider = "Memory";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var recorded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handshakes = 0;
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo
            .AddMemoryGrainStorage("PubSubStore")
            .AddMemoryStreams<DefaultMemoryMessageBodySerializer>(provider)
            .AddOutgoingGrainCallFilter(async context =>
            {
                var method = context.Request.GetMethodName();
                if (method == nameof(IStreamConsumerExtension.GetSequenceToken))
                {
                    Interlocked.Increment(ref handshakes);
                }

                await context.Invoke();
                if (method == nameof(IPubSubRendezvousGrain.RegisterProducer))
                {
                    recorded.TrySetResult();
                    await release.Task.WaitAsync(timeout.Token);
                }
            }));
        builder.ConfigureClient(client => client.AddMemoryStreams<DefaultMemoryMessageBodySerializer>(provider));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(timeout.Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var streamId = StreamId.Create("Recovery", Guid.NewGuid());
        var stream = cluster.Client.GetStreamProvider(provider).GetStream<int>(streamId);
        await stream.SubscribeAsync((_, _) => Task.CompletedTask);
        var id = new QualifiedStreamId(provider, streamId);
        var rendezvous = cluster.Client.GetGrain<IPubSubRendezvousGrain>(id.ToString());
        await cluster.Client.GetGrain<IManagementGrain>(0).DeactivateGrain(rendezvous.GetGrainId(), timeout.Token);
        var handle = Assert.Single(await stream.GetAllSubscriptionHandles());
        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);

        await stream.OnNextAsync(42);
        await recorded.Task.WaitAsync(timeout.Token);
        var resumed = await handle.ResumeAsync((item, _) =>
        {
            received.TrySetResult(item);
            return Task.CompletedTask;
        }).WaitAsync(timeout.Token);
        Assert.Equal(0, handshakes);
        release.SetResult();
        Assert.Equal(42, await received.Task.WaitAsync(timeout.Token));
        Assert.Equal(1, handshakes);
        await resumed.UnsubscribeAsync();
    }

    [Theory]
    [InlineData(false, "even")]
    [InlineData(false, "")]
    [InlineData(true, " ")]
    public async Task ResumeAfterFailedProducerNotificationRestoresDelivery(bool loseResponse, string filterData)
    {
        const string provider = "Memory";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var attempts = 0;
        var handshakes = 0;
        var rejectRemoval = false;
        var legacyProducer = false;
        var firstResumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirstResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failSecondResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var replacementStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rejectReplacement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var deliveryStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        string? recoveredFilter = null;
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo
            .AddMemoryGrainStorage("PubSubStore")
            .AddMemoryStreams<DefaultMemoryMessageBodySerializer>(provider)
            .AddOutgoingGrainCallFilter(async context =>
            {
                var method = context.Request.GetMethodName();
                if (method == nameof(IStreamConsumerExtension.GetSequenceToken))
                {
                    Interlocked.Increment(ref handshakes);
                }

                if (method == nameof(IStreamConsumerExtension.DeliverBatch) && replacementStarted.Task.IsCompleted)
                {
                    var delivery = context.Invoke();
                    deliveryStarted.TrySetResult();
                    await delivery;
                    return;
                }

                if (method == nameof(IStreamProducerExtension.RemoveSubscriber) && rejectRemoval)
                {
                    throw (OrleansMessageRejectionException)RuntimeHelpers.GetUninitializedObject(typeof(OrleansMessageRejectionException));
                }

                if (method == nameof(IStreamProducerExtension.ResumeSubscriber) && legacyProducer)
                {
                    throw new NotSupportedException("The producer only implements AddSubscriber and RemoveSubscriber.");
                }

                if (method is nameof(IStreamProducerExtension.AddSubscriber) or nameof(IStreamProducerExtension.ResumeSubscriber))
                {
                    var attempt = Interlocked.Increment(ref attempts);
                    if (attempt == 1)
                    {
                        if (loseResponse)
                        {
                            await context.Invoke();
                        }

                        throw new ApplicationException("Producer notification failed");
                    }

                    if (attempt == 2)
                    {
                        firstResumeStarted.SetResult();
                        await failFirstResume.Task.WaitAsync(timeout.Token);
                    }
                    else if (attempt == 3)
                    {
                        await failSecondResume.Task.WaitAsync(timeout.Token);
                    }
                    else if (attempt == 5)
                    {
                        replacementStarted.SetResult();
                        await rejectReplacement.Task.WaitAsync(timeout.Token);
                    }

                    if (attempt is 2 or 3 or 5)
                    {
                        throw (OrleansMessageRejectionException)RuntimeHelpers.GetUninitializedObject(typeof(OrleansMessageRejectionException));
                    }

                    recoveredFilter = (string?)context.Request.GetArgument(3);
                }

                await context.Invoke();
            }));
        builder.ConfigureClient(client => client.AddMemoryStreams<DefaultMemoryMessageBodySerializer>(provider));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var streamId = StreamId.Create("Recovery", Guid.NewGuid());
        var stream = cluster.Client.GetStreamProvider(provider).GetStream<int>(streamId);
        // Keep the pulling agent active and capture a token which predates the failed subscription.
        var retained = new TaskCompletionSource<StreamSequenceToken?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var initial = await stream.SubscribeAsync((_, token) =>
        {
            retained.TrySetResult(token);
            return Task.CompletedTask;
        });
        await stream.OnNextAsync(0);
        var start = await retained.Task.WaitAsync(timeout.Token);
        Assert.NotNull(start);

        using var diagnostics = StreamingDiagnosticObserver.Create(cluster);
        var attached = diagnostics.WaitForSubscriptionAttachedAsync(streamId, provider, timeout.Token);
        var observer = new GenericAsyncObserver<int>((_, _) => Task.CompletedTask, _ => Task.CompletedTask, () => Task.CompletedTask);
        await Assert.ThrowsAsync<ApplicationException>(() => stream.SubscribeAsync(observer, token: null, filterData));
        if (loseResponse)
        {
            await attached;
        }

        var id = new QualifiedStreamId(provider, streamId);
        var rendezvous = cluster.Client.GetGrain<IPubSubRendezvousGrain>(id.ToString());
        var stored = Assert.Single(await rendezvous.GetAllSubscriptions(id, cancellationToken: timeout.Token), s => s.SubscriptionId != initial.HandleId);
        var handle = Assert.Single(await stream.GetAllSubscriptionHandles(), h => h.HandleId != initial.HandleId);
        var otherHandle = Assert.Single(await stream.GetAllSubscriptionHandles(), h => h.HandleId != initial.HandleId);
        var json = new JsonGrainStorageSerializer(cluster.Client.ServiceProvider.GetRequiredService<OrleansJsonSerializer>());
        var persisted = json.Deserialize<StreamSubscriptionHandle<int>>(json.Serialize(handle));
        Assert.NotNull(persisted);
        var management = cluster.Client.GetGrain<IManagementGrain>(0);
        await management.DeactivateGrain(rendezvous.GetGrainId(), timeout.Token);
        var recovery = rendezvous.AsReference<IPubSubSubscriptionRecovery>();
        var subscriptionId = GuidId.GetGuidId(stored.SubscriptionId);
        await Assert.ThrowsAsync<InvalidOperationException>(() => recovery.ResumeConsumer(subscriptionId, default, hasResumeToken: false, timeout.Token));
        legacyProducer = true;
        await Assert.ThrowsAsync<NotSupportedException>(() => handle.ResumeAsync(observer));
        legacyProducer = false;
        Assert.Equal(1, attempts);
        // Both handles target the same slot. The second rollback must not restore the failed first attempt.
        var first = handle.ResumeAsync(observer);
        await firstResumeStarted.Task.WaitAsync(timeout.Token);
        var second = otherHandle.ResumeAsync(observer);
        failFirstResume.SetResult();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => first);
        failSecondResume.SetResult();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => second);
        var consumer = Assert.IsType<StreamConsumer<int>>(Assert.IsType<StreamImpl<int>>(stream).GetConsumerInterface());
        Assert.Equal(1, await consumer.DiagGetConsumerObserversCount());
        Assert.Equal(1, await rendezvous.ProducerCount(id, timeout.Token));

        var received = Channel.CreateUnbounded<int>();
        Task Receive(int item, StreamSequenceToken? token) => received.Writer.WriteAsync(item, timeout.Token).AsTask();
        var resumed = await persisted.ResumeAsync(Receive, start);
        Assert.Equal(stored.SubscriptionId, resumed.HandleId);
        Assert.Equal(filterData, recoveredFilter);
        Assert.Equal(resumed.HandleId, (await attached).SubscriptionId);
        Assert.Equal(0, await received.Reader.ReadAsync(timeout.Token));
        await recovery.ResumeConsumer(subscriptionId, stored.GrainId, hasResumeToken: false, timeout.Token);
        Assert.Equal(4, attempts);

        await stream.OnNextAsync(42);
        Assert.Equal(42, await received.Reader.ReadAsync(timeout.Token));
        var initialId = GuidId.GetGuidId(initial.HandleId);
        await rendezvous.FaultSubscription(initialId, timeout.Token);
        await Assert.ThrowsAsync<FaultedSubscriptionException>(() => recovery.ResumeConsumer(initialId, stored.GrainId, hasResumeToken: false, timeout.Token));
        await initial.UnsubscribeAsync();
        await management.DeactivateGrain(rendezvous.GetGrainId(), timeout.Token);
        var recovered = Assert.Single(await stream.GetAllSubscriptionHandles());
        var stale = Assert.Single(await stream.GetAllSubscriptionHandles());
        Assert.Equal(4, attempts);
        var replacing = recovered.ResumeAsync(observer);
        await replacementStarted.Task.WaitAsync(timeout.Token);
        await stream.OnNextAsync(43);
        await deliveryStarted.Task.WaitAsync(timeout.Token);
        rejectReplacement.SetResult();
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => replacing);
        Assert.Equal(43, await received.Reader.ReadAsync(timeout.Token));

        var replacement = await recovered.ResumeAsync(Receive);
        Assert.Equal(6, attempts);
        await stream.OnNextAsync(44);
        Assert.Equal(44, await received.Reader.ReadAsync(timeout.Token));
        Assert.Equal(loseResponse ? 3 : 2, handshakes);
        rejectRemoval = true;
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => replacement.UnsubscribeAsync());
        Assert.Equal(1, await rendezvous.ProducerCount(id, timeout.Token));
        rejectRemoval = false;
        await replacement.UnsubscribeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.ResumeAsync(Receive));
        Assert.Empty(await stream.GetAllSubscriptionHandles());
    }
}
