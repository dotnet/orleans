namespace Orleans.Persistence.Cosmos;

/// <summary>
/// Builds and validates Cosmos DB partition keys, including hierarchical partition keys.
/// </summary>
internal static class CosmosPartitionKey
{
    /// <summary>
    /// The maximum number of levels in a Cosmos DB hierarchical partition key.
    /// </summary>
    internal const int MaxLevels = 3;

    /// <summary>
    /// The document fields which hold the partition key components, in level order.
    /// </summary>
    internal static readonly string[] ComponentFields = { "PartitionKey", "PartitionKey2", "PartitionKey3" };

    /// <summary>
    /// Builds a <see cref="PartitionKey"/> from one to three ordered components.
    /// </summary>
    internal static PartitionKey Build(IReadOnlyList<string> components)
    {
        ValidateComponents(components);

        if (components.Count == 1)
        {
            return new PartitionKey(components[0]);
        }

        var builder = new PartitionKeyBuilder();
        foreach (var component in components)
        {
            builder.Add(component);
        }

        return builder.Build();
    }

    /// <summary>
    /// Validates that the components form a legal partition key. A single empty-string component is
    /// preserved for compatibility with existing single-level providers, since it is a valid Cosmos DB
    /// partition key; hierarchical components must be non-empty.
    /// </summary>
    internal static void ValidateComponents(IReadOnlyList<string> components)
    {
        ArgumentNullException.ThrowIfNull(components);
        if (components.Count is < 1 or > MaxLevels)
        {
            throw new OrleansConfigurationException(
                $"A Cosmos DB partition key must have between 1 and {MaxLevels} components, but {components.Count} were provided.");
        }

        foreach (var component in components)
        {
            if (component is null || (components.Count > 1 && component.Length == 0))
            {
                throw new OrleansConfigurationException("Hierarchical Cosmos DB partition key components must not be null or empty.");
            }
        }
    }

    /// <summary>
    /// Validates that an existing container's partition key paths match the configured paths and
    /// returns the first path. Callers must read <see cref="ContainerProperties.PartitionKeyPaths"/>
    /// rather than <see cref="ContainerProperties.PartitionKeyPath"/>, which the Cosmos DB SDK only
    /// supports for single-level keys.
    /// </summary>
    internal static string ValidateContainerPaths(
        string containerName,
        IReadOnlyList<string> containerPaths,
        IReadOnlyList<string> configuredPaths)
    {
        ArgumentNullException.ThrowIfNull(containerPaths);
        ArgumentNullException.ThrowIfNull(configuredPaths);
        if (!containerPaths.SequenceEqual(configuredPaths))
        {
            throw new OrleansConfigurationException(
                $"Cosmos DB container '{containerName}' has partition key paths [{string.Join(", ", containerPaths)}] " +
                $"which do not match the configured paths [{string.Join(", ", configuredPaths)}].");
        }

        return containerPaths[0];
    }

    /// <summary>
    /// Validates configured partition key paths. A single path may be any document field, preserving
    /// existing configurations such as <c>/PartitionKey</c> and <c>/GrainType</c>. Hierarchical
    /// configurations must use the fields which hold the components, in level order:
    /// <c>/PartitionKey</c>, <c>/PartitionKey2</c> and optionally <c>/PartitionKey3</c>.
    /// </summary>
    internal static void ValidatePaths(IReadOnlyList<string> paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        if (paths.Count is < 1 or > MaxLevels)
        {
            throw new OrleansConfigurationException(
                $"Cosmos DB partition key paths must contain between 1 and {MaxLevels} paths, but {paths.Count} were configured.");
        }

        foreach (var path in paths)
        {
            if (string.IsNullOrWhiteSpace(path) || !path.StartsWith('/'))
            {
                throw new OrleansConfigurationException($"Cosmos DB partition key path '{path}' must start with '/'.");
            }
        }

        if (paths.Count > 1)
        {
            for (var i = 0; i < paths.Count; i++)
            {
                var expected = $"/{ComponentFields[i]}";
                if (!string.Equals(paths[i], expected, StringComparison.Ordinal))
                {
                    throw new OrleansConfigurationException(
                        $"Hierarchical partition key path level {i + 1} must be '{expected}' so that it matches the stored document field, but '{paths[i]}' was configured.");
                }
            }
        }
    }
}
