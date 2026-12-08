using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics.CodeAnalysis;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.GrainDirectory;
using Orleans.Internal;

namespace Orleans.Runtime.GrainDirectory
{
    /// <summary>
    /// Implementation of <see cref="IGrainLocator"/> that uses <see cref="IGrainDirectory"/> stores.
    /// </summary>
    internal class CachedGrainLocator : IGrainLocator, ILifecycleParticipant<ISiloLifecycle>, CachedGrainLocator.ITestAccessor
    {
        private readonly GrainDirectoryResolver grainDirectoryResolver;
        private readonly IGrainDirectoryCache cache;
        private readonly bool disposeCache;
        private readonly DirectoryInstruments _directoryInstruments;

        private readonly CancellationTokenSource shutdownToken = new CancellationTokenSource();
        private readonly IClusterMembershipService clusterMembershipService;

        private Task? listenToClusterChangeTask;

        internal interface ITestAccessor
        {
            MembershipVersion LastMembershipVersion { get; set; }
        }

        MembershipVersion ITestAccessor.LastMembershipVersion { get; set; }

        public CachedGrainLocator(
            IServiceProvider serviceProvider,
            GrainDirectoryResolver grainDirectoryResolver,
            IClusterMembershipService clusterMembershipService,
            DirectoryInstruments directoryInstruments,
            IOptions<GrainDirectoryOptions> grainDirectoryOptions)
        {
            this.grainDirectoryResolver = grainDirectoryResolver;
            this.clusterMembershipService = clusterMembershipService;
            _directoryInstruments = directoryInstruments;
            this.cache = GrainDirectoryCacheFactory.CreateCustomGrainDirectoryCache(serviceProvider, grainDirectoryOptions.Value, out this.disposeCache, _directoryInstruments);
        }

        public async ValueTask<GrainAddress?> Lookup(GrainId grainId)
        {
            var grainType = grainId.Type;
            if (grainType.IsClient() || grainType.IsSystemTarget())
            {
                ThrowUnsupportedGrainType(grainId);
            }

            // Check cache first
            if (TryLookupInCache(grainId, out var cachedResult))
            {
                return cachedResult;
            }

            var entry = await GetGrainDirectory(grainId.Type).Lookup(grainId);

            // Nothing found
            if (entry is null)
            {
                return null;
            }

            // Check if the entry is pointing to a dead silo
            if (IsKnownDeadSilo(entry))
            {
                // Remove it from the directory
                await GetGrainDirectory(grainId.Type).Unregister(entry);
                entry = null;
            }
            else
            {
                // Add to the local cache and return it
                this.cache.AddOrUpdate(entry, 0);
            }

            return entry;
        }

        public Task<GrainAddress?> Register(GrainAddress address, GrainAddress? previousAddress) =>
            Register(address, previousAddress, CancellationToken.None);

        internal async Task<GrainAddress?> Register(
            GrainAddress address,
            GrainAddress? previousAddress,
            CancellationToken cancellationToken)
        {
            var grainType = address.GrainId.Type;
            if (grainType.IsClient() || grainType.IsSystemTarget())
            {
                ThrowUnsupportedGrainType(address.GrainId);
            }

            address = new()
            {
                GrainId = address.GrainId,
                ActivationId = address.ActivationId,
                SiloAddress = address.SiloAddress,
                MembershipVersion = clusterMembershipService.CurrentSnapshot.Version
            };

            var directory = GetGrainDirectory(grainType);
            var result = await directory.Register(address, previousAddress, cancellationToken);

            if (result is null)
            {
                // If the registration failed, we return a null address
                return null;
            }

            // Check if the entry point to a dead silo
            if (IsKnownDeadSilo(result))
            {
                // Conditionally replace the outdated entry.
                result = await directory.Register(address, result, cancellationToken);
            }

            // Cache update
            this.cache.AddOrUpdate(result!, (int)result!.MembershipVersion.Value);

            return result;

        }

        public Task Unregister(GrainAddress address, UnregistrationCause cause) =>
            Unregister(address, cause, CancellationToken.None);

        public async Task Unregister(GrainAddress address, UnregistrationCause cause, CancellationToken cancellationToken)
        {
            // Remove from local cache first so we don't return it anymore
            this.cache.Remove(address);

            try
            {
                // Remove from grain directory which may take significantly longer.
                // Enforce cancellation with WaitAsync as well so a directory implementation that ignores cancellationToken cannot block teardown indefinitely.
                await GetGrainDirectory(address.GrainId.Type).Unregister(address, cancellationToken).WaitAsync(cancellationToken);
            }
            finally
            {
                // There is the potential for a lookup to race with the Unregister and add the bad entry back to the cache.
                if (this.cache.LookUp(address.GrainId, out var entry, out _) && entry.Equals(address))
                {
                    this.cache.Remove(address);
                }
            }
        }

        public void Participate(ISiloLifecycle lifecycle)
        {
            Task OnStart(CancellationToken ct)
            {
                this.listenToClusterChangeTask = ListenToClusterChange();
                return Task.CompletedTask;
            }
            ;
            async Task OnStop(CancellationToken ct)
            {
                this.shutdownToken.Cancel();
                if (listenToClusterChangeTask != default && !ct.IsCancellationRequested)
                {
                    await listenToClusterChangeTask.WaitAsync(ct).SuppressThrowing();
                }

                if (this.disposeCache)
                {
                    await GrainDirectoryCacheFactory.DisposeGrainDirectoryCacheAsync(this.cache);
                }
            }
            ;
            lifecycle.Subscribe(nameof(CachedGrainLocator), ServiceLifecycleStage.RuntimeGrainServices, OnStart, OnStop);
        }

        private IGrainDirectory GetGrainDirectory(GrainType grainType) => this.grainDirectoryResolver.Resolve(grainType)!;

        private async Task ListenToClusterChange()
        {
            var previousSnapshot = this.clusterMembershipService.CurrentSnapshot;

            ((ITestAccessor)this).LastMembershipVersion = previousSnapshot.Version;

            var updates = this.clusterMembershipService.MembershipUpdates.WithCancellation(this.shutdownToken.Token);
            await foreach (var snapshot in updates)
            {
                // Active filtering: detect dead silos and try to clean proactively the directory
                var changes = snapshot.CreateUpdate(previousSnapshot).Changes;
                var deadSilos = changes
                    .Where(member => member.Status == SiloStatus.Dead)
                    .Select(member => member.SiloAddress)
                    .ToList();

                if (deadSilos.Count > 0)
                {
                    var tasks = new List<Task>();
                    foreach (var directory in this.grainDirectoryResolver.Directories)
                    {
                        tasks.Add(directory.UnregisterSilos(deadSilos));
                    }
                    await Task.WhenAll(tasks).WaitAsync(this.shutdownToken.Token);
                }

                ((ITestAccessor)this).LastMembershipVersion = snapshot.Version;
                previousSnapshot = snapshot;
            }
        }

        private bool IsKnownDeadSilo(GrainAddress grainAddress)
            => IsKnownDeadSilo(grainAddress.SiloAddress, grainAddress.MembershipVersion);

        private bool IsKnownDeadSilo(SiloAddress? siloAddress, MembershipVersion membershipVersion)
        {
            var current = this.clusterMembershipService.CurrentSnapshot;
            return siloAddress is null || current.GetSiloStatus(siloAddress, membershipVersion) == SiloStatus.Dead;
        }

        private static void ThrowUnsupportedGrainType(GrainId grainId) => throw new InvalidOperationException($"Unsupported grain type for grain {grainId}");

        public void UpdateCache(GrainId grainId, SiloAddress siloAddress)
        {
            var membershipVersion = this.clusterMembershipService.CurrentSnapshot.Version;
            cache.AddOrUpdate(new GrainAddress { GrainId = grainId, SiloAddress = siloAddress, MembershipVersion = membershipVersion }, (int)membershipVersion.Value);
        }
        public void InvalidateCache(GrainId grainId) => cache.Remove(grainId);
        public void InvalidateCache(GrainAddress address) => cache.Remove(address);
        public bool TryLookupInCache(GrainId grainId, [NotNullWhen(true)] out GrainAddress? address)
        {
            var grainType = grainId.Type;
            if (grainType.IsClient() || grainType.IsSystemTarget())
            {
                ThrowUnsupportedGrainType(grainId);
            }

            _directoryInstruments.LookupsCacheIssued.Add(1);
            if (this.cache.LookUp(grainId, out address, out _))
            {
                // If the silo is dead, remove the entry
                if (IsKnownDeadSilo(address))
                {
                    address = default;
                    this.cache.Remove(grainId);
                }
                else
                {
                    // Entry found and valid -> return it
                    _directoryInstruments.LookupsCacheSuccesses.Add(1);
                    return true;
                }
            }

            return false;
        }
    }
}
