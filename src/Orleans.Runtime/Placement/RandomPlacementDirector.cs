using System;
using System.Threading.Tasks;

namespace Orleans.Runtime.Placement
{
    internal class RandomPlacementDirector : IPlacementDirector
    {
        public virtual Task<SiloAddress> OnAddActivation(
            PlacementStrategy strategy, PlacementTarget target, IPlacementContext context)
        {
            var compatibleSilosTask = context.GetCompatibleSilosAsync(target);
            if (compatibleSilosTask.IsCompletedSuccessfully)
            {
                return Task.FromResult(SelectSilo(target, compatibleSilosTask.Result));
            }

            return AwaitAndSelectSiloAsync(compatibleSilosTask, target);

            static async Task<SiloAddress> AwaitAndSelectSiloAsync(
                Task<SiloAddress[]> pendingCompatibleSilos,
                PlacementTarget placementTarget)
            {
                var compatibleSilos = await pendingCompatibleSilos.ConfigureAwait(false);
                return SelectSilo(placementTarget, compatibleSilos);
            }
        }

        private static SiloAddress SelectSilo(PlacementTarget target, SiloAddress[] compatibleSilos)
        {
            // If a valid placement hint was specified, use it.
            if (IPlacementDirector.GetPlacementHint(target.RequestContextData, compatibleSilos) is { } placementHint)
            {
                return placementHint;
            }

            return SelectRandomSilo(compatibleSilos);
        }

        protected static SiloAddress SelectRandomSilo(SiloAddress[] compatibleSilos) =>
            compatibleSilos[Random.Shared.Next(compatibleSilos.Length)];
    }
}
