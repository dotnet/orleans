using Cassandra;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Tests;
using TestExtensions;
using Xunit;

namespace Tester.Cassandra.Journaling;

[TestSuite("BVT")]
[TestProvider("Cassandra")]
[TestArea("Journaling")]
[TestCategory("BVT")]
[TestCategory("Cassandra")]
[Collection("Cassandra journal storage")]
public sealed class CassandraJournalStorageConformanceTests(CassandraJournalContainer container) : JournalStorageConformanceTests
{
    private static readonly IReadOnlySet<JournalStorageFaultKind> FaultsSupported =
        new HashSet<JournalStorageFaultKind> { JournalStorageFaultKind.LoseResponse };

    private readonly string _tableName = $"jc_{Guid.NewGuid():N}";
    private readonly List<(CassandraJournalStorageProvider Provider, ServiceProvider Services)> _providers = [];
    private ISession? _session;

    protected override long? MaxAppendBytes => 2 * 1024 * 1024;

    protected override IReadOnlySet<JournalStorageFaultKind> SupportedFaults => FaultsSupported;

    protected override async ValueTask<IJournalStorageProvider> CreateProviderAsync(
        JournalStorageFaultInjector? faults,
        CancellationToken cancellationToken)
    {
        var session = await container.GetSessionAsync(cancellationToken);
        _session = session;
        var providerSession = faults is null
            ? session
            : new CassandraSessionFailureDecorator(session, faults);
        var options = new CassandraJournalStorageOptions { TableName = _tableName };
        options.ConfigureClient(_ => Task.FromResult(providerSession));
        var services = new ServiceCollection().BuildServiceProvider();
        var provider = new CassandraJournalStorageProvider(
            Options.Create(options),
            Options.Create(new JournaledStateManagerOptions { JournalFormatKey = "json" }),
            services,
            NullLogger<CassandraJournalStorage>.Instance);
        await provider.InitializeAsync(cancellationToken);
        _providers.Add((provider, services));
        return provider;
    }

    public override async ValueTask DisposeAsync()
    {
        foreach (var (provider, services) in _providers)
        {
            await provider.CloseAsync(CancellationToken.None);
            await services.DisposeAsync();
        }

        _providers.Clear();
        if (_session is { } session)
        {
            await session.ExecuteAsync(new SimpleStatement($"DROP TABLE IF EXISTS {_tableName}"));
            await session.ExecuteAsync(new SimpleStatement($"DROP TABLE IF EXISTS {_tableName}_catalog"));
        }
    }
}
