using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Diagnostics;
using Orleans.Internal;
using Orleans.Placement;
using Orleans.Runtime.Diagnostics;
using Orleans.Runtime.GrainDirectory;
using Orleans.Runtime.Internal;
using Orleans.Runtime.Placement.Filtering;
using Orleans.Runtime.Versions;
using Polly;
using Polly.Registry;
using Polly.Timeout;

namespace Orleans.Runtime.Placement
{
    /// <summary>
    /// Central point for placement decisions.
    /// </summary>
    internal partial class PlacementService : IPlacementContext, ILifecycleParticipant<ISiloLifecycle>, PlacementService.ITestAccessor
    {
        internal const int PlacementWorkerCount = 16;
        private readonly PlacementStrategyResolver _strategyResolver;
        private readonly PlacementDirectorResolver _directorResolver;
        private readonly ILogger<PlacementService> _logger;
        private readonly GrainLocator _grainLocator;
        private readonly GrainVersionManifest _grainInterfaceVersions;
        private readonly CachedVersionSelectorManager _versionSelectorManager;
        private readonly ISiloStatusOracle _siloStatusOracle;
        private readonly bool _assumeHomogeneousSilosForTesting;
        private readonly PlacementWorker[] _workers;
        private readonly PlacementFilterStrategyResolver _filterStrategyResolver;
        private readonly PlacementFilterDirectorResolver _placementFilterDirectoryResolver;
        private readonly CancellationTokenSource _shutdownCts = new();
        private readonly ResiliencePipeline<SiloAddress> _resiliencePipeline;

        internal interface ITestAccessor
        {
            Task[] WorkerTasks { get; }

            Task<SiloAddress> GetOrPlaceActivationAsync(Message message);
        }

        /// <summary>
        /// Create a <see cref="PlacementService"/> instance.
        /// </summary>
        public PlacementService(
            IOptionsMonitor<SiloMessagingOptions> siloMessagingOptions,
            ILocalSiloDetails localSiloDetails,
            ISiloStatusOracle siloStatusOracle,
            ILogger<PlacementService> logger,
            GrainLocator grainLocator,
            GrainVersionManifest grainInterfaceVersions,
            CachedVersionSelectorManager versionSelectorManager,
            PlacementDirectorResolver directorResolver,
            PlacementStrategyResolver strategyResolver,
            PlacementFilterStrategyResolver filterStrategyResolver,
            PlacementFilterDirectorResolver placementFilterDirectoryResolver,
            ResiliencePipelineProvider<string> resiliencePipelineProvider)
        {
            LocalSilo = localSiloDetails.SiloAddress;
            _strategyResolver = strategyResolver;
            _directorResolver = directorResolver;
            _filterStrategyResolver = filterStrategyResolver;
            _placementFilterDirectoryResolver = placementFilterDirectoryResolver;
            _logger = logger;
            _grainLocator = grainLocator;
            _grainInterfaceVersions = grainInterfaceVersions;
            _versionSelectorManager = versionSelectorManager;
            _siloStatusOracle = siloStatusOracle;
            _assumeHomogeneousSilosForTesting = siloMessagingOptions.CurrentValue.AssumeHomogenousSilosForTesting;
            _resiliencePipeline = resiliencePipelineProvider.GetPipeline<SiloAddress>(OrleansRuntimeResiliencePolicies.PlacementResiliencePipelineKey);
            _workers = new PlacementWorker[PlacementWorkerCount];
            for (var i = 0; i < PlacementWorkerCount; i++)
            {
                _workers[i] = new(this, i);
            }
        }

        public SiloAddress LocalSilo { get; }

        public SiloStatus LocalSiloStatus => _siloStatusOracle.CurrentStatus;

        Task[] ITestAccessor.WorkerTasks => _workers.Select(static worker => worker.CompletionTask).ToArray();

        Task<SiloAddress> ITestAccessor.GetOrPlaceActivationAsync(Message message)
        {
            if (message.TargetGrain.IsDefault)
            {
                throw new InvalidOperationException("Cannot address a message without a target");
            }

            var worker = _workers[message.TargetGrain.GetUniformHashCode() % PlacementWorkerCount];
            return worker.GetOrPlaceActivationAsyncForTest(message);
        }

        private bool IsStopping => _shutdownCts.IsCancellationRequested;

        void ILifecycleParticipant<ISiloLifecycle>.Participate(ISiloLifecycle lifecycle)
        {
            lifecycle.Subscribe(
                nameof(PlacementService),
                ServiceLifecycleStage.RuntimeInitialize + 1,
                _ => Task.CompletedTask,
                StopAsync);
        }

        private async Task StopAsync(CancellationToken cancellationToken)
        {
            if (!_shutdownCts.IsCancellationRequested)
            {
                try
                {
                    _shutdownCts.Cancel();
                }
                catch (AggregateException exception)
                {
                    LogWarnCancellationCallbackFailed(_logger, exception);
                }
            }

            foreach (var worker in _workers)
            {
                worker.Stop();
            }

            var completionTask = Task.WhenAll(_workers.Select(static worker => worker.CompletionTask));
            if (cancellationToken.IsCancellationRequested)
            {
                await completionTask.SuppressThrowing();
            }
            else
            {
                await completionTask.WaitAsync(cancellationToken).SuppressThrowing();
            }

        }

        /// <summary>
        /// Gets or places an activation.
        /// </summary>
        public Task AddressMessage(Message message)
        {
            if (message.IsTargetFullyAddressed) return Task.CompletedTask;
            if (message.TargetGrain.IsDefault) ThrowMissingAddress();
            ThrowIfStopping();

            var grainId = message.TargetGrain;
            if (_grainLocator.TryLookupInCache(grainId, out var result) && CachedAddressIsValid(message, result))
            {
                LogDebugFoundAddress(result, grainId, message);
                SetMessageTargetPlacement(message, result.SiloAddress);
                return Task.CompletedTask;
            }

            LogDebugLookingUpAddress(grainId, message);
            var worker = _workers[grainId.GetUniformHashCode() % PlacementWorkerCount];
            return worker.AddressMessage(message);

            static void ThrowMissingAddress() => throw new InvalidOperationException("Cannot address a message without a target");
        }

        private void SetMessageTargetPlacement(Message message, SiloAddress? targetSilo)
        {
            message.TargetSilo = targetSilo;
            LogTraceAddressMessageSelectTarget(message);
        }

        public Task<SiloAddress[]> GetCompatibleSilosAsync(PlacementTarget target, CancellationToken cancellationToken = default)
        {
            return GetCompatibleSilosWithCancellationAsync(target, _shutdownCts.Token, cancellationToken, translateStopping: true);
        }

        private Task<SiloAddress[]> GetCompatibleSilosWithCancellationAsync(
            PlacementTarget target,
            CancellationToken operationToken,
            CancellationToken queryToken,
            bool translateStopping)
        {
            if (translateStopping && IsStopping)
            {
                return Task.FromException<SiloAddress[]>(CreateStoppingException());
            }

            if (operationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SiloAddress[]>(operationToken);
            }

            if (queryToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SiloAddress[]>(queryToken);
            }

            var grainType = target.GrainIdentity.Type;
            // For test only: if we have silos that are not yet in the Cluster TypeMap, we assume that they are compatible
            // with the current silo
            if (_assumeHomogeneousSilosForTesting)
            {
                var activeSilos = _siloStatusOracle.GetActiveSilos();
                return CompleteCompatibleSilos(target, grainType, activeSilos, operationToken, queryToken, translateStopping);
            }

            var compatibleSilos = GetCompatibleSilos(grainType, target.InterfaceType, target.InterfaceVersion);
            var filters = _filterStrategyResolver.GetPlacementFilterStrategies(grainType);
            if (filters.Length == 0)
            {
                return CompleteCompatibleSilos(target, grainType, compatibleSilos, operationToken, queryToken, translateStopping);
            }

            return ApplyPlacementFiltersAsync(target, grainType, compatibleSilos, filters, operationToken, queryToken, translateStopping);
        }

        private Task<SiloAddress[]> CompleteCompatibleSilos(
            PlacementTarget target,
            GrainType grainType,
            SiloAddress[] compatibleSilos,
            CancellationToken operationToken,
            CancellationToken queryToken,
            bool translateStopping)
        {
            if (translateStopping && IsStopping)
            {
                return Task.FromException<SiloAddress[]>(CreateStoppingException());
            }

            if (operationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SiloAddress[]>(operationToken);
            }

            if (queryToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SiloAddress[]>(queryToken);
            }

            if (compatibleSilos.Length == 0)
            {
                return Task.FromException<SiloAddress[]>(CreateNoCompatibleSilosException(target, grainType));
            }

            return Task.FromResult(compatibleSilos);
        }

        private async Task<SiloAddress[]> ApplyPlacementFiltersAsync(
            PlacementTarget target,
            GrainType grainType,
            SiloAddress[] compatibleSilos,
            PlacementFilterStrategy[] filters,
            CancellationToken operationToken,
            CancellationToken queryToken,
            bool translateStopping)
        {
            using var linked = queryToken.CanBeCanceled && queryToken != operationToken
                ? CancellationTokenSource.CreateLinkedTokenSource(operationToken, queryToken)
                : null;
            var effectiveToken = linked?.Token ?? operationToken;
            var parentActivityContext = Activity.Current?.Context;

            try
            {
                // Expose an immutable view so filters cannot mutate the compatibility cache array in place.
                var readOnlyCandidates = Array.AsReadOnly(compatibleSilos);
                foreach (var placementFilter in filters)
                {
                    ThrowIfStoppingOrCanceled(effectiveToken, translateStopping);
                    var director = _placementFilterDirectoryResolver.GetFilterDirector(placementFilter);
                    using var filterSpan = parentActivityContext is { } parentContext
                        ? ActivitySources.LifecycleGrainSource.StartActivity(ActivityNames.FilterPlacementCandidates, ActivityKind.Internal, parentContext)
                        : ActivitySources.LifecycleGrainSource.StartActivity(ActivityNames.FilterPlacementCandidates);
                    filterSpan?.SetTag(ActivityTagKeys.PlacementFilterType, placementFilter.GetType().Name);
                    filterSpan?.SetTag(ActivityTagKeys.GrainType, grainType.ToString());

                    var pending = director.FilterAsync(placementFilter, target, readOnlyCandidates, effectiveToken)
                        ?? throw new InvalidOperationException($"Placement filter '{placementFilter.GetType().Name}' returned a null task.");
                    var result = pending.IsCompletedSuccessfully
                        ? pending.Result
                        : await AwaitWithCancellationAsync(pending, effectiveToken).ConfigureAwait(false);
                    ThrowIfStoppingOrCanceled(effectiveToken, translateStopping);
                    if (result is null)
                    {
                        throw new InvalidOperationException($"Placement filter '{placementFilter.GetType().Name}' returned a null candidate collection.");
                    }

                    if (!ReferenceEquals(result, readOnlyCandidates))
                    {
                        compatibleSilos = SnapshotFilterResult(result, placementFilter, effectiveToken, translateStopping);
                        readOnlyCandidates = Array.AsReadOnly(compatibleSilos);
                    }
                }

                ThrowIfStoppingOrCanceled(effectiveToken, translateStopping);
                if (compatibleSilos.Length == 0)
                {
                    throw CreateNoCompatibleSilosException(target, grainType);
                }

                return compatibleSilos;
            }
            catch (OperationCanceledException)
            {
                if (translateStopping && IsStopping && !queryToken.IsCancellationRequested)
                {
                    throw CreateStoppingException();
                }

                if (linked is not null)
                {
                    if (queryToken.IsCancellationRequested)
                    {
                        queryToken.ThrowIfCancellationRequested();
                    }

                    if (operationToken.IsCancellationRequested)
                    {
                        operationToken.ThrowIfCancellationRequested();
                    }
                }

                throw;
            }
        }

        private SiloAddress[] SnapshotFilterResult(
            IReadOnlyList<SiloAddress> result,
            PlacementFilterStrategy placementFilter,
            CancellationToken cancellationToken,
            bool translateStopping)
        {
            var count = result.Count;
            if (count == 0)
            {
                return [];
            }

            var snapshot = new SiloAddress[count];
            if (result is SiloAddress[] array)
            {
                CopyValidatedSpan(array.AsSpan(), snapshot, placementFilter);
            }
            else if (result is List<SiloAddress> list)
            {
                CopyValidatedSpan(CollectionsMarshal.AsSpan(list), snapshot, placementFilter);
            }
            else
            {
                for (var i = 0; i < count; i++)
                {
                    ThrowIfStoppingOrCanceled(cancellationToken, translateStopping);
                    snapshot[i] = result[i] ?? ThrowNullCandidate(placementFilter);
                }
            }

            return snapshot;

            static void CopyValidatedSpan(ReadOnlySpan<SiloAddress> source, SiloAddress[] destination, PlacementFilterStrategy filter)
            {
                for (var i = 0; i < source.Length; i++)
                {
                    destination[i] = source[i] ?? ThrowNullCandidate(filter);
                }
            }

            static SiloAddress ThrowNullCandidate(PlacementFilterStrategy filter) =>
                throw new InvalidOperationException($"Placement filter '{filter.GetType().Name}' returned a null candidate.");
        }

        private OrleansException CreateNoCompatibleSilosException(PlacementTarget target, GrainType grainType)
        {
            if (_assumeHomogeneousSilosForTesting)
            {
                return new OrleansException($"No active nodes are compatible with grain {grainType} and interface {target.InterfaceType} version {target.InterfaceVersion}.");
            }

            var allWithType = _grainInterfaceVersions.GetSupportedSilos(grainType).Result;
            var versions = _grainInterfaceVersions.GetSupportedSilos(target.InterfaceType, target.InterfaceVersion).Result;
            var allWithTypeString = string.Join(", ", allWithType.Select(s => s.ToString())) is string withGrain && !string.IsNullOrWhiteSpace(withGrain) ? withGrain : "none";
            var allWithInterfaceString = string.Join(", ", versions.Select(s => s.ToString())) is string withIface && !string.IsNullOrWhiteSpace(withIface) ? withIface : "none";
            return new OrleansException(
                $"No active nodes are compatible with grain {grainType} and interface {target.InterfaceType} version {target.InterfaceVersion}. "
                + $"Known nodes with grain type: {allWithTypeString}. "
                + $"All known nodes compatible with interface version: {allWithInterfaceString}");
        }

        private static async Task<T> AwaitWithCancellationAsync<T>(Task<T> pending, CancellationToken cancellationToken)
        {
            try
            {
                return await pending.WaitAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                pending.Ignore();
                throw;
            }
        }

        private void ThrowIfStoppingOrCanceled(CancellationToken cancellationToken, bool translateStopping)
        {
            if (translateStopping)
            {
                ThrowIfStopping();
            }

            cancellationToken.ThrowIfCancellationRequested();
        }

        private SiloAddress[] GetCompatibleSilos(GrainType grainType, GrainInterfaceType interfaceType, ushort interfaceVersion)
        {
            if (interfaceVersion == 0)
            {
                return _versionSelectorManager.GetSupportedSilos(grainType);
            }

            return _versionSelectorManager.GetSuitableSilos(grainType, interfaceType, interfaceVersion).SuitableSilos;
        }

        public IReadOnlyDictionary<ushort, SiloAddress[]> GetCompatibleSilosWithVersions(PlacementTarget target) =>
            GetCompatibleSilosWithVersions(target, _shutdownCts.Token, translateStopping: true);

        private IReadOnlyDictionary<ushort, SiloAddress[]> GetCompatibleSilosWithVersions(
            PlacementTarget target,
            CancellationToken cancellationToken,
            bool translateStopping)
        {
            if (target.InterfaceVersion == 0)
            {
                throw new ArgumentException("Interface version not provided", nameof(target));
            }

            ThrowIfStoppingOrCanceled(cancellationToken, translateStopping);
            var grainType = target.GrainIdentity.Type;
            return _versionSelectorManager
                .GetSuitableSilos(grainType, target.InterfaceType, target.InterfaceVersion)
                .SuitableSilosByVersion;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool CachedAddressIsValid(Message message, GrainAddress cachedAddress)
        {
            // Verify that the result from the cache has not been invalidated by the message being addressed.
            if (message.CacheInvalidationHeader is { } cacheUpdates)
            {
                lock (cacheUpdates)
                {
                    return CachedAddressIsValidCore(message, cachedAddress, cacheUpdates);
                }
            }

            return true;

            [MethodImpl(MethodImplOptions.NoInlining)]
            bool CachedAddressIsValidCore(Message message, GrainAddress cachedAddress, List<GrainAddressCacheUpdate> cacheUpdates)
            {
                var resultIsValid = true;
                LogDebugInvalidatingCachedEntries(cacheUpdates.Count, message);

                foreach (var update in cacheUpdates)
                {
                    // Invalidate/update cache entries while we are examining them.
                    var invalidAddress = update.InvalidGrainAddress;
                    var validAddress = update.ValidGrainAddress;
                    _grainLocator.UpdateCache(update);

                    if (cachedAddress.Matches(validAddress))
                    {
                        resultIsValid = true;
                    }
                    else if (cachedAddress.Matches(invalidAddress))
                    {
                        resultIsValid = false;
                    }
                }

                return resultIsValid;
            }
        }

        /// <summary>
        /// Places a grain without considering the grain's existing location, if any.
        /// </summary>
        /// <param name="grainId">The grain id of the grain being placed.</param>
        /// <param name="requestContextData">The request context, which will be available to the placement strategy.</param>
        /// <param name="placementStrategy">The placement strategy to use.</param>
        /// <param name="cancellationToken">A token which cancels destination selection.</param>
        /// <returns>A location for the new activation.</returns>
        public Task<SiloAddress> PlaceGrainAsync(
            GrainId grainId,
            Dictionary<string, object>? requestContextData,
            PlacementStrategy placementStrategy,
            CancellationToken cancellationToken = default)
        {
            if (IsStopping)
            {
                return Task.FromException<SiloAddress>(CreateStoppingException());
            }

            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<SiloAddress>(cancellationToken);
            }

            // Detach from any grain activation scheduler and thread-static RuntimeContext (e.g., during MigrateOnIdle)
            // so async placement directors and filters run on the default ThreadPool scheduler, matching PlacementWorker.
            if (RuntimeContext.Current is not null || TaskScheduler.Current != TaskScheduler.Default)
            {
                return Task.Run(() => PlaceGrainCoreAsync(grainId, requestContextData, placementStrategy, cancellationToken));
            }

            return PlaceGrainCoreAsync(grainId, requestContextData, placementStrategy, cancellationToken);
        }

        private async Task<SiloAddress> PlaceGrainCoreAsync(
            GrainId grainId,
            Dictionary<string, object>? requestContextData,
            PlacementStrategy placementStrategy,
            CancellationToken cancellationToken)
        {
            using var _ = TryRestoreActivityContext(requestContextData, ActivityNames.PlaceGrain);
            using var linked = cancellationToken.CanBeCanceled && cancellationToken != _shutdownCts.Token
                ? CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token, cancellationToken)
                : null;
            var operationToken = linked?.Token ?? _shutdownCts.Token;
            var target = new PlacementTarget(grainId, requestContextData!, default, 0);
            ThrowIfStopping();
            cancellationToken.ThrowIfCancellationRequested();
            var director = _directorResolver.GetPlacementDirector(placementStrategy);
            try
            {
                var pending = director.OnAddActivation(placementStrategy, target, new OperationPlacementContext(this, operationToken))
                    ?? throw new InvalidOperationException($"Placement director '{director.GetType().Name}' returned a null task.");
                var result = pending.IsCompletedSuccessfully
                    ? pending.Result
                    : await AwaitWithCancellationAsync(pending, operationToken).ConfigureAwait(false);
                ThrowIfStopping();
                cancellationToken.ThrowIfCancellationRequested();
                return result;
            }
            catch (OperationCanceledException)
            {
                if (IsStopping && !cancellationToken.IsCancellationRequested)
                {
                    throw CreateStoppingException();
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                throw;
            }
        }

        private sealed class OperationPlacementContext(PlacementService service, CancellationToken cancellationToken) : IPlacementContext
        {
            public SiloAddress LocalSilo => service.LocalSilo;

            public SiloStatus LocalSiloStatus => service.LocalSiloStatus;

            public Task<SiloAddress[]> GetCompatibleSilosAsync(PlacementTarget target, CancellationToken queryToken = default) =>
                service.GetCompatibleSilosWithCancellationAsync(target, cancellationToken, queryToken, translateStopping: false);

            public IReadOnlyDictionary<ushort, SiloAddress[]> GetCompatibleSilosWithVersions(PlacementTarget target) =>
                service.GetCompatibleSilosWithVersions(target, cancellationToken, translateStopping: false);
        }

        private void ThrowIfStopping()
        {
            if (IsStopping)
            {
                throw CreateStoppingException();
            }
        }

        private SiloUnavailableException CreateStoppingException() => new($"Silo '{LocalSilo}' is shutting down.");

        private partial class PlacementWorker
        {
            private readonly Dictionary<GrainId, GrainPlacementWorkItem> _inProgress = new();
            private readonly SingleWaiterAutoResetEvent _workSignal = new() { RunContinuationsAsynchronously = true };
            private readonly ILogger _logger;
#pragma warning disable IDE0052 // Remove unread private members. Justification: retained for debugging purposes
            private readonly Task _processLoopTask;
#pragma warning restore IDE0052 // Remove unread private members
            private readonly Lock _lockObj = new();
            private readonly PlacementService _placementService;
            private readonly Func<ResilienceContext, PlacementContext, ValueTask<Outcome<SiloAddress>>> _executePlacementDelegate;
            private readonly int _workerIndex;
            private List<(Message Message, TaskCompletionSource Completion)>? _messages = new();

            public PlacementWorker(PlacementService placementService, int workerIndex)
            {
                _logger = placementService._logger;
                _placementService = placementService;
                _workerIndex = workerIndex;
                _executePlacementDelegate = ExecutePlacementOutcomeAsync;

                using var _ = new ExecutionContextSuppressor();
                _processLoopTask = Task.Run(ProcessLoop);
            }

            public Task CompletionTask => _processLoopTask;

            internal Task<SiloAddress> GetOrPlaceActivationAsyncForTest(Message message) => GetOrPlaceActivationAsync(message);

            public void Stop() => _workSignal.Signal();

            public Task AddressMessage(Message message)
            {
                TaskCompletionSource completion;

                lock (_lockObj)
                {
                    if (_placementService.IsStopping)
                    {
                        return Task.FromException(_placementService.CreateStoppingException());
                    }

                    completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    _messages ??= new();
                    _messages.Add((message, completion));
                }

                _workSignal.Signal();
                return completion.Task;
            }

            private List<(Message Message, TaskCompletionSource Completion)>? GetMessages()
            {
                lock (_lockObj)
                {
                    if (_messages is { Count: > 0 } result)
                    {
                        _messages = null;
                        return result;
                    }

                    return null;
                }
            }

            private bool HasPendingMessages()
            {
                lock (_lockObj)
                {
                    return _messages is { Count: > 0 };
                }
            }

            private async Task ProcessLoop()
            {
                try
                {
                    Action signalWaiter = _workSignal.Signal;
                    while (true)
                    {
                        try
                        {
                            // Start processing new requests
                            var messages = GetMessages();
                            if (messages is not null)
                            {
                                if (_placementService.IsStopping)
                                {
                                    FailWaitingMessages(messages);
                                }
                                else
                                {
                                    foreach (var message in messages)
                                    {
                                        var target = message.Message.TargetGrain;
                                        var workItem = GetOrAddWorkItem(target);
                                        workItem.Messages.Add(message);
                                        if (workItem.Result is null)
                                        {
                                            // Note that the first message is used as the target to place the message,
                                            // so if subsequent messages do not agree with the first message's interface
                                            // type or version, then they may be sent to an incompatible silo, which is
                                            // fine since the remote silo will handle that incompatibility.
                                            workItem.Result = GetOrPlaceActivationAsync(message.Message);

                                            // Wake up this processing loop when the task completes
                                            workItem.Result.GetAwaiter().UnsafeOnCompleted(signalWaiter);
                                        }
                                    }
                                }
                            }

                            // Complete processing any completed request
                            foreach (var pair in _inProgress)
                            {
                                var workItem = pair.Value;
                                if (workItem.Result.IsCompleted)
                                {
                                    AddressWaitingMessages(workItem);
                                    _inProgress.Remove(pair.Key);
                                }
                            }
                        }
                        catch (Exception exception)
                        {
                            LogWarnInPlacementWorker(_logger, exception);
                        }

                        if (_placementService.IsStopping && _inProgress.Count == 0 && !HasPendingMessages())
                        {
                            break;
                        }

                        await _workSignal.WaitAsync();
                    }

                    GrainPlacementWorkItem GetOrAddWorkItem(GrainId target)
                    {
                        ref var workItem = ref CollectionsMarshal.GetValueRefOrAddDefault(_inProgress, target, out _);
                        workItem ??= new();
                        return workItem;
                    }
                }
                finally
                {
                    PlacementServiceEvents.EmitWorkerStopped(_placementService.LocalSilo, _workerIndex);
                }
            }

            private void FailWaitingMessages(List<(Message Message, TaskCompletionSource Completion)> messages)
            {
                foreach (var message in messages)
                {
                    message.Completion.TrySetException(_placementService.CreateStoppingException());
                }

                messages.Clear();
            }

            private void AddressWaitingMessages(GrainPlacementWorkItem completedWorkItem)
            {
                var resultTask = completedWorkItem.Result;
                var messages = completedWorkItem.Messages;

                try
                {
                    var siloAddress = resultTask.GetAwaiter().GetResult();
                    foreach (var message in messages)
                    {
                        _placementService.SetMessageTargetPlacement(message.Message, siloAddress);
                        message.Completion.TrySetResult();
                    }
                }
                catch (Exception exception)
                {
                    var originalException = exception switch
                    {
                        AggregateException ae when ae.InnerExceptions.Count == 1 => ae.InnerException!,
                        _ => exception,
                    };

                    foreach (var message in messages)
                    {
                        message.Completion.TrySetException(originalException);
                    }
                }

                messages.Clear();
            }

            private async Task<SiloAddress> GetOrPlaceActivationAsync(Message firstMessage)
            {
                await Task.Yield();
                _placementService.ThrowIfStopping();

                if (firstMessage.IsExpired)
                {
                    LogMessageExpiredDuringPlacement(_logger, firstMessage.TargetGrain);
                    throw new OperationCanceledException($"Message expired before placement could complete for grain {firstMessage.TargetGrain}.");
                }

                var target = new PlacementTarget(
                    firstMessage.TargetGrain,
                    firstMessage.RequestContextData!,
                    firstMessage.InterfaceType,
                    firstMessage.InterfaceVersion);

                var currentActivity = Activity.Current;
                var resilienceContext = ResilienceContextPool.Shared.Get(_placementService._shutdownCts.Token);
                try
                {
                    var outcome = await _placementService._resiliencePipeline.ExecuteOutcomeAsync(
                        _executePlacementDelegate,
                        resilienceContext,
                        new PlacementContext(firstMessage, target));
                    outcome.ThrowIfException();
                    return outcome.Result!;
                }
                catch (TimeoutRejectedException exception)
                {
                    throw new TimeoutException($"Grain placement operation timed out for grain {firstMessage.TargetGrain}.", exception);
                }
                catch (OperationCanceledException) when (_placementService.IsStopping)
                {
                    throw _placementService.CreateStoppingException();
                }
                finally
                {
                    ResilienceContextPool.Shared.Return(resilienceContext);
                    Activity.Current = currentActivity;
                }
            }

            private ValueTask<Outcome<SiloAddress>> ExecutePlacementOutcomeAsync(ResilienceContext context, PlacementContext state)
            {
                try
                {
                    var pending = ExecutePlacementAsync(state, context.CancellationToken);
                    return pending.IsCompletedSuccessfully
                        ? Outcome.FromResultAsValueTask(pending.Result)
                        : AwaitOutcome(pending);
                }
                catch (Exception exception)
                {
                    return Outcome.FromExceptionAsValueTask<SiloAddress>(exception);
                }

                static async ValueTask<Outcome<SiloAddress>> AwaitOutcome(ValueTask<SiloAddress> pending)
                {
                    try
                    {
                        return Outcome.FromResult(await pending);
                    }
                    catch (Exception exception)
                    {
                        return Outcome.FromException<SiloAddress>(exception);
                    }
                }
            }

            private async ValueTask<SiloAddress> ExecutePlacementAsync(PlacementContext context, CancellationToken cancellationToken)
            {
                var firstMessage = context.FirstMessage;
                var target = context.Target;
                var targetGrain = target.GrainIdentity;

                if (firstMessage.IsExpired)
                {
                    LogMessageExpiredDuringPlacement(_logger, targetGrain);
                    throw new OperationCanceledException($"Message expired before placement could complete for grain {targetGrain}.");
                }

                cancellationToken.ThrowIfCancellationRequested();

                // Restore activity context on every attempt so retried lookups remain children of the request.
                using var restoredActivity = TryRestoreActivityContext(firstMessage.RequestContextData, ActivityNames.PlaceGrain);
                var lookup = _placementService._grainLocator.Lookup(targetGrain);
                var result = lookup.IsCompletedSuccessfully
                    ? lookup.Result
                    : await lookup.AsTask().WaitAsync(cancellationToken).ConfigureAwait(false);
                if (result is not null)
                {
                    return result.SiloAddress!;
                }

                _placementService._shutdownCts.Token.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();
                var strategy = _placementService._strategyResolver.GetPlacementStrategy(target.GrainIdentity.Type);
                var director = _placementService._directorResolver.GetPlacementDirector(strategy);
                var pending = director.OnAddActivation(
                    strategy, target, new OperationPlacementContext(_placementService, cancellationToken))
                    ?? throw new InvalidOperationException($"Placement director '{director.GetType().Name}' returned a null task.");
                var siloAddress = pending.IsCompletedSuccessfully
                    ? pending.Result
                    : await AwaitWithCancellationAsync(pending, cancellationToken).ConfigureAwait(false);
                _placementService._shutdownCts.Token.ThrowIfCancellationRequested();
                cancellationToken.ThrowIfCancellationRequested();

                // Give the grain locator one last chance to tell us that the grain has already been placed
                if (_placementService._grainLocator.TryLookupInCache(targetGrain, out result) && _placementService.CachedAddressIsValid(firstMessage, result))
                {
                    return result.SiloAddress!;
                }

                _placementService._grainLocator.InvalidateCache(targetGrain);
                _placementService._grainLocator.UpdateCache(targetGrain, siloAddress);
                return siloAddress;
            }

            [LoggerMessage(
                Level = LogLevel.Debug,
                Message = "Message expired during placement for grain {GrainId}."
            )]
            private static partial void LogMessageExpiredDuringPlacement(ILogger logger, GrainId grainId);

            /// <summary>
            /// Context passed to the resilience pipeline to avoid allocations.
            /// </summary>
            private readonly struct PlacementContext(Message firstMessage, PlacementTarget target)
            {
                public Message FirstMessage { get; } = firstMessage;
                public PlacementTarget Target { get; } = target;
            }

            private class GrainPlacementWorkItem
            {
                public List<(Message Message, TaskCompletionSource Completion)> Messages { get; } = new();

                public Task<SiloAddress> Result { get; set; } = null!;
            }
        }

        /// <summary>
        /// Attempts to restore the parent activity context from request context data.
        /// </summary>
        private static Activity? TryRestoreActivityContext(Dictionary<string, object>? requestContextData, string operationName)
        {
            if (requestContextData is null)
            {
                return null;
            }

            var activityContext = requestContextData.TryGetActivityContext();

            if (activityContext is { } parentContext)
            {
                // Start the activity from the Catalog's ActivitySource to properly associate it with activation tracing
                return ActivitySources.LifecycleGrainSource.StartActivity(operationName, ActivityKind.Internal, parentContext);
            }

            return null;
        }

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "Found address {Address} for grain {GrainId} in cache for message {Message}"
        )]
        private partial void LogDebugFoundAddress(GrainAddress address, GrainId grainId, Message message);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "Looking up address for grain {GrainId} for message {Message}"
        )]
        private partial void LogDebugLookingUpAddress(GrainId grainId, Message message);

        [LoggerMessage(
            Level = LogLevel.Trace,
            Message = "AddressMessage Placement SelectTarget {Message}"
        )]
        private partial void LogTraceAddressMessageSelectTarget(Message message);

        [LoggerMessage(
            Level = LogLevel.Debug,
            Message = "Invalidating {Count} cached entries for message {Message}"
        )]
        private partial void LogDebugInvalidatingCachedEntries(int count, Message message);

        [LoggerMessage(
            Level = LogLevel.Warning,
            Message = "Error in placement worker."
        )]
        private static partial void LogWarnInPlacementWorker(ILogger logger, Exception exception);

        [LoggerMessage(
            Level = LogLevel.Warning,
            Message = "One or more placement cancellation callbacks failed."
        )]
        private static partial void LogWarnCancellationCallbackFailed(ILogger logger, Exception exception);

    }
}
