using System.Runtime.CompilerServices;
using System.Threading.Channels;
using Orleans.Providers;
using Orleans.Runtime;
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
    [Theory]
    [InlineData(false, "even")]
    [InlineData(false, "")]
    [InlineData(true, " ")]
    public async Task ResumeAfterFailedProducerNotificationRestoresDelivery(bool loseResponse, string filterData)
    {
        const string provider = "Memory";
        var attempts = 0;
        var handshakes = 0;
        var firstResumeStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failFirstResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failSecondResume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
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

                if (method == nameof(IStreamProducerExtension.AddSubscriber))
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
                        await failFirstResume.Task;
                    }
                    else if (attempt == 3)
                    {
                        await failSecondResume.Task;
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
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var streamId = StreamId.Create("Recovery", Guid.NewGuid());
        var stream = cluster.Client.GetStreamProvider(provider).GetStream<int>(streamId);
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
        Assert.Equal(1, attempts);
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
        var resumed = await handle.ResumeAsync(Receive, loseResponse ? null : start);
        Assert.Equal(stored.SubscriptionId, resumed.HandleId);
        Assert.Equal(filterData, recoveredFilter);
        Assert.Equal(resumed.HandleId, (await attached).SubscriptionId);
        if (!loseResponse)
        {
            Assert.Equal(0, await received.Reader.ReadAsync(timeout.Token));
        }

        await stream.OnNextAsync(42);
        Assert.Equal(42, await received.Reader.ReadAsync(timeout.Token));
        await initial.UnsubscribeAsync();
        await cluster.Client.GetGrain<IManagementGrain>(0).DeactivateGrain(rendezvous.GetGrainId(), timeout.Token);
        var recovered = Assert.Single(await stream.GetAllSubscriptionHandles());
        var stale = Assert.Single(await stream.GetAllSubscriptionHandles());
        Assert.Equal(4, attempts);
        await Assert.ThrowsAsync<OrleansMessageRejectionException>(() => recovered.ResumeAsync(observer));
        await stream.OnNextAsync(43);
        Assert.Equal(43, await received.Reader.ReadAsync(timeout.Token));

        var replacement = await recovered.ResumeAsync(Receive);
        Assert.Equal(6, attempts);
        await stream.OnNextAsync(44);
        Assert.Equal(44, await received.Reader.ReadAsync(timeout.Token));
        Assert.Equal(2, handshakes);
        await replacement.UnsubscribeAsync();
        await Assert.ThrowsAsync<InvalidOperationException>(() => stale.ResumeAsync(Receive));
        Assert.Empty(await stream.GetAllSubscriptionHandles());
    }
}
