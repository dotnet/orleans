using Microsoft.Extensions.DependencyInjection;
using NSubstitute;
using Orleans.Configuration;
using Orleans.Metadata;
using Orleans.Providers;
using Orleans.Runtime;
using Orleans.Streams;
using TestExtensions;
using Xunit;

namespace UnitTests.StreamingTests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestCategory("BVT")]
public sealed class GrainStreamQueueCheckpointerTests : StreamQueueCheckpointerTests
{
    protected override OffsetRegressionPolicy RegressionPolicy
        => OffsetRegressionPolicy.PersistLatestUpdate;

    protected override Task<IStreamQueueCheckpointer<string>> CreateCheckpointer(
        ControllableCheckpointStore store)
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<string>(store.Load()));
        grain.Update(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<string>(store.Write(call.ArgAt<string>(0))));
        return Task.FromResult<IStreamQueueCheckpointer<string>>(
            new GrainStreamQueueCheckpointer(grain));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Constructor_WhenPersistIntervalIsNotPositive_Throws(long ticks)
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        var options = new GrainStreamQueueCheckpointerOptions
        {
            PersistInterval = TimeSpan.FromTicks(ticks),
        };

        var exception = Assert.Throws<ArgumentOutOfRangeException>(
            () => new GrainStreamQueueCheckpointer(grain, options));

        Assert.Equal("options", exception.ParamName);
        Assert.Equal(options.PersistInterval, exception.ActualValue);
    }

    [Fact]
    public async Task Update_WhenOffsetIsNull_ThrowsWithoutWriting()
    {
        var store = new ControllableCheckpointStore("10");
        var checkpointer = await CreateCheckpointer(store);
        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        Assert.Throws<ArgumentNullException>(
            () => checkpointer.Update(null!, DateTime.UtcNow, CancellationToken.None));

        Assert.Empty(store.WriteAttempts);
        Assert.Equal("10", store.PersistedCheckpoint);
    }

    [Fact]
    public void StateHasOrleansSerializerMetadata()
    {
        Assert.NotNull(typeof(StreamCheckpointerGrainState).GetCustomAttributes(typeof(GenerateSerializerAttribute), inherit: false).SingleOrDefault());
        var checkpoint = typeof(StreamCheckpointerGrainState).GetProperty(nameof(StreamCheckpointerGrainState.Checkpoint));
        Assert.NotNull(checkpoint?.GetCustomAttributes(typeof(IdAttribute), inherit: false).SingleOrDefault());
    }

    [Fact]
    public void ConfiguredGrainInterface_UsesConfiguredGrainType()
    {
        var attribute = Assert.IsType<DefaultGrainTypeAttribute>(
            Assert.Single(typeof(IConfiguredStreamCheckpointerGrain).GetCustomAttributes(
                typeof(DefaultGrainTypeAttribute),
                inherit: false)));
        var properties = new Dictionary<string, string>();

        ((IGrainInterfacePropertiesProviderAttribute)attribute).Populate(
            null!,
            typeof(IConfiguredStreamCheckpointerGrain),
            properties);

        Assert.Equal(
            "stream.checkpoint.configured",
            properties[WellKnownGrainInterfaceProperties.DefaultGrainType]);
    }

    [Fact]
    public async Task FlushAsync_ForwardsCancellationTokenToGrainWrite()
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("10"));
        grain.Update(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(call.ArgAt<string>(0)));
        var checkpointer = new GrainStreamQueueCheckpointer(grain);
        await checkpointer.Load(CancellationToken.None);
        var utcNow = DateTime.UtcNow;
        checkpointer.Update("20", utcNow, CancellationToken.None);
        checkpointer.Update("30", utcNow, CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        await checkpointer.FlushAsync(cancellation.Token);

        await grain.Received(1).Update("20", "10", CancellationToken.None);
        await grain.Received(1).Update("30", "20", cancellation.Token);
    }

    [Fact]
    public async Task Update_ForwardsCancellationTokenToGrainWrite()
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("10"));
        grain.Update(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => ValueTask.FromResult(call.ArgAt<string>(0)));
        var checkpointer = new GrainStreamQueueCheckpointer(grain);
        await checkpointer.Load(CancellationToken.None);
        using var cancellation = new CancellationTokenSource();

        checkpointer.Update("20", DateTime.UtcNow, cancellation.Token);
        await checkpointer.FlushAsync(CancellationToken.None);

        await grain.Received(1).Update("20", "10", cancellation.Token);
    }

    [Fact]
    public async Task FlushAsync_RetriesSaveCanceledByUpdateToken()
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("10"));
        using var updateCancellation = new CancellationTokenSource();
        using var flushCancellation = new CancellationTokenSource();
        var writeStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var firstWrite = new TaskCompletionSource<string>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = updateCancellation.Token.Register(
            () => firstWrite.TrySetCanceled(updateCancellation.Token));
        grain.Update("20", "10", updateCancellation.Token)
            .Returns(_ =>
            {
                writeStarted.SetResult();
                return new ValueTask<string>(firstWrite.Task);
            });
        grain.Update("20", "10", flushCancellation.Token).Returns(ValueTask.FromResult("20"));
        var checkpointer = new GrainStreamQueueCheckpointer(grain);
        await checkpointer.Load(CancellationToken.None);
        checkpointer.Update("20", DateTime.UtcNow, updateCancellation.Token);
        await writeStarted.Task;

        updateCancellation.Cancel();
        await checkpointer.FlushAsync(flushCancellation.Token);

        await grain.Received(1).Update("20", "10", updateCancellation.Token);
        await grain.Received(1).Update("20", "10", flushCancellation.Token);
    }

    [Fact]
    public async Task Load_ForwardsCancellationTokenToGrain()
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("10"));
        var checkpointer = new GrainStreamQueueCheckpointer(grain);
        using var cancellation = new CancellationTokenSource();

        Assert.Equal("10", await checkpointer.Load(cancellation.Token));

        _ = await grain.Received(1).Load(cancellation.Token);
    }

    [Fact]
    public async Task GrainMethods_WhenCanceled_DoNotReadOrWriteState()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "10" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => grain.Load(cancellation.Token).AsTask());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => grain.Update("20", "10", cancellation.Token).AsTask());

        Assert.Equal("10", state.Checkpoint);
        await storage.DidNotReceive().WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GrainUpdate_ForwardsCancellationTokenToStorage()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "10" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        using var cancellation = new CancellationTokenSource();

        var checkpoint = await grain.Update("20", "10", cancellation.Token);

        Assert.Equal("20", checkpoint);
        Assert.Equal("20", state.Checkpoint);
        await storage.Received(1).WriteStateAsync(cancellation.Token);
    }

    [Fact]
    public async Task GrainUpdate_WhenExpectedCheckpointIsStale_DoesNotWrite()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "20" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);

        var checkpoint = await grain.Update("30", "10", CancellationToken.None);

        Assert.Equal("20", checkpoint);
        Assert.Equal("20", state.Checkpoint);
        await storage.DidNotReceive().WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task GrainUpdate_WhenStorageWriteFails_RestoresPreviousCheckpoint()
    {
        var expected = new InvalidOperationException("checkpoint write failed");
        var state = new StreamCheckpointerGrainState { Checkpoint = "10" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        storage.WriteStateAsync(Arg.Any<CancellationToken>()).Returns(Task.FromException(expected));
        var grain = CreateGrain(storage);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => grain.Update("20", "10", CancellationToken.None).AsTask());

        Assert.Same(expected, actual);
        Assert.Equal("10", state.Checkpoint);
    }

    [Fact]
    public async Task OrderedCheckpointers_WhenOneIsStale_DoNotRegressPersistedCheckpoint()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "20" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var options = new GrainStreamQueueCheckpointerOptions
        {
            CheckpointComparer = StreamCheckpointComparers.Numeric,
        };
        var first = new GrainStreamQueueCheckpointer(grain, options);
        var second = new GrainStreamQueueCheckpointer(grain, options);
        await first.Load(CancellationToken.None);
        await second.Load(CancellationToken.None);

        first.Update("40", DateTime.UtcNow, CancellationToken.None);
        await first.FlushAsync(CancellationToken.None);
        second.Update("30", DateTime.UtcNow, CancellationToken.None);
        await second.FlushAsync(CancellationToken.None);

        Assert.Equal("40", state.Checkpoint);
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task CheckpointersWithoutComparer_WhenOneIsStale_DoNotOverwritePersistedCheckpoint()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "20" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var first = new GrainStreamQueueCheckpointer(grain);
        var second = new GrainStreamQueueCheckpointer(grain);
        await first.Load(CancellationToken.None);
        await second.Load(CancellationToken.None);

        first.Update("opaque-40", DateTime.UtcNow, CancellationToken.None);
        await first.FlushAsync(CancellationToken.None);
        second.Update("opaque-30", DateTime.UtcNow, CancellationToken.None);
        await second.FlushAsync(CancellationToken.None);

        Assert.Equal("opaque-40", state.Checkpoint);
        Assert.Equal("opaque-40", await second.Load(CancellationToken.None));
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FlushAsync_WhenRetryFails_PropagatesFailure()
    {
        var expected = new InvalidOperationException("checkpoint write failed");
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult("10"));
        grain.Update(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(ValueTask.FromException<string>(expected));
        var checkpointer = new GrainStreamQueueCheckpointer(grain);
        await checkpointer.Load(CancellationToken.None);
        checkpointer.Update("20", DateTime.UtcNow, CancellationToken.None);

        var actual = await Assert.ThrowsAsync<InvalidOperationException>(
            () => checkpointer.FlushAsync(CancellationToken.None));

        Assert.Same(expected, actual);
        await grain.Received(2).Update("20", "10", Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Factory_UsesProviderSpecificServiceId()
    {
        const string providerName = "provider";
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(string.Empty));
        var clusterClient = Substitute.For<IClusterClient>();
        clusterClient.GetGrain<IStreamCheckpointerGrain>(Arg.Any<string>()).Returns(grain);
        using var services = new ServiceCollection()
            .AddOptions()
            .Configure<ClusterOptions>(options => options.ServiceId = "global-service")
            .AddOptions<GrainStreamQueueCheckpointerOptions>(providerName)
            .Services
            .AddSingleton(clusterClient)
            .AddKeyedSingleton(
                providerName,
                new ClusterOptions { ServiceId = "provider-service" })
            .BuildServiceProvider();

        var factory = GrainStreamQueueCheckpointerFactory.CreateFactory(services, providerName);
        _ = await factory.Create("partition", CancellationToken.None);

        _ = clusterClient.Received(1).GetGrain<IStreamCheckpointerGrain>(
            GrainStreamQueueCheckpointer.GetGrainKey(
                providerName,
                "provider-service",
                "partition",
                ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME));
    }

    [Theory]
    [InlineData("provider_one", "service", "partition", "provider", "one_service", "partition")]
    [InlineData("provider", "one_service", "partition", "provider", "one", "service_partition")]
    public void GrainKey_IncludesServiceProviderAndPartitionWithoutAmbiguity(
        string firstProvider,
        string firstService,
        string firstPartition,
        string secondProvider,
        string secondService,
        string secondPartition)
    {
        var first = GrainStreamQueueCheckpointer.GetGrainKey(
            firstProvider,
            firstService,
            firstPartition,
            ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME);
        var second = GrainStreamQueueCheckpointer.GetGrainKey(
            secondProvider,
            secondService,
            secondPartition,
            ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME);

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void GrainKey_UsesStorageCompatibleSeparator()
    {
        var key = GrainStreamQueueCheckpointer.GetGrainKey(
            "event-hubs",
            "my-service",
            "0",
            ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME);

        Assert.Equal("10-my-service10-event-hubs1-0", key);
    }

    [Fact]
    public async Task Create_DefaultStorageWithReservedPrefix_UsesDefaultGrainType()
    {
        const string providerName = "__orleans_storage_provider__:QQ==:provider";
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>()).Returns(ValueTask.FromResult(string.Empty));
        var clusterClient = Substitute.For<IClusterClient>();
        clusterClient
            .GetGrain<IStreamCheckpointerGrain>(Arg.Any<string>())
            .Returns(grain);
        using var cancellation = new CancellationTokenSource();

        _ = await GrainStreamQueueCheckpointer.Create(
            providerName,
            "partition",
            "service",
            clusterClient,
            new GrainStreamQueueCheckpointerOptions(),
            cancellation.Token);

        _ = clusterClient.Received(1).GetGrain<IStreamCheckpointerGrain>(
            GrainStreamQueueCheckpointer.GetGrainKey(
                providerName,
                "service",
                "partition",
                ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME));
        _ = await grain.Received(1).Load(cancellation.Token);
    }

    [Fact]
    public void CustomStorageProvider_IsSelectedFromGrainKey()
    {
        const string storageProviderName = "CheckpointStore";
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        var context = Substitute.For<IGrainContext>();
        context.GrainId.Returns(GrainId.Create(
            "stream.checkpoint.configured",
            GrainStreamQueueCheckpointer.GetGrainKey(
                "provider",
                "service",
                "partition",
                storageProviderName)));
        var persistentStateFactory = Substitute.For<IPersistentStateFactory>();
        IPersistentStateConfiguration? configuration = null;
        persistentStateFactory
            .Create<StreamCheckpointerGrainState>(
                context,
                Arg.Any<IPersistentStateConfiguration>())
            .Returns(call =>
            {
                configuration = call.ArgAt<IPersistentStateConfiguration>(1);
                return storage;
            });

        _ = new ConfiguredStreamCheckpointGrain(context, persistentStateFactory);

        Assert.NotNull(configuration);
        Assert.Equal("chk", configuration.StateName);
        Assert.Equal(storageProviderName, configuration.StorageName);
    }

    private static StreamCheckpointGrain CreateGrain(
        IPersistentState<StreamCheckpointerGrainState> storage)
        => new(storage);

    [Fact]
    public async Task CustomLegacyGrain_WithoutWatermarkInterface_LoadsAndCheckpoints()
    {
        var builder = new Orleans.TestingHost.TestClusterBuilder(1);
        await using var cluster = builder.Build();
        await cluster.DeployAsync(TestContext.Current.CancellationToken);

        var grain = cluster.GrainFactory.GetGrain<IStreamCheckpointerGrain>(
            GrainId.Create("test.legacy.checkpointer", "partition-0"));
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("initial", await checkpointer.Load(CancellationToken.None));

        var now = DateTime.UtcNow;
        checkpointer.Update("2:0:100", sequenceNumber: 42, now, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal("2:0:100", await grain.Load(CancellationToken.None));
        Assert.Equal("2:0:100", await checkpointer.Load(CancellationToken.None));
    }

    [Fact]
    public async Task CustomLegacyGrain_PreservesLocalSequenceNumberAcrossSuccessiveUpdatesAndReconcilesConflicts()
    {
        var grain = new WatermarkThrowingLegacyGrain("10");
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        var now = DateTime.UtcNow;
        checkpointer.Update("2:0:100", sequenceNumber: 42, now, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("2:0:100", await grain.Load(CancellationToken.None));

        // Older sequence number must be rejected using preserved local sequence number.
        checkpointer.Update("1:0:50", sequenceNumber: 10, now.AddMinutes(2), CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("2:0:100", await grain.Load(CancellationToken.None));
        Assert.Equal(1, grain.LegacyUpdateCalls);

        // Concurrent writer advances numeric checkpoint on legacy grain -> conflict reconciles cleanly.
        Assert.Equal("300", await grain.Update("300", "2:0:100", CancellationToken.None));
        checkpointer.Update("200", sequenceNumber: 50, now.AddMinutes(4), CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("300", await grain.Load(CancellationToken.None));
    }

    [Fact]
    public async Task WatermarkUnsupported_CachesFallbackAfterFirstFailure()
    {
        var grain = new WatermarkThrowingLegacyGrain("10");

        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        checkpointer.Update("2:0:100", sequenceNumber: 42, DateTime.UtcNow, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal(1, grain.WatermarkLoadCalls);
        Assert.Equal(0, grain.WatermarkUpdateCalls);
        Assert.Equal(1, grain.LegacyLoadCalls);
        Assert.Equal(1, grain.LegacyUpdateCalls);
        Assert.Equal("2:0:100", await checkpointer.Load(CancellationToken.None));
        Assert.Equal(1, grain.WatermarkLoadCalls);
        Assert.Equal(2, grain.LegacyLoadCalls);
    }

    [Fact]
    public async Task TransientStorageOrleansException_PropagatesWithoutLegacyFallback()
    {
        var storageFailure = new OrleansException("Transient storage write failure");
        var grain = new TransientStorageErrorGrain("10", storageFailure);
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        checkpointer.Update("2:0:100", sequenceNumber: 42, DateTime.UtcNow, CancellationToken.None);

        var actual = await Assert.ThrowsAsync<OrleansException>(
            () => checkpointer.FlushAsync(CancellationToken.None));

        Assert.Same(storageFailure, actual);
        Assert.Equal(0, grain.LegacyUpdateCalls);
        Assert.Equal(2, grain.WatermarkUpdateCalls);
    }

    [Fact]
    public async Task Update_SameOffset_EnrichesAndPersistsWatermarkMetadata()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "10" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        var t0 = DateTime.UtcNow;
        checkpointer.Update("20", t0, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("20", state.Checkpoint);
        Assert.Null(state.SequenceNumber);

        checkpointer.Update("20", sequenceNumber: 42, t0.AddSeconds(5), CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal("20", state.Checkpoint);
        Assert.Equal(42, state.SequenceNumber);
        await storage.Received(2).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task TwoWriters_AfterSameOffsetEnrichment_StaleWriterDoesNotOverwriteHigherSequenceNumber()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "20", SequenceNumber = null };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var options = new GrainStreamQueueCheckpointerOptions
        {
            CheckpointComparer = StreamCheckpointComparers.Numeric,
            PersistInterval = TimeSpan.FromMinutes(1),
        };

        var writer1 = new GrainStreamQueueCheckpointer(grain, options);
        var writer2 = new GrainStreamQueueCheckpointer(grain, options);
        Assert.Equal("20", await writer1.Load(CancellationToken.None));
        Assert.Equal("20", await writer2.Load(CancellationToken.None));

        var now = DateTime.UtcNow;
        writer1.Update("20", sequenceNumber: 42, now, CancellationToken.None);
        await writer1.FlushAsync(CancellationToken.None);
        Assert.Equal("20", state.Checkpoint);
        Assert.Equal(42, state.SequenceNumber);

        // Stale writer2 tries to advance to ("30", 30) with expected ("20", null).
        // Must be rejected because persisted state is now ("20", 42) with higher SequenceNumber.
        writer2.Update("30", sequenceNumber: 30, now, CancellationToken.None);
        await writer2.FlushAsync(CancellationToken.None);

        Assert.Equal("20", state.Checkpoint);
        Assert.Equal(42, state.SequenceNumber);
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task OlderSiloTypeLoadException_FallsBackToLegacyCheckpointing()
    {
        var grain = new OlderSiloTypeLoadLegacyGrain("10");
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("10", await checkpointer.Load(CancellationToken.None));

        checkpointer.Update("2:0:100", sequenceNumber: 42, DateTime.UtcNow, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal(1, grain.WatermarkLoadCalls);
        Assert.Equal(0, grain.WatermarkUpdateCalls);
        Assert.Equal(1, grain.LegacyLoadCalls);
        Assert.Equal(1, grain.LegacyUpdateCalls);
        Assert.Equal("2:0:100", await checkpointer.Load(CancellationToken.None));
        Assert.Equal(1, grain.WatermarkLoadCalls);
    }

    [Fact]
    public async Task UnwatermarkedCompoundOffset_RoundTripsAndAdvancesWithSequenceNumber()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "1:0:50", SequenceNumber = null };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("1:0:50", await checkpointer.Load(CancellationToken.None));

        checkpointer.Update("2:0:100", sequenceNumber: 60, DateTime.UtcNow, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal("2:0:100", state.Checkpoint);
        Assert.Equal(60, state.SequenceNumber);
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task LegacyGrainUpdate_AgainstWatermarkedState_SucceedsAndClearsMetadataOnOffsetChange()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "20", SequenceNumber = 42 };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        IStreamCheckpointerGrain grain = CreateGrain(storage);

        Assert.Equal("20", await grain.Update("30", "10", CancellationToken.None));
        Assert.Equal("20", state.Checkpoint);
        Assert.Equal(42, state.SequenceNumber);

        Assert.Equal("30", await grain.Update("30", "20", CancellationToken.None));
        Assert.Equal("30", state.Checkpoint);
        Assert.Null(state.SequenceNumber);
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NumericComparer_NegativeOneIsNotSentinelForNonEventHubProviders()
    {
        var state = new StreamCheckpointerGrainState { Checkpoint = "-2" };
        var storage = Substitute.For<IPersistentState<StreamCheckpointerGrainState>>();
        storage.State.Returns(state);
        var grain = CreateGrain(storage);
        var checkpointer = new GrainStreamQueueCheckpointer(
            grain,
            new GrainStreamQueueCheckpointerOptions
            {
                CheckpointComparer = StreamCheckpointComparers.Numeric,
                PersistInterval = TimeSpan.FromMinutes(1),
            });

        Assert.Equal("-2", await checkpointer.Load(CancellationToken.None));

        var now = DateTime.UtcNow;
        checkpointer.Update("-1", now, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("-1", state.Checkpoint);

        checkpointer.Update("-2", now.AddMinutes(2), CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);
        Assert.Equal("-1", state.Checkpoint);
        await storage.Received(1).WriteStateAsync(Arg.Any<CancellationToken>());
    }

    private sealed class OlderSiloTypeLoadLegacyGrain(string initialCheckpoint)
        : IStreamCheckpointerGrain, IWatermarkStreamCheckpointerGrain
    {
        private string _checkpoint = initialCheckpoint;
        public int WatermarkLoadCalls { get; private set; }
        public int WatermarkUpdateCalls { get; private set; }
        public int LegacyLoadCalls { get; private set; }
        public int LegacyUpdateCalls { get; private set; }

        public ValueTask<string> Load(CancellationToken cancellationToken)
        {
            LegacyLoadCalls++;
            return ValueTask.FromResult(_checkpoint);
        }

        public ValueTask<string> Update(string offset, string expectedCheckpoint, CancellationToken cancellationToken)
        {
            LegacyUpdateCalls++;
            if (string.Equals(_checkpoint, expectedCheckpoint, StringComparison.Ordinal))
            {
                _checkpoint = offset;
            }

            return ValueTask.FromResult(_checkpoint);
        }

        public ValueTask<StreamCheckpointWatermark> LoadWithWatermark(CancellationToken cancellationToken)
        {
            WatermarkLoadCalls++;
            return ValueTask.FromException<StreamCheckpointWatermark>(
                new TypeLoadException("Could not load type 'Orleans.Streams.StreamCheckpointWatermark'"));
        }

        public ValueTask<StreamCheckpointWatermark> UpdateWithWatermark(
            string offset,
            long? sequenceNumber,
            string expectedCheckpoint,
            long? expectedSequenceNumber,
            CancellationToken cancellationToken)
        {
            WatermarkUpdateCalls++;
            return ValueTask.FromException<StreamCheckpointWatermark>(
                new TypeLoadException("Could not load type 'Orleans.Streams.StreamCheckpointWatermark'"));
        }
    }

    private sealed class TransientStorageErrorGrain(string initialCheckpoint, OrleansException failure)
        : IStreamCheckpointerGrain, IWatermarkStreamCheckpointerGrain
    {
        public int LegacyUpdateCalls { get; private set; }
        public int WatermarkUpdateCalls { get; private set; }

        public ValueTask<string> Load(CancellationToken cancellationToken)
            => ValueTask.FromResult(initialCheckpoint);

        public ValueTask<string> Update(string offset, string expectedCheckpoint, CancellationToken cancellationToken)
        {
            LegacyUpdateCalls++;
            return ValueTask.FromResult(offset);
        }

        public ValueTask<StreamCheckpointWatermark> LoadWithWatermark(CancellationToken cancellationToken)
            => ValueTask.FromResult(new StreamCheckpointWatermark(initialCheckpoint, null));

        public ValueTask<StreamCheckpointWatermark> UpdateWithWatermark(
            string offset,
            long? sequenceNumber,
            string expectedCheckpoint,
            long? expectedSequenceNumber,
            CancellationToken cancellationToken)
        {
            WatermarkUpdateCalls++;
            return ValueTask.FromException<StreamCheckpointWatermark>(failure);
        }
    }

    private sealed class WatermarkThrowingLegacyGrain(string initialCheckpoint)
        : IStreamCheckpointerGrain, IWatermarkStreamCheckpointerGrain
    {
        private string _checkpoint = initialCheckpoint;
        public int WatermarkLoadCalls { get; private set; }
        public int WatermarkUpdateCalls { get; private set; }
        public int LegacyLoadCalls { get; private set; }
        public int LegacyUpdateCalls { get; private set; }

        public ValueTask<string> Load(CancellationToken cancellationToken)
        {
            LegacyLoadCalls++;
            return ValueTask.FromResult(_checkpoint);
        }

        public ValueTask<string> Update(string offset, string expectedCheckpoint, CancellationToken cancellationToken)
        {
            LegacyUpdateCalls++;
            if (string.Equals(_checkpoint, expectedCheckpoint, StringComparison.Ordinal))
            {
                _checkpoint = offset;
            }

            return ValueTask.FromResult(_checkpoint);
        }

        public ValueTask<StreamCheckpointWatermark> LoadWithWatermark(CancellationToken cancellationToken)
        {
            WatermarkLoadCalls++;
            return ValueTask.FromException<StreamCheckpointWatermark>(
                new InvalidOperationException("does not implement interface"));
        }

        public ValueTask<StreamCheckpointWatermark> UpdateWithWatermark(
            string offset,
            long? sequenceNumber,
            string expectedCheckpoint,
            long? expectedSequenceNumber,
            CancellationToken cancellationToken)
        {
            WatermarkUpdateCalls++;
            return ValueTask.FromException<StreamCheckpointWatermark>(
                new InvalidOperationException("does not implement interface"));
        }
    }

    [GrainType("test.legacy.checkpointer")]
    public sealed class LegacyOnlyStreamCheckpointerGrain : Grain, IStreamCheckpointerGrain
    {
        private string _checkpoint = "initial";

        public ValueTask<string> Load(CancellationToken cancellationToken)
            => ValueTask.FromResult(_checkpoint);

        public ValueTask<string> Update(string offset, string expectedCheckpoint, CancellationToken cancellationToken)
        {
            if (string.Equals(_checkpoint, expectedCheckpoint, StringComparison.Ordinal))
            {
                _checkpoint = offset;
            }

            return ValueTask.FromResult(_checkpoint);
        }
    }

}

[TestSuite("BVT")]
[TestProvider("None")]
[TestCategory("BVT")]
public sealed class OrderedGrainStreamQueueCheckpointerTests : StreamQueueCheckpointerTests
{
    private static readonly DateTime TestTimeUtc = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    protected override OffsetRegressionPolicy RegressionPolicy
        => OffsetRegressionPolicy.Ignore;

    protected override TimeSpan PersistInterval => TimeSpan.FromSeconds(5);

    protected override string EquivalentCheckpoint => "020";

    protected override Task<IStreamQueueCheckpointer<string>> CreateCheckpointer(
        ControllableCheckpointStore store)
    {
        var grain = Substitute.For<IStreamCheckpointerGrain>();
        grain.Load(Arg.Any<CancellationToken>())
            .Returns(_ => new ValueTask<string>(store.Load()));
        grain.Update(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call => new ValueTask<string>(store.Write(call.ArgAt<string>(0))));
        return Task.FromResult<IStreamQueueCheckpointer<string>>(
            new GrainStreamQueueCheckpointer(
                grain,
                new GrainStreamQueueCheckpointerOptions
                {
                    CheckpointComparer = StreamCheckpointComparers.Numeric,
                    PersistInterval = PersistInterval,
                }));
    }

    [Fact]
    public async Task Update_WithArbitrarySizeNumericOffsets_PersistsOnlyAdvance()
    {
        const string initial = "99999999999999999999999999999999999999999999999999";
        const string regressed = "88888888888888888888888888888888888888888888888888";
        const string advanced = "100000000000000000000000000000000000000000000000000";
        var store = new ControllableCheckpointStore(initial);
        var checkpointer = await CreateCheckpointer(store);
        Assert.Equal(initial, await checkpointer.Load(CancellationToken.None));

        checkpointer.Update(regressed, TestTimeUtc, CancellationToken.None);
        checkpointer.Update(advanced, TestTimeUtc, CancellationToken.None);
        await store.WaitForCompletedWrites(1);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Equal([advanced], store.WriteAttempts);
        Assert.Equal([advanced], store.CompletedWrites);
        Assert.Equal(advanced, store.PersistedCheckpoint);
    }

    [Theory]
    [InlineData("20", "not-an-offset")]
    [InlineData("not-an-offset", "20")]
    public async Task Update_WhenEitherNumericOffsetIsMalformed_DoesNotAdvance(
        string initial,
        string candidate)
    {
        var store = new ControllableCheckpointStore(initial);
        var checkpointer = await CreateCheckpointer(store);
        Assert.Equal(initial, await checkpointer.Load(CancellationToken.None));

        checkpointer.Update(candidate, TestTimeUtc, CancellationToken.None);
        await checkpointer.FlushAsync(CancellationToken.None);

        Assert.Empty(store.WriteAttempts);
        Assert.Empty(store.CompletedWrites);
        Assert.Equal(initial, store.PersistedCheckpoint);
    }

}
