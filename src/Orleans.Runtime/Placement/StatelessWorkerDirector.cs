using System;
using System.Threading.Tasks;

namespace Orleans.Runtime.Placement
{
    internal class StatelessWorkerDirector : IPlacementDirector
    {
        private Task<SiloAddress>? _cachedLocalSilo;

        public Task<SiloAddress> OnAddActivation(PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
        {
            var compatibleSilosTask = context.GetCompatibleSilosAsync(target);
            if (compatibleSilosTask.IsCompletedSuccessfully)
            {
                var selected = SelectSilo(target, context, compatibleSilosTask.Result);
                if (selected.Equals(context.LocalSilo))
                {
                    var cached = Volatile.Read(ref _cachedLocalSilo);
                    if (cached is not null && cached.Result.Equals(context.LocalSilo))
                    {
                        return cached;
                    }

                    cached = Task.FromResult(context.LocalSilo);
                    Volatile.Write(ref _cachedLocalSilo, cached);
                    return cached;
                }

                return Task.FromResult(selected);
            }

            return AwaitAndSelectSiloAsync(compatibleSilosTask, target, context);

            static async Task<SiloAddress> AwaitAndSelectSiloAsync(
                Task<SiloAddress[]> pendingCompatibleSilos,
                PlacementTarget placementTarget,
                IPlacementContext placementContext)
            {
                var compatibleSilos = await pendingCompatibleSilos.ConfigureAwait(false);
                return SelectSilo(placementTarget, placementContext, compatibleSilos);
            }
        }

        private static SiloAddress SelectSilo(PlacementTarget target, IPlacementContext context, SiloAddress[] compatibleSilos)
        {
            // If a valid placement hint was specified, use it.
            if (IPlacementDirector.GetPlacementHint(target.RequestContextData, compatibleSilos) is { } placementHint)
            {
                return placementHint;
            }

            // If the current silo is not shutting down, place locally if we are compatible
            if (!context.LocalSiloStatus.IsTerminating())
            {
                foreach (var silo in compatibleSilos)
                {
                    if (silo.Equals(context.LocalSilo))
                    {
                        return context.LocalSilo;
                    }
                }
            }

            // otherwise, place somewhere else
            return compatibleSilos[Random.Shared.Next(compatibleSilos.Length)];
        }
    }
}
