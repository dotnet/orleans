using System.Diagnostics;
using System.Net;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization.Serializers;
using Orleans.Storage;

namespace Orleans.Persistence.Cosmos;

/// <summary>
/// Stores Orleans grain state in Azure Cosmos DB.
/// </summary>
public sealed partial class CosmosGrainStorage : IGrainStorage, ILifecycleParticipant<ISiloLifecycle>
{
    private const string ANY_ETAG = "*";
    private const string GRAINTYPE_PARTITION_KEY_PATH = "/GrainType";
    private readonly ILogger _logger;
    private readonly CosmosGrainStorageOptions _options;
    private readonly string _name;
    private readonly IServiceProvider _serviceProvider;
    private readonly string _serviceId;
    private string _partitionKeyPath;
    private readonly IDocumentIdProvider _documentIdProvider;
    private readonly IActivatorProvider _activatorProvider;
    private readonly ICosmosOperationExecutor _executor;
    private CosmosClient _client = default!;
    private Container _container = default!;

    /// <summary>
    /// Initializes a new instance of the <see cref="CosmosGrainStorage"/> class.
    /// </summary>
    /// <param name="name">The storage provider name.</param>
    /// <param name="options">The storage provider options.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="clusterOptions">The cluster options.</param>
    /// <param name="documentIdProvider">The provider used to create Cosmos DB document identifiers.</param>
    /// <param name="activatorProvider">The provider used to create grain state instances.</param>
    /// <exception cref="ArgumentNullException">
    /// <paramref name="options"/> or <paramref name="clusterOptions"/> is <see langword="null"/>.
    /// </exception>
    public CosmosGrainStorage(
        string name,
        CosmosGrainStorageOptions options,
        ILoggerFactory loggerFactory,
        IServiceProvider serviceProvider,
        IOptions<ClusterOptions> clusterOptions,
        IDocumentIdProvider documentIdProvider,
        IActivatorProvider activatorProvider)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(clusterOptions);

        _logger = loggerFactory.CreateLogger<CosmosGrainStorage>();
        _options = options;
        _name = name;
        _serviceProvider = serviceProvider;
        _serviceId = clusterOptions.Value.ServiceId;
        _documentIdProvider = documentIdProvider;
        _activatorProvider = activatorProvider;
        _executor = options.OperationExecutor;
        CosmosPartitionKey.ValidatePaths(_options.EffectivePartitionKeyPaths);
        _partitionKeyPath = _options.EffectivePartitionKeyPaths[0];
    }

    /// <inheritdoc/>
    public Task ReadStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        => ReadStateAsync(grainType, grainId, grainState, CancellationToken.None);

    /// <inheritdoc/>
    public async Task ReadStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grainState);
        cancellationToken.ThrowIfCancellationRequested();

        var (id, partitionKeyComponents) = await _documentIdProvider.GetHierarchicalDocumentIdentifiers(grainType, grainId);
        var partitionKey = string.Join("/", partitionKeyComponents);
        cancellationToken.ThrowIfCancellationRequested();

        LogTraceReadingState(grainType, id, grainId, _options.ContainerName, partitionKey);

        var pk = BuildPartitionKey(partitionKeyComponents);
        try
        {
            var entity = await _executor.ExecuteOperation(static args =>
            {
                var (self, id, pk, cancellationToken) = args;
                return self._container.ReadItemAsync<GrainStateEntity<T>>(id, pk, cancellationToken: cancellationToken);
            },
            (this, id, pk, cancellationToken), cancellationToken).ConfigureAwait(false);

            if (entity.Resource.State != null)
            {
                grainState.State = entity.Resource.State;
                grainState.RecordExists = true;
            }
            else
            {
                grainState.State = CreateInstance<T>();
                grainState.RecordExists = false;
            }

            grainState.ETag = entity.Resource.ETag;
        }
        catch (CosmosException dce)
        {
            if (dce.StatusCode == HttpStatusCode.NotFound)
            {
                // State is new, just activate a default and return.
                ResetGrainState(grainState);
                return;
            }

            LogErrorReadingState(dce, grainType, id);
            WrappedException.CreateAndRethrow(dce);
            throw;
        }
        catch (Exception exc) when (exc is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogErrorReadingState(exc, grainType, id);
            WrappedException.CreateAndRethrow(exc);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task WriteStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        => WriteStateAsync(grainType, grainId, grainState, CancellationToken.None);

    /// <inheritdoc/>
    public async Task WriteStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grainState);
        cancellationToken.ThrowIfCancellationRequested();

        var (id, partitionKeyComponents) = await _documentIdProvider.GetHierarchicalDocumentIdentifiers(grainType, grainId);
        var partitionKey = string.Join("/", partitionKeyComponents);
        cancellationToken.ThrowIfCancellationRequested();

        LogTraceWritingState(grainType, id, grainId, grainState.ETag, _options.ContainerName, partitionKey);

        ItemResponse<GrainStateEntity<T>>? response = null;

        var pk = BuildPartitionKey(partitionKeyComponents);

        try
        {
            var entity = new GrainStateEntity<T>
            {
                ETag = grainState.ETag,
                Id = id,
                GrainType = grainType,
                State = grainState.State,
                PartitionKey = partitionKeyComponents[0],
                PartitionKey2 = partitionKeyComponents.Count > 1 ? partitionKeyComponents[1] : null,
                PartitionKey3 = partitionKeyComponents.Count > 2 ? partitionKeyComponents[2] : null
            };

            if (string.IsNullOrWhiteSpace(grainState.ETag))
            {
                response = await _executor.ExecuteOperation(
                    static args =>
                    {
                        var (self, entity, pk, cancellationToken) = args;
                        return self._container.CreateItemAsync(entity, pk, cancellationToken: cancellationToken);
                    },
                    (this, entity, pk, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            else if (grainState.ETag == ANY_ETAG)
            {
                var requestOptions = new ItemRequestOptions { IfMatchEtag = grainState.ETag };
                response = await _executor.ExecuteOperation(
                    static args =>
                    {
                        var (self, entity, pk, requestOptions, cancellationToken) = args;
                        return self._container.UpsertItemAsync(entity, pk, requestOptions, cancellationToken);
                    },
                    (this, entity, pk, requestOptions, cancellationToken), cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var requestOptions = new ItemRequestOptions { IfMatchEtag = grainState.ETag };
                response = await _executor.ExecuteOperation(
                    static args =>
                    {
                        var (self, entity, pk, requestOptions, cancellationToken) = args;
                        return self._container.ReplaceItemAsync(entity, entity.Id, pk, requestOptions, cancellationToken);
                    },
                    (this, entity, pk, requestOptions, cancellationToken), cancellationToken).ConfigureAwait(false);
            }

            grainState.ETag = response.Resource.ETag;
            grainState.RecordExists = true;
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            throw new CosmosConditionNotSatisfiedException(grainType, grainId, _options.ContainerName, "Unknown", grainState.ETag);
        }
        catch (Exception exc) when (exc is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogErrorWritingState(exc, grainType, id);
            WrappedException.CreateAndRethrow(exc);
            throw;
        }
    }

    /// <inheritdoc/>
    public Task ClearStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState)
        => ClearStateAsync(grainType, grainId, grainState, CancellationToken.None);

    /// <inheritdoc/>
    public async Task ClearStateAsync<T>(string grainType, GrainId grainId, IGrainState<T> grainState, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(grainState);
        cancellationToken.ThrowIfCancellationRequested();

        var (id, partitionKeyComponents) = await _documentIdProvider.GetHierarchicalDocumentIdentifiers(grainType, grainId);
        var partitionKey = string.Join("/", partitionKeyComponents);
        cancellationToken.ThrowIfCancellationRequested();

        LogTraceClearingState(grainType, id, grainId, grainState.ETag, _options.DeleteStateOnClear, _options.ContainerName, partitionKey);

        var pk = BuildPartitionKey(partitionKeyComponents);
        var requestOptions = new ItemRequestOptions { IfMatchEtag = grainState.ETag };
        try
        {
            if (_options.DeleteStateOnClear)
            {
                if (string.IsNullOrWhiteSpace(grainState.ETag))
                {
                    try
                    {
                        var entity = await _executor.ExecuteOperation(static args =>
                        {
                            var (self, id, pk, cancellationToken) = args;
                            return self._container.ReadItemAsync<GrainStateEntity<T>>(id, pk, cancellationToken: cancellationToken);
                        },
                        (this, id, pk, cancellationToken), cancellationToken).ConfigureAwait(false);

                        // State exists but the current activation has not observed state creation. Therefore, we have inconsistent
                        // state and should throw to give the grain a chance to deactivate and recover.
                        throw new CosmosConditionNotSatisfiedException(grainType, grainId, _options.ContainerName, "None", entity.ETag);
                    }
                    catch (CosmosException dce) when (dce.StatusCode == HttpStatusCode.NotFound)
                    {
                        // Ignore, since this is the expected outcome.
                        // All other exceptions will be handled by the outer catch blocks.
                    }
                }
                else
                {
                    await _executor.ExecuteOperation(static args =>
                    {
                        var (self, id, pk, requestOptions, cancellationToken) = args;
                        return self._container.DeleteItemAsync<GrainStateEntity<T>>(id, pk, requestOptions, cancellationToken);
                    },
                    (this, id, pk, requestOptions, cancellationToken), cancellationToken);
                }

                ResetGrainState(grainState);
            }
            else
            {
                var entity = new GrainStateEntity<T>
                {
                    ETag = grainState.ETag,
                    Id = id,
                    GrainType = grainType,
                    State = default,
                    PartitionKey = partitionKeyComponents[0],
                    PartitionKey2 = partitionKeyComponents.Count > 1 ? partitionKeyComponents[1] : null,
                    PartitionKey3 = partitionKeyComponents.Count > 2 ? partitionKeyComponents[2] : null
                };

                var response = await _executor.ExecuteOperation(static args =>
                {
                    var (self, grainState, entity, pk, requestOptions, cancellationToken) = args;
                    return grainState.ETag switch
                    {
                        null or { Length: 0 } => self._container.CreateItemAsync(entity, pk, cancellationToken: cancellationToken),
                        ANY_ETAG => self._container.ReplaceItemAsync(entity, entity.Id, pk, requestOptions, cancellationToken),
                        _ => self._container.ReplaceItemAsync(entity, entity.Id, pk, requestOptions, cancellationToken),
                    };
                },
                (this, grainState, entity, pk, requestOptions, cancellationToken), cancellationToken).ConfigureAwait(false);

                grainState.ETag = response.Resource.ETag;
                grainState.RecordExists = false;
                grainState.State = CreateInstance<T>();
            }
        }
        catch (CosmosException ex) when (ex.StatusCode is HttpStatusCode.PreconditionFailed or HttpStatusCode.Conflict or HttpStatusCode.NotFound)
        {
            throw new CosmosConditionNotSatisfiedException(grainType, grainId, _options.ContainerName, "Unknown", grainState.ETag ?? "Unknown");
        }
        catch (Exception exc) when (exc is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            LogErrorClearingState(exc, grainType, id);
            WrappedException.CreateAndRethrow(exc);
            throw;
        }
    }

    /// <inheritdoc/>
    public void Participate(ISiloLifecycle lifecycle)
    {
        lifecycle.Subscribe(OptionFormattingUtilities.Name<CosmosGrainStorage>(_name), _options.InitStage, Init);
    }

    private async Task Init(CancellationToken ct)
    {
        var stopWatch = Stopwatch.StartNew();

        try
        {
            LogDebugInit(_name, _serviceId, _options.ContainerName, _options.DeleteStateOnClear);

            await InitializeCosmosClient().ConfigureAwait(false);

            if (_options.IsResourceCreationEnabled)
            {
                if (_options.CleanResourcesOnInitialization)
                {
                    await TryDeleteDatabase().ConfigureAwait(false);
                }

                await TryCreateResources().ConfigureAwait(false);
            }

            _container = _client.GetContainer(_options.DatabaseName, _options.ContainerName);
            if (!_options.IsResourceCreationEnabled)
            {
                // Validate pre-provisioned containers too, so a partition key mismatch fails at
                // startup instead of surfacing as missing-state reads or failed writes.
                var containerResponse = await _container.ReadContainerAsync(cancellationToken: ct).ConfigureAwait(false);
                ValidateContainer(containerResponse.Resource);
            }

            stopWatch.Stop();
            LogDebugInitializingProvider(_name, GetType().Name, _options.InitStage, stopWatch.ElapsedMilliseconds);
        }
        catch (Exception ex)
        {
            stopWatch.Stop();
            LogErrorInitializationFailed(ex, _name, GetType().Name, _options.InitStage, stopWatch.ElapsedMilliseconds);
            WrappedException.CreateAndRethrow(ex);
            throw;
        }
    }

    private async Task InitializeCosmosClient()
    {
        try
        {
            _client = await _options.CreateClient(_serviceProvider).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            LogErrorInitializingClient(ex);
            WrappedException.CreateAndRethrow(ex);
            throw;
        }
    }

    private async Task TryCreateResources()
    {
        var dbResponse = await _client.CreateDatabaseIfNotExistsAsync(_options.DatabaseName, _options.DatabaseThroughput);
        var db = dbResponse.Database;

        var partitionKeyPaths = _options.EffectivePartitionKeyPaths;
        var stateContainer = partitionKeyPaths.Count == 1
            ? new ContainerProperties(_options.ContainerName, partitionKeyPaths[0])
            : new ContainerProperties(_options.ContainerName, partitionKeyPaths.ToList());
        stateContainer.IndexingPolicy.IndexingMode = IndexingMode.Consistent;
        stateContainer.IndexingPolicy.ExcludedPaths.Add(new ExcludedPath { Path = "/*" });
        stateContainer.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = $"/{nameof(GrainStateEntity<object>.GrainType)}/?" });
        foreach (var partitionKeyPath in partitionKeyPaths)
        {
            stateContainer.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = ToScalarIndexPath(partitionKeyPath) });
        }

        if (_options.StateFieldsToIndex != null)
        {
            foreach (var idx in _options.StateFieldsToIndex)
            {
                var path = idx.StartsWith("/", StringComparison.Ordinal) ? idx[1..] : idx;
                stateContainer.IndexingPolicy.IncludedPaths.Add(new IncludedPath { Path = $"/\"State\"/\"{path}\"/?" });
            }
        }

        const int maxRetries = 3;
        for (var retry = 0; retry <= maxRetries; ++retry)
        {
            var containerResponse = await db.CreateContainerIfNotExistsAsync(stateContainer, _options.ContainerThroughputProperties);

            if (containerResponse.StatusCode == HttpStatusCode.OK || containerResponse.StatusCode == HttpStatusCode.Created)
            {
                ValidateContainer(containerResponse.Resource);
            }

            if (retry == maxRetries || dbResponse.StatusCode != HttpStatusCode.Created || containerResponse.StatusCode == HttpStatusCode.Created)
            {
                break;  // Apparently some throttling logic returns HttpStatusCode.OK (not 429) when the collection wasn't created in a new DB.
            }
            await Task.Delay(1000);
        }
    }

    private async Task TryDeleteDatabase()
    {
        try
        {
            await _client.GetDatabase(_options.DatabaseName).DeleteAsync().ConfigureAwait(false);
        }
        catch (CosmosException dce) when (dce.StatusCode == HttpStatusCode.NotFound)
        {
            return;
        }
        catch (Exception ex)
        {
            LogErrorDeletingDatabase(ex);
            WrappedException.CreateAndRethrow(ex);
            throw;
        }
    }

    private void ValidateContainer(ContainerProperties container)
    {
        // PartitionKeyPath throws for hierarchical containers, so always read PartitionKeyPaths first.
        // It can be empty for a single-level container, in which case PartitionKeyPath is safe to read.
        var containerPaths = container.PartitionKeyPaths;
        if (containerPaths is null or { Count: 0 })
        {
            containerPaths = _options.EffectivePartitionKeyPaths.Count == 1
                ? new[] { container.PartitionKeyPath }
                : Array.Empty<string>();
        }

        // Containers created by older versions may use /GrainType even though the current
        // default is /PartitionKey. Preserve that adoption only when hierarchical paths
        // were not configured; explicit configurations remain strictly validated.
        _partitionKeyPath = _options.PartitionKeyPaths is null &&
            containerPaths.Count == 1 &&
            containerPaths[0] == GRAINTYPE_PARTITION_KEY_PATH
                ? GRAINTYPE_PARTITION_KEY_PATH
                : CosmosPartitionKey.ValidateContainerPaths(
                    _options.ContainerName, containerPaths, _options.EffectivePartitionKeyPaths);
        if (_partitionKeyPath == GRAINTYPE_PARTITION_KEY_PATH &&
            (_documentIdProvider is not DefaultDocumentIdProvider defaultProvider || defaultProvider.HasCustomPartitionKeyProvider))
            throw new OrleansConfigurationException("Custom document id or partition key providers are not compatible with partition key path set to /GrainType");
    }

    private static string ToScalarIndexPath(string path)
    {
        if (path.EndsWith("/?", StringComparison.Ordinal))
        {
            return path;
        }

        return path.EndsWith("/", StringComparison.Ordinal) ? $"{path}?" : $"{path}/?";
    }

    private PartitionKey BuildPartitionKey(IReadOnlyList<string> partitionKeyComponents)
    {
        var configuredLevels = _options.EffectivePartitionKeyPaths.Count;
        if (partitionKeyComponents.Count != configuredLevels)
        {
            throw new OrleansConfigurationException(
                $"The document id provider returned {partitionKeyComponents.Count} partition key component(s), but {configuredLevels} level(s) are configured. " +
                "Configure CosmosGrainStorageOptions.PartitionKeyPaths to match the components returned by IDocumentIdProvider.GetHierarchicalDocumentIdentifiers.");
        }

        return CosmosPartitionKey.Build(partitionKeyComponents);
    }

    private void ResetGrainState<T>(IGrainState<T> grainState)
    {
        grainState.State = CreateInstance<T>();
        grainState.ETag = null;
        grainState.RecordExists = false;
    }

    private T CreateInstance<T>() => _activatorProvider.GetActivator<T>().Create();

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message = "Reading: GrainType={GrainType} Key={Id} GrainId={GrainId} from Container={Container} with PartitionKey={PartitionKey}"
    )]
    private partial void LogTraceReadingState(string grainType, string id, GrainId grainId, string container, string partitionKey);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failure reading state for Grain Type {GrainType} with Id {Id}"
    )]
    private partial void LogErrorReadingState(Exception exception, string grainType, string id);

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message = "Writing: GrainType={GrainType} Key={Id} GrainId={GrainId} ETag={ETag} from Container={Container} with PartitionKey={PartitionKey}"
    )]
    private partial void LogTraceWritingState(string grainType, string id, GrainId grainId, string? eTag, string container, string partitionKey);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failure writing state for Grain Type {GrainType} with Id {Id}"
    )]
    private partial void LogErrorWritingState(Exception exception, string grainType, string id);

    [LoggerMessage(
        Level = LogLevel.Trace,
        Message = "Clearing: GrainType={GrainType} Key={Id} GrainId={GrainId} ETag={ETag} DeleteStateOnClear={DeleteStateOnClear} from Container={Container} with PartitionKey {PartitionKey}"
    )]
    private partial void LogTraceClearingState(string grainType, string id, GrainId grainId, string? eTag, bool deleteStateOnClear, string container, string partitionKey);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failure clearing state for Grain Type {GrainType} with Id {Id}"
    )]
    private partial void LogErrorClearingState(Exception exception, string grainType, string id);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Initializing: Name={Name} ServiceId={ServiceId} Collection={Collection} DeleteStateOnClear={DeleteStateOnClear}"
    )]
    private partial void LogDebugInit(string name, string serviceId, string collection, bool deleteStateOnClear);

    [LoggerMessage(
        Level = LogLevel.Debug,
        Message = "Initializing provider {ProviderName} of type {ProviderType} in stage {Stage} took {ElapsedMilliseconds} milliseconds"
    )]
    private partial void LogDebugInitializingProvider(string providerName, string providerType, int stage, long elapsedMilliseconds);

    [LoggerMessage(
        EventId = (int)ErrorCode.Provider_ErrorFromInit,
        Level = LogLevel.Error,
        Message = "Initialization failed for provider {ProviderName} of type {ProviderType} in stage {Stage} in {ElapsedMilliseconds} milliseconds"
    )]
    private partial void LogErrorInitializationFailed(Exception exception, string providerName, string providerType, int stage, long elapsedMilliseconds);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Error initializing Azure Cosmos DB client for grain storage provider"
    )]
    private partial void LogErrorInitializingClient(Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Error deleting Azure Cosmos DB database"
    )]
    private partial void LogErrorDeletingDatabase(Exception exception);
}

/// <summary>
/// Creates configured <see cref="CosmosGrainStorage"/> instances.
/// </summary>
public static class CosmosStorageFactory
{
    /// <summary>
    /// Creates a Cosmos DB grain storage provider with the specified name.
    /// </summary>
    /// <param name="services">The service provider.</param>
    /// <param name="name">The storage provider name.</param>
    /// <returns>The configured grain storage provider.</returns>
    public static CosmosGrainStorage Create(IServiceProvider services, string name)
    {
        var optionsMonitor = services.GetRequiredService<IOptionsMonitor<CosmosGrainStorageOptions>>();
        var clusterOptions = services.GetRequiredService<IOptions<ClusterOptions>>();
        var documentIdProvider = services.GetKeyedService<IDocumentIdProvider>(name);
        if (documentIdProvider is null)
        {
#pragma warning disable CS0618 // Type or member is obsolete
            var partitionKeyProvider = services.GetKeyedService<IPartitionKeyProvider>(name)
                ?? services.GetRequiredService<IPartitionKeyProvider>();
#pragma warning restore CS0618 // Type or member is obsolete
            documentIdProvider = partitionKeyProvider is DefaultPartitionKeyProvider
                ? services.GetRequiredService<IDocumentIdProvider>()
                : new DefaultDocumentIdProvider(clusterOptions, partitionKeyProvider);
        }

        var loggerFactory = services.GetRequiredService<ILoggerFactory>();
        var activatorProvider = services.GetRequiredService<IActivatorProvider>();
        return new CosmosGrainStorage(
            name,
            optionsMonitor.Get(name),
            loggerFactory,
            services,
            clusterOptions,
            documentIdProvider,
            activatorProvider);
    }
}
