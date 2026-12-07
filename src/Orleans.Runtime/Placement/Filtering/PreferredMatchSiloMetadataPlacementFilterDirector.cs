using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Orleans.Placement;
using Orleans.Runtime.MembershipService.SiloMetadata;

namespace Orleans.Runtime.Placement.Filtering;

internal class PreferredMatchSiloMetadataPlacementFilterDirector(
    ILocalSiloDetails localSiloDetails,
    ISiloMetadataCache siloMetadataCache)
    : IPlacementFilterDirector
{
    private const int StackAllocScoreLimit = 256;
    private const int StackAllocKeyLimit = 32;

    public Task<IReadOnlyList<SiloAddress>> FilterAsync(
        PlacementFilterStrategy filterStrategy,
        PlacementTarget target,
        IReadOnlyList<SiloAddress> silos,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<SiloAddress>>(cancellationToken);
        }

        var preferredMatchSiloMetadataPlacementFilterStrategy = filterStrategy as PreferredMatchSiloMetadataPlacementFilterStrategy;
        var minCandidates = preferredMatchSiloMetadataPlacementFilterStrategy?.MinCandidates ?? 1;
        var orderedMetadataKeys = preferredMatchSiloMetadataPlacementFilterStrategy?.OrderedMetadataKeys ?? [];

        var localSiloMetadata = siloMetadataCache.GetSiloMetadata(localSiloDetails.SiloAddress).Metadata;

        if (localSiloMetadata.Count == 0 || silos.Count <= minCandidates)
        {
            return Task.FromResult(silos);
        }

        // Return the silos that match the most metadata keys. The first key in the list is the least important,
        // and the last key in the list is the most important.
        // If no silos match any metadata keys, return the original list of silos.
        var maxScore = 0;
        Span<int> siloScores = silos.Count <= StackAllocScoreLimit
            ? stackalloc int[silos.Count]
            : new int[silos.Count];
        Span<int> scoreCounts = orderedMetadataKeys.Length < StackAllocKeyLimit
            ? stackalloc int[orderedMetadataKeys.Length + 1]
            : new int[orderedMetadataKeys.Length + 1];

        for (var i = 0; i < silos.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.FromCanceled<IReadOnlyList<SiloAddress>>(cancellationToken);
            }

            var siloMetadata = siloMetadataCache.GetSiloMetadata(silos[i]).Metadata;
            var siloScore = 0;
            for (var j = orderedMetadataKeys.Length - 1; j >= 0; --j)
            {
                if (siloMetadata.TryGetValue(orderedMetadataKeys[j], out var siloMetadataValue) &&
                    localSiloMetadata.TryGetValue(orderedMetadataKeys[j], out var localSiloMetadataValue) &&
                    siloMetadataValue == localSiloMetadataValue)
                {
                    siloScore = ++siloScores[i];
                    maxScore = Math.Max(maxScore, siloScore);
                }
                else
                {
                    break;
                }
            }
            scoreCounts[siloScore]++;
        }

        if (maxScore == 0)
        {
            return Task.FromResult(silos);
        }

        var candidateCount = 0;
        var scoreCutOff = orderedMetadataKeys.Length;
        for (var i = scoreCounts.Length - 1; i >= 0; i--)
        {
            candidateCount += scoreCounts[i];
            if (candidateCount >= minCandidates)
            {
                scoreCutOff = i;
                break;
            }
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<SiloAddress>>(cancellationToken);
        }

        if (candidateCount == silos.Count)
        {
            return Task.FromResult(silos);
        }

        var result = new SiloAddress[candidateCount];
        var resultIndex = 0;
        for (var i = 0; i < silos.Count; i++)
        {
            if (siloScores[i] >= scoreCutOff)
            {
                result[resultIndex++] = silos[i];
            }
        }

        return Task.FromResult<IReadOnlyList<SiloAddress>>(result);
    }
}
