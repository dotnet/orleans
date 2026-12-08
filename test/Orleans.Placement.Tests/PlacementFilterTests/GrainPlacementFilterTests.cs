using Microsoft.Extensions.DependencyInjection;
using Orleans.Core.Internal;
using Orleans.Placement;
using Orleans.Runtime.Placement;
using Orleans.TestingHost;
using Xunit;

namespace UnitTests.PlacementFilterTests;

/// <summary>
/// Tests for grain placement filter registration, ordering, and execution.
/// </summary>
[TestSuite("Functional")]
[TestProvider("None")]
[TestArea("Placement")]
[TestCategory("Placement"), TestCategory("Filters")]
public class GrainPlacementFilterTests(GrainPlacementFilterTests.Fixture fixture) : IClassFixture<GrainPlacementFilterTests.Fixture>
{
    public static Dictionary<string, List<string>> FilterScratchpad = [];
    private static Random random = new();

    public class Fixture : IAsyncLifetime
    {
        public InProcessTestCluster Cluster { get; private set; } = null!;
        public async ValueTask DisposeAsync()
        {
            if (Cluster is { } cluster)
            {
                await cluster.DisposeAsync();
            }
        }

        public async ValueTask InitializeAsync()
        {
            var builder = new InProcessTestClusterBuilder(3);
            builder.ConfigureSilo((options, siloBuilder) =>
            {
                siloBuilder.Services.AddPlacementFilter<TestPlacementFilterStrategy, TestPlacementFilterDirector>(ServiceLifetime.Singleton);
                siloBuilder.Services.AddPlacementFilter<OrderAPlacementFilterStrategy, OrderAPlacementFilterDirector>(ServiceLifetime.Singleton);
                siloBuilder.Services.AddPlacementFilter<OrderBPlacementFilterStrategy, OrderBPlacementFilterDirector>(ServiceLifetime.Singleton);
                siloBuilder.Services.AddPlacementFilter<AsyncGatedPlacementFilterStrategy, AsyncGatedPlacementFilterDirector>(ServiceLifetime.Singleton);
            });

            Cluster = builder.Build();
            await Cluster.DeployAsync();
            await Cluster.WaitForLivenessToStabilizeAsync();
        }
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_GrainWithoutFilterCanBeCalled()
    {
        var managementGrain = fixture.Cluster.Client!.GetGrain<IManagementGrain>(0);
        var silos = await managementGrain.GetHosts(true, TestContext.Current.CancellationToken);
        Assert.NotNull(silos);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_FilterIsTriggered()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var triggered = false;
        var task = Task.Run(async () =>
        {
            triggered = await TestPlacementFilterDirector.Triggered.WaitAsync(TimeSpan.FromSeconds(1), cancellationToken);
        }, cancellationToken);
        var localOnlyGrain = fixture.Cluster.Client!.GetGrain<ITestFilteredGrain>(0);
        await localOnlyGrain.Ping();
        await task;
        Assert.True(triggered);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_OrderAB12()
    {
        var primaryKey = random.Next();
        var testGrain = fixture.Cluster.Client!.GetGrain<ITestAB12FilteredGrain>(primaryKey);
        await testGrain.Ping();
        var list = FilterScratchpad.GetValueOrAddNew(testGrain.GetGrainId().Type.ToString()!);
        Assert.Equal(2, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("B", list[1]);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_OrderAB21()
    {
        var primaryKey = random.Next();
        var testGrain = fixture.Cluster.Client!.GetGrain<ITestAB21FilteredGrain>(primaryKey);
        await testGrain.Ping();
        var list = FilterScratchpad.GetValueOrAddNew(testGrain.GetGrainId().Type.ToString()!);
        Assert.Equal(2, list.Count);
        Assert.Equal("B", list[0]);
        Assert.Equal("A", list[1]);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_OrderBA12()
    {
        var primaryKey = random.Next();
        var testGrain = fixture.Cluster.Client!.GetGrain<ITestBA12FilteredGrain>(primaryKey);
        await testGrain.Ping();
        var list = FilterScratchpad.GetValueOrAddNew(testGrain.GetGrainId().Type.ToString()!);
        Assert.Equal(2, list.Count);
        Assert.Equal("B", list[0]);
        Assert.Equal("A", list[1]);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_OrderBA21()
    {
        var primaryKey = random.Next();
        var testGrain = fixture.Cluster.Client!.GetGrain<ITestBA21FilteredGrain>(primaryKey);
        await testGrain.Ping();

        var list = FilterScratchpad.GetValueOrAddNew(testGrain.GetGrainId().Type.ToString()!);
        Assert.Equal(2, list.Count);
        Assert.Equal("A", list[0]);
        Assert.Equal("B", list[1]);
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_DuplicateOrder()
    {
        var primaryKey = random.Next();
        var testGrain = fixture.Cluster.Client!.GetGrain<ITestDuplicateOrderFilteredGrain>(primaryKey);
        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
        {
            await testGrain.Ping();
        });
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_AsyncFilterAwaitsBeforeSubsequentFilterAndActivatesGrain()
    {
        var primaryKey = random.Next();
        var grain = fixture.Cluster.Client!.GetGrain<IAsyncOrderedFilteredGrain>(primaryKey);
        var grainId = grain.GetGrainId();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        AsyncGatedPlacementFilterDirector.RegisterGate(grainId, async (silos, cancellationToken) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(cancellationToken);
            return silos;
        });

        try
        {
            var pingTask = grain.GetSiloAddress();
            await started.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.False(pingTask.IsCompleted);

            var scratchpadKey = grainId.Type.ToString()!;
            Assert.False(FilterScratchpad.TryGetValue(scratchpadKey, out var observedBeforeRelease) && observedBeforeRelease.Count > 0);

            release.SetResult();
            var hostSilo = await pingTask.WaitAsync(TestContext.Current.CancellationToken);
            Assert.NotNull(hostSilo);
            Assert.Contains("B", FilterScratchpad[scratchpadKey]);
        }
        finally
        {
            release.TrySetResult();
            AsyncGatedPlacementFilterDirector.UnregisterGate(grainId);
        }
    }

    [Fact, TestCategory("Functional")]
    public async Task PlacementFilter_MigrateOnIdlePropagatesCancellationToAsyncFilter()
    {
        var primaryKey = random.Next();
        var grain = fixture.Cluster.Client!.GetGrain<IAsyncMigratableFilteredGrain>(primaryKey);
        var grainId = grain.GetGrainId();

        // First activate the grain with pass-through filtering.
        var initialSilo = await grain.GetSiloAddress();

        var filterStarted = new TaskCompletionSource<CancellationToken>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        AsyncGatedPlacementFilterDirector.RegisterGate(grainId, async (silos, cancellationToken) =>
        {
            filterStarted.TrySetResult(cancellationToken);
            await release.Task.WaitAsync(cancellationToken);
            return silos;
        });

        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var managementExtension = grain.AsReference<IGrainManagementExtension>();
            var migrateTask = managementExtension.MigrateOnIdle(cts.Token).AsTask();

            var filterToken = await filterStarted.Task.WaitAsync(TestContext.Current.CancellationToken);
            Assert.True(filterToken.CanBeCanceled);
            Assert.False(filterToken.IsCancellationRequested);

            var filterCanceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var registration = filterToken.Register(() => filterCanceled.TrySetResult());

            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => migrateTask.WaitAsync(TestContext.Current.CancellationToken));
            await filterCanceled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.True(filterToken.IsCancellationRequested);

            // Confirm the grain stayed hosted on its original silo.
            Assert.Equal(initialSilo, await grain.GetSiloAddress());
        }
        finally
        {
            release.TrySetResult();
            AsyncGatedPlacementFilterDirector.UnregisterGate(grainId);
        }
    }
}

[TestPlacementFilter(order: 1)]
public class TestFilteredGrain : Grain, ITestFilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestFilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}

public class TestPlacementFilterAttribute(int order) : PlacementFilterAttribute(new TestPlacementFilterStrategy(order));

public class TestPlacementFilterStrategy(int order) : PlacementFilterStrategy(order)
{
    public TestPlacementFilterStrategy() : this(0)
    {
    }
}

public class TestPlacementFilterDirector() : IPlacementFilterDirector
{
    public static SemaphoreSlim Triggered { get; } = new(0);

    public Task<IReadOnlyList<SiloAddress>> FilterAsync(PlacementFilterStrategy filterStrategy, PlacementTarget target, IReadOnlyList<SiloAddress> silos, CancellationToken cancellationToken = default)
    {
        Triggered.Release(1);
        return Task.FromResult(silos);
    }
}



public class OrderAPlacementFilterAttribute(int order) : PlacementFilterAttribute(new OrderAPlacementFilterStrategy(order));

public class OrderAPlacementFilterStrategy(int order) : PlacementFilterStrategy(order)
{
    public OrderAPlacementFilterStrategy() : this(0)
    {
    }
}

public class OrderAPlacementFilterDirector : IPlacementFilterDirector
{
    public Task<IReadOnlyList<SiloAddress>> FilterAsync(PlacementFilterStrategy filterStrategy, PlacementTarget target, IReadOnlyList<SiloAddress> silos, CancellationToken cancellationToken = default)
    {
        var dict = GrainPlacementFilterTests.FilterScratchpad;
        var list = dict.GetValueOrAddNew(target.GrainIdentity.Type.ToString()!);
        list.Add("A");
        return Task.FromResult(silos);
    }
}


public class OrderBPlacementFilterAttribute(int order) : PlacementFilterAttribute(new OrderBPlacementFilterStrategy(order));

public class OrderBPlacementFilterStrategy(int order) : PlacementFilterStrategy(order)
{

    public OrderBPlacementFilterStrategy() : this(0)
    {
    }
}

public class OrderBPlacementFilterDirector() : IPlacementFilterDirector
{
    public Task<IReadOnlyList<SiloAddress>> FilterAsync(PlacementFilterStrategy filterStrategy, PlacementTarget target, IReadOnlyList<SiloAddress> silos, CancellationToken cancellationToken = default)
    {
        var dict = GrainPlacementFilterTests.FilterScratchpad;
        var list = dict.GetValueOrAddNew(target.GrainIdentity.Type.ToString()!);
        list.Add("B");
        return Task.FromResult(silos);
    }
}

[OrderAPlacementFilter(order: 1)]
[OrderBPlacementFilter(order: 2)]
public class TestAB12FilteredGrain : Grain, ITestAB12FilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestAB12FilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}

[OrderAPlacementFilter(order: 2)]
[OrderBPlacementFilter(order: 1)]
public class TestAB21FilteredGrain : Grain, ITestAB21FilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestAB21FilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}

[OrderBPlacementFilter(order: 1)]
[OrderAPlacementFilter(order: 2)]
public class TestBA12FilteredGrain : Grain, ITestBA12FilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestBA12FilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}


[OrderBPlacementFilter(order: 2)]
[OrderAPlacementFilter(order: 1)]
public class TestBA121FilteredGrain : Grain, ITestBA21FilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestBA21FilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}



[OrderBPlacementFilter(order: 2)]
[OrderAPlacementFilter(order: 2)]
public class TestDuplicateOrderFilteredGrain : Grain, ITestDuplicateOrderFilteredGrain
{
    public Task Ping() => Task.CompletedTask;
}

public interface ITestDuplicateOrderFilteredGrain : IGrainWithIntegerKey
{
    Task Ping();
}

public class AsyncGatedPlacementFilterAttribute(int order) : PlacementFilterAttribute(new AsyncGatedPlacementFilterStrategy(order));

public class AsyncGatedPlacementFilterStrategy(int order) : PlacementFilterStrategy(order)
{
    public AsyncGatedPlacementFilterStrategy() : this(0)
    {
    }
}

public class AsyncGatedPlacementFilterDirector : IPlacementFilterDirector
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<GrainId, Func<IReadOnlyList<SiloAddress>, CancellationToken, Task<IReadOnlyList<SiloAddress>>>> Gates = new();

    public static void RegisterGate(GrainId grainId, Func<IReadOnlyList<SiloAddress>, CancellationToken, Task<IReadOnlyList<SiloAddress>>> gate) =>
        Gates[grainId] = gate;

    public static void UnregisterGate(GrainId grainId) =>
        Gates.TryRemove(grainId, out _);

    public Task<IReadOnlyList<SiloAddress>> FilterAsync(
        PlacementFilterStrategy filterStrategy,
        PlacementTarget target,
        IReadOnlyList<SiloAddress> silos,
        CancellationToken cancellationToken = default)
    {
        if (Gates.TryGetValue(target.GrainIdentity, out var gate))
        {
            return gate(silos, cancellationToken);
        }

        return Task.FromResult(silos);
    }
}

[AsyncGatedPlacementFilter(order: 1)]
[OrderBPlacementFilter(order: 2)]
public class AsyncOrderedFilteredGrain : Grain, IAsyncOrderedFilteredGrain
{
    public Task<SiloAddress> GetSiloAddress() => Task.FromResult(GrainContext.Address.SiloAddress!);
}

public interface IAsyncOrderedFilteredGrain : IGrainWithIntegerKey
{
    Task<SiloAddress> GetSiloAddress();
}

[AsyncGatedPlacementFilter(order: 1)]
public class AsyncMigratableFilteredGrain : Grain, IAsyncMigratableFilteredGrain
{
    public Task<SiloAddress> GetSiloAddress() => Task.FromResult(GrainContext.Address.SiloAddress!);
}

public interface IAsyncMigratableFilteredGrain : IGrainWithIntegerKey
{
    Task<SiloAddress> GetSiloAddress();
}
