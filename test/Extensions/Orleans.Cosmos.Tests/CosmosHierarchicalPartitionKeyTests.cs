using System.Reflection;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Newtonsoft.Json;
using NSubstitute;
using NSubstitute.Extensions;
using Orleans.Configuration;
using Orleans.Persistence.Cosmos;
using Orleans.Runtime;
using Orleans.Serialization.Activators;
using Orleans.Serialization.Serializers;

namespace Tester.Cosmos.Persistence;

[TestCategory("Cosmos"), TestCategory("BVT")]
[TestSuite("BVT")]
[TestProvider("Cosmos")]
[TestArea("Persistence")]
public sealed class CosmosHierarchicalPartitionKeyTests
{
    private static readonly GrainId TestGrainId = GrainId.Create("test-grain", "tenant-1/grain-1");

    [Fact]
    public async Task LegacyProviderKeepsSingleComponentPartitionKey()
    {
        IDocumentIdProvider provider = new LegacyDocumentIdProvider();

        var (documentId, components) = await provider.GetHierarchicalDocumentIdentifiers("TestGrain", TestGrainId);

        Assert.Equal("document-id", documentId);
        Assert.Equal(new[] { "TestGrain" }, components);
        Assert.Equal(new PartitionKey("TestGrain"), CosmosPartitionKey.Build(components));
    }

    [Fact]
    public async Task DefaultProviderKeepsSingleComponentPartitionKey()
    {
        IDocumentIdProvider provider = new DefaultDocumentIdProvider(
            Options.Create(new ClusterOptions { ServiceId = "service" }));

        var (_, components) = await provider.GetHierarchicalDocumentIdentifiers("TestGrain", TestGrainId);

        Assert.Single(components);
        Assert.Equal(new PartitionKey(components[0]), CosmosPartitionKey.Build(components));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void HierarchicalComponentsBuildOrderedPartitionKey(int levels)
    {
        var components = new[] { "tenant-1", "TestGrain", "westus" }.Take(levels).ToArray();
        var builder = new PartitionKeyBuilder();
        foreach (var component in components)
        {
            builder.Add(component);
        }

        Assert.Equal(builder.Build(), CosmosPartitionKey.Build(components));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void InvalidComponentCountsAreRejected(int levels)
    {
        var components = Enumerable.Range(0, levels).Select(i => $"level-{i}").ToArray();

        Assert.Throws<OrleansConfigurationException>(() => CosmosPartitionKey.Build(components));
    }

    [Fact]
    public void EmptyHierarchicalComponentsAreRejected()
    {
        Assert.Throws<OrleansConfigurationException>(() => CosmosPartitionKey.Build(new[] { "tenant-1", "" }));
    }

    [Fact]
    public void LegacyEmptyStringPartitionKeyIsPreserved()
    {
        Assert.Equal(new PartitionKey(""), CosmosPartitionKey.Build(new[] { "" }));
    }

    [Fact]
    public void LegacyNullPartitionKeyIsPreserved()
    {
        Assert.Equal(PartitionKey.Null, CosmosPartitionKey.Build(new string[] { null! }));
    }

    [Fact]
    public void NullHierarchicalComponentsAreRejected()
    {
        Assert.Throws<OrleansConfigurationException>(() => CosmosPartitionKey.Build(new string[] { "tenant-1", null! }));
    }

    [Theory]
    [InlineData("/PartitionKey")]
    [InlineData("/GrainType")]
    public void SingleLevelPathsKeepExistingBehaviour(string path)
    {
        CosmosPartitionKey.ValidatePaths(new[] { path });
    }

    [Theory]
    [InlineData("/PartitionKey", "/PartitionKey2")]
    [InlineData("/PartitionKey", "/PartitionKey2", "/PartitionKey3")]
    public void HierarchicalPathsMatchingStoredFieldsAreAccepted(params string[] paths)
    {
        CosmosPartitionKey.ValidatePaths(paths);
    }

    [Theory]
    [InlineData("/TenantId", "/GrainType")]
    [InlineData("/PartitionKey", "/PartitionKey3")]
    [InlineData("PartitionKey", "/PartitionKey2")]
    public void HierarchicalPathsNotMatchingStoredFieldsAreRejected(params string[] paths)
    {
        Assert.Throws<OrleansConfigurationException>(() => CosmosPartitionKey.ValidatePaths(paths));
    }

    [Fact]
    public void OptionsDefaultToSingleLevelPath()
    {
        var options = new CosmosGrainStorageOptions();

        Assert.Null(options.PartitionKeyPaths);
        Assert.Equal(new[] { "/PartitionKey" }, options.EffectivePartitionKeyPaths);
    }

    [Fact]
    public void ExplicitlyEmptyPartitionKeyPathsAreRejected()
    {
        var options = new CosmosGrainStorageOptions
        {
            PartitionKeyPaths = new List<string>(),
        };

        Assert.Empty(options.EffectivePartitionKeyPaths);
        Assert.Throws<OrleansConfigurationException>(
            () => CosmosPartitionKey.ValidatePaths(options.EffectivePartitionKeyPaths));
    }

    [Fact]
    public void OptionsPreferHierarchicalPathsWhenConfigured()
    {
        var options = new CosmosGrainStorageOptions
        {
            PartitionKeyPaths = new List<string> { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" },
        };

        Assert.Equal(options.PartitionKeyPaths, options.EffectivePartitionKeyPaths);
    }

    public static TheoryData<int, string, string?, bool> StorageOperations
    {
        get
        {
            var data = new TheoryData<int, string, string?, bool>();
            foreach (var levels in new[] { 2, 3 })
            {
                data.Add(levels, "Read", "original-etag", false);
                data.Add(levels, "Write", null, false);
                data.Add(levels, "Write", "*", false);
                data.Add(levels, "Write", "original-etag", false);
                data.Add(levels, "Clear", "original-etag", true);
                data.Add(levels, "Clear", null, false);
                data.Add(levels, "Clear", "*", false);
                data.Add(levels, "Clear", "original-etag", false);
            }

            return data;
        }
    }

    [Theory]
    [MemberData(nameof(StorageOperations))]
    public async Task HierarchicalStorageOperationsRouteByAllComponents(int levels, string operation, string? etag, bool deleteOnClear)
    {
        var components = new[] { "tenant-1", "TestGrain", "westus" }.Take(levels).ToArray();
        using var harness = new StorageHarness(levels, components, deleteOnClear);
        var state = new GrainState<TestState>
        {
            State = new TestState { Value = "original" },
            ETag = etag,
            RecordExists = true,
        };

        await Invoke(harness.Storage, operation, state);

        var expectedMethod = operation switch
        {
            "Read" => "ReadItemAsync",
            "Write" when etag is null => "CreateItemAsync",
            "Write" when etag == "*" => "UpsertItemAsync",
            "Write" => "ReplaceItemAsync",
            "Clear" when deleteOnClear => "DeleteItemAsync",
            "Clear" when etag is null => "CreateItemAsync",
            "Clear" => "ReplaceItemAsync",
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        var call = Assert.Single(harness.Container.ReceivedCalls());
        Assert.Equal(expectedMethod, call.GetMethodInfo().Name);
        var arguments = call.GetArguments();
        var partitionIndex = expectedMethod == "ReplaceItemAsync" ? 2 : 1;
        var builder = new PartitionKeyBuilder();
        foreach (var component in components)
        {
            builder.Add(component);
        }

        Assert.Equal(builder.Build(), Assert.IsType<PartitionKey>(arguments[partitionIndex]));
        if (expectedMethod is not ("ReadItemAsync" or "DeleteItemAsync"))
        {
            var entity = Assert.IsType<GrainStateEntity<TestState>>(arguments[0]);
            Assert.Equal(components[0], entity.PartitionKey);
            Assert.Equal(components[1], entity.PartitionKey2);
            Assert.Equal(levels == 3 ? components[2] : null, entity.PartitionKey3);
            var json = JsonConvert.SerializeObject(entity);
            var first = json.IndexOf("\"PartitionKey\":", StringComparison.Ordinal);
            var second = json.IndexOf("\"PartitionKey2\":", StringComparison.Ordinal);
            Assert.True(first >= 0 && first < second, json);
            if (levels == 3)
            {
                var third = json.IndexOf("\"PartitionKey3\":", StringComparison.Ordinal);
                Assert.True(second < third, json);
            }
            else
            {
                Assert.DoesNotContain("\"PartitionKey3\":", json);
            }
        }
    }

    [Theory]
    [InlineData(2, 1, "Read")]
    [InlineData(2, 3, "Write")]
    [InlineData(3, 2, "Clear")]
    public async Task ComponentCountMismatchIsRejectedBeforeIo(int configuredLevels, int returnedLevels, string operation)
    {
        var components = new[] { "tenant-1", "TestGrain", "westus" }.Take(returnedLevels).ToArray();
        using var harness = new StorageHarness(configuredLevels, components, deleteOnClear: false);
        var state = new GrainState<TestState>
        {
            State = new TestState { Value = "original" },
            ETag = "original-etag",
            RecordExists = true,
        };

        await Assert.ThrowsAsync<OrleansConfigurationException>(() => Invoke(harness.Storage, operation, state));

        Assert.Empty(harness.Container.ReceivedCalls());
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    public async Task LegacyEmptyOrNullKeyStillReadsAndWrites(string? legacyKey)
    {
        using var harness = new StorageHarness(
            configuredLevels: 1,
            components: new string[] { legacyKey! },
            deleteOnClear: false,
            legacyProvider: true,
            legacyValue: legacyKey);
        var state = new GrainState<TestState>
        {
            State = new TestState { Value = "original" },
            ETag = null,
            RecordExists = false,
        };

        await Invoke(harness.Storage, "Write", state);
        await Invoke(harness.Storage, "Read", state);

        var calls = harness.Container.ReceivedCalls().ToArray();
        Assert.Equal(2, calls.Length);
        var expectedKey = legacyKey is null ? PartitionKey.Null : new PartitionKey(legacyKey);
        foreach (var call in calls)
        {
            var arguments = call.GetArguments();
            Assert.Equal(expectedKey, Assert.IsType<PartitionKey>(arguments[1]));
        }

        var entity = Assert.IsType<GrainStateEntity<TestState>>(calls[0].GetArguments()[0]);
        Assert.Equal(legacyKey, entity.PartitionKey);
        Assert.Null(entity.PartitionKey2);
        Assert.Null(entity.PartitionKey3);
        if (legacyKey is null)
        {
            Assert.Contains("\"PartitionKey\":null", JsonConvert.SerializeObject(entity));
        }
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public void HierarchicalContainerPathsValidateWithoutPartitionKeyPath(int levels)
    {
        var paths = new[] { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" }.Take(levels).ToList();
        var container = new ContainerProperties("OrleansStorage", paths);

        Assert.Equal(paths, container.PartitionKeyPaths);
        Assert.Equal(
            "/PartitionKey",
            CosmosPartitionKey.ValidateContainerPaths("OrleansStorage", container.PartitionKeyPaths, paths));
    }

    [Fact]
    public void MismatchedContainerPathsAreRejected()
    {
        Assert.Throws<OrleansConfigurationException>(() =>
            CosmosPartitionKey.ValidateContainerPaths(
                "OrleansStorage",
                new[] { "/PartitionKey" },
                new[] { "/PartitionKey", "/PartitionKey2" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PreProvisionedContainerPathsAreValidatedOnInit(bool matching)
    {
        var containerPaths = matching
            ? new List<string> { "/PartitionKey", "/PartitionKey2" }
            : new List<string> { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" };
        var container = Substitute.For<Container>();
        var containerResponse = Substitute.For<ContainerResponse>();
        containerResponse.Resource.Returns(new ContainerProperties("OrleansStorage", containerPaths));
        container.ReadContainerAsync(Arg.Any<ContainerRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(containerResponse));
        var client = Substitute.For<CosmosClient>();
        client.GetContainer(Arg.Any<string>(), Arg.Any<string>()).Returns(container);
        var options = new CosmosGrainStorageOptions
        {
            IsResourceCreationEnabled = false,
            PartitionKeyPaths = new List<string> { "/PartitionKey", "/PartitionKey2" },
        };
        options.ConfigureCosmosClient(_ => new ValueTask<CosmosClient>(client));
        using var services = new ServiceCollection().BuildServiceProvider();
        var storage = new CosmosGrainStorage(
            "storage",
            options,
            NullLoggerFactory.Instance,
            services,
            Options.Create(new ClusterOptions { ServiceId = "service" }),
            new HierarchicalDocumentIdProvider(new[] { "tenant-1", "TestGrain" }),
            new ActivatorProvider());
        var init = typeof(CosmosGrainStorage).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(init.Invoke(storage, new object[] { CancellationToken.None }));

        if (matching)
        {
            await task;
        }
        else
        {
            var exception = await Assert.ThrowsAsync<WrappedException>(() => task);
            Assert.Contains("do not match the configured paths", exception.Message);
        }

        await container.Received(1).ReadContainerAsync(Arg.Any<ContainerRequestOptions>(), Arg.Any<CancellationToken>());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HierarchicalContainerProvisioningUsesConfiguredPaths(bool matching)
    {
        var configuredPaths = new List<string> { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" };
        var existingPaths = matching ? configuredPaths : configuredPaths.Take(2).ToList();
        ContainerProperties? requestedContainer = null;
        var containerResponse = Substitute.For<ContainerResponse>();
        containerResponse.StatusCode.Returns(System.Net.HttpStatusCode.OK);
        containerResponse.Resource.Returns(new ContainerProperties("OrleansStorage", existingPaths));
        var database = Substitute.For<Database>();
        database.CreateContainerIfNotExistsAsync(
                Arg.Do<ContainerProperties>(properties => requestedContainer = properties),
                Arg.Any<ThroughputProperties>(),
                Arg.Any<RequestOptions>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(containerResponse));
        var databaseResponse = Substitute.For<DatabaseResponse>();
        databaseResponse.StatusCode.Returns(System.Net.HttpStatusCode.OK);
        databaseResponse.Database.Returns(database);
        var client = Substitute.For<CosmosClient>();
        client.CreateDatabaseIfNotExistsAsync(
                Arg.Any<string>(),
                Arg.Any<int?>(),
                Arg.Any<RequestOptions>(),
                Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(databaseResponse));
        client.GetContainer(Arg.Any<string>(), Arg.Any<string>()).Returns(Substitute.For<Container>());
        var options = new CosmosGrainStorageOptions
        {
            IsResourceCreationEnabled = true,
            PartitionKeyPaths = configuredPaths,
        };
        options.ConfigureCosmosClient(_ => new ValueTask<CosmosClient>(client));
        using var services = new ServiceCollection().BuildServiceProvider();
        var storage = new CosmosGrainStorage(
            "storage",
            options,
            NullLoggerFactory.Instance,
            services,
            Options.Create(new ClusterOptions { ServiceId = "service" }),
            new HierarchicalDocumentIdProvider(new[] { "tenant-1", "TestGrain", "westus" }),
            new ActivatorProvider());
        var init = typeof(CosmosGrainStorage).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(init.Invoke(storage, new object[] { CancellationToken.None }));

        if (matching)
        {
            await task;
        }
        else
        {
            var exception = await Assert.ThrowsAsync<WrappedException>(() => task);
            Assert.Contains("do not match the configured paths", exception.Message);
        }

        Assert.NotNull(requestedContainer);
        Assert.Equal(configuredPaths, requestedContainer.PartitionKeyPaths);
        Assert.Equal(PartitionKeyDefinitionVersion.V2, requestedContainer.PartitionKeyDefinitionVersion);
        Assert.Contains(requestedContainer.IndexingPolicy.IncludedPaths, path => path.Path == "/PartitionKey2/?");
        Assert.Contains(requestedContainer.IndexingPolicy.IncludedPaths, path => path.Path == "/PartitionKey3/?");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyGrainTypeContainerIsAdoptedWhenPathsAreUnset(bool useDefaultProvider)
    {
        var container = Substitute.For<Container>();
        var containerResponse = Substitute.For<ContainerResponse>();
        containerResponse.Resource.Returns(new ContainerProperties("OrleansStorage", "/GrainType"));
        container.ReadContainerAsync(Arg.Any<ContainerRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(containerResponse));
        var client = Substitute.For<CosmosClient>();
        client.GetContainer(Arg.Any<string>(), Arg.Any<string>()).Returns(container);
        var options = new CosmosGrainStorageOptions
        {
            IsResourceCreationEnabled = false,
        };
        options.ConfigureCosmosClient(_ => new ValueTask<CosmosClient>(client));
        using var services = new ServiceCollection().BuildServiceProvider();
        var clusterOptions = Options.Create(new ClusterOptions { ServiceId = "service" });
        IDocumentIdProvider provider = useDefaultProvider
            ? new DefaultDocumentIdProvider(clusterOptions)
            : new LegacyDocumentIdProvider();
        var storage = new CosmosGrainStorage(
            "storage",
            options,
            NullLoggerFactory.Instance,
            services,
            clusterOptions,
            provider,
            new ActivatorProvider());
        var init = typeof(CosmosGrainStorage).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(init.Invoke(storage, new object[] { CancellationToken.None }));

        if (useDefaultProvider)
        {
            await task;
            var partitionKeyPath = typeof(CosmosGrainStorage)
                .GetField("_partitionKeyPath", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(storage);
            Assert.Equal("/GrainType", partitionKeyPath);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<WrappedException>(() => task);
            Assert.Contains("Custom document id or partition key providers", exception.Message);
        }
    }

    [Theory]
    [InlineData("/PartitionKey")]
    [InlineData("/id")]
    [InlineData("/TenantId")]
    public async Task LegacySingleLevelContainerPathIsAdoptedWhenPathsAreUnset(string containerPath)
    {
        var container = Substitute.For<Container>();
        var containerResponse = Substitute.For<ContainerResponse>();
        containerResponse.Resource.Returns(new ContainerProperties("OrleansStorage", containerPath));
        container.ReadContainerAsync(Arg.Any<ContainerRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(containerResponse));
        var client = Substitute.For<CosmosClient>();
        client.GetContainer(Arg.Any<string>(), Arg.Any<string>()).Returns(container);
        var options = new CosmosGrainStorageOptions
        {
            IsResourceCreationEnabled = false,
            PartitionKeyPath = "/GrainType",
        };
        options.ConfigureCosmosClient(_ => new ValueTask<CosmosClient>(client));
        using var services = new ServiceCollection().BuildServiceProvider();
        var storage = new CosmosGrainStorage(
            "storage",
            options,
            NullLoggerFactory.Instance,
            services,
            Options.Create(new ClusterOptions { ServiceId = "service" }),
            new LegacyDocumentIdProvider(),
            new ActivatorProvider());
        var init = typeof(CosmosGrainStorage).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(init.Invoke(storage, new object[] { CancellationToken.None }));

        await task;

        var partitionKeyPath = typeof(CosmosGrainStorage)
            .GetField("_partitionKeyPath", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(storage);
        Assert.Equal(containerPath, partitionKeyPath);
    }

    [Fact]
    public async Task ExplicitSingleLevelPathMismatchIsRejectedOnInit()
    {
        var container = Substitute.For<Container>();
        var containerResponse = Substitute.For<ContainerResponse>();
        containerResponse.Resource.Returns(new ContainerProperties("OrleansStorage", "/TenantId"));
        container.ReadContainerAsync(Arg.Any<ContainerRequestOptions>(), Arg.Any<CancellationToken>())
            .Returns(Task.FromResult(containerResponse));
        var client = Substitute.For<CosmosClient>();
        client.GetContainer(Arg.Any<string>(), Arg.Any<string>()).Returns(container);
        var options = new CosmosGrainStorageOptions
        {
            IsResourceCreationEnabled = false,
            PartitionKeyPaths = new List<string> { "/PartitionKey" },
        };
        options.ConfigureCosmosClient(_ => new ValueTask<CosmosClient>(client));
        using var services = new ServiceCollection().BuildServiceProvider();
        var storage = new CosmosGrainStorage(
            "storage",
            options,
            NullLoggerFactory.Instance,
            services,
            Options.Create(new ClusterOptions { ServiceId = "service" }),
            new LegacyDocumentIdProvider(),
            new ActivatorProvider());
        var init = typeof(CosmosGrainStorage).GetMethod("Init", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var task = Assert.IsAssignableFrom<Task>(init.Invoke(storage, new object[] { CancellationToken.None }));

        var exception = await Assert.ThrowsAsync<WrappedException>(() => task);
        Assert.Contains("do not match the configured paths", exception.Message);
    }

    private static Task Invoke(CosmosGrainStorage storage, string operation, GrainState<TestState> state)
    {
        Orleans.Storage.IGrainStorage provider = storage;
        return operation switch
        {
            "Read" => provider.ReadStateAsync("TestGrain", TestGrainId, state, CancellationToken.None),
            "Write" => provider.WriteStateAsync("TestGrain", TestGrainId, state, CancellationToken.None),
            "Clear" => provider.ClearStateAsync("TestGrain", TestGrainId, state, CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
    }

    private sealed class StorageHarness : IDisposable
    {
        private readonly ServiceProvider _services = new ServiceCollection().BuildServiceProvider();

        public StorageHarness(int configuredLevels, string[] components, bool deleteOnClear, bool legacyProvider = false, string? legacyValue = "")
        {
            var entity = new GrainStateEntity<TestState>
            {
                ETag = "updated-etag",
                State = new TestState { Value = "stored" },
            };
            Container.ReturnsForAll<Task<ItemResponse<GrainStateEntity<TestState>>>>(
                Task.FromResult<ItemResponse<GrainStateEntity<TestState>>>(new StateResponse(entity)));
            IDocumentIdProvider provider = legacyProvider
                ? new LegacyValueDocumentIdProvider(legacyValue)
                : new HierarchicalDocumentIdProvider(components);
            Storage = new CosmosGrainStorage(
                "storage",
                new CosmosGrainStorageOptions
                {
                    DeleteStateOnClear = deleteOnClear,
                    PartitionKeyPaths = configuredLevels == 1
                        ? null
                        : new[] { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" }.Take(configuredLevels).ToList(),
                },
                NullLoggerFactory.Instance,
                _services,
                Options.Create(new ClusterOptions { ServiceId = "service" }),
                provider,
                new ActivatorProvider());
            typeof(CosmosGrainStorage).GetField("_container", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(Storage, Container);
        }

        public CosmosGrainStorage Storage { get; }
        public Container Container { get; } = Substitute.For<Container>();

        public void Dispose() => _services.Dispose();
    }

    private sealed class StateResponse(GrainStateEntity<TestState> entity) : ItemResponse<GrainStateEntity<TestState>>
    {
        public override GrainStateEntity<TestState> Resource => entity;
        public override string? ETag => entity.ETag;
    }

    private sealed class HierarchicalDocumentIdProvider(string[] components) : IDocumentIdProvider
    {
        public ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId)
            => new(("document-id", components[0]));

        public ValueTask<(string DocumentId, IReadOnlyList<string> PartitionKeyComponents)> GetHierarchicalDocumentIdentifiers(
            string grainType, GrainId grainId)
            => new(("document-id", components));
    }

    private sealed class LegacyValueDocumentIdProvider(string? value) : IDocumentIdProvider
    {
        public ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId)
            => new(("document-id", value!));
    }

    private sealed class ActivatorProvider : IActivatorProvider
    {
        public IActivator<T> GetActivator<T>() => new DefaultActivator<T>();
    }

    private sealed class DefaultActivator<T> : IActivator<T>
    {
        public T Create() => Activator.CreateInstance<T>();
    }

    public sealed class TestState
    {
        public string? Value { get; set; }
    }

    private sealed class LegacyDocumentIdProvider : IDocumentIdProvider
    {
        public ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId)
            => new(("document-id", grainType));
    }
}
