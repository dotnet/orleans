using Orleans.Providers;
using Orleans.Runtime;

namespace Orleans.Durable.Journaling;

internal sealed class CassandraJournalStorageOptionsValidator(
    CassandraJournalStorageOptions options,
    string name = ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME) : IConfigurationValidator
{
    public void ValidateConfiguration()
    {
        ArgumentNullException.ThrowIfNull(options);

        if (!options.HasSessionFactory)
        {
            throw new OrleansConfigurationException(
                $"Invalid configuration for {nameof(CassandraJournalStorageProvider)} '{name}'. Call {nameof(CassandraJournalStorageOptions)}.{nameof(CassandraJournalStorageOptions.ConfigureClient)} before starting the silo.");
        }

        try
        {
            options.Validate();
        }
        catch (ArgumentException exception)
        {
            throw new OrleansConfigurationException(
                $"Invalid configuration for {nameof(CassandraJournalStorageProvider)} '{name}': {exception.Message}",
                exception);
        }
    }
}
