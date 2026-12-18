using System;
using System.Collections.Generic;
using System.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.GrainReferences;
using Orleans.Metadata;
using Orleans.Runtime.GrainDirectory;
using Orleans.Runtime.Scheduler;
using Orleans.Runtime.Placement;
using Orleans.Serialization.Session;
using Orleans.Serialization.TypeSystem;

namespace Orleans.Runtime;

/// <summary>
/// Functionality which is shared between all instances of a grain type.
/// </summary>
public sealed class GrainTypeSharedContext
{
    private readonly IServiceProvider _serviceProvider;
    private readonly Dictionary<Type, object> _components = [];
    private Action<IGrainContext>? _activationSetup;
    private bool _configurationCompleted;

    /// <summary>
    /// Initializes a new instance of the <see cref="GrainTypeSharedContext"/> class.
    /// </summary>
    /// <param name="grainType">The grain type represented by this context.</param>
    /// <param name="clusterManifestProvider">The provider for cluster grain manifests.</param>
    /// <param name="grainClassMap">The mapping from grain types to implementation classes.</param>
    /// <param name="placementStrategyResolver">The resolver for the grain type's placement strategy.</param>
    /// <param name="messagingOptions">The silo messaging options.</param>
    /// <param name="collectionOptions">The activation collection options.</param>
    /// <param name="schedulingOptions">The grain scheduling options.</param>
    /// <param name="grainRuntime">The grain runtime.</param>
    /// <param name="loggerFactory">The logger factory.</param>
    /// <param name="grainReferenceActivator">The grain reference activator.</param>
    /// <param name="serviceProvider">The service provider.</param>
    /// <param name="serializerSessionPool">The serializer session pool.</param>
    /// <exception cref="KeyNotFoundException">A grain implementation class is not registered for <paramref name="grainType"/>.</exception>
    public GrainTypeSharedContext(
        GrainType grainType,
        IClusterManifestProvider clusterManifestProvider,
        GrainClassMap grainClassMap,
        PlacementStrategyResolver placementStrategyResolver,
        IOptions<SiloMessagingOptions> messagingOptions,
        IOptions<GrainCollectionOptions> collectionOptions,
        IOptions<SchedulingOptions> schedulingOptions,
        IGrainRuntime grainRuntime,
        ILoggerFactory loggerFactory,
        GrainReferenceActivator grainReferenceActivator,
        IServiceProvider serviceProvider,
        SerializerSessionPool serializerSessionPool)
    {
        if (!grainClassMap.TryGetGrainClass(grainType, out var grainClass))
        {
            throw new KeyNotFoundException($"Could not find corresponding grain class for grain of type {grainType}");
        }

        CatalogInstruments = serviceProvider.GetRequiredService<CatalogInstruments>();
        GrainTypeMetrics = CatalogInstruments.GetGrainTypeMetrics(grainType);
        Interlocked.CompareExchange(ref GrainTypeMetrics.GrainClassName, RuntimeTypeNameFormatter.Format(grainClass), null);
        SerializerSessionPool = serializerSessionPool;
        Logger = loggerFactory.CreateLogger("Orleans.Grain");
        SchedulerLogger = loggerFactory.CreateLogger<WorkItemGroup>();
        MessagingOptions = messagingOptions.Value;
        GrainReferenceActivator = grainReferenceActivator;
        _serviceProvider = serviceProvider;
        MaxWarningRequestProcessingTime = messagingOptions.Value.ResponseTimeout.Multiply(5);
        MaxRequestProcessingTime = messagingOptions.Value.MaxRequestProcessingTime;
        PlacementStrategy = placementStrategyResolver.GetPlacementStrategy(grainType);
        var grainDirectoryResolver = serviceProvider.GetRequiredService<GrainDirectoryResolver>();
        GrainDirectory = PlacementStrategy.IsUsingGrainDirectory ? grainDirectoryResolver.Resolve(grainType) : null;
        SchedulingOptions = schedulingOptions.Value;
        Runtime = grainRuntime;
        MigrationManager = _serviceProvider.GetService<IActivationMigrationManager>();
        GrainInstruments = serviceProvider.GetRequiredService<GrainInstruments>();
        MessagingProcessingInstruments = serviceProvider.GetRequiredService<MessagingProcessingInstruments>();

        CollectionAgeLimit = GetCollectionAgeLimit(
            grainType,
            grainClass,
            clusterManifestProvider.LocalGrainManifest,
            collectionOptions.Value);
    }

    /// <summary>
    /// Gets the grain instance type name, if available.
    /// </summary>
    public string GrainTypeName => GrainTypeMetrics.GrainClassName!;

    /// <summary>
    /// Adds a synchronous setup action to run for each activation of this grain type.
    /// </summary>
    /// <param name="setup">The setup action.</param>
    /// <remarks>
    /// <para>
    /// Add actions during <see cref="IConfigureGrainTypeComponents.Configure"/>. Orleans caches the composed actions
    /// with this shared context and runs them in registration order after the grain constructor completes and
    /// <see cref="IGrainContext.GrainInstance"/> is assigned, before the grain object's lifecycle participation and
    /// before lifecycle startup. Each addition runs once per activation, including each stateless worker activation.
    /// </para>
    /// <para>
    /// Actions are shared across activations and can execute concurrently for different activations. Keep captured
    /// state safe for concurrent use. Resolve activation-scoped state from <see cref="IGrainContext.ActivationServices"/>
    /// inside the action. An action can enroll that state using <see cref="ILifecycleParticipant{TLifecycleObservable}"/>
    /// or subscribe callbacks to <see cref="IGrainContext.ObservableLifecycle"/>.
    /// Use lifecycle callbacks for asynchronous startup and shutdown, with distinct stages for ordered work.
    /// </para>
    /// <para>
    /// A setup exception fails activation, skips subsequent setup actions and lifecycle startup, and triggers normal
    /// grain and activation-scope cleanup. Each action owns enrollment of the services it resolves.
    /// </para>
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="setup"/> is <see langword="null"/>.</exception>
    /// <exception cref="InvalidOperationException">Shared grain type configuration has completed.</exception>
    public void AddActivationSetup(Action<IGrainContext> setup)
    {
        ArgumentNullException.ThrowIfNull(setup);
        if (_configurationCompleted)
        {
            throw new InvalidOperationException("Activation setup actions must be added during grain type configuration.");
        }

        _activationSetup += setup;
    }

    internal void CompleteConfiguration() => _configurationCompleted = true;

    internal void SetupActivation(IGrainContext context) => _activationSetup?.Invoke(context);

    internal GrainTypeMetrics GrainTypeMetrics { get; }
    internal string GrainTypeMetricName => GrainTypeMetrics.GrainTypeTagValue;
    internal CatalogInstruments CatalogInstruments { get; }
    internal GrainInstruments GrainInstruments { get; }
    internal MessagingProcessingInstruments MessagingProcessingInstruments { get; }

    private static TimeSpan GetCollectionAgeLimit(GrainType grainType, Type grainClass, GrainManifest siloManifest, GrainCollectionOptions collectionOptions)
    {
        if (siloManifest.Grains.TryGetValue(grainType, out var properties)
            && properties.Properties.TryGetValue(WellKnownGrainTypeProperties.IdleDeactivationPeriod, out var idleTimeoutString))
        {
            if (string.Equals(idleTimeoutString, WellKnownGrainTypeProperties.IndefiniteIdleDeactivationPeriodValue, StringComparison.Ordinal))
            {
                return Timeout.InfiniteTimeSpan;
            }

            if (TimeSpan.TryParse(idleTimeoutString, out var result))
            {
                return result;
            }
        }

        if (collectionOptions.ClassSpecificCollectionAge.TryGetValue(grainClass.FullName!, out var specified))
        {
            return specified;
        }

        return collectionOptions.CollectionAge;
    }

    /// <summary>
    /// Gets a component.
    /// </summary>
    /// <typeparam name="TComponent">The type specified in the corresponding <see cref="SetComponent{TComponent}"/> call.</typeparam>
    public TComponent? GetComponent<TComponent>()
    {
        if (typeof(TComponent) == typeof(PlacementStrategy) && PlacementStrategy is TComponent component)
        {
            return component;
        }

        if (typeof(TComponent) == typeof(ILogger))
        {
            return (TComponent)Logger;
        }

        if (_components is null) return default;
        _components.TryGetValue(typeof(TComponent), out var resultObj);
        return (TComponent?)resultObj;
    }

    /// <summary>
    /// Gets a component.
    /// </summary>
    /// <param name="componentType">The type of the component.</param>
    /// <returns>The component with the specified type.</returns>
    public object? GetComponent(Type componentType)
    {
        if (componentType == typeof(PlacementStrategy))
        {
            return PlacementStrategy;
        }

        if (componentType == typeof(ILogger))
        {
            return Logger;
        }

        if (_components is null) return default;
        _components.TryGetValue(componentType, out var resultObj);
        return resultObj;
    }

    /// <summary>
    /// Registers a component.
    /// </summary>
    /// <typeparam name="TComponent">The type which can be used as a key to <see cref="GetComponent{TComponent}"/>.</typeparam>
    public void SetComponent<TComponent>(TComponent? instance)
    {
        if (instance == null)
        {
            _components.Remove(typeof(TComponent));
            return;
        }

        _components[typeof(TComponent)] = instance;
    }

    /// <summary>
    /// Gets the duration after which idle grains are eligible for collection.
    /// </summary>
    public TimeSpan CollectionAgeLimit { get; }

    /// <summary>
    /// Gets the logger.
    /// </summary>
    public ILogger Logger { get; }

    internal ILogger SchedulerLogger { get; }

    /// <summary>
    /// Gets the serializer session pool.
    /// </summary>
    public SerializerSessionPool SerializerSessionPool { get; }

    /// <summary>
    /// Gets the silo messaging options.
    /// </summary>
    public SiloMessagingOptions MessagingOptions { get; }

    /// <summary>
    /// Gets the grain reference activator.
    /// </summary>
    public GrainReferenceActivator GrainReferenceActivator { get; }

    /// <summary>
    /// Gets the maximum amount of time we expect a request to continue processing before it is considered hung.
    /// </summary>
    public TimeSpan MaxRequestProcessingTime { get; }

    /// <summary>
    /// Gets the maximum amount of time we expect a request to continue processing before a warning may be logged.
    /// </summary>
    public TimeSpan MaxWarningRequestProcessingTime { get; }

    /// <summary>
    /// Gets the placement strategy used by grains of this type.
    /// </summary>
    public PlacementStrategy PlacementStrategy { get; }

    /// <summary>
    /// Gets the grain directory used by grains of this type, if this type uses a grain directory.
    /// </summary>
    public IGrainDirectory? GrainDirectory { get; }

    /// <summary>
    /// Gets the scheduling options.
    /// </summary>
    public SchedulingOptions SchedulingOptions { get; }

    /// <summary>
    /// Gets the grain runtime.
    /// </summary>
    public IGrainRuntime Runtime { get; }

    /// <summary>
    /// Gets the local activation migration manager.
    /// </summary>
    internal IActivationMigrationManager? MigrationManager { get; }

    /// <summary>
    /// Gets or sets a value indicating whether activations of this type record, for the code which each request runs,
    /// the request it belongs to, so <see cref="IGrainRequestAdmission.IsBlockedByCurrentRequest"/> can answer.
    /// </summary>
    /// <remarks>
    /// Components which wait for work that the activation runs as its own requests, such as durable task segments, set it
    /// as each activation is created, before it invokes requests. It only ever becomes <see langword="true"/>, so
    /// activations of other types pay one branch per request. Activations of this type set and clear an
    /// <see cref="AsyncLocal{T}"/> around each request invocation.
    /// </remarks>
    internal bool TracksCurrentRequest { get; set; }

    /// <summary>
    /// Gets the internal grain runtime.
    /// </summary>
    internal InternalGrainRuntime InternalRuntime => field ??= _serviceProvider.GetRequiredService<InternalGrainRuntime>();

    /// <summary>
    /// Called on creation of an activation.
    /// </summary>
    /// <param name="grainContext">The grain activation.</param>
    public void OnCreateActivation(IGrainContext grainContext)
    {
        GrainInstruments.IncrementGrainCounts(GrainTypeMetrics);
    }

    /// <summary>
    /// Called when an activation is disposed.
    /// </summary>
    /// <param name="grainContext">The grain activation.</param>
    public void OnDestroyActivation(IGrainContext grainContext)
    {
        GrainInstruments.DecrementGrainCounts(GrainTypeMetrics);
    }
}

internal interface IActivationLifecycleObserver
{
    void OnCreateActivation(IGrainContext grainContext);
    void OnDestroyActivation(IGrainContext grainContext);
}
