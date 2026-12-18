using Orleans.Placement.Repartitioning;
using Orleans.Runtime.Placement.Repartitioning;
using Xunit;

namespace UnitTests.ActivationRepartitioningTests;

[Alias("UnitTests.ActivationRepartitioningTests.IMyPartitionableGrain")]
public interface IMyPartitionableGrain : IGrainWithStringKey
{
    [Alias("GetValue")]
    Task<T> GetValue<T>();

    [Alias("GetValue1")]
    Task<T> GetValue<T, H>();
}

[Alias("UnitTests.ActivationRepartitioningTests.IMyGrain`1")]
public interface IMyActiveBalancingGrain<T> : IGrainWithStringKey
{
    Task<T> GetValue();
}

/// <summary>
/// Tests for the frequent edge counter used to track communication patterns in activation repartitioning.
/// </summary>
[TestSuite("Functional")]
[TestProvider("None")]
[TestArea("Placement")]
[TestCategory("Functional"), TestCategory("ActivationRepartitioning")]
public class FrequentEdgeCounterTests
{
    private static readonly GrainId Id_A = GrainId.Create("A", Guid.NewGuid().ToString());
    private static readonly GrainId Id_B = GrainId.Create("B", Guid.NewGuid().ToString());
    private static readonly GrainId Id_C = GrainId.Create("C", Guid.NewGuid().ToString());
    private static readonly GrainId Id_D = GrainId.Create("D", Guid.NewGuid().ToString());
    private static readonly GrainId Id_E = GrainId.Create("E", Guid.NewGuid().ToString());
    private static readonly GrainId Id_F = GrainId.Create("F", Guid.NewGuid().ToString());

    [Fact]
    public void Add_ShouldIncrementCounter_WhenEdgeIsAdded()
    {
        var sink = new FrequentEdgeCounter(capacity: 10);
        var edge = new Edge(new(Id_A, SiloAddress.Zero, true), new(Id_B, SiloAddress.Zero, true));

        sink.Add(edge);

        var counters = sink.Elements.ToList();

        Assert.Single(counters);
        Assert.Equal(1u, counters[0].Count);
        Assert.Equal(edge, counters[0].Element);
    }

    [Fact]
    public void Add_ShouldUpdateExistingCounter_WhenSameEdgeIsAddedAgain()
    {
        var sink = new FrequentEdgeCounter(capacity: 10);
        var edge = new Edge(new(Id_A, SiloAddress.Zero, true), new(Id_B, SiloAddress.Zero, true));

        sink.Add(edge);
        sink.Add(edge);

        var counters = sink.Elements.ToList();

        Assert.Single(counters);
        Assert.Equal(2u, counters[0].Count);
        Assert.Equal(edge, counters[0].Element);
    }

    [Fact]
    public void Add_ShouldRemoveMinCounter_WhenCapacityIsReached()
    {
        var sink = new FrequentEdgeCounter(capacity: 2);

        var edge1 = new Edge(new(Id_A, SiloAddress.Zero, true), new(Id_B, SiloAddress.Zero, true));
        var edge2 = new Edge(new(Id_C, SiloAddress.Zero, true), new(Id_D, SiloAddress.Zero, true));

        sink.Add(edge1);
        sink.Add(edge1);
        sink.Add(edge2);

        Assert.Equal(2, sink.Count);

        var edge3 = new Edge(new(Id_E, SiloAddress.Zero, true), new(Id_F, SiloAddress.Zero, true));
        sink.Add(edge3);  // should remove the minimum counter (edge2) since capacity is 2

        var counters = sink.Elements.ToList();

        Assert.Equal(2, counters.Count);
        Assert.DoesNotContain(counters, c => c.Element == edge2);
    }

    [Fact]
    public void Remove_ShouldRemoveCounter_WhenEdgeIsRemoved()
    {
        var sink = new FrequentEdgeCounter(capacity: 10);
        var edge = new Edge(new(Id_A, SiloAddress.Zero, true), new(Id_B, SiloAddress.Zero, true));

        sink.Add(edge);
        sink.Remove(edge);

        Assert.Empty(sink.Elements);
    }

    [Fact]
    public void Remove_InteriorEdgePreservesMinimumForSubsequentEvictions()
    {
        var sink = new FrequentEdgeCounter(capacity: 10);
        var edges = Enumerable.Range(0, 12).Select(i => new Edge(
            new(GrainId.Create("source", i.ToString()), SiloAddress.Zero, true),
            new(GrainId.Create("target", "fixed"), SiloAddress.Zero, true))).ToArray();

        // Build two branches of a quaternary heap. The last leaf is lighter than the parent of edge 5.
        for (var i = 0; i < sink.Capacity; i++)
        {
            sink.Add(edges[i]);
        }

        for (var i = sink.Capacity - 1; i >= 0; i--)
        {
            if (i is not (0 or 2 or 9))
            {
                sink.Add(edges[i]);
            }
        }

        sink.Remove(edges[5]);
        sink.Add(edges[10]);

        // Re-adding the evicted edge gives it credit for its previous observation.
        var next = edges[11];
        for (var i = 0; i < 5; i++)
        {
            var before = sink.Elements.ToArray();
            sink.Add(next);
            var remaining = sink.Elements.Select(c => c.Element).ToHashSet();
            var evicted = Assert.Single(before, counter => !remaining.Contains(counter.Element));
            Assert.Equal(1u, evicted.Count);
            next = evicted.Element;
        }
    }
}
