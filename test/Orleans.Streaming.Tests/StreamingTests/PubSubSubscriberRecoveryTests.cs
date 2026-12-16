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
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResumeAfterFailedProducerNotificationRestoresDelivery(bool loseResponse)
    {
        const string provider = "Memory";
        var attempts = 0;
        var handshakes = 0;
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
                    if (Interlocked.Increment(ref attempts) == 1)
                    {
                        if (loseResponse)
                        {
                            await context.Invoke();
                        }

                        throw new ApplicationException("Producer notification failed");
                    }

                    recoveredFilter = (string?)context.Request.GetArgument(3);
                }

                await context.Invoke();
            }));
        builder.ConfigureClient(client => client.AddMemoryStreams<DefaultMemoryMessageBodySerializer>(provider));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(TestContext.Current.CancellationToken);
        using var diagnostics = StreamingDiagnosticObserver.Create(cluster);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var streamId = StreamId.Create("Recovery", Guid.NewGuid());
        var stream = cluster.Client.GetStreamProvider(provider).GetStream<int>(streamId);
        var registered = diagnostics.WaitForPullingAgentStreamRegisteredAsync(streamId, provider, timeout.Token);
        await stream.OnNextAsync(0);
        await registered;

        var attached = diagnostics.WaitForSubscriptionAttachedAsync(streamId, provider, timeout.Token);
        var observer = new GenericAsyncObserver<int>((_, _) => Task.CompletedTask, _ => Task.CompletedTask, () => Task.CompletedTask);
        await Assert.ThrowsAsync<ApplicationException>(() => stream.SubscribeAsync(observer, token: null, filterData: "even"));
        if (loseResponse)
        {
            await attached;
        }

        var id = new QualifiedStreamId(provider, streamId);
        var rendezvous = cluster.Client.GetGrain<IPubSubRendezvousGrain>(id.ToString());
        var stored = Assert.Single(await rendezvous.GetAllSubscriptions(id, cancellationToken: timeout.Token));
        Assert.Equal(1, attempts);

        var handle = Assert.Single(await stream.GetAllSubscriptionHandles());
        var received = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resumed = await handle.ResumeAsync((item, _) =>
        {
            received.TrySetResult(item);
            return Task.CompletedTask;
        });

        Assert.Equal(stored.SubscriptionId, resumed.HandleId);
        Assert.Equal("even", recoveredFilter);
        Assert.Equal(resumed.HandleId, (await attached).SubscriptionId);
        Assert.Equal(resumed.HandleId, Assert.Single(await stream.GetAllSubscriptionHandles()).HandleId);
        Assert.Equal(2, attempts);
        await stream.OnNextAsync(42);
        Assert.Equal(42, await received.Task.WaitAsync(timeout.Token));
        Assert.Equal(1, handshakes);
        await resumed.UnsubscribeAsync();
    }
}
