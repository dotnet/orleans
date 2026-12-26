using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Persistence.Cosmos;
using Orleans.Runtime;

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
    public void EmptyComponentsAreRejected()
    {
        Assert.Throws<OrleansConfigurationException>(() => CosmosPartitionKey.Build(new[] { "tenant-1", "" }));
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
    public void OptionsPreferHierarchicalPathsWhenConfigured()
    {
        var options = new CosmosGrainStorageOptions
        {
            PartitionKeyPaths = new List<string> { "/PartitionKey", "/PartitionKey2", "/PartitionKey3" },
        };

        Assert.Equal(options.PartitionKeyPaths, options.EffectivePartitionKeyPaths);
    }

    private sealed class LegacyDocumentIdProvider : IDocumentIdProvider
    {
        public ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId)
            => new(("document-id", grainType));
    }
}
