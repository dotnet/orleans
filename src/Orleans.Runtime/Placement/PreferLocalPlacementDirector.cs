using System.Linq;
using System.Threading.Tasks;

namespace Orleans.Runtime.Placement
{
    /// <summary>
    /// PreferLocalPlacementDirector is a single activation placement.
    /// It is similar to RandomPlacementDirector except for how new activations are placed.
    /// When activation is requested (OnSelectActivation), it uses the same algorithm as RandomPlacementDirector to pick one if one already exists.
    /// That is, it checks with the Distributed Directory.
    /// If none exits, it prefers to place a new one in the local silo. If there are no races (only one silo at a time tries to activate this grain),
    /// the local silo wins. In the case of concurrent activations of the first activation of this grain, only one silo wins.
    /// </summary>
    internal class PreferLocalPlacementDirector : RandomPlacementDirector, IPlacementDirector
    {
        private Task<SiloAddress>? _cachedLocalSilo;

        public override Task<SiloAddress> OnAddActivation(PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
        {
            var compatibleSilosTask = context.GetCompatibleSilosAsync(target);
            if (compatibleSilosTask.IsCompletedSuccessfully)
            {
                return SelectSiloTask(target, context, compatibleSilosTask.Result);
            }

            return AwaitAndSelectSiloAsync(compatibleSilosTask, target, context);

            async Task<SiloAddress> AwaitAndSelectSiloAsync(
                Task<SiloAddress[]> pendingCompatibleSilos,
                PlacementTarget placementTarget,
                IPlacementContext placementContext)
            {
                var compatibleSilos = await pendingCompatibleSilos.ConfigureAwait(false);
                return SelectSilo(placementTarget, placementContext, compatibleSilos);
            }
        }

        private Task<SiloAddress> SelectSiloTask(PlacementTarget target, IPlacementContext context, SiloAddress[] compatibleSilos)
        {
            var selected = SelectSilo(target, context, compatibleSilos);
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

        private static SiloAddress SelectSilo(PlacementTarget target, IPlacementContext context, SiloAddress[] compatibleSilos)
        {
            // If a valid placement hint was specified, use it.
            if (IPlacementDirector.GetPlacementHint(target.RequestContextData, compatibleSilos) is { } placementHint)
            {
                return placementHint;
            }

            // if local silo is not active or does not support this type of grain, revert to random placement
            if (context.LocalSiloStatus != SiloStatus.Active || !compatibleSilos.Contains(context.LocalSilo))
            {
                return SelectRandomSilo(compatibleSilos);
            }

            return context.LocalSilo;
        }
    }
}
