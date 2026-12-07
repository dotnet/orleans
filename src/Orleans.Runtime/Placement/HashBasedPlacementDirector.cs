using System.Linq;
using System.Threading.Tasks;

namespace Orleans.Runtime.Placement
{
    internal class HashBasedPlacementDirector : IPlacementDirector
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

            var sortedSilos = compatibleSilos.OrderBy(s => s).ToArray(); // need to sort the list, so that the outcome is deterministic
            int hash = (int)(target.GrainIdentity.GetUniformHashCode() & 0x7fffffff); // reset highest order bit to avoid negative ints

            return sortedSilos[hash % sortedSilos.Length];
        }
    }
}
