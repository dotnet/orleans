namespace Orleans.Persistence.Cosmos;

/// <summary>
/// Gets document and partition identifiers for grain state documents.
/// </summary>
public interface IDocumentIdProvider
{
    /// <summary>
    /// Gets the document identifier for the specified grain.
    /// </summary>
    /// <param name="grainType">The grain type.</param>
    /// <param name="grainId">The grain identifier.</param>
    /// <returns>The document id and partition key.</returns>
    ValueTask<(string DocumentId, string PartitionKey)> GetDocumentIdentifiers(string grainType, GrainId grainId);

    /// <summary>
    /// Gets the document identifier and the ordered partition key components for the specified grain.
    /// </summary>
    /// <remarks>
    /// Override this method to use Cosmos DB hierarchical partition keys: return between one and three
    /// components, ordered from the first partition key level to the last, and configure the matching
    /// paths via <see cref="CosmosGrainStorageOptions.PartitionKeyPaths"/>. The default implementation
    /// wraps the single partition key returned by <see cref="GetDocumentIdentifiers"/>, so existing
    /// implementations keep working unchanged.
    /// </remarks>
    /// <param name="grainType">The grain type.</param>
    /// <param name="grainId">The grain identifier.</param>
    /// <returns>The document id and the ordered partition key components.</returns>
    async ValueTask<(string DocumentId, IReadOnlyList<string> PartitionKeyComponents)> GetHierarchicalDocumentIdentifiers(string grainType, GrainId grainId)
    {
        var (documentId, partitionKey) = await GetDocumentIdentifiers(grainType, grainId).ConfigureAwait(false);
        return (documentId, new[] { partitionKey });
    }
}
