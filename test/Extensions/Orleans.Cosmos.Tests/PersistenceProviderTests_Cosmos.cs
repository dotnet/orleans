using System.Diagnostics;
using System.Globalization;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using TestExtensions;
using Orleans.Runtime;
using Orleans.Storage;
using Orleans.Providers;
using Orleans.Configuration;
using Orleans.Persistence.Cosmos;
using UnitTests.Persistence;
using Orleans.Persistence.TestKit;
using Microsoft.Extensions.Options;
using Xunit;

namespace Tester.Cosmos.Persistence;

/// <summary>
/// Tests for Orleans grain state persistence operations using Azure Cosmos DB as the storage provider.
/// </summary>
[Collection(TestEnvironmentFixture.DefaultCollection)]
[TestCategory("Persistence"), TestCategory("Cosmos")]
[TestSuite("Functional")]
[TestProvider("Cosmos")]
[TestArea("Persistence")]
public class PersistenceProviderTests_Cosmos
{
    private const string CosmosEmulatorWildcardEtagSkipReason = "The Cosmos DB emulator does not support the wildcard ETag condition semantics required by this test.";
    private readonly IProviderRuntime providerRuntime;
    private readonly Dictionary<string, string> providerCfgProps = new Dictionary<string, string>();
    private readonly ITestOutputHelper output;
    private readonly TestEnvironmentFixture fixture;
    private readonly string _clusterId;
    private readonly string _serviceId;

    public PersistenceProviderTests_Cosmos(ITestOutputHelper output, TestEnvironmentFixture fixture)
    {
        CosmosTestUtils.CheckCosmosStorage();

        this.output = output;
        this.fixture = fixture;
        providerRuntime = new ClientProviderRuntime(
            fixture.InternalGrainFactory,
            fixture.Services,
            fixture.Services.GetRequiredService<ClientGrainContext>());
        providerCfgProps.Clear();
        _clusterId = Guid.NewGuid().ToString("N");
        _serviceId = Guid.NewGuid().ToString("N");
    }

    private async Task<CosmosGrainStorage> InitializeStorage(
        bool deleteStateOnClear = false,
        string? containerName = null,
        List<string>? partitionKeyPaths = null,
        IDocumentIdProvider? documentIdProvider = null)
    {
        var options = new CosmosGrainStorageOptions();

        options.ConfigureTestDefaults();
        options.DeleteStateOnClear = deleteStateOnClear;
        if (containerName is not null)
        {
            options.ContainerName = containerName;
        }

        options.PartitionKeyPaths = partitionKeyPaths;

        var clusterOptions = Options.Create(new ClusterOptions { ClusterId = _clusterId, ServiceId = _serviceId });
        var idProvider = documentIdProvider ?? new DefaultDocumentIdProvider(clusterOptions);

        var store = ActivatorUtilities.CreateInstance<CosmosGrainStorage>(providerRuntime.ServiceProvider, options, clusterOptions, "TestStorage", idProvider);
        var lifecycle = ActivatorUtilities.CreateInstance<SiloLifecycleSubject>(providerRuntime.ServiceProvider);
        store.Participate(lifecycle);
        await lifecycle.OnStart();
        return store;
    }

    [Fact, TestCategory("Functional"), TestCategory("ModelBased")]
    public async Task CosmosStorage_ModelBasedGeneratedConformance()
    {
        var storage = await InitializeStorage(deleteStateOnClear: false);
        var runner = new GrainStorageModelBasedTestRunner(storage, "Cosmos", output.WriteLine);

        await runner.RunGeneratedConformanceTests(TestContext.Current.CancellationToken);
    }

    [Fact, TestCategory("Functional"), TestCategory("ModelBased")]
    public async Task CosmosStorage_DeleteStateOnClear_ModelBasedGeneratedConformance()
    {
        var storage = await InitializeStorage(deleteStateOnClear: true);
        var runner = new GrainStorageModelBasedTestRunner(storage, "CosmosDeleteStateOnClear", output.WriteLine);

        await runner.RunGeneratedConformanceTests(TestContext.Current.CancellationToken);
    }

    [Fact, TestCategory("Functional")]
    public async Task PersistenceProvider_Azure_Read()
    {
        const string testName = nameof(PersistenceProvider_Azure_Read);

        var store = await InitializeStorage();
        await Test_PersistenceProvider_Read(testName, store, null, grainId: GrainId.Create("testgrain", Guid.NewGuid().ToString()));
    }

    [Theory, TestCategory("Functional")]
    [InlineData(null)]
    [InlineData(15 * 64 * 1024 - 256)]
    [InlineData(15 * 32 * 1024 - 256)]
    public async Task PersistenceProvider_Azure_WriteRead(int? stringLength)
    {
        var testName = string.Format("{0}({1} = {2})",
            nameof(PersistenceProvider_Azure_WriteRead),
            nameof(stringLength), stringLength == null ? "default" : stringLength.ToString());

        var grainState = TestStoreGrainState.NewRandomState(stringLength);

        var store = await InitializeStorage();

        await Test_PersistenceProvider_WriteRead(testName, store, grainState, GrainId.Create("testgrain", Guid.NewGuid().ToString()));
    }

    [Theory, TestCategory("Functional")]
    [InlineData(null)]
    [InlineData(15 * 64 * 1024 - 256)]
    [InlineData(15 * 32 * 1024 - 256)]
    public async Task PersistenceProvider_Azure_WriteClearRead(int? stringLength)
    {
        var testName = string.Format("{0}({1} = {2})",
            nameof(PersistenceProvider_Azure_WriteClearRead),
            nameof(stringLength), stringLength == null ? "default" : stringLength.ToString());

        var grainState = TestStoreGrainState.NewRandomState(stringLength);

        var store = await InitializeStorage();

        await Test_PersistenceProvider_WriteClearRead(testName, store, grainState);
    }

    [Theory, TestCategory("Functional")]
    [InlineData(2)]
    [InlineData(3)]
    public async Task PersistenceProvider_Azure_HierarchicalPartitionKey_WriteReadClear(int levels)
    {
        var containerName = $"OrleansStorageHierarchical{levels}-{Guid.NewGuid():N}";
        var partitionKeyPaths = new[] { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" }
            .Take(levels)
            .ToList();
        var components = new[] { $"tenant-{Guid.NewGuid():N}", nameof(PersistenceProvider_Azure_HierarchicalPartitionKey_WriteReadClear), "westus" }
            .Take(levels)
            .ToArray();
        using var client = CosmosOptionsExtensions.CreateTestCosmosClient();
        try
        {
            var store = await InitializeStorage(
                deleteStateOnClear: true,
                containerName: containerName,
                partitionKeyPaths: partitionKeyPaths,
                documentIdProvider: new HierarchicalDocumentIdProvider(components));
            var grainId = GrainId.Create("testgrain", Guid.NewGuid().ToString());
            var grainState = TestStoreGrainState.NewRandomState();

            var storedState = await Test_PersistenceProvider_WriteRead(
                nameof(PersistenceProvider_Azure_HierarchicalPartitionKey_WriteReadClear),
                store,
                grainState,
                grainId);

            var container = client.GetContainer(new CosmosGrainStorageOptions().DatabaseName, containerName);
            var containerProperties = (await container.ReadContainerAsync(cancellationToken: TestContext.Current.CancellationToken)).Resource;
            Assert.Equal(partitionKeyPaths, containerProperties.PartitionKeyPaths);

            var partitionKeyBuilder = new Microsoft.Azure.Cosmos.PartitionKeyBuilder();
            foreach (var component in components)
            {
                partitionKeyBuilder.Add(component);
            }

            var document = await container.ReadItemAsync<GrainStateEntity<TestStoreGrainState>>(
                HierarchicalDocumentIdProvider.DocumentId,
                partitionKeyBuilder.Build(), cancellationToken: TestContext.Current.CancellationToken);
            Assert.Equal(components[0], document.Resource.PartitionKey);
            Assert.Equal(components[1], document.Resource.PartitionKey2);
            Assert.Equal(levels == 3 ? components[2] : null, document.Resource.PartitionKey3);

            await store.ClearStateAsync(
                nameof(PersistenceProvider_Azure_HierarchicalPartitionKey_WriteReadClear),
                grainId,
                storedState, TestContext.Current.CancellationToken);
            var clearedState = new GrainState<TestStoreGrainState> { State = new TestStoreGrainState() };
            await store.ReadStateAsync(
                nameof(PersistenceProvider_Azure_HierarchicalPartitionKey_WriteReadClear),
                grainId,
                clearedState, TestContext.Current.CancellationToken);
            Assert.Equal(default, clearedState.State.A);
            Assert.Equal(default, clearedState.State.B);
            Assert.Equal(default, clearedState.State.C);
        }
        finally
        {
            try
            {
                await client.GetContainer(new CosmosGrainStorageOptions().DatabaseName, containerName).DeleteContainerAsync(cancellationToken: CancellationToken.None);
            }
            catch (Microsoft.Azure.Cosmos.CosmosException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
            }
        }
    }

    private sealed class HierarchicalDocumentIdProvider(string[] components) : IDocumentIdProvider
    {
        public const string DocumentId = "hierarchical-test-document";

        public ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId)
            => new((DocumentId, components[0]));

        public ValueTask<(string DocumentId, IReadOnlyList<string> PartitionKeyComponents)> GetHierarchicalDocumentIdentifiers(
            string grainType, GrainId grainId)
            => new((DocumentId, components));
    }

    [Theory, TestCategory("Functional")]
    [InlineData(null)]
    [InlineData(15 * 32 * 1024 - 256)]
    public async Task PersistenceProvider_Azure_ChangeReadFormat(int? stringLength)
    {
        var testName = string.Format("{0}({1} = {2})",
            nameof(PersistenceProvider_Azure_ChangeReadFormat),
            nameof(stringLength), stringLength == null ? "default" : stringLength.ToString());

        var grainState = TestStoreGrainState.NewRandomState(stringLength);
        var grainId = GrainId.Create("testgrain", Guid.NewGuid().ToString());

        var store = await InitializeStorage();

        grainState = await Test_PersistenceProvider_WriteRead(testName, store, grainState, grainId);

        store = await InitializeStorage();

        await Test_PersistenceProvider_Read(testName, store, grainState, grainId);
    }

    [Theory, TestCategory("Functional")]
    [InlineData(null)]
    [InlineData(15 * 32 * 1024 - 256)]
    public async Task PersistenceProvider_Azure_ChangeWriteFormat(int? stringLength)
    {
        CosmosTestUtils.SkipIfCosmosEmulator(CosmosEmulatorWildcardEtagSkipReason);

        var testName = string.Format("{0}({1}={2})",
            nameof(PersistenceProvider_Azure_ChangeWriteFormat),
            nameof(stringLength), stringLength == null ? "default" : stringLength.ToString());

        var grainState = TestStoreGrainState.NewRandomState(stringLength);

        var grainId = GrainId.Create("testgrain", Guid.NewGuid().ToString());

        var store = await InitializeStorage();

        await Test_PersistenceProvider_WriteRead(testName, store, grainState, grainId);

        grainState = TestStoreGrainState.NewRandomState(stringLength);
        grainState.ETag = "*";

        store = await InitializeStorage();

        await Test_PersistenceProvider_WriteRead(testName, store, grainState, grainId);
    }

    private async Task Test_PersistenceProvider_Read(string grainTypeName, IGrainStorage store, GrainState<TestStoreGrainState>? grainState, GrainId grainId)
    {
        grainState ??= new GrainState<TestStoreGrainState>(new TestStoreGrainState());

        var storedGrainState = new GrainState<TestStoreGrainState>(new TestStoreGrainState());

        Stopwatch sw = new Stopwatch();
        sw.Start();

        await store.ReadStateAsync(grainTypeName, grainId, storedGrainState);

        TimeSpan readTime = sw.Elapsed;
        output.WriteLine("{0} - Read time = {1}", store.GetType().FullName!, readTime);

        var storedState = storedGrainState.State;
        Assert.NotNull(grainState.State);
        Assert.NotNull(storedState);
        Assert.Equal(grainState.State.A, storedState.A);
        Assert.Equal(grainState.State.B, storedState.B);
        Assert.Equal(grainState.State.C, storedState.C);
    }

    private async Task<GrainState<TestStoreGrainState>> Test_PersistenceProvider_WriteRead(string grainTypeName,
        IGrainStorage store, GrainState<TestStoreGrainState>? grainState, GrainId grainId)
    {
        grainState ??= TestStoreGrainState.NewRandomState();

        Stopwatch sw = new Stopwatch();
        sw.Start();

        await store.WriteStateAsync(grainTypeName, grainId, grainState);

        TimeSpan writeTime = sw.Elapsed;
        sw.Restart();

        var storedGrainState = new GrainState<TestStoreGrainState>
        {
            State = new TestStoreGrainState()
        };
        await store.ReadStateAsync(grainTypeName, grainId, storedGrainState);
        TimeSpan readTime = sw.Elapsed;
        output.WriteLine("{0} - Write time = {1} Read time = {2}", store.GetType().FullName!, writeTime, readTime);
        Assert.NotNull(grainState.State);
        Assert.NotNull(storedGrainState.State);
        Assert.Equal(grainState.State.A, storedGrainState.State.A);
        Assert.Equal(grainState.State.B, storedGrainState.State.B);
        Assert.Equal(grainState.State.C, storedGrainState.State.C);

        return storedGrainState;
    }

    private async Task<GrainState<TestStoreGrainState>> Test_PersistenceProvider_WriteClearRead(string grainTypeName,
        IGrainStorage store, GrainState<TestStoreGrainState>? grainState = null, GrainId grainId = default)
    {
        grainId = fixture.InternalGrainFactory.GetGrain(grainId.IsDefault ? LegacyGrainId.NewId().ToGrainId() : grainId).GetGrainId();

        if (grainState == null)
        {
            grainState = TestStoreGrainState.NewRandomState();
        }

        Stopwatch sw = new Stopwatch();
        sw.Start();

        await store.WriteStateAsync(grainTypeName, grainId, grainState);

        TimeSpan writeTime = sw.Elapsed;
        sw.Restart();

        await store.ClearStateAsync(grainTypeName, grainId, grainState);

        var storedGrainState = new GrainState<TestStoreGrainState>
        {
            State = new TestStoreGrainState()
        };
        await store.ReadStateAsync(grainTypeName, grainId, storedGrainState);
        TimeSpan readTime = sw.Elapsed;
        output.WriteLine("{0} - Write time = {1} Read time = {2}", store.GetType().FullName!, writeTime, readTime);
        Assert.NotNull(storedGrainState.State);
        Assert.Equal(default, storedGrainState.State.A);
        Assert.Equal(default, storedGrainState.State.B);
        Assert.Equal(default, storedGrainState.State.C);

        return storedGrainState;
    }

    public class TestStoreGrainStateWithCustomJsonProperties
    {
        [JsonPropertyName("s")]
        public string? String { get; set; }

        internal static GrainState<TestStoreGrainStateWithCustomJsonProperties> NewRandomState(int? aPropertyLength = null)
        {
            return new GrainState<TestStoreGrainStateWithCustomJsonProperties>
            {
                State = new TestStoreGrainStateWithCustomJsonProperties
                {
                    String = aPropertyLength == null
                        ? Random.Shared.Next().ToString(CultureInfo.InvariantCulture)
                        : GenerateRandomDigitString(aPropertyLength.Value)
                }
            };
        }

        private static string GenerateRandomDigitString(int stringLength)
        {
            var characters = new char[stringLength];
            for (var i = 0; i < stringLength; ++i)
            {
                characters[i] = (char)Random.Shared.Next('0', '9' + 1);
            }
            return new string(characters);
        }
    }
}
