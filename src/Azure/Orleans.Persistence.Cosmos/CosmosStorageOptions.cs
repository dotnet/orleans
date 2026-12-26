using Orleans.Core;

namespace Orleans.Persistence.Cosmos;

/// <summary>
/// Options for Azure Cosmos DB grain persistence.
/// </summary>
public class CosmosGrainStorageOptions : CosmosOptions
{
    private const string ORLEANS_STORAGE_CONTAINER = "OrleansStorage";

    /// <summary>
    /// The default silo lifecycle stage at which the storage provider is initialized.
    /// </summary>
    public const int DEFAULT_INIT_STAGE = ServiceLifecycleStage.ApplicationServices;
    private const string DEFAULT_PARTITION_KEY_PATH = "/PartitionKey";

    /// <summary>
    /// Stage of silo lifecycle where storage should be initialized. Storage must be initialized prior to use.
    /// </summary>
    public int InitStage { get; set; } = DEFAULT_INIT_STAGE;

    /// <summary>
    /// Gets or sets a value indicating whether state should be deleted when <see cref="IStorage.ClearStateAsync()"/> is called.
    /// </summary>
    public bool DeleteStateOnClear { get; set; }

    /// <summary>
    /// List of JSON path strings.
    /// Each entry on this list represents a property in the State Object that will be included in the document index.
    /// The default is to not add any property in the State object.
    /// </summary>
    public List<string> StateFieldsToIndex { get; set; } = new();

    /// <summary>
    /// Gets or sets the partition key path for the Cosmos DB container.
    /// </summary>
    public string PartitionKeyPath { get; set; } = DEFAULT_PARTITION_KEY_PATH;

    /// <summary>
    /// Gets or sets the ordered partition key paths for a container which uses Cosmos DB
    /// hierarchical partition keys. When set, this takes precedence over <see cref="PartitionKeyPath"/>.
    /// Configure two or three paths matching the stored document fields, in level order:
    /// <c>/PartitionKey</c>, <c>/PartitionKey2</c> and optionally <c>/PartitionKey3</c>, and return the
    /// same number of components from
    /// <see cref="IDocumentIdProvider.GetHierarchicalDocumentIdentifiers"/>.
    /// Leave unset for the existing single-level partition key behaviour.
    /// </summary>
    public List<string>? PartitionKeyPaths { get; set; }

    /// <summary>
    /// Gets the effective ordered partition key paths for the container.
    /// </summary>
    internal IReadOnlyList<string> EffectivePartitionKeyPaths =>
        PartitionKeyPaths is { Count: > 0 } ? PartitionKeyPaths : new[] { PartitionKeyPath };

    /// <summary>
    /// Initializes a new <see cref="CosmosGrainStorageOptions"/> instance.
    /// </summary>
    public CosmosGrainStorageOptions()
    {
        ContainerName = ORLEANS_STORAGE_CONTAINER;
    }
}
