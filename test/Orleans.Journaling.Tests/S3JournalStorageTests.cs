using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using Amazon.S3.Model;
using Docker.DotNet;
using DotNet.Testcontainers.Configurations;
using DotNet.Testcontainers.Containers;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans.Hosting;
using Orleans.Providers;
using Orleans.Serialization;
using Orleans.Storage;
using Xunit;

namespace Orleans.Durable.Journaling.Tests;

[TestSuite("BVT")]
[TestProvider("S3")]
[TestCategory("BVT")]
[TestCategory("AWS")]
[TestCategory("S3")]
[TestArea("Journaling")]
public sealed class S3JournalStorageTests : IAsyncLifetime
{
    private const string BucketName = "journaling-tests";
    private static readonly Lazy<string?> DockerSkipReason = new(GetDockerSkipReason);
    private readonly IContainer? _container;
    private AmazonS3Client? _client;
    private string? _bucketName;

    public S3JournalStorageTests()
    {
        if (DockerSkipReason.Value is null)
        {
            _container = SeaweedFSTestContainer.Create();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [TestCategory("BVT")]
    public sealed class S3JournalStorageProviderTests
    {
        [Theory]
        [InlineData(0, 5, nameof(S3JournalStorageOptions.CompactionPartCountThreshold))]
        [InlineData(-1, 5, nameof(S3JournalStorageOptions.CompactionPartCountThreshold))]
        [InlineData(3, 0, nameof(S3JournalStorageOptions.CompactionRequiredPartCountThreshold))]
        [InlineData(3, 2, nameof(S3JournalStorageOptions.CompactionRequiredPartCountThreshold))]
        [InlineData(3, 3, nameof(S3JournalStorageOptions.CompactionRequiredPartCountThreshold))]
        [InlineData(3, 10_001, nameof(S3JournalStorageOptions.CompactionRequiredPartCountThreshold))]
        public void Constructor_InvalidCompactionPartThresholds_Throw(int requested, int required, string optionName)
        {
            var options = CreateOptions();
            options.CompactionPartCountThreshold = requested;
            options.CompactionRequiredPartCountThreshold = required;

            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => CreateProvider(options));

            Assert.Contains(optionName, exception.Message, StringComparison.Ordinal);
        }

        [Fact]
        public async Task CloseAsync_DisposesProviderOwnedClient()
        {
            var client = CreateTrackingClient();
            var options = CreateOptions();
            options.ConfigureS3Client(_ => Task.FromResult(client));
            var provider = CreateProvider(options);

            await provider.InitializeAsync(CancellationToken.None);
            await provider.CloseAsync(CancellationToken.None);

            client.Received(1).Dispose();
        }

        [Fact]
        public async Task CloseAsync_PreservesCallerOwnedClient()
        {
            var client = CreateTrackingClient();
            var options = CreateOptions();
            options.S3Client = client;
            var provider = CreateProvider(options);

            await provider.InitializeAsync(CancellationToken.None);
            await provider.CloseAsync(CancellationToken.None);

            client.DidNotReceive().Dispose();
            client.Dispose();
        }

        [Fact]
        public async Task CloseAsync_WhenCancellationRequested_CompletesAfterDisposingProviderOwnedClient()
        {
            var client = CreateTrackingClient();
            var options = CreateOptions();
            options.ConfigureS3Client(_ => Task.FromResult(client));
            var provider = CreateProvider(options);
            await provider.InitializeAsync(CancellationToken.None);
            using var cancellation = new CancellationTokenSource();
            cancellation.Cancel();

            await provider.CloseAsync(cancellation.Token);

            client.Received(1).Dispose();
        }

        [Fact]
        public async Task InitializeAsync_WhenClientFactoryReturnsNull_ThrowsDescriptiveException()
        {
            var options = CreateOptions();
            options.ConfigureS3Client(_ => Task.FromResult<IAmazonS3>(null!));
            var provider = CreateProvider(options);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => provider.InitializeAsync(CancellationToken.None));

            Assert.Equal("The configured S3 client factory returned null.", exception.Message);
        }

        [Fact]
        public async Task InitializeAsync_WhenBucketCreationRaces_RechecksBucket()
        {
            var client = CreateTrackingClient();
            var headCalls = 0;
            client.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    headCalls++;
                    return headCalls == 1
                        ? Task.FromException<HeadBucketResponse>(CreateS3Exception(HttpStatusCode.NotFound))
                        : Task.FromResult(new HeadBucketResponse());
                });
            client.PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<PutBucketResponse>(CreateS3Exception(HttpStatusCode.Conflict)));
            var options = CreateOptions();
            options.S3Client = client;
            options.CreateBucketIfNotExists = true;
            var provider = CreateProvider(options);

            await provider.InitializeAsync(CancellationToken.None);

            await client.Received(2).HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>());
            await client.Received(1).PutBucketAsync(Arg.Any<PutBucketRequest>(), Arg.Any<CancellationToken>());
            await provider.CloseAsync(CancellationToken.None);
        }

        [Fact]
        public void Constructor_WhenRetryBackoffExceedsTaskDelayLimit_Throws()
        {
            var options = CreateOptions();
            options.MetadataOnlyConflictMaxBackoff = TimeSpan.FromDays(50);

            var exception = Assert.Throws<ArgumentOutOfRangeException>(() => CreateProvider(options));

            Assert.Contains(nameof(S3JournalStorageOptions.MetadataOnlyConflictMaxBackoff), exception.Message);
        }

        [Fact]
        public void AddS3JournalStorage_RegistersDiscoverableProviderAliasesOnce()
        {
            var builder = new TestSiloBuilder();
            builder.Services.AddLogging();
            builder.Services.AddMetrics();
            builder.Services.AddSingleton<OrleansInstruments>();

            builder.AddS3JournalStorage(options => options.BucketName = "first");
            builder.AddS3JournalStorage(options => options.BucketName = "second");

            Assert.Single(builder.Services, descriptor => descriptor.ServiceType == typeof(S3JournalStorageProvider));
            Assert.Single(builder.Services, descriptor => descriptor.ServiceType == typeof(S3JournalStorageInstruments));
            foreach (var serviceType in new[] { typeof(IJournalStorageProvider), typeof(IJournalStorageCatalog), typeof(IJournaledStateManagerFactory) })
            {
                Assert.Single(builder.Services, descriptor => !descriptor.IsKeyedService && descriptor.ServiceType == serviceType);
                Assert.Single(builder.Services, descriptor => descriptor.IsKeyedService
                    && Equals(descriptor.ServiceKey, ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME)
                    && descriptor.ServiceType == serviceType);
            }

            Assert.Single(builder.Services, descriptor => descriptor.ServiceType == typeof(ILifecycleParticipant<ISiloLifecycle>));
            using var services = builder.Services.BuildServiceProvider();
            var provider = services.GetRequiredService<S3JournalStorageProvider>();
            Assert.Same(provider, services.GetRequiredService<IJournalStorageProvider>());
            Assert.Same(provider, services.GetRequiredService<IJournalStorageCatalog>());
            Assert.Same(provider, services.GetRequiredKeyedService<IJournalStorageProvider>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME));
            Assert.Same(provider, services.GetRequiredKeyedService<IJournalStorageCatalog>(ProviderConstants.DEFAULT_STORAGE_PROVIDER_NAME));
            Assert.Same(provider, services.GetRequiredService<ILifecycleParticipant<ISiloLifecycle>>());
            Assert.Equal("second", services.GetRequiredService<IOptions<S3JournalStorageOptions>>().Value.BucketName);
        }

        [Fact]
        public void AddS3JournalStorage_NullBuilder_ThrowsBeforeConfiguring()
        {
            ISiloBuilder builder = null!;
            var configureInvoked = false;

            var exception = Assert.Throws<ArgumentNullException>(
                () => builder.AddS3JournalStorage(_ => configureInvoked = true));

            Assert.Equal("builder", exception.ParamName);
            Assert.False(configureInvoked);
        }

        [Fact]
        public async Task ListAsync_CustomObjectKeyMapping_FiltersParsedJournalIds()
        {
            var client = CreateTrackingClient();
            var response = new ListObjectsV2Response
            {
                IsTruncated = false,
                S3Objects =
                [
                    new S3Object { Key = "wal/tenant/journals/alpha" },
                    new S3Object { Key = "wal/tenant/other/beta" },
                ],
            };
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(response));
            var options = CreateOptions();
            options.S3Client = client;
            options.GetObjectKey = static id => $"tenant/{id.Value}";
            options.GetObjectKeyPrefix = static prefix => $"tenant/{prefix.Value}";
            options.UseOrderedListing = true;
            options.TryParseJournalId = static key => key.StartsWith("tenant/", StringComparison.Ordinal)
                ? new JournalId(key["tenant/".Length..])
                : null;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(CancellationToken.None);

            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(
                new() { Prefix = new("journals"), MinId = new("journals/alpha"), MaxId = new("journals/gamma") },
                CancellationToken.None))
            {
                listed.Add(entry);
            }

            Assert.Equal(["journals/alpha"], listed.Select(static entry => entry.Id.Value));
            await client.Received(1).ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(request => request.Prefix == "wal/tenant/journals/" && request.StartAfter == null),
                Arg.Any<CancellationToken>());
            await provider.CloseAsync(CancellationToken.None);
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, false, true)]
        [InlineData(false, true, false)]
        [InlineData(false, true, true)]
        [InlineData(true, false, false)]
        [InlineData(true, false, true)]
        [InlineData(true, true, false)]
        [InlineData(true, true, true)]
        public async Task ListAsync_ListsOnlyWalNamespaceWithoutMetadataRequests(bool ordered, bool customMapping, bool prefixed)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var basePrefix = customMapping ? "tenant/" : string.Empty;
            string[] objectKeys =
            [
                $"wal/{basePrefix}journals/alpha",
                $"wal/{basePrefix}journals/beta",
                $"checkpoints/{basePrefix}journals/alpha/snapshot",
                $"{basePrefix}journals/legacy/wal",
                "unrelated",
            ];
            var requests = new List<ListObjectsV2Request>();
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<ListObjectsV2Request>();
                    requests.Add(request);
                    return Task.FromResult(new ListObjectsV2Response
                    {
                        IsTruncated = false,
                        S3Objects = objectKeys
                            .Where(key => key.StartsWith(request.Prefix, StringComparison.Ordinal))
                            .Select(key => new S3Object { Key = key, ETag = "object-etag" })
                            .ToList(),
                    });
                });
            var options = CreateOptions();
            options.S3Client = client;
            options.UseOrderedListing = ordered;
            var parsedKeys = new List<string>();
            if (customMapping)
            {
                options.GetObjectKey = static id => $"tenant/{id.Value}";
                if (prefixed)
                {
                    options.GetObjectKeyPrefix = static prefix => $"tenant/{prefix.Value}";
                }

                options.TryParseJournalId = key =>
                {
                    parsedKeys.Add(key);
                    return key.StartsWith("tenant/", StringComparison.Ordinal)
                        ? new JournalId(key["tenant/".Length..]) : null;
                };
            }

            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);
            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(
                new() { Prefix = prefixed ? new("journ") : default, IncludeMetadata = true },
                cancellationToken))
            {
                listed.Add(entry);
            }

            Assert.Equal(["journals/alpha", "journals/beta"], listed.Select(entry => entry.Id.Value));
            Assert.All(listed, entry => Assert.Null(entry.Metadata));
            var listingRequest = Assert.Single(requests);
            Assert.Equal(prefixed ? $"wal/{basePrefix}{(ordered ? "journ" : string.Empty)}" : "wal/", listingRequest.Prefix);
            Assert.Null(listingRequest.StartAfter);
            Assert.Null(listingRequest.ContinuationToken);
            if (customMapping)
            {
                Assert.Equal(["tenant/journals/alpha", "tenant/journals/beta"], parsedKeys);
            }

            await client.DidNotReceive().GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>());
            await client.DidNotReceive().GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>());
            await provider.CloseAsync(cancellationToken);
        }

        [Theory]
        [InlineData("journals/", "journals/a1", "journals/c", "wal/journals/", "wal/journals/a")]
        [InlineData(null, "journals/a1", "journals/c", "wal/journals/", "wal/journals/a")]
        [InlineData("journals/", "journals/a", "journals/c", "wal/journals/", null)]
        [InlineData(null, "journals/a", "journals/a2", "wal/journals/a", null)]
        [InlineData(null, "a", "c", "wal/", null)]
        public async Task ListAsync_OrderedBoundsIncludeExactLowerId(
            string? prefix, string minId, string maxId, string nativePrefix, string? startAfter)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            // Include the shorter key used as the exclusive marker, the minimum itself, and both adjacent keys.
            string[] objectKeys = [$"wal/{minId[..^1]}", $"wal/{minId[..^1]}!", $"wal/{minId}", $"wal/{minId}0", $"wal/{maxId}", $"wal/{maxId}0"];
            var requests = new List<ListObjectsV2Request>();
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<ListObjectsV2Request>();
                    requests.Add(request);
                    Assert.Null(request.ContinuationToken);
                    return Task.FromResult(new ListObjectsV2Response
                    {
                        IsTruncated = true,
                        NextContinuationToken = "beyond-upper-bound",
                        S3Objects = objectKeys
                            .Where(key => key.StartsWith(request.Prefix, StringComparison.Ordinal)
                                && (request.StartAfter is null || string.CompareOrdinal(key, request.StartAfter) > 0))
                            .Order(StringComparer.Ordinal)
                            .Select(key => new S3Object { Key = key })
                            .ToList(),
                    });
                });
            var options = CreateOptions();
            options.S3Client = client;
            options.UseOrderedListing = true;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);
            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(
                new() { Prefix = prefix is null ? default : new(prefix), MinId = new(minId), MaxId = new(maxId) },
                cancellationToken))
            {
                listed.Add(entry);
            }

            Assert.Equal([minId, $"{minId}0", maxId], listed.Select(entry => entry.Id.Value));
            var listingRequest = Assert.Single(requests);
            Assert.Equal(nativePrefix, listingRequest.Prefix);
            Assert.Equal(startAfter, listingRequest.StartAfter);
            await provider.CloseAsync(cancellationToken);
        }

        [Fact]
        public async Task ListAsync_UnorderedUpperBoundRetainsAllOverdueIdsAcrossPages()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call => Task.FromResult(call.Arg<ListObjectsV2Request>().ContinuationToken is null
                    ? new ListObjectsV2Response
                    {
                        S3Objects = [new S3Object { Key = "wal/journals/9999999" }],
                        IsTruncated = true,
                        NextContinuationToken = "overdue",
                    }
                    : new ListObjectsV2Response
                    {
                        S3Objects =
                        [
                            new S3Object { Key = "wal/journals/1000000" },
                            new S3Object { Key = "wal/journals/0000001" },
                        ],
                        IsTruncated = false,
                    }));
            var options = CreateOptions();
            options.S3Client = client;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);
            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(
                new() { Prefix = new("journals/"), MaxId = new("journals/1000000") },
                cancellationToken))
            {
                listed.Add(entry);
            }

            Assert.Equal(["journals/1000000", "journals/0000001"], listed.Select(entry => entry.Id.Value));
            await client.Received(2).ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(request => request.Prefix == "wal/journals/" && request.StartAfter == null),
                cancellationToken);
            await provider.CloseAsync(cancellationToken);
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task ListAsync_NullObjectCollectionHonorsContinuation(bool ordered, bool hasContinuation)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var requests = new List<ListObjectsV2Request>();
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<ListObjectsV2Request>();
                    requests.Add(request);
                    Assert.Equal(cancellationToken, call.Arg<CancellationToken>());
                    return Task.FromResult(requests.Count switch
                    {
                        1 => new ListObjectsV2Response
                        {
                            S3Objects = null,
                            IsTruncated = hasContinuation,
                            NextContinuationToken = hasContinuation ? "next" : null
                        },
                        2 when hasContinuation => new ListObjectsV2Response
                        {
                            S3Objects = [new S3Object { Key = "wal/journals/alpha" }],
                            IsTruncated = true,
                            NextContinuationToken = "last"
                        },
                        3 when hasContinuation => new ListObjectsV2Response
                        {
                            S3Objects = null,
                            IsTruncated = false
                        },
                        _ => throw new InvalidOperationException("Unexpected extra listing request.")
                    });
                });
            var options = CreateOptions();
            options.S3Client = client;
            options.UseOrderedListing = ordered;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);

            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(new() { Prefix = new("journals/") }, cancellationToken))
            {
                listed.Add(entry);
            }

            Assert.Equal(hasContinuation ? new[] { "journals/alpha" } : [], listed.Select(entry => entry.Id.Value));
            Assert.Equal(hasContinuation ? new string?[] { null, "next", "last" } : [null],
                requests.Select(request => request.ContinuationToken));
            Assert.All(requests, request =>
            {
                Assert.Equal("journaling-tests", request.BucketName);
                Assert.Equal("wal/journals/", request.Prefix);
                Assert.Null(request.StartAfter);
            });
            await provider.CloseAsync(cancellationToken);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ListAsync_OrderedSeekIsOnlySentOnInitialPage(bool emptyFirstPage)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var requests = new List<ListObjectsV2Request>();
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<ListObjectsV2Request>();
                    requests.Add(request);
                    Assert.Equal(cancellationToken, call.Arg<CancellationToken>());
                    Assert.False(request.StartAfter is not null && request.ContinuationToken is not null);
                    return Task.FromResult(requests.Count switch
                    {
                        1 => new ListObjectsV2Response
                        {
                            S3Objects = emptyFirstPage ? null : [new S3Object { Key = "wal/journals/b100" }],
                            IsTruncated = true,
                            NextContinuationToken = "opaque-next"
                        },
                        2 => new ListObjectsV2Response
                        {
                            S3Objects = [new S3Object { Key = "wal/journals/c100" }],
                            IsTruncated = true,
                            NextContinuationToken = "opaque-last"
                        },
                        3 => new ListObjectsV2Response
                        {
                            S3Objects = [new S3Object { Key = "wal/journals/d100" }],
                            IsTruncated = false
                        },
                        _ => throw new InvalidOperationException("Unexpected extra listing request.")
                    });
                });
            var options = CreateOptions();
            options.S3Client = client;
            options.UseOrderedListing = true;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);
            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(
                new() { Prefix = new("journals/"), MinId = new("journals/b100"), MaxId = new("journals/d100") },
                cancellationToken))
            {
                listed.Add(entry);
            }

            Assert.Equal(emptyFirstPage ? new[] { "journals/c100", "journals/d100" } : ["journals/b100", "journals/c100", "journals/d100"],
                listed.Select(entry => entry.Id.Value));
            Assert.Equal(new string?[] { "wal/journals/b10", null, null }, requests.Select(request => request.StartAfter));
            Assert.Equal(new string?[] { null, "opaque-next", "opaque-last" }, requests.Select(request => request.ContinuationToken));
            Assert.All(requests, request => Assert.Equal("wal/journals/", request.Prefix));
            await provider.CloseAsync(cancellationToken);
        }

        [Fact]
        public async Task ListAsync_NullObjectCollectionObservesResponseCancellation()
        {
            using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    cancellation.Cancel();
                    return Task.FromResult(new ListObjectsV2Response
                    {
                        S3Objects = null,
                        IsTruncated = true,
                        NextContinuationToken = "next"
                    });
                });
            var options = CreateOptions();
            options.S3Client = client;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(TestContext.Current.CancellationToken);

            await using var enumerator = provider.ListAsync(cancellationToken: cancellation.Token).GetAsyncEnumerator(cancellation.Token);
            var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => enumerator.MoveNextAsync().AsTask());

            Assert.Equal(cancellation.Token, exception.CancellationToken);
            await client.Received(1).ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), cancellation.Token);
            await provider.CloseAsync(TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task ListAsync_NullObjectCollectionPreservesLaterServiceFailure()
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var failure = new AmazonS3Exception("The continuation request failed.");
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(call => call.Arg<ListObjectsV2Request>().ContinuationToken is null
                    ? Task.FromResult(new ListObjectsV2Response
                    {
                        S3Objects = null,
                        IsTruncated = true,
                        NextContinuationToken = "next"
                    })
                    : Task.FromException<ListObjectsV2Response>(failure));
            var options = CreateOptions();
            options.S3Client = client;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(cancellationToken);

            await using var enumerator = provider.ListAsync(cancellationToken: cancellationToken).GetAsyncEnumerator(cancellationToken);
            Assert.Same(failure, await Assert.ThrowsAsync<AmazonS3Exception>(() => enumerator.MoveNextAsync().AsTask()));
            await client.Received(2).ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), cancellationToken);
            await client.Received(1).ListObjectsV2Async(
                Arg.Is<ListObjectsV2Request>(request => request.ContinuationToken == "next"), cancellationToken);
            await provider.CloseAsync(cancellationToken);
        }

        [Fact]
        public async Task ListAsync_WhenAliasMapsToCanonicalJournalId_ReturnsCanonicalIdentityOnce()
        {
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ListObjectsV2Response
                {
                    IsTruncated = false,
                    S3Objects =
                    [
                        new S3Object { Key = "wal/current/journals/alpha" },
                        new S3Object { Key = "wal/legacy/journals/alpha" },
                    ],
                }));
            var options = CreateOptions();
            options.S3Client = client;
            options.GetObjectKey = static id => $"current/{id.Value}";
            options.GetObjectKeyPrefix = static prefix => $"current/{prefix.Value}";
            options.TryParseJournalId = static key =>
                key.EndsWith("journals/alpha", StringComparison.Ordinal)
                    ? new JournalId("journals/alpha")
                    : null;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(CancellationToken.None);

            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(new() { Prefix = new JournalId("journals") }, CancellationToken.None))
            {
                listed.Add(entry);
            }

            Assert.Equal(["journals/alpha"], listed.Select(static entry => entry.Id.Value));
            await provider.CloseAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ListAsync_WhenOnlyAliasMapsToJournalId_DoesNotReturnDanglingIdentity()
        {
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ListObjectsV2Response
                {
                    IsTruncated = false,
                    S3Objects =
                    [
                        new S3Object { Key = "wal/legacy/journals/alpha" },
                    ],
                }));
            var options = CreateOptions();
            options.S3Client = client;
            options.GetObjectKey = static id => $"current/{id.Value}";
            options.GetObjectKeyPrefix = static prefix => $"current/{prefix.Value}";
            options.TryParseJournalId = static key =>
                key.EndsWith("journals/alpha", StringComparison.Ordinal)
                    ? new JournalId("journals/alpha")
                    : null;
            var provider = CreateProvider(options);
            await provider.InitializeAsync(CancellationToken.None);

            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(new() { Prefix = new JournalId("journals") }, CancellationToken.None))
            {
                listed.Add(entry);
            }

            Assert.Empty(listed);
            await provider.CloseAsync(CancellationToken.None);
        }

        [Fact]
        public async Task ListAsync_WhenParserReturnsDefaultJournalId_SkipsObject()
        {
            var client = CreateTrackingClient();
            client.ListObjectsV2Async(Arg.Any<ListObjectsV2Request>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new ListObjectsV2Response
                {
                    IsTruncated = false,
                    S3Objects = [new S3Object { Key = "wal/invalid" }],
                }));
            var options = CreateOptions();
            options.S3Client = client;
            options.TryParseJournalId = static _ => default(JournalId);
            var provider = CreateProvider(options);
            await provider.InitializeAsync(CancellationToken.None);

            var listed = new List<JournalCatalogEntry>();
            await foreach (var entry in provider.ListAsync(cancellationToken: CancellationToken.None))
            {
                listed.Add(entry);
            }

            Assert.Empty(listed);
            await provider.CloseAsync(CancellationToken.None);
        }

        private static S3JournalStorageOptions CreateOptions() => new()
        {
            BucketName = "journaling-tests",
            CreateBucketIfNotExists = false,
        };

        private static S3JournalStorageProvider CreateProvider(S3JournalStorageOptions options)
        {
            var services = new ServiceCollection();
            services.AddSerializer();
            services.AddLogging();
            services.AddSingleton<OrleansBinaryJournalFormat>();
            services.AddKeyedSingleton<IJournalFormat>(
                OrleansBinaryJournalFormat.JournalFormatKey,
                static (sp, _) => sp.GetRequiredService<OrleansBinaryJournalFormat>());
            using var serviceProvider = services.BuildServiceProvider();
            return new S3JournalStorageProvider(
                Options.Create(options),
                Options.Create(new JournaledStateManagerOptions { JournalFormatKey = OrleansBinaryJournalFormat.JournalFormatKey }),
                serviceProvider,
                NullLogger<S3JournalStorage>.Instance);
        }

        private static IAmazonS3 CreateTrackingClient()
        {
            var client = Substitute.For<IAmazonS3>();
            client.HeadBucketAsync(Arg.Any<HeadBucketRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new HeadBucketResponse()));
            return client;
        }

        private sealed class TestSiloBuilder : ISiloBuilder
        {
            public IServiceCollection Services { get; } = new ServiceCollection();

            public IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [TestCategory("BVT")]
    public sealed class S3JournalStorageRequestTests
    {
        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public Task Statistics_TrackSuccessfulBatchesAcrossRecoveryAndReset(bool expressAppend)
        {
            var client = CreateInMemoryClient();
            return JournalStorageContractTests.StatisticsTrackSuccessfulBatchesAcrossRecoveryAndReset(
                () => CreateStorage(client, new() { BucketName = BucketName, UseS3ExpressAppend = expressAppend }));
        }

        [Theory]
        [InlineData("append")]
        [InlineData("replace")]
        [InlineData("delete")]
        public Task Statistics_MetadataAndRejectedWritesPreserveSuccessfulCounters(string operation)
        {
            var client = CreateInMemoryClient();
            return JournalStorageContractTests.MetadataPreservesStalePrecondition(
                () => CreateStorage(client, new() { BucketName = BucketName, UseS3ExpressAppend = false }), operation);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Statistics_RetainedWalPrefixAndCheckpointBytesAreExcluded(bool expressAppend)
        {
            var token = TestContext.Current.CancellationToken;
            var client = CreateInMemoryClient();
            var options = new S3JournalStorageOptions { BucketName = BucketName, UseS3ExpressAppend = expressAppend };
            const string checkpointName = "checkpoints/retained";
            using var checkpoint = new MemoryStream(new byte[1024], writable: false);
            await client.PutObjectAsync(new PutObjectRequest
            {
                BucketName = BucketName, Key = checkpointName, InputStream = checkpoint
            }, token);
            using var retainedWal = new MemoryStream([9, 8, 3, 4], writable: false);
            var request = new PutObjectRequest
            {
                BucketName = BucketName,
                Key = S3JournalStorageOptions.GetWalObjectKeyForJournal(new("journals/test"), "journals/test"),
                InputStream = retainedWal
            };
            request.Metadata.Add(S3JournalStorage.CheckpointMetadataKey, checkpointName);
            request.Metadata.Add(S3JournalStorage.CheckpointOffsetMetadataKey, "2");
            // The retained prefix predates this snapshot; the tail represents one append batch.
            request.Metadata.Add(S3JournalStorage.AppendCountMetadataKey, "1");
            await client.PutObjectAsync(request, token);
            var storage = await CreateStorage(client, options).ReadForWriteAsync();
            Assert.Equal(new JournalStorageStatistics(1, 2), storage.GetStatistics());

            await storage.AppendAsync(new ReadOnlySequence<byte>([5, 6, 7]), token);
            Assert.Equal(new JournalStorageStatistics(2, 5), storage.GetStatistics());
            var recovered = CreateStorage(client, options);
            var consumer = new CapturingJournalStorageConsumer();
            await recovered.ReadAsync(consumer, token);
            Assert.Equal(new JournalStorageStatistics(2, 5), recovered.GetStatistics());
            Assert.Equal([.. new byte[1024], 3, 4, 5, 6, 7], consumer.Bytes.ToArray());
            await recovered.ReplaceAsync(new ReadOnlySequence<byte>([10, 11]), token);
            Assert.Equal(new JournalStorageStatistics(0, 0), recovered.GetStatistics());
            await recovered.AppendAsync(new ReadOnlySequence<byte>([12]), token);
            Assert.Equal(new JournalStorageStatistics(1, 1), (await CreateStorage(client, options).ReadForWriteAsync()).GetStatistics());
        }

        [Theory]
        [InlineData(1, 2, 1)]
        [InlineData(2, 4, 1)]
        [InlineData(2, 4, 2)]
        [InlineData(2, 4, 3)]
        [InlineData(2, 4, 4)]
        [InlineData(2, 4, 5)]
        [InlineData(9_999, 10_000, 10_000)]
        public async Task Compaction_ConfiguredPartThresholds_RequestAboveAndRejectAtRequired(int requested, int required, int parts)
        {
            var client = Substitute.For<IAmazonS3>();
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new GetObjectMetadataResponse { ETag = "etag", ContentLength = 1, PartsCount = parts }));
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new GetObjectResponse
                {
                    ETag = "etag",
                    ContentLength = 1,
                    ResponseStream = new MemoryStream([1], writable: false)
                }));
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new PutObjectResponse { ETag = "appended" }));
            var storage = CreateStorage(client, new()
            {
                BucketName = BucketName,
                CompactionPartCountThreshold = requested,
                CompactionRequiredPartCountThreshold = required
            });
            await storage.ReadForWriteAsync();
            Assert.Equal(parts > requested, storage.IsCompactionRequested);
            while (parts < required)
            {
                await storage.AppendAsync(new ReadOnlySequence<byte>([2]), TestContext.Current.CancellationToken);
                parts++;
                Assert.Equal(parts > requested, storage.IsCompactionRequested);
            }

            client.ClearReceivedCalls();
            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.AppendAsync(new ReadOnlySequence<byte>([3]), TestContext.Current.CancellationToken).AsTask());
            Assert.Contains("compacted", exception.Message, StringComparison.Ordinal);
            await client.DidNotReceive().PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(false, false)]
        [InlineData(false, true)]
        [InlineData(true, false)]
        [InlineData(true, true)]
        public async Task MetadataRefresh_GenerationlessWalRetainsContentOwnership(bool recreated, bool changeMetadata)
        {
            var token = TestContext.Current.CancellationToken;
            var client = Substitute.For<IAmazonS3>();
            var eTag = "original";
            byte[] content = [1];
            var metadata = new Dictionary<string, string>();
            var exists = true;
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectMetadataRequest>();
                    if (request.EtagToMatch is { } expected && expected != eTag)
                    {
                        throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                    }

                    var response = new GetObjectMetadataResponse { ETag = eTag, ContentLength = content.Length, PartsCount = 1 };
                    foreach (var (key, value) in metadata)
                    {
                        response.Metadata.Add(key, value);
                    }

                    return Task.FromResult(response);
                });
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Assert.Equal(eTag, call.Arg<GetObjectRequest>().EtagToMatch);
                    return Task.FromResult(new GetObjectResponse
                    {
                        ETag = eTag,
                        ContentLength = content.Length,
                        ResponseStream = new MemoryStream(content, writable: false),
                    });
                });
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var request = call.Arg<PutObjectRequest>();
                    Assert.Equal(eTag, request.IfMatch);
                    using var buffer = new MemoryStream();
                    await request.InputStream.CopyToAsync(buffer, token);
                    content = buffer.ToArray();
                    metadata = request.Metadata.Keys.ToDictionary(key => key, key => request.Metadata[key]);
                    eTag = "metadata-update";
                    return new PutObjectResponse { ETag = eTag };
                });
            client.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    Assert.Equal(eTag, call.Arg<DeleteObjectRequest>().IfMatch);
                    exists = false;
                    return Task.FromResult(new DeleteObjectResponse());
                });
            var storage = CreateStorage(client, new() { BucketName = BucketName, MetadataOnlyConflictInitialBackoff = TimeSpan.Zero });
            await storage.ReadAsync(new CapturingJournalStorageConsumer(), token);
            if (recreated)
            {
                eTag = "recreated";
                content = [9];
            }

            Assert.NotNull(await storage.UpdateMetadataAsync(
                set: changeMetadata ? new Dictionary<string, string> { ["owner"] = "test" } : null,
                cancellationToken: token));

            if (recreated)
            {
                await Assert.ThrowsAsync<InconsistentStateException>(() => storage.DeleteAsync(token).AsTask());
                Assert.True(exists);
                Assert.Equal(9, content[^1]);
            }
            else
            {
                await storage.DeleteAsync(token);
                Assert.False(exists);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ReplaceAsync_SeparatesWalAndCheckpointNamespaces(bool customMapping)
        {
            var cancellationToken = TestContext.Current.CancellationToken;
            var client = Substitute.For<IAmazonS3>();
            var requests = new List<PutObjectRequest>();
            var metadataRequests = new List<GetObjectMetadataRequest>();
            client.PutObjectAsync(Arg.Do<PutObjectRequest>(requests.Add), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new PutObjectResponse { ETag = $"etag-{requests.Count}" }));
            client.GetObjectMetadataAsync(Arg.Do<GetObjectMetadataRequest>(metadataRequests.Add), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(CreateWalProperties(requests[0], "etag-1")));
            var options = new S3JournalStorageOptions { BucketName = BucketName };
            if (customMapping)
            {
                options.GetObjectKey = static id => $"tenant/{id.Value}";
            }

            var storage = CreateStorage(client, options);
            await storage.CreateIfNotExistsAsync(cancellationToken: cancellationToken);
            await storage.ReplaceAsync(new ReadOnlySequence<byte>([1, 2]), cancellationToken);

            var baseKey = customMapping ? "tenant/journals/test" : "journals/test";
            Assert.Equal(3, requests.Count);
            Assert.Equal($"wal/{baseKey}", requests[0].Key);
            Assert.Equal("*", requests[0].IfNoneMatch);
            var checkpointPrefix = $"checkpoints/{baseKey}/";
            Assert.StartsWith(checkpointPrefix, requests[1].Key);
            Assert.True(Guid.TryParseExact(requests[1].Key[checkpointPrefix.Length..], "N", out _));
            Assert.Equal($"wal/{baseKey}", requests[2].Key);
            Assert.Equal("etag-1", requests[2].IfMatch);
            Assert.Equal(requests[1].Key, requests[2].Metadata[S3JournalStorage.CheckpointMetadataKey]);
            // S3 Express refreshes WAL properties, then queries the append-part count.
            Assert.Collection(metadataRequests,
                request => Assert.Null(request.PartNumber),
                request => Assert.Equal(1, request.PartNumber));
            Assert.All(metadataRequests, request =>
            {
                Assert.Equal(BucketName, request.BucketName);
                Assert.Equal("etag-1", request.EtagToMatch);
            });
            await client.Received(2).GetObjectMetadataAsync(
                Arg.Is<GetObjectMetadataRequest>(request => request.Key == $"wal/{baseKey}"),
                cancellationToken);
        }

        [Fact]
        public async Task AppendAsync_DefaultS3ExpressPath_UsesWriteOffsetAndAdvancesState()
        {
            var client = Substitute.For<IAmazonS3>();
            var requests = new List<PutObjectRequest>();
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(requests.Add),
                    Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new PutObjectResponse { ETag = $"etag-{requests.Count}" }));
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            // Creating the journal establishes the write precondition, as recovering an absent journal does.
            Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None));

            await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), CancellationToken.None);
            await storage.AppendAsync(new ReadOnlySequence<byte>([4, 5]), CancellationToken.None);

            Assert.Equal(3, requests.Count);
            Assert.Equal("etag-1", requests[1].IfMatch);
            Assert.Equal(16, requests[1].WriteOffsetBytes);
            Assert.False(requests[1].UseChunkEncoding);
            Assert.Equal("etag-2", requests[2].IfMatch);
            Assert.Equal(19, requests[2].WriteOffsetBytes);
            Assert.False(requests[2].UseChunkEncoding);
        }

        [Fact]
        public async Task AppendAsync_TwoStorageInstancesWithSameETag_OneConditionalWriteWins()
        {
            var client = Substitute.For<IAmazonS3>();
            var winnerCommitted = false;
            var appendRequests = new ConcurrentBag<PutObjectRequest>();
            var bothAppendsEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var winnerCompleted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var appendCalls = 0;
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(CreateWalResponse()));
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(CreateWalProperties(
                    winnerCommitted ? "etag-2" : "etag-1",
                    winnerCommitted ? 17 : 16,
                    winnerCommitted ? 2 : 1)));
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(appendRequests.Add),
                    Arg.Any<CancellationToken>())
                .Returns(async _ =>
                {
                    var call = Interlocked.Increment(ref appendCalls);
                    if (call == 2)
                    {
                        bothAppendsEntered.SetResult();
                    }

                    await bothAppendsEntered.Task;
                    if (call == 1)
                    {
                        winnerCommitted = true;
                        winnerCompleted.SetResult();
                        return new PutObjectResponse { ETag = "etag-2" };
                    }

                    await winnerCompleted.Task;
                    throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                });
            var first = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            var second = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            await first.ReadAsync(new CapturingJournalStorageConsumer(), CancellationToken.None);
            await second.ReadAsync(new CapturingJournalStorageConsumer(), CancellationToken.None);

            var errors = await Task.WhenAll(
                CaptureExceptionAsync(() => first.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None)),
                CaptureExceptionAsync(() => second.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None)));

            Assert.Single(errors, static error => error is null);
            Assert.Single(errors, static error => error is InconsistentStateException);
            Assert.Equal(2, appendRequests.Count);
            Assert.All(appendRequests, request =>
            {
                Assert.Equal("etag-1", request.IfMatch);
                Assert.Equal(16, request.WriteOffsetBytes);
            });

            static GetObjectResponse CreateWalResponse()
            {
                var response = new GetObjectResponse
                {
                    ETag = "etag-1",
                    ContentLength = 16,
                    PartsCount = 1,
                    ResponseStream = new MemoryStream(new byte[16], writable: false),
                };
                AddWalMetadata(response.Metadata);
                return response;
            }

            static GetObjectMetadataResponse CreateWalProperties(string eTag, long contentLength, int partsCount)
            {
                var response = new GetObjectMetadataResponse
                {
                    ETag = eTag,
                    ContentLength = contentLength,
                    PartsCount = partsCount,
                    LastModified = DateTime.UtcNow,
                };
                AddWalMetadata(response.Metadata);
                return response;
            }

            static void AddWalMetadata(MetadataCollection metadata)
            {
                metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
                metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
                metadata.Add(S3JournalStorage.CheckpointOffsetMetadataKey, "16");
            }

            static async Task<Exception?> CaptureExceptionAsync(Func<ValueTask> operation)
            {
                try
                {
                    await operation();
                    return null;
                }
                catch (Exception exception)
                {
                    return exception;
                }
            }
        }

        [Fact]
        public async Task ReadAsync_RecoversS3ExpressPartCount()
        {
            var client = Substitute.For<IAmazonS3>();
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GetObjectResponse
                {
                    ETag = "etag-1",
                    ContentLength = 1,
                    ResponseStream = new MemoryStream([1], writable: false),
                }));
            GetObjectMetadataRequest? partRequest = null;
            client.GetObjectMetadataAsync(
                    Arg.Do<GetObjectMetadataRequest>(request => partRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectMetadataRequest>();
                    return Task.FromResult(request.PartNumber == 1
                        ? new GetObjectMetadataResponse { ETag = "etag-1", PartsCount = 9_801 }
                        : new GetObjectMetadataResponse { ETag = "etag-1", ContentLength = 1 });
                });
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            await storage.ReadAsync(new CapturingJournalStorageConsumer(), CancellationToken.None);

            Assert.True(storage.IsCompactionRequested);
            Assert.NotNull(partRequest);
            Assert.Equal(1, partRequest.PartNumber);
            Assert.Equal("etag-1", partRequest.EtagToMatch);
            var exception = Assert.Throws<InvalidOperationException>(() => storage.GetStatistics());
            Assert.Contains("snapshot", exception.Message, StringComparison.OrdinalIgnoreCase);
        }

        [Fact]
        public async Task ReadAsync_WhenPartCountSnapshotConflicts_RequestsCompaction()
        {
            var client = Substitute.For<IAmazonS3>();
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new GetObjectResponse
                {
                    ETag = "etag-1",
                    ContentLength = 1,
                    ResponseStream = new MemoryStream([1], writable: false),
                }));
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectMetadataRequest>();
                    return request.PartNumber == 1
                        ? Task.FromException<GetObjectMetadataResponse>(CreateS3Exception(HttpStatusCode.PreconditionFailed))
                        : Task.FromResult(new GetObjectMetadataResponse { ETag = "etag-1", ContentLength = 1 });
                });
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            await storage.ReadAsync(new CapturingJournalStorageConsumer(), CancellationToken.None);

            Assert.True(storage.IsCompactionRequested);
        }

        [Fact]
        public async Task ReadAsync_WithCheckpoint_DisposesCheckpointResponseBeforeOpeningWal()
        {
            const string checkpointName = "journals/test/checkpoints/checkpoint-1";
            var client = Substitute.For<IAmazonS3>();
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 1,
                PartsCount = 1,
            };
            properties.Metadata.Add(S3JournalStorage.CheckpointMetadataKey, checkpointName);
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            var checkpointStream = new TrackingMemoryStream([1, 2]);
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectRequest>();
                    if (request.Key == checkpointName)
                    {
                        return Task.FromResult(new GetObjectResponse
                        {
                            ContentLength = checkpointStream.Length,
                            ResponseStream = checkpointStream,
                        });
                    }

                    Assert.True(checkpointStream.IsDisposed);
                    return Task.FromResult(new GetObjectResponse
                    {
                        ETag = "etag-1",
                        ContentLength = 1,
                        PartsCount = 1,
                        ResponseStream = new MemoryStream([3], writable: false),
                    });
                });
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            var consumer = new CapturingJournalStorageConsumer();

            await storage.ReadAsync(consumer, CancellationToken.None);

            Assert.Equal([1, 2, 3], consumer.Bytes.ToArray());
        }

        [Fact]
        public async Task AppendAsync_WhenAppendExceedsSinglePutLimit_Throws()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            var first = new SparseSequenceSegment(new byte[] { 0 }, runningIndex: 0);
            var last = first.Append(new byte[] { 0 }, nextRunningIndex: 5_000_000_000);
            var oversized = new ReadOnlySequence<byte>(first, 0, last, 1);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.AppendAsync(oversized, CancellationToken.None).AsTask());

            Assert.Contains("appends larger than 5 GB", exception.Message);
            await client.DidNotReceive().PutObjectAsync(
                Arg.Any<PutObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AppendAsync_WhenConditionalRewriteExceedsSinglePutLimit_ThrowsBeforeStorageMutation(bool exists)
        {
            var client = Substitute.For<IAmazonS3>();
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new PutObjectResponse { ETag = "etag-1" }));
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns<GetObjectMetadataResponse>(_ => throw CreateS3Exception(HttpStatusCode.NotFound));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                });
            if (exists)
            {
                Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None));
            }
            else
            {
                await storage.ReadForWriteAsync();
            }

            client.ClearReceivedCalls();
            var first = new SparseSequenceSegment(new byte[] { 0 }, runningIndex: 0);
            var last = first.Append(new byte[] { 0 }, nextRunningIndex: 4_999_999_984);
            var oversizedCombinedValue = new ReadOnlySequence<byte>(first, 0, last, 1);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.AppendAsync(oversizedCombinedValue, CancellationToken.None).AsTask());

            Assert.Contains("cannot produce an object larger than 5 GB", exception.Message);
            await client.DidNotReceive().GetObjectAsync(
                Arg.Any<GetObjectRequest>(),
                Arg.Any<CancellationToken>());
            await client.DidNotReceive().PutObjectAsync(
                Arg.Any<PutObjectRequest>(),
                Arg.Any<CancellationToken>());
            if (!exists)
            {
                Assert.Null(await storage.GetMetadataAsync(TestContext.Current.CancellationToken));
            }
        }

        [Fact]
        public async Task AppendAsync_ConditionalRewrite_StreamsViaTemporaryFile()
        {
            var client = Substitute.For<IAmazonS3>();
            PutObjectRequest? createRequest = null;
            Type? rewriteStreamType = null;
            var putCount = 0;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request =>
                    {
                        putCount++;
                        if (putCount == 1)
                        {
                            createRequest = request;
                        }
                        else
                        {
                            rewriteStreamType = request.InputStream.GetType();
                        }
                    }),
                    Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new PutObjectResponse { ETag = $"etag-{putCount}" }));
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    var response = new GetObjectResponse
                    {
                        ETag = "etag-1",
                        ContentLength = 16,
                        PartsCount = 1,
                        ResponseStream = new MemoryStream(new byte[16], writable: false),
                    };
                    foreach (var key in createRequest!.Metadata.Keys)
                    {
                        response.Metadata.Add(key, createRequest.Metadata[key]);
                    }

                    return Task.FromResult(response);
                });
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                });
            // Creating the journal establishes the write precondition, as recovering an absent journal does.
            Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None));

            await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), CancellationToken.None);

            Assert.Equal(typeof(FileStream), rewriteStreamType);
        }

        [Fact]
        public async Task AppendAsync_WhenPayloadOffsetExceedsWalLength_ThrowsBeforeRewrite()
        {
            var client = Substitute.For<IAmazonS3>();
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new PutObjectResponse { ETag = "etag-1" }));
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 3,
                LastModified = DateTime.UtcNow,
                PartsCount = 1,
            };
            properties.Metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
            properties.Metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
            properties.Metadata.Add(S3JournalStorage.CheckpointOffsetMetadataKey, "10");
            client.GetObjectMetadataAsync(
                    Arg.Any<GetObjectMetadataRequest>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            var walResponse = new GetObjectResponse
            {
                ETag = properties.ETag,
                ContentLength = properties.ContentLength,
                PartsCount = properties.PartsCount,
                ResponseStream = new MemoryStream(new byte[properties.ContentLength], writable: false),
            };
            foreach (var key in properties.Metadata.Keys)
            {
                walResponse.Metadata.Add(key, properties.Metadata[key]);
            }

            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(walResponse));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                });
            await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);
            client.ClearReceivedCalls();

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None).AsTask());

            Assert.Contains("payload offset 10", exception.Message);
            await client.DidNotReceive().PutObjectAsync(
                Arg.Any<PutObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task CreateIfNotExistsAsync_WhenConditionalRequestConflicts_Retries()
        {
            var client = Substitute.For<IAmazonS3>();
            var putCount = 0;
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    putCount++;
                    return putCount == 1
                        ? Task.FromException<PutObjectResponse>(CreateS3Exception(HttpStatusCode.Conflict))
                        : Task.FromResult(new PutObjectResponse { ETag = "etag-1" });
                });
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<GetObjectMetadataResponse>(CreateS3Exception(HttpStatusCode.NotFound)));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    MetadataOnlyConflictInitialBackoff = TimeSpan.Zero,
                });

            var created = await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);

            Assert.True(created);
            await client.Received(2).PutObjectAsync(
                Arg.Any<PutObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task DeleteAsync_WhenMetadataChanged_RetriesWithRefreshedETag()
        {
            var client = Substitute.For<IAmazonS3>();
            PutObjectRequest? createRequest = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request => createRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new PutObjectResponse { ETag = "etag-1" }));
            var options = new S3JournalStorageOptions
            {
                BucketName = BucketName,
                UseS3ExpressAppend = false,
                MetadataOnlyConflictInitialBackoff = TimeSpan.Zero,
            };
            var storage = CreateStorage(client, options);
            await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);
            var refreshedProperties = new GetObjectMetadataResponse
            {
                ETag = "etag-2",
                ContentLength = 16,
                LastModified = DateTime.UtcNow,
                PartsCount = 1,
            };
            foreach (var key in createRequest!.Metadata.Keys)
            {
                refreshedProperties.Metadata.Add(key, createRequest.Metadata[key]);
            }

            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(
                    call => call.Arg<GetObjectMetadataRequest>().EtagToMatch == "etag-1"
                        ? Task.FromException<GetObjectMetadataResponse>(CreateS3Exception(HttpStatusCode.PreconditionFailed))
                        : Task.FromResult(refreshedProperties));
            DeleteObjectRequest? deleteRequest = null;
            client.DeleteObjectAsync(
                    Arg.Do<DeleteObjectRequest>(request => deleteRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new DeleteObjectResponse()));

            await storage.DeleteAsync(CancellationToken.None);

            Assert.NotNull(deleteRequest);
            Assert.Equal("etag-2", deleteRequest.IfMatch);
        }

        [Fact]
        public async Task DeleteAsync_BeforeRead_ThrowsWithoutRequests()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                });

            await Assert.ThrowsAsync<InvalidOperationException>(() => storage.DeleteAsync(CancellationToken.None).AsTask());

            Assert.Empty(client.ReceivedCalls());
        }
        [Fact]
        public void GetRetryDelay_WhenMultiplicationWouldOverflow_ReturnsMaximum()
        {
            var initial = TimeSpan.FromDays(30);
            var maximum = TimeSpan.FromDays(40);

            var delay = S3JournalStorage.GetRetryDelay(initial, maximum, attempt: 16);

            Assert.Equal(maximum, delay);
        }

        [Fact]
        public async Task UpdateMetadataAsync_DefaultPath_RewritesWalWithConditionalPut()
        {
            var client = Substitute.For<IAmazonS3>();
            var requests = new List<PutObjectRequest>();
            var payloads = new List<byte[]>();
            Type? rewriteStreamType = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request =>
                    {
                        requests.Add(request);
                        if (requests.Count == 3)
                        {
                            rewriteStreamType = request.InputStream.GetType();
                        }

                        using var payload = new MemoryStream();
                        request.InputStream.CopyTo(payload);
                        payloads.Add(payload.ToArray());
                    }),
                    Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(new PutObjectResponse { ETag = $"etag-{requests.Count}" }));
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            // Creating the journal establishes the write precondition, as recovering an absent journal does.
            Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None));
            await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), CancellationToken.None);

            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-2",
                ContentLength = 19,
                LastModified = DateTime.UtcNow,
                PartsCount = 2,
            };
            foreach (var key in requests[0].Metadata.Keys)
            {
                properties.Metadata.Add(key, requests[0].Metadata[key]);
            }

            client.GetObjectMetadataAsync(
                    Arg.Any<GetObjectMetadataRequest>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            var walResponse = new GetObjectResponse
            {
                ETag = "etag-2",
                ContentLength = 19,
                LastModified = properties.LastModified,
                PartsCount = 2,
                ResponseStream = new MemoryStream([.. payloads[0], 1, 2, 3], writable: false),
            };
            foreach (var key in properties.Metadata.Keys)
            {
                walResponse.Metadata.Add(key, properties.Metadata[key]);
            }

            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(walResponse));

            var updated = await storage.UpdateMetadataAsync(
                set: new Dictionary<string, string> { ["catalog"] = "closed" },
                cancellationToken: CancellationToken.None);

            Assert.NotNull(updated);
            Assert.Equal(3, requests.Count);
            Assert.Equal("etag-2", requests[2].IfMatch);
            Assert.Equal("closed", requests[2].Metadata["catalog"]);
            Assert.Equal(16 + 3, payloads[2].Length);
            Assert.Equal([1, 2, 3], payloads[2][16..]);
            Assert.Equal(typeof(FileStream), rewriteStreamType);
            await client.DidNotReceive().CopyObjectAsync(
                Arg.Any<CopyObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenSetContainsNullKey_ThrowsArgumentNullException()
        {
            var client = Substitute.For<IAmazonS3>();
            var set = Substitute.For<IReadOnlyDictionary<string, string>>();
            var entries = new[] { new KeyValuePair<string, string>(null!, "value") };
            set.GetEnumerator().Returns(_ => entries.AsEnumerable().GetEnumerator());
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            var exception = await Assert.ThrowsAsync<ArgumentNullException>(
                () => storage.UpdateMetadataAsync(set: set, cancellationToken: TestContext.Current.CancellationToken).AsTask());

            Assert.Equal("set", exception.ParamName);
            await client.DidNotReceiveWithAnyArgs().GetObjectMetadataAsync(
                default!,
                TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenRemoveContainsNullName_ThrowsArgumentNullException()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            var exception = await Assert.ThrowsAsync<ArgumentNullException>(
                () => storage.UpdateMetadataAsync(
                    remove: [null!],
                    cancellationToken: TestContext.Current.CancellationToken).AsTask());

            Assert.Equal("remove", exception.ParamName);
            await client.DidNotReceiveWithAnyArgs().GetObjectMetadataAsync(
                default!,
                TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenSetKeysNormalizeToSameName_ThrowsArgumentException()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            var set = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["Catalog"] = "open",
                ["x-amz-meta-catalog"] = "closed",
            };

            await Assert.ThrowsAsync<ArgumentException>(
                () => storage.UpdateMetadataAsync(
                    set: set,
                    cancellationToken: TestContext.Current.CancellationToken).AsTask());

            await client.DidNotReceiveWithAnyArgs().GetObjectMetadataAsync(
                default!,
                TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenSetAndRemoveDifferOnlyByCase_ThrowsArgumentException()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            var exception = await Assert.ThrowsAsync<ArgumentException>(
                () => storage.UpdateMetadataAsync(
                    set: new Dictionary<string, string> { ["Catalog"] = "closed" },
                    remove: ["catalog"],
                    cancellationToken: TestContext.Current.CancellationToken).AsTask());

            Assert.Equal("remove", exception.ParamName);
            await client.DidNotReceiveWithAnyArgs().GetObjectMetadataAsync(
                default!,
                TestContext.Current.CancellationToken);
        }

        [Fact]
        public async Task UpdateMetadataAsync_NoOpRecoversS3ExpressPartCount()
        {
            var client = Substitute.For<IAmazonS3>();
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 16,
                LastModified = DateTime.UtcNow,
            };
            properties.Metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
            properties.Metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
            var partsCountCalls = 0;
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectMetadataRequest>();
                    if (request.PartNumber != 1)
                    {
                        return Task.FromResult(properties);
                    }

                    // Recovery observes one part; other appends grow the WAL before the metadata update.
                    partsCountCalls++;
                    return Task.FromResult(new GetObjectMetadataResponse { ETag = "etag-1", PartsCount = partsCountCalls == 1 ? 1 : 9_801 });
                });
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    var response = new GetObjectResponse
                    {
                        ETag = "etag-1",
                        ContentLength = 16,
                        ResponseStream = new MemoryStream(new byte[16], writable: false),
                    };
                    foreach (var key in properties.Metadata.Keys)
                    {
                        response.Metadata.Add(key, properties.Metadata[key]);
                    }

                    return Task.FromResult(response);
                });
            var storage = await CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName }).ReadForWriteAsync();
            Assert.False(storage.IsCompactionRequested);

            var metadata = await storage.UpdateMetadataAsync(cancellationToken: CancellationToken.None);

            Assert.NotNull(metadata);
            Assert.True(storage.IsCompactionRequested);
        }

        [Theory]
        [InlineData(HttpStatusCode.NotFound)]
        [InlineData(HttpStatusCode.PreconditionFailed)]
        [InlineData(HttpStatusCode.Conflict)]
        public async Task UpdateMetadataAsync_WithExpectedETag_WhenWalMutationConflicts_ReturnsNull(
            HttpStatusCode statusCode)
        {
            var client = Substitute.For<IAmazonS3>();
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 16,
                LastModified = DateTime.UtcNow,
                PartsCount = 1,
            };
            properties.Metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
            properties.Metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(Task.FromException<GetObjectResponse>(CreateS3Exception(statusCode)));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                });

            var updated = await storage.UpdateMetadataAsync(
                set: new Dictionary<string, string> { ["catalog"] = "closed" },
                expectedETag: "etag-1:version",
                cancellationToken: CancellationToken.None);

            Assert.Null(updated);
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenPayloadOffsetExceedsWalLength_Throws()
        {
            var client = Substitute.For<IAmazonS3>();
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 3,
                LastModified = DateTime.UtcNow,
                PartsCount = 1,
            };
            properties.Metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
            properties.Metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
            properties.Metadata.Add(S3JournalStorage.CheckpointOffsetMetadataKey, "10");
            client.GetObjectMetadataAsync(
                    Arg.Any<GetObjectMetadataRequest>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.UpdateMetadataAsync(
                    set: new Dictionary<string, string> { ["catalog"] = "closed" },
                    cancellationToken: CancellationToken.None).AsTask());

            Assert.Contains("payload offset 10", exception.Message);
            await client.DidNotReceive().GetObjectAsync(
                Arg.Any<GetObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task UpdateMetadataAsync_WhenReplacementExceedsSinglePutLimit_Throws()
        {
            var client = Substitute.For<IAmazonS3>();
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 5_000_000_017,
                LastModified = DateTime.UtcNow,
                PartsCount = 2,
            };
            properties.Metadata.Add(S3JournalStorage.WalGenerationMetadataKey, "generation");
            properties.Metadata.Add(S3JournalStorage.MetadataVersionMetadataKey, "version");
            properties.Metadata.Add(S3JournalStorage.CheckpointOffsetMetadataKey, "16");
            client.GetObjectMetadataAsync(
                    Arg.Any<GetObjectMetadataRequest>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.UpdateMetadataAsync(
                    set: new Dictionary<string, string> { ["catalog"] = "closed" },
                    cancellationToken: CancellationToken.None).AsTask());

            Assert.Contains("larger than 5 GB", exception.Message);
            Assert.Contains("checkpoint", exception.Message, StringComparison.OrdinalIgnoreCase);
            await client.DidNotReceive().GetObjectAsync(
                Arg.Any<GetObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task ReplaceAsync_WhenCheckpointExceedsSinglePutLimit_Throws()
        {
            var client = Substitute.For<IAmazonS3>();
            var storage = CreateStorage(client, new S3JournalStorageOptions { BucketName = BucketName });
            var first = new SparseSequenceSegment(new byte[] { 0 }, runningIndex: 0);
            var last = first.Append(new byte[] { 0 }, nextRunningIndex: 5_000_000_000);
            var oversized = new ReadOnlySequence<byte>(first, 0, last, 1);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(
                () => storage.ReplaceAsync(oversized, CancellationToken.None).AsTask());

            Assert.Contains("checkpoints larger than 5 GB", exception.Message);
            await client.DidNotReceive().PutObjectAsync(
                Arg.Any<PutObjectRequest>(),
                Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(HttpStatusCode.PreconditionFailed)]
        [InlineData(HttpStatusCode.Conflict)]
        public async Task ReplaceAsync_WhenWalPublicationIsDefinitivelyRejected_DeletesUnreferencedCheckpointUsingCallerCancellation(
            HttpStatusCode statusCode)
        {
            var client = Substitute.For<IAmazonS3>();
            using var cancellation = new CancellationTokenSource();
            var cancellationToken = cancellation.Token;
            PutObjectRequest? createRequest = null;
            string? checkpointName = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request =>
                    {
                        if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                        {
                            createRequest = request;
                        }
                        else if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                        {
                            checkpointName = request.Key;
                        }
                    }),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<PutObjectRequest>();
                    if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "etag-1" });
                    }

                    if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "checkpoint-etag" });
                    }

                    return Task.FromException<PutObjectResponse>(CreateS3Exception(statusCode));
                });
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(CreateWalProperties(createRequest!, "etag-1")));
            DeleteObjectRequest? deleteRequest = null;
            client.DeleteObjectAsync(
                    Arg.Do<DeleteObjectRequest>(request => deleteRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new DeleteObjectResponse()));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                    MaxMetadataOnlyConflictRetries = 0,
                });
            await storage.CreateIfNotExistsAsync(cancellationToken: cancellationToken);

            await Assert.ThrowsAsync<InconsistentStateException>(
                () => storage.ReplaceAsync(new ReadOnlySequence<byte>([1]), cancellationToken).AsTask());

            Assert.NotNull(checkpointName);
            Assert.NotNull(deleteRequest);
            Assert.Equal(checkpointName, deleteRequest.Key);
            await client.Received(2).GetObjectMetadataAsync(
                Arg.Any<GetObjectMetadataRequest>(),
                cancellationToken);
            await client.Received(1).DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.Key == checkpointName),
                cancellationToken);
        }

        [Fact]
        public async Task ReplaceAsync_WhenRejectedPublicationIsAlreadyVisible_PreservesReferencedCheckpoint()
        {
            var client = Substitute.For<IAmazonS3>();
            PutObjectRequest? createRequest = null;
            string? checkpointName = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request =>
                    {
                        if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                        {
                            createRequest = request;
                        }
                        else if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                        {
                            checkpointName = request.Key;
                        }
                    }),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<PutObjectRequest>();
                    if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "etag-1" });
                    }

                    if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "checkpoint-etag" });
                    }

                    return Task.FromException<PutObjectResponse>(CreateS3Exception(HttpStatusCode.PreconditionFailed));
                });
            var metadataCalls = 0;
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ =>
                {
                    metadataCalls++;
                    var properties = CreateWalProperties(createRequest!, metadataCalls == 1 ? "etag-1" : "etag-2");
                    if (metadataCalls > 1)
                    {
                        properties.Metadata[S3JournalStorage.CheckpointMetadataKey] = checkpointName;
                        properties.Metadata[S3JournalStorage.CheckpointOffsetMetadataKey] = "16";
                    }

                    return Task.FromResult(properties);
                });
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                    MaxMetadataOnlyConflictRetries = 0,
                });
            await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);

            await Assert.ThrowsAsync<InconsistentStateException>(
                () => storage.ReplaceAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None).AsTask());

            Assert.NotNull(checkpointName);
            await client.DidNotReceive().DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.Key == checkpointName),
                Arg.Any<CancellationToken>());
        }

        [Fact]
        public async Task ReplaceAsync_WhenWalPublicationIsAmbiguous_PreservesCheckpoint()
        {
            var client = Substitute.For<IAmazonS3>();
            PutObjectRequest? createRequest = null;
            string? checkpointName = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request =>
                    {
                        if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                        {
                            createRequest = request;
                        }
                        else if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                        {
                            checkpointName = request.Key;
                        }
                    }),
                    Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<PutObjectRequest>();
                    if (request.IfNoneMatch == "*" && request.Key.StartsWith("wal/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "etag-1" });
                    }

                    if (request.Key.StartsWith("checkpoints/", StringComparison.Ordinal))
                    {
                        return Task.FromResult(new PutObjectResponse { ETag = "checkpoint-etag" });
                    }

                    return Task.FromException<PutObjectResponse>(CreateS3Exception(HttpStatusCode.InternalServerError));
                });
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(_ => Task.FromResult(CreateWalProperties(createRequest!, "etag-1")));
            var storage = CreateStorage(
                client,
                new S3JournalStorageOptions
                {
                    BucketName = BucketName,
                    UseS3ExpressAppend = false,
                    MaxMetadataOnlyConflictRetries = 0,
                });
            await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);

            await Assert.ThrowsAsync<AmazonS3Exception>(
                () => storage.ReplaceAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None).AsTask());

            Assert.NotNull(checkpointName);
            await client.DidNotReceive().DeleteObjectAsync(
                Arg.Is<DeleteObjectRequest>(request => request.Key == checkpointName),
                Arg.Any<CancellationToken>());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task DeleteAsync_AlwaysUsesETagCondition(bool useConditionalDelete)
        {
            var client = Substitute.For<IAmazonS3>();
            PutObjectRequest? createRequest = null;
            client.PutObjectAsync(
                    Arg.Do<PutObjectRequest>(request => createRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new PutObjectResponse { ETag = "etag-1" }));
            var options = new S3JournalStorageOptions
            {
                BucketName = BucketName,
                UseConditionalDelete = useConditionalDelete,
            };
            var storage = CreateStorage(client, options);
            await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None);

            var lastModified = DateTime.UtcNow;
            var properties = new GetObjectMetadataResponse
            {
                ETag = "etag-1",
                ContentLength = 16,
                LastModified = lastModified,
                PartsCount = 1,
            };
            foreach (var key in createRequest!.Metadata.Keys)
            {
                properties.Metadata.Add(key, createRequest.Metadata[key]);
            }

            client.GetObjectMetadataAsync(
                    Arg.Any<GetObjectMetadataRequest>(),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(properties));
            DeleteObjectRequest? deleteRequest = null;
            client.DeleteObjectAsync(
                    Arg.Do<DeleteObjectRequest>(request => deleteRequest = request),
                    Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new DeleteObjectResponse()));

            await storage.DeleteAsync(CancellationToken.None);

            Assert.NotNull(deleteRequest);
            Assert.Equal("etag-1", deleteRequest.IfMatch);
            if (useConditionalDelete)
            {
                Assert.Equal(16, deleteRequest.IfMatchSize);
                Assert.Equal(lastModified, deleteRequest.IfMatchLastModifiedTime);
            }
            else
            {
                Assert.Null(deleteRequest.IfMatchSize);
                Assert.Null(deleteRequest.IfMatchLastModifiedTime);
            }
        }

        // Model S3's physical part behavior: a rewrite collapses parts, an Express append retains
        // object metadata and adds one part. Recovery must not mistake either for logical batches.
        private static IAmazonS3 CreateInMemoryClient()
        {
            var objects = new Dictionary<string, (byte[] Bytes, Dictionary<string, string> Metadata, string ETag, int Parts)>();
            var version = 0;
            var client = Substitute.For<IAmazonS3>();
            client.PutObjectAsync(Arg.Any<PutObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(async call =>
                {
                    var request = call.Arg<PutObjectRequest>();
                    var exists = objects.TryGetValue(request.Key, out var previous);
                    if (request.IfNoneMatch == "*" && exists
                        || request.IfMatch is { } expected && (!exists || expected != previous.ETag))
                    {
                        throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                    }

                    using var payload = new MemoryStream();
                    await request.InputStream.CopyToAsync(payload, call.Arg<CancellationToken>());
                    var bytes = payload.ToArray();
                    var append = request.WriteOffsetBytes is > 0;
                    if (append)
                    {
                        Assert.True(exists);
                        Assert.Equal(previous.Bytes.Length, request.WriteOffsetBytes);
                        bytes = [.. previous.Bytes, .. bytes];
                    }

                    var metadata = append
                        ? previous.Metadata
                        : request.Metadata.Keys.ToDictionary(key => key, key => request.Metadata[key]);
                    var eTag = $"etag-{++version}";
                    objects[request.Key] = (bytes, metadata, eTag, append ? previous.Parts + 1 : 1);
                    return new PutObjectResponse { ETag = eTag };
                });
            client.GetObjectMetadataAsync(Arg.Any<GetObjectMetadataRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectMetadataRequest>();
                    if (!objects.TryGetValue(request.Key, out var stored))
                    {
                        throw CreateS3Exception(HttpStatusCode.NotFound);
                    }

                    if (request.EtagToMatch is { } expected && expected != stored.ETag)
                    {
                        throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                    }

                    var response = new GetObjectMetadataResponse
                    {
                        ETag = stored.ETag, ContentLength = stored.Bytes.Length, PartsCount = stored.Parts,
                        LastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                    };
                    foreach (var (key, value) in stored.Metadata)
                    {
                        response.Metadata.Add(key, value);
                    }

                    return Task.FromResult(response);
                });
            client.GetObjectAsync(Arg.Any<GetObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<GetObjectRequest>();
                    if (!objects.TryGetValue(request.Key, out var stored))
                    {
                        throw CreateS3Exception(HttpStatusCode.NotFound);
                    }

                    if (request.EtagToMatch is { } expected && expected != stored.ETag)
                    {
                        throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                    }

                    var response = new GetObjectResponse
                    {
                        ETag = stored.ETag, ContentLength = stored.Bytes.Length, PartsCount = stored.Parts,
                        ResponseStream = new MemoryStream(stored.Bytes, writable: false)
                    };
                    foreach (var (key, value) in stored.Metadata)
                    {
                        response.Metadata.Add(key, value);
                    }

                    return Task.FromResult(response);
                });
            client.DeleteObjectAsync(Arg.Any<DeleteObjectRequest>(), Arg.Any<CancellationToken>())
                .Returns(call =>
                {
                    var request = call.Arg<DeleteObjectRequest>();
                    if (request.IfMatch is { } expected
                        && (!objects.TryGetValue(request.Key, out var stored) || expected != stored.ETag))
                    {
                        throw CreateS3Exception(HttpStatusCode.PreconditionFailed);
                    }

                    objects.Remove(request.Key);
                    return Task.FromResult(new DeleteObjectResponse());
                });
            return client;
        }

        private static S3JournalStorage CreateStorage(IAmazonS3 client, S3JournalStorageOptions options)
            => new(
                new S3JournalStorage.S3JournalStorageShared(
                    NullLogger<S3JournalStorage>.Instance,
                    Options.Create(options),
                    S3JournalStorageInstruments.CreateForDirectConstruction(),
                    mimeType: "application/octet-stream",
                    journalFormatKey: null),
                client,
                new JournalId("journals/test"));

        private static GetObjectMetadataResponse CreateWalProperties(PutObjectRequest createRequest, string eTag)
        {
            var properties = new GetObjectMetadataResponse
            {
                ETag = eTag,
                ContentLength = 16,
                LastModified = DateTime.UtcNow,
                PartsCount = 1,
            };
            foreach (var key in createRequest.Metadata.Keys)
            {
                properties.Metadata.Add(key, createRequest.Metadata[key]);
            }

            return properties;
        }

        private sealed class SparseSequenceSegment : ReadOnlySequenceSegment<byte>
        {
            public SparseSequenceSegment(ReadOnlyMemory<byte> memory, long runningIndex)
            {
                Memory = memory;
                RunningIndex = runningIndex;
            }

            public SparseSequenceSegment Append(ReadOnlyMemory<byte> nextMemory, long nextRunningIndex)
            {
                var segment = new SparseSequenceSegment(nextMemory, nextRunningIndex);
                Next = segment;
                return segment;
            }
        }
    }

    public async ValueTask InitializeAsync()
    {
        if (DockerSkipReason.Value is not null)
        {
            return;
        }

        await _container!.StartAsync(TestContext.Current.CancellationToken);
        _client = new AmazonS3Client(
            new BasicAWSCredentials(SeaweedFSTestContainer.AccessKey, SeaweedFSTestContainer.SecretKey),
            new AmazonS3Config
            {
                ServiceURL = $"http://127.0.0.1:{_container.GetMappedPublicPort(SeaweedFSTestContainer.Port)}",
                ForcePathStyle = true,
                AuthenticationRegion = RegionEndpoint.USEast1.SystemName,
            });
        _bucketName = $"{BucketName}-{Guid.NewGuid():N}";
        await _client.PutBucketAsync(
            new PutBucketRequest { BucketName = _bucketName },
            TestContext.Current.CancellationToken);
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }

    [Fact]
    public async Task AppendReadReplaceAndDelete_RoundTripsThroughSeaweedFS()
    {
        EnsureDockerAvailable();
        var storage = CreateStorage("journals/test", journalFormatKey: "json-lines");

        Assert.True(await storage.CreateIfNotExistsAsync(
            new Dictionary<string, string> { ["catalog"] = "open" },
            CancellationToken.None));
        Assert.False(await storage.CreateIfNotExistsAsync(cancellationToken: CancellationToken.None));

        var metadata = await storage.GetMetadataAsync(CancellationToken.None);
        Assert.NotNull(metadata);
        Assert.Equal("json-lines", metadata.FormatKey);
        Assert.Equal("open", metadata.Properties["catalog"]);

        await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2]), CancellationToken.None);
        await storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);

        var consumer = new CapturingJournalStorageConsumer();
        await storage.ReadAsync(consumer, CancellationToken.None);
        Assert.Equal("json-lines", consumer.JournalFormatKey);
        Assert.Equal([1, 2, 3], consumer.Bytes.ToArray());

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([4, 5]), CancellationToken.None);
        await storage.AppendAsync(new ReadOnlySequence<byte>([6]), CancellationToken.None);

        var reloaded = CreateStorage("journals/test", journalFormatKey: "json-lines");
        var reloadedConsumer = new CapturingJournalStorageConsumer();
        await reloaded.ReadAsync(reloadedConsumer, CancellationToken.None);
        Assert.Equal("json-lines", reloadedConsumer.JournalFormatKey);
        Assert.Equal([4, 5, 6], reloadedConsumer.Bytes.ToArray());

        await reloaded.DeleteAsync(CancellationToken.None);
        var emptyConsumer = new CapturingJournalStorageConsumer();
        await CreateStorage("journals/test", journalFormatKey: "json-lines").ReadAsync(emptyConsumer, CancellationToken.None);
        Assert.Empty(emptyConsumer.Bytes.ToArray());
    }

    [Fact]
    public async Task UpdateMetadataAsync_IsConditionalAndPreservesProviderMetadata()
    {
        EnsureDockerAvailable();
        var storage = CreateStorage("journals/metadata", journalFormatKey: "json-lines");
        await storage.ReadForWriteAsync();
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var before = await storage.GetMetadataAsync(CancellationToken.None);
        Assert.NotNull(before);

        var updated = await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "closed" },
            expectedETag: before.ETag,
            cancellationToken: CancellationToken.None);

        Assert.NotNull(updated);
        Assert.Equal("json-lines", updated.FormatKey);
        Assert.Equal("closed", updated.Properties["catalog"]);
        Assert.NotEqual(before.ETag, updated.ETag);

        var stale = await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "stale" },
            expectedETag: before.ETag,
            cancellationToken: CancellationToken.None);
        Assert.Null(stale);

        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage("journals/metadata", journalFormatKey: "json-lines").ReadAsync(consumer, CancellationToken.None);
        Assert.Equal([1], consumer.Bytes.ToArray());
        Assert.Equal("json-lines", consumer.JournalFormatKey);
    }

    [Fact]
    public async Task ReplaceAsync_MigratesStoredFormatToConfiguredWriteFormat()
    {
        EnsureDockerAvailable();
        var original = CreateStorage("journals/format-migration", journalFormatKey: "old-format");
        await original.ReadForWriteAsync();
        await original.AppendAsync(new ReadOnlySequence<byte>([1, 2, 3]), CancellationToken.None);

        var replacement = CreateStorage("journals/format-migration", journalFormatKey: "new-format");
        await replacement.ReadForWriteAsync();
        await replacement.ReplaceAsync(new ReadOnlySequence<byte>([4, 5]), CancellationToken.None);

        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage("journals/format-migration", journalFormatKey: "new-format")
            .ReadAsync(consumer, CancellationToken.None);

        Assert.Equal("new-format", consumer.JournalFormatKey);
        Assert.Equal([4, 5], consumer.Bytes.ToArray());
    }

    [Fact]
    public async Task ListAsync_ReturnsJournalIdsMatchingPrefix()
    {
        EnsureDockerAvailable();
        var provider = CreateProvider();
        await (await CreateStorage("journals/zeta").ReadForWriteAsync()).AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await (await CreateStorage("journals/alpha").ReadForWriteAsync()).AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await (await CreateStorage("other/beta").ReadForWriteAsync()).AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var listed = new List<JournalCatalogEntry>();
        await foreach (var entry in provider.ListAsync(new() { Prefix = new JournalId("journals") }, CancellationToken.None))
        {
            listed.Add(entry);
        }

        Assert.Equal(["journals/alpha", "journals/zeta"], listed.Select(static entry => entry.Id.Value).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("delete")]
    public Task ObservedAbsenceFencesCompetingCreation(string operation)
    {
        EnsureDockerAvailable();
        return JournalStorageContractTests.ObservedAbsenceFencesCompetingCreation(
            () => CreateStorage("journals/absence"), operation);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("delete")]
    public Task MetadataPreservesStalePrecondition(string operation)
    {
        EnsureDockerAvailable();
        return JournalStorageContractTests.MetadataPreservesStalePrecondition(
            () => CreateStorage("journals/stale-metadata"), operation);
    }

    [Fact]
    public async Task AppendAsync_WhenWalChangedExternally_RequiresRecovery()
    {
        EnsureDockerAvailable();
        var storage = CreateStorage("journals/conflict");
        await storage.ReadForWriteAsync();
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var other = CreateStorage("journals/conflict");
        await other.ReadForWriteAsync();
        await other.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None).AsTask());
        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task DeleteAsync_WhenMetadataChangedExternally_Retries()
    {
        EnsureDockerAvailable();
        var storage = CreateStorage("journals/delete-conflict");
        await storage.ReadForWriteAsync();
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var other = CreateStorage("journals/delete-conflict");
        var metadata = await other.GetMetadataAsync(CancellationToken.None);
        Assert.NotNull(metadata);
        var updated = await other.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "updated" },
            expectedETag: metadata.ETag,
            cancellationToken: CancellationToken.None);
        Assert.NotNull(updated);

        await storage.DeleteAsync(CancellationToken.None);

        Assert.Null(await other.GetMetadataAsync(CancellationToken.None));
    }

    [Fact]
    public async Task DeleteAsync_WhenJournalWasRecreatedWithSameLogicalBytes_RequiresRecovery()
    {
        EnsureDockerAvailable();
        var stale = CreateStorage("journals/recreated");
        await stale.ReadForWriteAsync();
        await stale.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var replacement = CreateStorage("journals/recreated");
        await replacement.ReadForWriteAsync();
        await replacement.DeleteAsync(CancellationToken.None);
        await replacement.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => stale.DeleteAsync(CancellationToken.None).AsTask());
        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    private S3JournalStorage CreateStorage(string journalId, string? journalFormatKey = null)
    {
        var options = CreateOptions();
        return new S3JournalStorage(
            new S3JournalStorage.S3JournalStorageShared(
                NullLogger<S3JournalStorage>.Instance,
                Options.Create(options),
                S3JournalStorageInstruments.CreateForDirectConstruction(),
                mimeType: "application/octet-stream",
                journalFormatKey),
            _client!,
            new JournalId(journalId));
    }

    private S3JournalStorageProvider CreateProvider()
    {
        var services = new ServiceCollection();
        services.AddSerializer();
        services.AddLogging();
        services.AddSingleton<OrleansBinaryJournalFormat>();
        services.AddKeyedSingleton<IJournalFormat>(
            OrleansBinaryJournalFormat.JournalFormatKey,
            static (sp, _) => sp.GetRequiredService<OrleansBinaryJournalFormat>());
        using var serviceProvider = services.BuildServiceProvider();
        var provider = new S3JournalStorageProvider(
            Options.Create(CreateOptions()),
            Options.Create(new JournaledStateManagerOptions { JournalFormatKey = OrleansBinaryJournalFormat.JournalFormatKey }),
            serviceProvider,
            NullLogger<S3JournalStorage>.Instance);
        provider.InitializeAsync(CancellationToken.None).GetAwaiter().GetResult();
        return provider;
    }

    private S3JournalStorageOptions CreateOptions()
    {
        return new S3JournalStorageOptions
        {
            BucketName = _bucketName!,
            S3Client = _client!,
            UseS3ExpressAppend = false,
            UseConditionalDelete = false,
            StorageClass = null,
            MetadataOnlyConflictInitialBackoff = TimeSpan.Zero,
            UseOrderedListing = true,
        };
    }

    private static void EnsureDockerAvailable()
    {
        if (DockerSkipReason.Value is { } reason)
        {
            throw Xunit.Sdk.SkipException.ForSkip(reason);
        }
    }

    internal static string? GetDockerSkipReason()
    {
        try
        {
            var endpointAuthConfig = TestcontainersSettings.OS?.DockerEndpointAuthConfig;
            if (endpointAuthConfig is null)
            {
                return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
            }

            using var dockerClient = endpointAuthConfig
                .GetDockerClientConfiguration(Guid.NewGuid())
                .CreateClient();
            var dockerInfo = dockerClient.System.GetSystemInfoAsync().GetAwaiter().GetResult();
            if (string.IsNullOrWhiteSpace(dockerInfo.OSType))
            {
                return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
            }

            if (string.Equals(dockerInfo.OSType, "windows", StringComparison.OrdinalIgnoreCase))
            {
                return "Docker is running in Windows container mode, so SeaweedFS S3 journal storage tests are skipped.";
            }

            return null;
        }
        catch (HttpRequestException)
        {
            return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
        }
        catch (OperationCanceledException)
        {
            return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
        }
        catch (DockerApiException)
        {
            return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
        }
        catch (InvalidOperationException)
        {
            return "Docker is unavailable, so SeaweedFS S3 journal storage tests are skipped.";
        }
    }

    private static AmazonS3Exception CreateS3Exception(HttpStatusCode statusCode)
        => new()
        {
            StatusCode = statusCode,
        };

    private sealed class CapturingJournalStorageConsumer : IJournalStorageConsumer
    {
        public string? JournalFormatKey { get; private set; }

        public MemoryStream Bytes { get; } = new();

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
            JournalFormatKey = metadata?.FormatKey;
            while (buffer.Length > 0)
            {
                var chunk = new byte[buffer.Length];
                buffer.Read(chunk);
                Bytes.Write(chunk);
            }
        }
    }

    private sealed class TrackingMemoryStream(byte[] buffer) : MemoryStream(buffer, writable: false)
    {
        public bool IsDisposed { get; private set; }

        protected override void Dispose(bool disposing)
        {
            IsDisposed = true;
            base.Dispose(disposing);
        }
    }
}
