using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Hosting;
using Xunit;

namespace Orleans.Durable.Journaling.Tests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestCategory("BVT")]
public sealed class AzureBlobStorageJournalingProviderBuilderTests
{
    [Theory]
    [InlineData(null, null, 49_000, 49_900)]
    [InlineData("123", "456", 123, 456)]
    public void Configure_CompactionThresholds_AppliesNamedOptions(string? requested, string? required, int expectedRequested, int expectedRequired)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Provider:CompactionBlockCountThreshold"] = requested,
            ["Provider:CompactionRequiredBlockCountThreshold"] = required,
        }).Build();
        var builder = new TestSiloBuilder(configuration);
        new AzureBlobStorageJournalingProviderBuilder().Configure(builder, "journal", configuration.GetSection("Provider"));

        using var services = builder.Services.BuildServiceProvider();
        var options = services.GetRequiredService<IOptionsMonitor<AzureBlobJournalStorageOptions>>().Get("journal");
        Assert.Equal(expectedRequested, options.CompactionBlockCountThreshold);
        Assert.Equal(expectedRequired, options.CompactionRequiredBlockCountThreshold);
        var defaults = services.GetRequiredService<IOptions<AzureBlobJournalStorageOptions>>().Value;
        Assert.Equal(49_000, defaults.CompactionBlockCountThreshold);
        Assert.Equal(49_900, defaults.CompactionRequiredBlockCountThreshold);
    }

    [Theory]
    [InlineData("CompactionBlockCountThreshold")]
    [InlineData("CompactionRequiredBlockCountThreshold")]
    public void Configure_InvalidCompactionThreshold_Throws(string optionName)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Provider:{optionName}"] = "many",
        }).Build();
        var builder = new TestSiloBuilder(configuration);
        new AzureBlobStorageJournalingProviderBuilder().Configure(builder, "journal", configuration.GetSection("Provider"));

        using var services = builder.Services.BuildServiceProvider();
        var exception = Assert.Throws<InvalidOperationException>(
            () => services.GetRequiredService<IOptionsMonitor<AzureBlobJournalStorageOptions>>().Get("journal"));
        Assert.Contains($"Provider:{optionName}", exception.Message);
    }

    private sealed class TestSiloBuilder(IConfiguration configuration) : ISiloBuilder
    {
        public IConfiguration Configuration { get; } = configuration;

        public IServiceCollection Services { get; } = new ServiceCollection();
    }
}
