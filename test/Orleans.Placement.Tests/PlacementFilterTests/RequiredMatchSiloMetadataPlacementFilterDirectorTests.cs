using System.Net;
using Orleans.Runtime.MembershipService.SiloMetadata;
using Orleans.Runtime.Placement.Filtering;
using Xunit;

namespace UnitTests.PlacementFilterTests;

/// <summary>
/// Tests for required match silo metadata placement filter director behavior.
/// </summary>
[TestSuite("Functional")]
[TestProvider("None")]
[TestArea("Placement")]
[TestCategory("Placement"), TestCategory("Filters"), TestCategory("SiloMetadata")]
public class RequiredMatchSiloMetadataPlacementFilterDirectorTests
{
    [Fact, TestCategory("Functional")]
    public void RequiredMatchSiloMetadataPlacementFilterDirector_CanBeCreated()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testLocalSiloAddress, SiloMetadata.Empty}
            }));
        Assert.NotNull(director);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_CanBeCalled()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testLocalSiloAddress, SiloMetadata.Empty}
            }));
        var result = await director.FilterAsync(new RequiredMatchSiloMetadataPlacementFilterStrategy(), default,
                new[] { testLocalSiloAddress }, TestContext.Current.CancellationToken
        );
        Assert.NotNull(result);
        Assert.NotEmpty(result);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_FiltersToNothingWhenNoEntry()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var testOtherSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var siloMetadata = new SiloMetadata();
        siloMetadata.AddMetadata("metadata.key", "something");
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testOtherSiloAddress, SiloMetadata.Empty},
                {testLocalSiloAddress, siloMetadata},
            }));
        var result = await director.FilterAsync(new RequiredMatchSiloMetadataPlacementFilterStrategy(["metadata.key"], 0), default,
                new[] { testOtherSiloAddress }, TestContext.Current.CancellationToken);
        Assert.Empty(result);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_FiltersToNothingWhenDifferentValue()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var testOtherSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var localSiloMetadata = new SiloMetadata();
        localSiloMetadata.AddMetadata("metadata.key", "local");
        var otherSiloMetadata = new SiloMetadata();
        otherSiloMetadata.AddMetadata("metadata.key", "other");
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testOtherSiloAddress, otherSiloMetadata},
                {testLocalSiloAddress, localSiloMetadata},
            }));
        var result = await director.FilterAsync(new RequiredMatchSiloMetadataPlacementFilterStrategy(["metadata.key"], 0), default,
                new[] { testOtherSiloAddress }, TestContext.Current.CancellationToken);
        Assert.Empty(result);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_FiltersToSiloWhenMatching()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var testOtherSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var localSiloMetadata = new SiloMetadata();
        localSiloMetadata.AddMetadata("metadata.key", "same");
        var otherSiloMetadata = new SiloMetadata();
        otherSiloMetadata.AddMetadata("metadata.key", "same");
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testOtherSiloAddress, otherSiloMetadata},
                {testLocalSiloAddress, localSiloMetadata},
            }));
        var result = await director.FilterAsync(new RequiredMatchSiloMetadataPlacementFilterStrategy(["metadata.key"], 0), default,
                new[] { testOtherSiloAddress }, TestContext.Current.CancellationToken);
        Assert.NotEmpty(result);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_FiltersToMultipleSilosWhenMatching()
    {
        var testLocalSiloAddress = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var testOtherSiloAddress1 = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var testOtherSiloAddress2 = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1002, 1);
        var localSiloMetadata = new SiloMetadata();
        localSiloMetadata.AddMetadata("metadata.key", "same");
        var otherSiloMetadata1 = new SiloMetadata();
        otherSiloMetadata1.AddMetadata("metadata.key", "same");
        var otherSiloMetadata2 = new SiloMetadata();
        otherSiloMetadata2.AddMetadata("metadata.key", "same");
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName",
                testLocalSiloAddress,
                testLocalSiloAddress),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>()
            {
                {testOtherSiloAddress1, otherSiloMetadata1},
                {testOtherSiloAddress2, otherSiloMetadata2},
                {testLocalSiloAddress, localSiloMetadata},
            }));
        var result = await director.FilterAsync(new RequiredMatchSiloMetadataPlacementFilterStrategy(["metadata.key"], 0), default,
                new[] { testOtherSiloAddress1, testOtherSiloAddress2 }, TestContext.Current.CancellationToken);
        Assert.NotEmpty(result);
        Assert.Equal(2, result.Count);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_SelectsExactMatchingSubsetAndPassThroughWhenAllMatch()
    {
        var localSilo = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var matchSilo = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var mismatchSilo = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1002, 1);
        var localMetadata = new SiloMetadata();
        localMetadata.AddMetadata("zone", "a");
        var matchMetadata = new SiloMetadata();
        matchMetadata.AddMetadata("zone", "a");
        var mismatchMetadata = new SiloMetadata();
        mismatchMetadata.AddMetadata("zone", "b");

        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName", localSilo, localSilo),
            new TestSiloMetadataCache(new Dictionary<SiloAddress, SiloMetadata>
            {
                [localSilo] = localMetadata,
                [matchSilo] = matchMetadata,
                [mismatchSilo] = mismatchMetadata,
            }));

        var strategy = new RequiredMatchSiloMetadataPlacementFilterStrategy(["zone"], 0);
        var mixed = await director.FilterAsync(strategy, default, [mismatchSilo, matchSilo], TestContext.Current.CancellationToken);
        Assert.Equal([matchSilo], mixed);

        SiloAddress[] allMatching = [localSilo, matchSilo];
        var passThrough = await director.FilterAsync(strategy, default, allMatching, TestContext.Current.CancellationToken);
        Assert.Same(allMatching, passThrough);
    }

    [Fact, TestCategory("Functional")]
    public async Task RequiredMatchSiloMetadataPlacementFilterDirector_HonorsPreCanceledAndMidLoopCancellation()
    {
        var localSilo = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1000, 1);
        var otherSilo1 = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1001, 1);
        var otherSilo2 = SiloAddress.New(IPAddress.Parse("1.1.1.1"), 1002, 1);
        var localMetadata = new SiloMetadata();
        localMetadata.AddMetadata("zone", "a");

        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        var lookupCount = 0;
        var director = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName", localSilo, localSilo),
            new CallbackSiloMetadataCache(_ =>
            {
                lookupCount++;
                return localMetadata;
            }));

        var preCanceledTask = director.FilterAsync(
            new RequiredMatchSiloMetadataPlacementFilterStrategy(["zone"], 0),
            default,
            [otherSilo1, otherSilo2],
            preCanceled.Token);
        Assert.True(preCanceledTask.IsCanceled);
        Assert.Equal(0, lookupCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => preCanceledTask);

        using var midLoopCts = new CancellationTokenSource();
        var midLoopDirector = new RequiredMatchSiloMetadataPlacementFilterDirector(
            new TestLocalSiloDetails("name", "clusterId", "dnsHostName", localSilo, localSilo),
            new CallbackSiloMetadataCache(address =>
            {
                if (address.Equals(otherSilo1))
                {
                    midLoopCts.Cancel();
                }

                return localMetadata;
            }));

        var midLoopTask = midLoopDirector.FilterAsync(
            new RequiredMatchSiloMetadataPlacementFilterStrategy(["zone"], 0),
            default,
            [otherSilo1, otherSilo2],
            midLoopCts.Token);
        Assert.True(midLoopTask.IsCanceled);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => midLoopTask);
    }

    private sealed class CallbackSiloMetadataCache(Func<SiloAddress, SiloMetadata> lookup) : ISiloMetadataCache
    {
        public SiloMetadata GetSiloMetadata(SiloAddress siloAddress) => lookup(siloAddress);
    }

}
