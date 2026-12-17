using System;
using System.Diagnostics.CodeAnalysis;
using System.Threading.Tasks;
using Orleans.Runtime.ConsistentRing;
using Orleans.Streams;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Streams.Filtering;
using Orleans.Streams.Core;
using Orleans.Internal;

namespace Orleans.Runtime.Providers
{
    internal partial class SiloStreamProviderRuntime : ISiloSideStreamProviderRuntime
    {
        private readonly IConsistentRingProvider consistentRingProvider;
        private readonly InsideRuntimeClient runtimeClient;
        private readonly GrainBasedPubSubRuntime grainBasedPubSub;
        private readonly IStreamPubSub implictPubSub;
        private readonly IStreamPubSub combinedGrainBasedAndImplicitPubSub;
        private readonly ILoggerFactory loggerFactory;
        private readonly ILocalSiloDetails siloDetails;
        private readonly IGrainContextAccessor grainContextAccessor;
        private readonly ILogger logger;
        private readonly StreamDirectory hostedClientStreamDirectory = new StreamDirectory();

        public IGrainFactory GrainFactory => this.runtimeClient.InternalGrainFactory;
        public IServiceProvider ServiceProvider => this.runtimeClient.ServiceProvider;

        public SiloStreamProviderRuntime(
            IConsistentRingProvider consistentRingProvider,
            InsideRuntimeClient runtimeClient,
            ImplicitStreamSubscriberTable implicitStreamSubscriberTable,
            ILoggerFactory loggerFactory,
            ILocalSiloDetails siloDetails,
            IGrainContextAccessor grainContextAccessor)
        {
            this.loggerFactory = loggerFactory;
            this.siloDetails = siloDetails;
            this.grainContextAccessor = grainContextAccessor;
            this.consistentRingProvider = consistentRingProvider;
            this.runtimeClient = runtimeClient;
            this.logger = this.loggerFactory.CreateLogger<SiloProviderRuntime>();
            this.grainBasedPubSub = new GrainBasedPubSubRuntime(
                this.GrainFactory,
                this.ServiceProvider.GetRequiredService<IClusterMembershipService>());
            var tmp = new ImplicitStreamPubSub(implicitStreamSubscriberTable);
            this.implictPubSub = tmp;
            this.combinedGrainBasedAndImplicitPubSub = new StreamPubSubImpl(this.grainBasedPubSub, tmp);
        }

        public IStreamPubSub? PubSub(StreamPubSubType pubSubType)
        {
            switch (pubSubType)
            {
                case StreamPubSubType.ExplicitGrainBasedAndImplicit:
                    return combinedGrainBasedAndImplicitPubSub;
                case StreamPubSubType.ExplicitGrainBasedOnly:
                    return grainBasedPubSub;
                case StreamPubSubType.ImplicitOnly:
                    return implictPubSub;
                default:
                    return null;
            }
        }

        [SuppressMessage("Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The manager constructor registers with ActivationDirectory, which owns disposal even when initialization fails.")]
        public async Task<IPersistentStreamPullingManager> InitializePullingAgents(
            string streamProviderName,
            IQueueAdapterFactory adapterFactory,
            IQueueAdapter queueAdapter,
            CancellationToken cancellationToken)
        {
            IStreamQueueBalancer queueBalancer = CreateQueueBalancer(streamProviderName);
            (var deliveryProvider, var queueReaderProvider) = CreateBackoffProviders(streamProviderName);
            var managerId = SystemTargetGrainId.Create(Constants.StreamPullingAgentManagerType, this.siloDetails.SiloAddress, streamProviderName);
            var pubsubOptions = this.ServiceProvider.GetOptionsByName<StreamPubSubOptions>(streamProviderName);
            var pullingAgentOptions = this.ServiceProvider.GetOptionsByName<StreamPullingAgentOptions>(streamProviderName);
            var filter = this.ServiceProvider.GetKeyedService<IStreamFilter>(streamProviderName) ?? new NoOpStreamFilter();
            var timeProvider = this.ServiceProvider.GetKeyedService<TimeProvider>(StreamingTimeProviderNames.Streaming) ?? TimeProvider.System;
            var manager = new PersistentStreamPullingManager(
                managerId,
                streamProviderName,
                this.PubSub(pubsubOptions.PubSubType)!, // Configured StreamPubSubType values always select a runtime.
                adapterFactory,
                queueBalancer,
                filter,
                pullingAgentOptions,
                queueAdapter,
                deliveryProvider,
                queueReaderProvider,
                timeProvider,
                ServiceProvider.GetRequiredService<StreamInstruments>(),
                ServiceProvider.GetRequiredService<SystemTargetShared>());

            // Init the manager only after it was registered locally.
            var pullingAgentManager = manager.AsReference<IPersistentStreamPullingManager>();

            // Need to call it as a grain reference though.
            await pullingAgentManager.Initialize(cancellationToken);
            return pullingAgentManager;
        }

        private (IBackoffProvider, IBackoffProvider) CreateBackoffProviders(string streamProviderName)
        {
            var deliveryProvider = ServiceProvider.GetKeyedService<IMessageDeliveryBackoffProvider>(streamProviderName) as IBackoffProvider ??
                new ExponentialBackoff(TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(1));

            var queueReaderProvider = ServiceProvider.GetKeyedService<IQueueReaderBackoffProvider>(streamProviderName) as IBackoffProvider ??
                new ExponentialBackoff(TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(20), TimeSpan.FromSeconds(1));

            return new(deliveryProvider, queueReaderProvider);
        }

        private IStreamQueueBalancer CreateQueueBalancer(string streamProviderName)
        {
            try
            {
                var balancer = this.ServiceProvider.GetKeyedService<IStreamQueueBalancer>(streamProviderName) ?? this.ServiceProvider.GetService<IStreamQueueBalancer>();
                if (balancer == null)
                    throw new ArgumentOutOfRangeException(nameof(streamProviderName), streamProviderName, $"Cannot create stream queue balancer for StreamProvider: {streamProviderName}. Please configure your stream provider with a queue balancer.");
                LogInfoSuccessfullyCreatedQueueBalancer(balancer.GetType(), streamProviderName);
                return balancer;
            }
            catch (Exception e)
            {
                string error = $"Cannot create stream queue balancer for StreamProvider: {streamProviderName}, Exception: {e}. Please configure your stream provider with a queue balancer.";
                throw new ArgumentOutOfRangeException(nameof(streamProviderName), streamProviderName, error);
            }
        }

        /// <inheritdoc />
        public string ExecutingEntityIdentity() => runtimeClient.CurrentActivationIdentity;

        /// <inheritdoc />
        public StreamDirectory GetStreamDirectory()
        {
            if (RuntimeContext.Current is { } activation)
            {
                var directory = activation.GetComponent<StreamDirectory>();
                if (directory is null)
                {
                    directory = activation.ActivationServices.GetRequiredService<StreamDirectory>();
                    activation.SetComponent(directory);
                }

                return directory;
            }

            return this.hostedClientStreamDirectory;
        }

        public (TExtension, TExtensionInterface) BindExtension<TExtension, TExtensionInterface>(Func<TExtension> newExtensionFunc)
            where TExtension : class, TExtensionInterface
            where TExtensionInterface : class, IGrainExtension
        {
            var grainContext = this.grainContextAccessor.GrainContext;
            if (grainContext is ActivationData { IsStatelessWorker: true } activationData)
            {
                if (typeof(TExtension) != typeof(StreamConsumerExtension)
                    || typeof(TExtensionInterface) != typeof(IStreamConsumerExtension)
                    || activationData.GrainInstance is not IStreamSubscriptionObserver)
                {
                    throw new InvalidOperationException(
                        $"The extension {typeof(TExtension)} cannot be bound to stateless worker grain '{activationData.GrainId}'. "
                        + $"Stateless worker stream consumers must implement {typeof(IStreamSubscriptionObserver).FullName}.");
                }
            }

            return grainContext.GetComponent<IGrainExtensionBinder>()! // Grain contexts expose an extension binder.
                .GetOrSetExtension<TExtension, TExtensionInterface>(newExtensionFunc);
        }

        [LoggerMessage(
            Level = LogLevel.Information,
            Message = "Successfully created queue balancer of type {BalancerType} for stream provider {StreamProviderName}"
        )]
        private partial void LogInfoSuccessfullyCreatedQueueBalancer(Type balancerType, string streamProviderName);
    }
}
