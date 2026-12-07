using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans;
using Orleans.Durable.Jobs;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Hosting;
using Orleans.Runtime;
using TestExtensions;
using Xunit;

namespace Tester.Cassandra.Journaling;

[TestSuite("BVT")]
[TestProvider("Cassandra")]
[TestArea("DurableJobs")]
[TestCategory("BVT")]
[TestCategory("Cassandra")]
public sealed class CassandraDurableJobsConfigurationTests
{
    [Theory]
    [InlineData("_journal", "catalog", nameof(CassandraJournalStorageOptions.TableName))]
    [InlineData("journal", "_catalog", nameof(CassandraJournalStorageOptions.CatalogTableName))]
    public void CassandraJournalStorageOptions_RejectsTableNamesStartingWithUnderscore(
        string tableName,
        string catalogTableName,
        string expectedParameter)
    {
        var options = new CassandraJournalStorageOptions { TableName = tableName, CatalogTableName = catalogTableName };

        var exception = Assert.Throws<ArgumentException>(options.Validate);
        Assert.Equal(expectedParameter, exception.ParamName);
    }

    [Fact]
    public void CassandraJournalStorageOptions_AcceptsEmbeddedUnderscoresAndDigits()
    {
        var options = new CassandraJournalStorageOptions { TableName = "Journal_1", CatalogTableName = "Catalog_2" };

        options.Validate();
    }

    [Fact]
    public void CassandraJournalStorageOptions_RejectsCatalogTableNameResolvingToJournalTable()
    {
        AssertCatalogTableNameRejected("same_table", "same_table");
        AssertCatalogTableNameRejected("Journal", "journal");

        static void AssertCatalogTableNameRejected(string tableName, string catalogTableName)
        {
            var options = new CassandraJournalStorageOptions
            {
                TableName = tableName,
                CatalogTableName = catalogTableName,
            };

            Assert.Throws<ArgumentException>(options.Validate);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UseCassandraDurableJobs_RegistersJournaledDurableJobs(bool useServiceCollection)
    {
        var builder = new TestSiloBuilder();
        static void Configure(CassandraJournalStorageOptions options)
        {
            options.TableName = "durable_jobs_test";
            options.CatalogTableName = "durable_jobs_catalog_test";
            options.ConfigureClient(_ => throw new InvalidOperationException("The Cassandra session is not needed for this test."));
        }

        if (useServiceCollection)
        {
            Assert.Same(builder.Services, builder.Services.UseCassandraDurableJobs(Configure));
        }
        else
        {
            Assert.Same(builder, builder.UseCassandraDurableJobs(Configure));
        }

        Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(IJournalStorageProvider));
        Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(IJournalStorageCatalog));
        using var serviceProvider = builder.Services.BuildServiceProvider();
        var options = serviceProvider.GetRequiredService<IOptions<CassandraJournalStorageOptions>>().Value;
        Assert.Equal("durable_jobs_test", options.TableName);
        Assert.Equal("durable_jobs_catalog_test", options.CatalogTableName);
        Assert.Contains(builder.Services, descriptor => descriptor.ServiceType == typeof(IDurableJobsStorageInspector));
        var jsonOptions = serviceProvider.GetRequiredService<IOptions<JsonJournalOptions>>().Value;
        var durableJobsJsonContextType = typeof(DurableJob).Assembly.GetType("Orleans.Durable.Jobs.DurableJobsJsonContext", throwOnError: true)!;
        Assert.Contains(jsonOptions.SerializerOptions.TypeInfoResolverChain, resolver => durableJobsJsonContextType.IsInstanceOfType(resolver));
    }

    [Fact]
    public void CassandraJournalStorageOptions_RejectsInvalidBoundsAndIdentifiers()
    {
        Assert.Throws<ArgumentException>(() => new CassandraJournalStorageOptions { TableName = "1bad" }.Validate());
        Assert.Throws<ArgumentException>(() => new CassandraJournalStorageOptions { TableName = "bad-name" }.Validate());
        var whitespaceCatalog = Assert.Throws<ArgumentException>(() => new CassandraJournalStorageOptions { CatalogTableName = " " }.Validate());
        Assert.Equal(nameof(CassandraJournalStorageOptions.CatalogTableName), whitespaceCatalog.ParamName);
        Assert.Throws<ArgumentOutOfRangeException>(() => new CassandraJournalStorageOptions { MaxAppendBytes = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new CassandraJournalStorageOptions { RowSizeBytes = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new CassandraJournalStorageOptions { CompactionAppendCount = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new CassandraJournalStorageOptions { CompactionThresholdBytes = 0 }.Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => new CassandraJournalStorageOptions { ReadPageSize = 0 }.Validate());
        Assert.Throws<ArgumentException>(() => new CassandraJournalStorageOptions().ConfigureClient(" ", "orleans"));
        Assert.Throws<ArgumentException>(() => new CassandraJournalStorageOptions().ConfigureClient("Contact Points=localhost", " "));
        Assert.Throws<ArgumentNullException>(() => new CassandraJournalStorageOptions().ConfigureClient(sessionFactory: null!));
    }

    [Fact]
    public void AddCassandraJournalStorage_RegistersKeyedValidatorsAndRejectsMissingClient()
    {
        var builder = new TestSiloBuilder();
        builder.AddCassandraJournalStorage();
        builder.AddCassandraJournalStorage("named", options =>
        {
            options.TableName = "named_journal";
            options.ConfigureClient(_ => throw new InvalidOperationException("Not called during validation."));
        });

        using var serviceProvider = builder.Services.BuildServiceProvider();
        var validators = serviceProvider.GetServices<IConfigurationValidator>().ToArray();
        Assert.Equal(2, validators.Length);
        Assert.Throws<OrleansConfigurationException>(() => validators[0].ValidateConfiguration());
        validators[1].ValidateConfiguration();

        Assert.Throws<ArgumentNullException>(() => ((ISiloBuilder)null!).AddCassandraJournalStorage());
        Assert.Throws<ArgumentException>(() => builder.AddCassandraJournalStorage(" ", _ => { }));
        Assert.Throws<ArgumentNullException>(() => ((ISiloBuilder)null!).UseCassandraDurableJobs(_ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.UseCassandraDurableJobs(null!));
        Assert.Throws<ArgumentNullException>(() => ((IServiceCollection)null!).UseCassandraDurableJobs(_ => { }));
        Assert.Throws<ArgumentNullException>(() => builder.Services.UseCassandraDurableJobs(null!));
    }

    private sealed class TestSiloBuilder : ISiloBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();
    }
}
