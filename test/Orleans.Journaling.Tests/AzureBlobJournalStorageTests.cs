using System.Buffers;
using System.Globalization;
using Azure;
using Azure.Core;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Orleans.Runtime;
using Orleans.Storage;
using Xunit;

namespace Orleans.Durable.Journaling.Tests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestCategory("BVT")]
public sealed class AzureBlobJournalStorageTests
{
    [Fact]
    public Task Statistics_TrackSuccessfulBatchesAcrossRecoveryAndReset()
    {
        var store = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        return JournalStorageContractTests.StatisticsTrackSuccessfulBatchesAcrossRecoveryAndReset(
            () => CreateStorage(store, checkpoints));
    }

    private static readonly JournalId TestJournalId = JournalId.FromGrainId(GrainId.Create("test-grain", "0"));

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("delete")]
    public Task ObservedAbsenceFencesCompetingCreation(string operation)
    {
        var store = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        return JournalStorageContractTests.ObservedAbsenceFencesCompetingCreation(
            () => CreateStorage(store, checkpoints), operation);
    }

    [Theory]
    [InlineData("append")]
    [InlineData("replace")]
    [InlineData("delete")]
    public Task MetadataPreservesStalePrecondition(string operation)
    {
        var store = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        return JournalStorageContractTests.MetadataPreservesStalePrecondition(
            () => CreateStorage(store, checkpoints), operation);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MetadataUpdate_GenerationlessWalPreservesRecreatedContentFence(bool changeMetadata)
    {
        var store = new FakeAppendBlobStore();
        store.Add("blob/wal", [1], WalMetadata(), isSealed: false);
        var storage = CreateStorage(store);
        await storage.ReadAsync(new CapturingJournalStorageConsumer(), TestContext.Current.CancellationToken);
        await (await CreateStorage(store).ReadForWriteAsync()).DeleteAsync(TestContext.Current.CancellationToken);
        store.Add("blob/wal", [9], WalMetadata(), isSealed: false);

        Assert.NotNull(await storage.UpdateMetadataAsync(
            set: changeMetadata ? new Dictionary<string, string> { ["owner"] = "test" } : null,
            cancellationToken: TestContext.Current.CancellationToken));

        await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), TestContext.Current.CancellationToken).AsTask());
        Assert.Equal([9], store.GetContent("blob/wal"));
    }

    [Fact]
    public async Task MetadataUpdate_GenerationlessWalFollowsOwnUpdatedETag()
    {
        var store = new FakeAppendBlobStore();
        store.Add("blob/wal", [1], WalMetadata(), isSealed: false);
        var storage = CreateStorage(store);
        await storage.ReadAsync(new CapturingJournalStorageConsumer(), TestContext.Current.CancellationToken);

        Assert.NotNull(await storage.UpdateMetadataAsync(
            new Dictionary<string, string> { ["owner"] = "test" },
            cancellationToken: TestContext.Current.CancellationToken));
        await storage.AppendAsync(new ReadOnlySequence<byte>([2]), TestContext.Current.CancellationToken);

        Assert.Equal(new ETag("\"metadata-1\""), store.AppendCalls.Last().IfMatch);
        Assert.Equal([1, 2], store.GetContent("blob/wal"));
    }

    [Fact]
    public async Task Telemetry_MetadataConflictRecordsOnlyActualProviderRetries()
    {
        using var metrics = new AzureJournalStorageMetricsFixture("azure_blob");
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs, instruments: metrics.Blob);
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: TestContext.Current.CancellationToken));
        appendBlobs.BeforeSetMetadata = (_, _, _) =>
        {
            Assert.Equal(appendBlobs.SetMetadataCalls.Count - 1, metrics.Retries.GetMeasurementSnapshot().Count);
            throw new RequestFailedException(412, "concurrent update");
        };

        Assert.Null(await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["owner"] = "alice" }, cancellationToken: TestContext.Current.CancellationToken));

        var retries = metrics.Retries.GetMeasurementSnapshot();
        Assert.Equal([1L, 1L], retries.Select(retry => retry.Value));
        Assert.All(retries, retry =>
        {
            Assert.Equal(2, retry.Tags.Count);
            Assert.Equal("azure_blob", retry.Tags["provider"]);
            Assert.Equal("metadata_conflict", retry.Tags["reason"]);
        });
        Assert.Equal(3, appendBlobs.SetMetadataCalls.Count);
    }

    [Fact]
    public async Task DeleteAsync_AllowsNextAppendToRecreateWal()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await storage.DeleteAsync(CancellationToken.None);
        await storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        Assert.Equal(2, appendBlobs.CreateCalls.Count(call => call.Name == "blob/wal"));
        Assert.Equal(2, appendBlobs.AppendCalls.Count(call => call.Name == "blob/wal"));
        Assert.Equal([2], appendBlobs.GetContent("blob/wal"));
    }

    [Fact]
    public async Task DeleteAsync_WhenWalETagChanges_DoesNotDeleteUpdatedWal()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.BeforeDelete = (name, conditions) =>
        {
            if (name == "blob/wal" && conditions?.IfMatch == new ETag("\"append-1\""))
            {
                appendBlobs.BeforeDelete = null;
                appendBlobs.Add("blob/wal", [1, 2], WalMetadata(), isSealed: false);
            }
        };

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.DeleteAsync(CancellationToken.None).AsTask());

        var requestFailed = Assert.IsType<RequestFailedException>(exception.InnerException);
        Assert.Equal(412, requestFailed.Status);

        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage(appendBlobs).ReadAsync(consumer, CancellationToken.None);

        Assert.Equal([1, 2], consumer.Bytes.ToArray());
    }

    [Fact]
    public async Task AppendAsync_WhenWalETagChangesOnlyForMetadata_ReloadsWalAndAppends()
    {
        using var metrics = new AzureJournalStorageMetricsFixture("azure_blob");
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs, instruments: metrics.Blob);
        await storage.ReadForWriteAsync();
        var catalogStorage = CreateStorage(appendBlobs);

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        Assert.NotNull(await catalogStorage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "closed" },
            cancellationToken: CancellationToken.None));

        await storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        Assert.Equal([1, 2], appendBlobs.GetContent("blob/wal"));
        var retry = Assert.Single(metrics.Retries.GetMeasurementSnapshot());
        Assert.Equal(2, retry.Tags.Count);
        Assert.Equal("azure_blob", retry.Tags["provider"]);
        Assert.Equal("metadata_only_conflict", retry.Tags["reason"]);
        Assert.Equal(1, retry.Value);
        Assert.Equal(3, appendBlobs.AppendCalls.Count);
    }

    [Fact]
    public async Task AppendAsync_WhenWalRecreatedWithSameShape_RequiresRecovery()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.Add("blob/wal", [9], WalMetadata(generation: "recreated"), isSealed: false);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([9], appendBlobs.GetContent("blob/wal"));
    }

    [Fact]
    public async Task AppendAsync_AfterSameInstanceMetadataUpdate_UsesUpdatedETag()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        Assert.NotNull(await storage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "closed" },
            cancellationToken: CancellationToken.None));
        await storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        Assert.Equal(new ETag("\"metadata-1\""), appendBlobs.AppendCalls.Last().IfMatch);
        Assert.Equal([1, 2], appendBlobs.GetContent("blob/wal"));
    }

    [Fact]
    public async Task DeleteAsync_WhenWalETagChangesOnlyForMetadata_ReloadsWalAndDeletes()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();
        var catalogStorage = CreateStorage(appendBlobs);

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        Assert.NotNull(await catalogStorage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "closed" },
            cancellationToken: CancellationToken.None));

        await storage.DeleteAsync(CancellationToken.None);

        Assert.False(appendBlobs.Exists("blob/wal"));
    }

    [Fact]
    public async Task ReplaceAsync_WhenWalETagChangesOnlyForMetadata_ReloadsWalAndPublishesCheckpoint()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();
        var catalogStorage = CreateStorage(appendBlobs, checkpoints);

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        Assert.NotNull(await catalogStorage.UpdateMetadataAsync(
            set: new Dictionary<string, string> { ["catalog"] = "closed" },
            cancellationToken: CancellationToken.None));

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        Assert.Equal("closed", appendBlobs.CreateCalls.Last().Metadata["catalog"]);
        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage(appendBlobs, checkpoints).ReadAsync(consumer, CancellationToken.None);
        Assert.Equal([2], consumer.Bytes.ToArray());
    }

    [Fact]
    public async Task AppendAsync_WhenMimeTypeConfigured_SetsBlobContentType()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs, mimeType: "application/jsonl");
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        Assert.Equal("application/jsonl", appendBlobs.CreateCalls.Single().ContentType);
    }

    [Fact]
    public void DefaultWalAndCheckpointNames_UseSeparatePrefixes()
    {
        var journalId = new JournalId("journals/test");

        var options = new AzureBlobJournalStorageOptions();
        Assert.Equal("wal/journals/test", options.GetWalBlobNameForJournal(journalId));
        Assert.Equal("checkpoints/journals/test/snapshot", options.GetCheckpointBlobNameForJournal(journalId, "snapshot"));
    }

    [Fact]
    public async Task DefaultLayout_ReplaceReplayAndDeleteFollowPublishedCheckpointNames()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var options = new AzureBlobJournalStorageOptions();
        var walName = options.GetWalBlobNameForJournal(TestJournalId);
        AzureBlobJournalStorage Create() => CreateStorage(
            appendBlobs,
            checkpoints,
            journalFormatKey: "json-lines",
            walBlobName: walName,
            getCheckpointName: snapshotId => options.GetCheckpointBlobNameForJournal(TestJournalId, snapshotId));

        var cancellationToken = TestContext.Current.CancellationToken;
        var storage = Create();
        await storage.ReadForWriteAsync();
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), cancellationToken);
        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), cancellationToken);
        var firstCheckpoint = Assert.Single(checkpoints.UploadCalls).Name;
        Assert.StartsWith($"checkpoints/{TestJournalId.Value}/", firstCheckpoint);
        Assert.Equal(firstCheckpoint, appendBlobs.CreateCalls[^1].Metadata[AzureBlobJournalStorage.CheckpointMetadataKey]);
        Assert.Equal("wal/" + TestJournalId.Value, appendBlobs.CreateCalls[^1].Name);
        Assert.Equal(new ETag("\"append-1\""), appendBlobs.CreateCalls[^1].IfMatch);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([3]), cancellationToken);
        var secondCheckpoint = checkpoints.UploadCalls[^1].Name;
        Assert.NotEqual(firstCheckpoint, secondCheckpoint);
        Assert.StartsWith($"checkpoints/{TestJournalId.Value}/", secondCheckpoint);
        Assert.False(checkpoints.Exists(firstCheckpoint));
        Assert.True(checkpoints.Exists(secondCheckpoint));
        Assert.Equal(secondCheckpoint, appendBlobs.CreateCalls[^1].Metadata[AzureBlobJournalStorage.CheckpointMetadataKey]);
        await storage.AppendAsync(new ReadOnlySequence<byte>([4]), cancellationToken);

        var recovered = Create();
        var consumer = new CapturingJournalStorageConsumer();
        await recovered.ReadAsync(consumer, cancellationToken);
        Assert.Equal([3, 4], consumer.Bytes.ToArray());
        Assert.Equal(secondCheckpoint, Assert.Single(checkpoints.DownloadCalls).Name);

        await recovered.DeleteAsync(cancellationToken);
        Assert.False(appendBlobs.Exists(walName));
        Assert.False(checkpoints.Exists(secondCheckpoint));
        Assert.Equal(2, checkpoints.DeleteCalls.Count);
    }

    [Fact]
    public void GetWalBlobNameForJournal_UsesConfiguredWalBlobName()
    {
        var options = new AzureBlobJournalStorageOptions
        {
            GetWalBlobName = static journalId => $"{journalId.Value}.bin",
        };

        var blobName = options.GetWalBlobNameForJournal(TestJournalId);

        Assert.Equal($"{TestJournalId.Value}.bin", blobName);
    }

    [Fact]
    public void GetCheckpointBlobNameForJournal_UsesConfiguredCheckpointBlobName()
    {
        var options = new AzureBlobJournalStorageOptions
        {
            GetCheckpointBlobName = static (journalId, snapshotId) => $"{journalId.Value}/snapshots/{snapshotId}.chk",
        };

        var blobName = options.GetCheckpointBlobNameForJournal(
            TestJournalId,
            "snapshot");

        Assert.Equal($"{TestJournalId.Value}/snapshots/snapshot.chk", blobName);
    }

    [Fact]
    public async Task AppendAsync_WhenCurrentWalIsSealed_RequiresRecovery()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.Seal("blob/wal");

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(appendBlobs.Operations, static operation => operation.Contains("seg.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReplaceAsync_UploadsImmutableCheckpointAndPublishesWalMetadata()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints, mimeType: "application/jsonl", journalFormatKey: "json-lines");
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2, 3]), CancellationToken.None);

        var upload = checkpoints.UploadCalls.Single();
        Assert.StartsWith("blob/chk.", upload.Name);
        Assert.Equal(ETag.All, upload.IfNoneMatch);
        Assert.Equal([2, 3], upload.Payload);
        Assert.Equal("application/jsonl", upload.ContentType);
        AssertAzureMetadataKeys(upload.Metadata);
        Assert.Equal("json-lines", upload.Metadata[AzureBlobJournalStorage.FormatMetadataKey]);
        Assert.DoesNotContain("generation", upload.Metadata.Keys);

        var walPublish = appendBlobs.CreateCalls.Last();
        Assert.Equal("blob/wal", walPublish.Name);
        Assert.Equal(new ETag("\"append-1\""), walPublish.IfMatch);
        AssertAzureMetadataKeys(walPublish.Metadata);
        Assert.Equal("json-lines", walPublish.Metadata[AzureBlobJournalStorage.FormatMetadataKey]);
        Assert.Equal(upload.Name, walPublish.Metadata[AzureBlobJournalStorage.CheckpointMetadataKey]);
        Assert.Equal("0", walPublish.Metadata[AzureBlobJournalStorage.CheckpointOffsetMetadataKey]);
        Assert.DoesNotContain("generation", walPublish.Metadata.Keys);
        Assert.DoesNotContain("checkpoint_etag", walPublish.Metadata.Keys);
        Assert.DoesNotContain("checkpoint_length", walPublish.Metadata.Keys);
        Assert.DoesNotContain("checkpoint_format", walPublish.Metadata.Keys);

        await storage.AppendAsync(new ReadOnlySequence<byte>([4]), CancellationToken.None);
        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage(appendBlobs, checkpoints).ReadAsync(consumer, CancellationToken.None);

        Assert.Equal([2, 3, 4], consumer.Bytes.ToArray());
    }

    [Fact]
    public async Task ReadAsync_WhenNoCheckpointMetadata_ReadsWalOnly()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add("blob/wal", [1, 2], metadata: WalMetadata(), isSealed: false);
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);

        var consumer = new CapturingJournalStorageConsumer();
        await storage.ReadAsync(consumer, CancellationToken.None);

        Assert.Equal([1, 2], consumer.Bytes.ToArray());
        Assert.Equal(["blob/wal"], appendBlobs.DownloadCalls.Select(static call => call.Name));
        Assert.Empty(checkpoints.DownloadCalls);
    }

    [Fact]
    public async Task AppendAsync_WhenWalBlobNameConfigured_UsesConfiguredWalBlob()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs, walBlobName: "custom/wal.bin");
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        Assert.Equal([1], appendBlobs.GetContent("custom/wal.bin"));
        Assert.False(appendBlobs.Exists("blob/wal"));
    }

    [Fact]
    public async Task ReplaceAsync_WhenCheckpointBlobNameConfigured_UsesConfiguredCheckpointBlob()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(
            appendBlobs,
            checkpoints,
            getCheckpointName: static snapshotId => $"custom/checkpoints/{snapshotId}.chk");
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);

        var checkpointName = checkpoints.UploadCalls.Single().Name;
        Assert.StartsWith("custom/checkpoints/", checkpointName);
        Assert.EndsWith(".chk", checkpointName);
        Assert.Equal(checkpointName, appendBlobs.CreateCalls.Last().Metadata[AzureBlobJournalStorage.CheckpointMetadataKey]);
    }

    [Fact]
    public async Task ReadAsync_WhenCheckpointMetadataPresent_ReadsCheckpointThenWalTail()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add(
            "blob/wal",
            [9, 8, 3, 4],
            CheckpointMarkerMetadata("blob/chk.snapshot", "json-lines", checkpointOffset: 2),
            isSealed: false);
        var checkpoints = new FakeBlockBlobStore();
        checkpoints.Add(
            "blob/chk.snapshot",
            [1, 2],
            new ETag("\"checkpoint-etag\""),
            new Dictionary<string, string>
            {
                [AzureBlobJournalStorage.FormatMetadataKey] = "json-lines",
            });
        var storage = CreateStorage(appendBlobs, checkpoints);

        var consumer = new CapturingJournalStorageConsumer();
        await storage.ReadAsync(consumer, CancellationToken.None);

        Assert.Equal("json-lines", consumer.JournalFormatKey);
        Assert.Equal([1, 2, 3, 4], consumer.Bytes.ToArray());
        var exception = Assert.Throws<InvalidOperationException>(() => storage.GetStatistics());
        Assert.Contains("snapshot", exception.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["blob/wal"], appendBlobs.DownloadCalls.Select(static call => call.Name));
        Assert.Single(checkpoints.DownloadCalls);
        Assert.Equal(default(ETag), checkpoints.DownloadCalls.Single().IfMatch);
    }

    [Fact]
    public async Task ReplaceAsync_WhenCheckpointUploadFails_DoesNotPublishWalMetadata()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore { FailNextUpload = true };
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await Assert.ThrowsAsync<RequestFailedException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        await storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);
        Assert.Equal([1, 3], appendBlobs.GetContent("blob/wal"));
        Assert.Empty(appendBlobs.SetMetadataCalls);
    }

    [Fact]
    public async Task ReplaceAsync_WhenWalPublishFails_DoesNotResetWal()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.FailNextCreate = true;
        await Assert.ThrowsAsync<RequestFailedException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        Assert.Single(checkpoints.UploadCalls);

        await storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);
        Assert.Equal([1, 3], appendBlobs.GetContent("blob/wal"));
    }

    [Fact]
    public async Task ReplaceAsync_WhenWalETagConflicts_RequiresRecovery()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.Add("blob/wal", [1], WalMetadata(), isSealed: false);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        var requestFailed = Assert.IsType<RequestFailedException>(exception.InnerException);
        Assert.Equal(412, requestFailed.Status);
        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReplaceAsync_WhenWalETagChanges_DoesNotUploadStaleCheckpoint()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.Add("blob/wal", [1, 2], WalMetadata(), isSealed: false);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.ReplaceAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None).AsTask());

        var requestFailed = Assert.IsType<RequestFailedException>(exception.InnerException);
        Assert.Equal(412, requestFailed.Status);
        Assert.Empty(checkpoints.UploadCalls);

        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage(appendBlobs, checkpoints).ReadAsync(consumer, CancellationToken.None);

        Assert.Equal([1, 2], consumer.Bytes.ToArray());
        Assert.Empty(checkpoints.DownloadCalls);
    }

    [Fact]
    public async Task ReplaceAsync_WhenWalNearBlockLimit_ResetsBlockBudgetAndAllowsMoreAppends()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add("blob/wal", [1], metadata: WalMetadata(), isSealed: false, committedBlockCount: 49_900);
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);

        await storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None);
        Assert.True(storage.IsCompactionRequested);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);
        await storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);

        Assert.False(storage.IsCompactionRequested);
        Assert.Equal([3], appendBlobs.GetContent("blob/wal"));
        var consumer = new CapturingJournalStorageConsumer();
        await CreateStorage(appendBlobs, checkpoints).ReadAsync(consumer, CancellationToken.None);
        Assert.Equal([2, 3], consumer.Bytes.ToArray());
    }

    [Fact]
    public async Task ReplaceAsync_WhenReplacingExistingCheckpoint_DeletesPreviousCheckpointAfterPublishingNewWal()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);
        var previousCheckpoint = checkpoints.UploadCalls.Single().Name;

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);

        var currentCheckpoint = checkpoints.UploadCalls.Last().Name;
        Assert.NotEqual(previousCheckpoint, currentCheckpoint);
        Assert.False(checkpoints.Exists(previousCheckpoint));
        Assert.True(checkpoints.Exists(currentCheckpoint));
        Assert.Equal([previousCheckpoint], checkpoints.DeleteCalls.Select(static call => call.Name));
    }

    [Fact]
    public async Task ReplaceAsync_WhenOldCheckpointCleanupDisabled_DoesNotDeletePreviousCheckpoint()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints, deleteOldCheckpoints: false);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        await storage.ReplaceAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);
        var previousCheckpoint = checkpoints.UploadCalls.Single().Name;
        appendBlobs.PropertiesCalls.Clear();

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);

        Assert.Single(appendBlobs.PropertiesCalls);
        Assert.True(checkpoints.Exists(previousCheckpoint));
        Assert.Empty(checkpoints.DeleteCalls);
    }

    [Fact]
    public async Task DeleteAsync_AfterRead_DeletesWalAndReferencedCheckpoint()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add(
            "blob/wal",
            [1],
            CheckpointMarkerMetadata("blob/chk.snapshot", "json-lines"),
            isSealed: false);
        var checkpoints = new FakeBlockBlobStore();
        checkpoints.Add(
            "blob/chk.snapshot",
            [2],
            new ETag("\"checkpoint-etag\""),
            new Dictionary<string, string>
            {
                [AzureBlobJournalStorage.FormatMetadataKey] = "json-lines",
            });

        await (await CreateStorage(appendBlobs, checkpoints).ReadForWriteAsync()).DeleteAsync(CancellationToken.None);

        Assert.False(appendBlobs.Exists("blob/wal"));
        Assert.False(checkpoints.Exists("blob/chk.snapshot"));
    }

    [Fact]
    public async Task ReadAsync_WhenCheckpointIsMissing_Throws()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add(
            "blob/wal",
            [],
            CheckpointMarkerMetadata("missing-checkpoint", "json-lines"),
            isSealed: false);
        var storage = CreateStorage(appendBlobs, new FakeBlockBlobStore());

        var exception = await Assert.ThrowsAsync<RequestFailedException>(
            () => storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None).AsTask());
        Assert.Equal(404, exception.Status);
    }

    [Fact]
    public async Task ReadAsync_WhenCheckpointFormatMetadataIsMissing_Throws()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add(
            "blob/wal",
            [],
            CheckpointMarkerMetadata("blob/chk.snapshot", "json-lines"),
            isSealed: false);
        var checkpoints = new FakeBlockBlobStore();
        checkpoints.Add(
            "blob/chk.snapshot",
            [2],
            new ETag("\"checkpoint-etag\""),
            new Dictionary<string, string>());
        var storage = CreateStorage(appendBlobs, checkpoints);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None).AsTask());
        Assert.Contains("format", exception.Message);
    }

    [Fact]
    public async Task ReadAsync_WhenCheckpointFormatDiffersFromWal_Throws()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add(
            "blob/wal",
            [],
            CheckpointMarkerMetadata("blob/chk.snapshot", "json-lines"),
            isSealed: false);
        var checkpoints = new FakeBlockBlobStore();
        checkpoints.Add(
            "blob/chk.snapshot",
            [1, 2],
            new ETag("\"checkpoint-etag\""),
            new Dictionary<string, string>
            {
                [AzureBlobJournalStorage.FormatMetadataKey] = "binary",
            });
        var storage = CreateStorage(appendBlobs, checkpoints);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None).AsTask());

        Assert.Contains("format", exception.Message);
        Assert.Contains("binary", exception.Message);
        Assert.Contains("json-lines", exception.Message);
    }

    [Theory]
    [InlineData(49_000, false)]
    [InlineData(49_001, true)]
    public async Task ReadAsync_UpdatesCompactionRequestFromCommittedBlockCount(int blockCount, bool expected)
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add("blob/wal", [1], metadata: WalMetadata(), isSealed: false, committedBlockCount: blockCount);
        var storage = CreateStorage(appendBlobs);

        await storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None);

        Assert.Equal(expected, storage.IsCompactionRequested);
    }

    [Theory]
    [InlineData(3, 5, 2, false)]
    [InlineData(3, 5, 3, false)]
    [InlineData(3, 5, 4, true)]
    [InlineData(3, 5, 5, true)]
    [InlineData(3, 5, 6, true)]
    [InlineData(1, 2, 1, false)]
    [InlineData(49_999, 50_000, 49_999, false)]
    public async Task Compaction_UsesConfiguredBlockCountThresholds(int requested, int required, int blockCount, bool compactionRequested)
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add("blob/wal", [1], metadata: WalMetadata(), isSealed: false, committedBlockCount: blockCount);
        var storage = CreateStorage(appendBlobs, options: new AzureBlobJournalStorageOptions
        {
            CompactionBlockCountThreshold = requested,
            CompactionRequiredBlockCountThreshold = required,
        });
        await storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None);
        Assert.Equal(compactionRequested, storage.IsCompactionRequested);

        while (blockCount < required)
        {
            await storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None);
            blockCount++;
            Assert.Equal(blockCount > requested, storage.IsCompactionRequested);
        }

        var appendCount = appendBlobs.AppendCalls.Count;
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None).AsTask());
        Assert.Contains("compacted", exception.Message);
        Assert.Equal(appendCount, appendBlobs.AppendCalls.Count);

        await storage.ReplaceAsync(new ReadOnlySequence<byte>([4]), CancellationToken.None);
        Assert.False(storage.IsCompactionRequested);
        await storage.AppendAsync(new ReadOnlySequence<byte>([5]), CancellationToken.None);
        Assert.Equal(appendCount + 1, appendBlobs.AppendCalls.Count);
    }

    [Theory]
    [InlineData(0, 5, nameof(AzureBlobJournalStorageOptions.CompactionBlockCountThreshold))]
    [InlineData(-1, 5, nameof(AzureBlobJournalStorageOptions.CompactionBlockCountThreshold))]
    [InlineData(3, 0, nameof(AzureBlobJournalStorageOptions.CompactionRequiredBlockCountThreshold))]
    [InlineData(3, -1, nameof(AzureBlobJournalStorageOptions.CompactionRequiredBlockCountThreshold))]
    [InlineData(3, 2, nameof(AzureBlobJournalStorageOptions.CompactionRequiredBlockCountThreshold))]
    [InlineData(3, 3, nameof(AzureBlobJournalStorageOptions.CompactionRequiredBlockCountThreshold))]
    [InlineData(3, 50_001, nameof(AzureBlobJournalStorageOptions.CompactionRequiredBlockCountThreshold))]
    public void Compaction_InvalidBlockCountThresholds_Throw(int requested, int required, string optionName)
    {
        var exception = Assert.Throws<ArgumentOutOfRangeException>(() => CreateStorage(new FakeAppendBlobStore(), options: new AzureBlobJournalStorageOptions
        {
            CompactionBlockCountThreshold = requested,
            CompactionRequiredBlockCountThreshold = required,
        }));

        Assert.Contains(optionName, exception.Message);
    }

    [Fact]
    public async Task AppendAsync_WhenJournalFormatKeyConfigured_StampsWalMetadata()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs, journalFormatKey: "json-lines");
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var create = appendBlobs.CreateCalls.Single();
        Assert.True(create.Metadata.TryGetValue(AzureBlobJournalStorage.FormatMetadataKey, out var stamped));
        Assert.Equal("json-lines", stamped);
    }

    [Fact]
    public async Task AppendAsync_WhenAppendFails_ReusesLastObservedETag()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.FailNextAppend = true;

        await Assert.ThrowsAsync<RequestFailedException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());
        Assert.Equal(new JournalStorageStatistics(1, 1), storage.GetStatistics());
        await storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None);
        Assert.Equal(new JournalStorageStatistics(2, 2), storage.GetStatistics());

        Assert.Equal(new ETag("\"append-1\""), appendBlobs.AppendCalls[1].IfMatch);
        Assert.Equal(new ETag("\"append-1\""), appendBlobs.AppendCalls[2].IfMatch);
        Assert.Equal([3], appendBlobs.AppendCalls[2].Payload);
    }

    [Fact]
    public async Task AppendAsync_WithoutPriorRead_ThrowsWithoutWriting()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var first = await CreateStorage(appendBlobs).ReadForWriteAsync();
        await first.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);

        var second = CreateStorage(appendBlobs);
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => second.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        Assert.Equal([1], appendBlobs.GetContent("blob/wal"));
        Assert.Single(appendBlobs.AppendCalls);
    }

    [Fact]
    public async Task AppendAsync_WhenWalETagConflicts_RequiresRecovery()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);
        await storage.ReadForWriteAsync();

        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), CancellationToken.None);
        appendBlobs.Add("blob/wal", [1, 2], WalMetadata(), isSealed: false);

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([3]), CancellationToken.None).AsTask());

        var requestFailed = Assert.IsType<RequestFailedException>(exception.InnerException);
        Assert.Equal(412, requestFailed.Status);
        Assert.Contains("recovery", exception.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AppendAsync_WhenWalNearBlockLimit_RequiresCompactionInsteadOfRolling()
    {
        var appendBlobs = new FakeAppendBlobStore();
        appendBlobs.Add("blob/wal", [1], metadata: WalMetadata(), isSealed: false, committedBlockCount: 49_900);
        var storage = CreateStorage(appendBlobs);

        await storage.ReadAsync(DiscardingJournalStorageConsumer.Instance, CancellationToken.None);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.AppendAsync(new ReadOnlySequence<byte>([2]), CancellationToken.None).AsTask());

        Assert.Contains("compacted", exception.Message);
        Assert.Empty(appendBlobs.AppendCalls);
        Assert.DoesNotContain(appendBlobs.Operations, static operation => operation.Contains("seg.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AppendAsync_WhenBatchExceedsMaxAppendBlockBytes_ThrowsBeforeRoundTrip()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var storage = CreateStorage(appendBlobs);

        var oversize = OversizedSequence(AzureBlobJournalStorage.MaxAppendBlockBytes + 1);
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => storage.AppendAsync(oversize, CancellationToken.None).AsTask());

        Assert.Contains("100 MiB", ex.Message);
        Assert.Contains("journal batch", ex.Message);
        Assert.Empty(appendBlobs.CreateCalls);
        Assert.Empty(appendBlobs.AppendCalls);
    }

    [Fact]
    public async Task ReadAsync_WhenWalDoesNotExist_CompletesEmpty()
    {
        var appendBlobs = new FakeAppendBlobStore();
        var checkpoints = new FakeBlockBlobStore();
        var storage = CreateStorage(appendBlobs, checkpoints);

        var consumer = new CapturingJournalStorageConsumer();
        await storage.ReadAsync(consumer, CancellationToken.None);

        Assert.Empty(consumer.Bytes.ToArray());
        Assert.Empty(checkpoints.DownloadCalls);
    }

    private static AzureBlobJournalStorage CreateStorage(
        FakeAppendBlobStore appendBlobs,
        FakeBlockBlobStore? checkpoints = null,
        string? mimeType = null,
        string? journalFormatKey = null,
        bool deleteOldCheckpoints = true,
        string? walBlobName = null,
        Func<string, string>? getCheckpointName = null,
        AzureBlobJournalStorageInstruments? instruments = null,
        AzureBlobJournalStorageOptions? options = null)
    {
        checkpoints ??= new FakeBlockBlobStore();
        walBlobName ??= "blob/wal";
        getCheckpointName ??= static snapshotId => $"blob/chk.{snapshotId}";
        return new AzureBlobJournalStorage(
            new AzureBlobJournalStorage.AzureBlobJournalStorageShared(
                NullLogger<AzureBlobJournalStorage>.Instance,
                Options.Create(options ?? new AzureBlobJournalStorageOptions { DeleteOldCheckpoints = deleteOldCheckpoints }),
                new FakeBlobClientProvider(appendBlobs, checkpoints, walBlobName, getCheckpointName),
                instruments ?? CreateAzureBlobJournalStorageInstruments(),
                mimeType,
                journalFormatKey),
            TestJournalId);
    }

    private static AzureBlobJournalStorageInstruments CreateAzureBlobJournalStorageInstruments()
    {
        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton<OrleansInstruments>();
        services.AddSingleton<AzureBlobJournalStorageInstruments>();
        return services.BuildServiceProvider().GetRequiredService<AzureBlobJournalStorageInstruments>();
    }

    private static Dictionary<string, string> WalMetadata(string? format = null, string? generation = null)
    {
        var result = new Dictionary<string, string>();
        if (format is not null)
        {
            result[AzureBlobJournalStorage.FormatMetadataKey] = format;
        }

        if (generation is not null)
        {
            result[AzureBlobJournalStorage.WalGenerationMetadataKey] = generation;
        }

        return result;
    }

    private static Dictionary<string, string> CheckpointMarkerMetadata(
        string checkpointName,
        string format,
        long? checkpointOffset = null)
    {
        var result = new Dictionary<string, string>
        {
            [AzureBlobJournalStorage.FormatMetadataKey] = format,
            [AzureBlobJournalStorage.CheckpointMetadataKey] = checkpointName,
        };

        if (checkpointOffset is { } offset)
        {
            result[AzureBlobJournalStorage.CheckpointOffsetMetadataKey] = offset.ToString(CultureInfo.InvariantCulture);
        }

        return result;
    }

    private static void AssertAzureMetadataKeys(IDictionary<string, string> metadata)
        => Assert.All(metadata.Keys, key => Assert.Matches("^[A-Za-z_][A-Za-z0-9_]*$", key));

    private static ReadOnlySequence<byte> OversizedSequence(long length)
    {
        var segmentSize = 1 << 20;
        var first = new ChunkSegment(new byte[segmentSize], 0);
        var current = first;
        var remaining = length - segmentSize;
        while (remaining > 0)
        {
            var size = (int)Math.Min(segmentSize, remaining);
            current = current.Append(new byte[size]);
            remaining -= size;
        }

        return new ReadOnlySequence<byte>(first, 0, current, current.Memory.Length);
    }

    private sealed class ChunkSegment : ReadOnlySequenceSegment<byte>
    {
        public ChunkSegment(byte[] buffer, long runningIndex)
        {
            Memory = buffer;
            RunningIndex = runningIndex;
        }

        public ChunkSegment Append(byte[] buffer)
        {
            var next = new ChunkSegment(buffer, RunningIndex + Memory.Length);
            Next = next;
            return next;
        }
    }

    private sealed class DiscardingJournalStorageConsumer : IJournalStorageConsumer
    {
        public static DiscardingJournalStorageConsumer Instance { get; } = new();

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata) => buffer.Skip(buffer.Length);
    }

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

    private sealed class FakeBlobClientProvider(
        FakeAppendBlobStore appendBlobs,
        FakeBlockBlobStore blockBlobs,
        string walBlobName,
        Func<string, string> getCheckpointName) : AzureBlobJournalStorage.BlobClientProvider
    {
        public override AppendBlobClient GetWalClient(JournalId journalId)
            => appendBlobs.GetAppendBlobClient(walBlobName);

        public override string GetCheckpointName(JournalId journalId, string snapshotId)
            => getCheckpointName(snapshotId);

        public override BlockBlobClient GetCheckpointClient(JournalId journalId, string checkpointName)
            => blockBlobs.GetBlockBlobClient(checkpointName);
    }

    private sealed class FakeAppendBlobStore
    {
        private readonly Dictionary<string, StoredAppendBlob> _blobs = [];
        private int _createCount;
        private int _appendCount;
        private int _sealCount;
        private int _metadataCount;
        private int _addCount;

        public bool FailNextAppend { get; set; }

        public bool FailNextCreate { get; set; }

        public bool FailNextSetMetadata { get; set; }

        public Action<string, AppendBlobCreateOptions>? BeforeCreate { get; set; }

        public Action<string, IDictionary<string, string>, BlobRequestConditions?>? BeforeSetMetadata { get; set; }

        public Action<string, BlobRequestConditions?>? BeforeDelete { get; set; }

        public List<string> Operations { get; } = [];

        public List<CreateCall> CreateCalls { get; } = [];

        public List<AppendCall> AppendCalls { get; } = [];

        public List<SealCall> SealCalls { get; } = [];

        public List<SetMetadataCall> SetMetadataCalls { get; } = [];

        public List<DeleteCall> DeleteCalls { get; } = [];

        public List<DownloadCall> DownloadCalls { get; } = [];

        public List<GetPropertiesCall> PropertiesCalls { get; } = [];

        public AppendBlobClient GetAppendBlobClient(string name) => new FakeAppendBlobClient(this, name);

        public byte[] GetContent(string name) => _blobs[name].Content;

        public bool Exists(string name) => _blobs.ContainsKey(name);

        public void Add(string name, byte[] content, IDictionary<string, string> metadata, bool isSealed, int? committedBlockCount = null)
            => _blobs[name] = new StoredAppendBlob(content, new ETag($"\"{name}-etag-{++_addCount}\""), new Dictionary<string, string>(metadata), ContentType: null, committedBlockCount ?? (content.Length == 0 ? 0 : 1), isSealed);

        public void Seal(string name)
        {
            Operations.Add($"seal:{name}");
            var blob = _blobs[name];
            blob.IsSealed = true;
        }

        private Task<Response<BlobContentInfo>> CreateAsync(string name, AppendBlobCreateOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Operations.Add($"create:{name}");
            CreateCalls.Add(new(
                name,
                options.Conditions?.IfMatch ?? default,
                options.Conditions?.IfNoneMatch ?? default,
                options.HttpHeaders?.ContentType,
                options.Metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(options.Metadata)));
            BeforeCreate?.Invoke(name, options);
            ThrowIfConditionsFail(name, options.Conditions);

            if (FailNextCreate)
            {
                FailNextCreate = false;
                throw new RequestFailedException(500, "Create failed.");
            }

            _createCount++;
            var eTag = new ETag($"\"create-{_createCount}\"");
            _blobs[name] = new StoredAppendBlob(
                [],
                eTag,
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata),
                options.HttpHeaders?.ContentType,
                CommittedBlockCount: 0,
                IsSealed: false);
            return Task.FromResult(Response.FromValue(
                BlobsModelFactory.BlobContentInfo(eTag, default, null, null, null, null, 0),
                TestResponse.Instance));
        }

        private async Task<Response<BlobAppendInfo>> AppendBlockAsync(string name, Stream content, AppendBlobAppendBlockOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Blob does not exist.");
            }

            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var payload = buffer.ToArray();
            Operations.Add($"append:{name}");
            AppendCalls.Add(new(
                name,
                options.Conditions?.IfMatch ?? default,
                options.Conditions?.IfNoneMatch ?? default,
                payload));

            if (blob.IsSealed)
            {
                throw new RequestFailedException(409, "The specified blob is sealed.", "BlobIsSealed", null);
            }

            ThrowIfConditionsFail(name, options.Conditions);
            if (FailNextAppend)
            {
                FailNextAppend = false;
                throw new RequestFailedException(500, "Append failed.");
            }

            _appendCount++;
            blob.Content = [.. blob.Content, .. payload];
            blob.CommittedBlockCount++;
            blob.ETag = new ETag($"\"append-{_appendCount}\"");
            return Response.FromValue(
                BlobsModelFactory.BlobAppendInfo(blob.ETag, default, null, null, "0", blob.CommittedBlockCount, false, null, null),
                TestResponse.Instance);
        }

        private Task<Response<BlobInfo>> SealAsync(string name, AppendBlobRequestConditions? conditions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Operations.Add($"seal:{name}");
            SealCalls.Add(new(name, conditions?.IfMatch ?? default));
            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Blob does not exist.");
            }

            ThrowIfConditionsFail(name, conditions);
            blob.IsSealed = true;
            _sealCount++;
            blob.ETag = new ETag($"\"seal-{_sealCount}\"");
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobInfo(blob.ETag, default), TestResponse.Instance));
        }

        private Task<Response<BlobInfo>> SetMetadataAsync(string name, IDictionary<string, string> metadata, BlobRequestConditions? conditions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Operations.Add($"setMetadata:{name}");
            SetMetadataCalls.Add(new(
                name,
                conditions?.IfMatch ?? default,
                conditions?.IfNoneMatch ?? default,
                new Dictionary<string, string>(metadata)));
            BeforeSetMetadata?.Invoke(name, metadata, conditions);
            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Blob does not exist.");
            }

            ThrowIfConditionsFail(name, conditions);
            if (FailNextSetMetadata)
            {
                FailNextSetMetadata = false;
                throw new RequestFailedException(500, "Set metadata failed.");
            }

            _metadataCount++;
            blob.Metadata = new Dictionary<string, string>(metadata);
            blob.ETag = new ETag($"\"metadata-{_metadataCount}\"");
            return Task.FromResult(Response.FromValue(BlobsModelFactory.BlobInfo(blob.ETag, default), TestResponse.Instance));
        }

        private Task<Response<bool>> DeleteIfExistsAsync(string name, BlobRequestConditions? conditions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Operations.Add($"delete:{name}");
            DeleteCalls.Add(new(name, conditions?.IfMatch ?? default, conditions?.IfNoneMatch ?? default));
            BeforeDelete?.Invoke(name, conditions);
            if (!_blobs.TryGetValue(name, out _))
            {
                return Task.FromResult(Response.FromValue(false, TestResponse.Instance));
            }

            ThrowIfConditionsFail(name, conditions);
            _blobs.Remove(name);
            return Task.FromResult(Response.FromValue(true, TestResponse.Instance));
        }

        private Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(string name, BlobDownloadOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DownloadCalls.Add(new(name));
            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Blob does not exist.");
            }

            var details = BlobsModelFactory.BlobDownloadDetails(
                blobType: BlobType.Append,
                contentLength: blob.Content.Length,
                contentType: blob.ContentType,
                metadata: blob.Metadata,
                blobCommittedBlockCount: blob.CommittedBlockCount,
                isSealed: blob.IsSealed,
                eTag: blob.ETag);
            var result = BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(blob.Content), details);
            return Task.FromResult(Response.FromValue(result, TestResponse.Instance));
        }

        private Task<Response<BlobProperties>> GetPropertiesAsync(string name, BlobRequestConditions? conditions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            PropertiesCalls.Add(new(name, conditions?.IfMatch ?? default, conditions?.IfNoneMatch ?? default));
            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Blob does not exist.");
            }

            ThrowIfConditionsFail(name, conditions);

            var result = BlobsModelFactory.BlobProperties(
                contentLength: blob.Content.Length,
                contentType: blob.ContentType,
                eTag: blob.ETag,
                blobCommittedBlockCount: blob.CommittedBlockCount,
                blobCopyStatus: default(CopyStatus?),
                blobType: BlobType.Append,
                metadata: blob.Metadata,
                isSealed: blob.IsSealed,
                immutabilityPolicy: null,
                hasLegalHold: false);
            return Task.FromResult(Response.FromValue(result, TestResponse.Instance));
        }

        private void ThrowIfConditionsFail(string name, BlobRequestConditions? conditions)
        {
            if (conditions is null)
            {
                return;
            }

            var exists = _blobs.TryGetValue(name, out var blob);
            if (conditions.IfNoneMatch == ETag.All && exists)
            {
                throw new RequestFailedException(409, "Blob already exists.");
            }

            if (conditions.IfMatch is { } ifMatch && ifMatch != default && (!exists || ifMatch != blob!.ETag))
            {
                throw new RequestFailedException(412, "ETag mismatch.");
            }
        }

        private sealed class FakeAppendBlobClient(FakeAppendBlobStore store, string name) : AppendBlobClient
        {
            public override string BlobContainerName => "container";

            public override string Name => name;

            public override int AppendBlobMaxAppendBlockBytes => (int)AzureBlobJournalStorage.MaxAppendBlockBytes;

            public override int AppendBlobMaxBlocks => 50_000;

            public override Task<Response<BlobContentInfo>> CreateAsync(AppendBlobCreateOptions options, CancellationToken cancellationToken = default)
                => store.CreateAsync(name, options, cancellationToken);

            public override Task<Response<BlobAppendInfo>> AppendBlockAsync(Stream content, AppendBlobAppendBlockOptions options, CancellationToken cancellationToken = default)
                => store.AppendBlockAsync(name, content, options, cancellationToken);

            public override Task<Response<BlobInfo>> SealAsync(AppendBlobRequestConditions conditions = default!, CancellationToken cancellationToken = default)
                => store.SealAsync(name, conditions, cancellationToken);

            public override Task<Response<BlobInfo>> SetMetadataAsync(IDictionary<string, string> metadata, BlobRequestConditions conditions = default!, CancellationToken cancellationToken = default)
                => store.SetMetadataAsync(name, metadata, conditions, cancellationToken);

            public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None, BlobRequestConditions conditions = default!, CancellationToken cancellationToken = default)
                => store.DeleteIfExistsAsync(name, conditions, cancellationToken);

            public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(BlobDownloadOptions? options = null, CancellationToken cancellationToken = default)
                => store.DownloadStreamingAsync(name, options, cancellationToken);

            public override Task<Response<BlobProperties>> GetPropertiesAsync(BlobRequestConditions conditions = default!, CancellationToken cancellationToken = default)
                => store.GetPropertiesAsync(name, conditions, cancellationToken);
        }
    }

    private sealed class FakeBlockBlobStore
    {
        private readonly Dictionary<string, StoredBlockBlob> _blobs = [];
        private int _uploadCount;

        public bool FailNextUpload { get; set; }

        public List<BlockUploadCall> UploadCalls { get; } = [];

        public List<BlockDownloadCall> DownloadCalls { get; } = [];

        public List<BlockDeleteCall> DeleteCalls { get; } = [];

        public BlockBlobClient GetBlockBlobClient(string name) => new FakeBlockBlobClient(this, name);

        public void Add(string name, byte[] content, ETag eTag, IDictionary<string, string> metadata)
            => _blobs[name] = new StoredBlockBlob(content, eTag, new Dictionary<string, string>(metadata), ContentType: null);

        public bool Exists(string name) => _blobs.ContainsKey(name);

        private async Task<Response<BlobContentInfo>> UploadAsync(string name, Stream content, BlobUploadOptions options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, cancellationToken);
            var payload = buffer.ToArray();
            UploadCalls.Add(new(
                name,
                options.Conditions?.IfMatch ?? default,
                options.Conditions?.IfNoneMatch ?? default,
                options.HttpHeaders?.ContentType,
                options.Metadata is null ? new Dictionary<string, string>() : new Dictionary<string, string>(options.Metadata),
                payload));

            if (options.Conditions?.IfNoneMatch == ETag.All && _blobs.ContainsKey(name))
            {
                throw new RequestFailedException(409, "Blob already exists.");
            }

            if (FailNextUpload)
            {
                FailNextUpload = false;
                throw new RequestFailedException(500, "Checkpoint upload failed.");
            }

            _uploadCount++;
            var eTag = new ETag($"\"checkpoint-{_uploadCount}\"");
            _blobs[name] = new StoredBlockBlob(
                payload,
                eTag,
                options.Metadata is null ? [] : new Dictionary<string, string>(options.Metadata),
                options.HttpHeaders?.ContentType);
            return Response.FromValue(
                BlobsModelFactory.BlobContentInfo(eTag, default, null, null, null, null, payload.Length),
                TestResponse.Instance);
        }

        private Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(string name, BlobDownloadOptions? options, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var ifMatch = options?.Conditions?.IfMatch ?? default;
            DownloadCalls.Add(new(name, ifMatch));

            if (!_blobs.TryGetValue(name, out var blob))
            {
                throw new RequestFailedException(404, "Checkpoint does not exist.");
            }

            if (ifMatch != default && ifMatch != blob.ETag)
            {
                throw new RequestFailedException(412, "Checkpoint ETag mismatch.");
            }

            var details = BlobsModelFactory.BlobDownloadDetails(
                blobType: BlobType.Block,
                contentLength: blob.Content.Length,
                contentType: blob.ContentType,
                metadata: blob.Metadata,
                eTag: blob.ETag);
            var result = BlobsModelFactory.BlobDownloadStreamingResult(new MemoryStream(blob.Content), details);
            return Task.FromResult(Response.FromValue(result, TestResponse.Instance));
        }

        private Task<Response<bool>> DeleteIfExistsAsync(string name, BlobRequestConditions? conditions, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            DeleteCalls.Add(new(name, conditions?.IfMatch ?? default, conditions?.IfNoneMatch ?? default));

            if (!_blobs.TryGetValue(name, out var blob))
            {
                return Task.FromResult(Response.FromValue(false, TestResponse.Instance));
            }

            if (conditions?.IfMatch is { } ifMatch && ifMatch != default && ifMatch != blob.ETag)
            {
                throw new RequestFailedException(412, "Checkpoint ETag mismatch.");
            }

            _blobs.Remove(name);
            return Task.FromResult(Response.FromValue(true, TestResponse.Instance));
        }

        private sealed class FakeBlockBlobClient(FakeBlockBlobStore store, string name) : BlockBlobClient
        {
            public override string BlobContainerName => "container";

            public override string Name => name;

            public override Task<Response<BlobContentInfo>> UploadAsync(Stream content, BlobUploadOptions options, CancellationToken cancellationToken = default)
                => store.UploadAsync(name, content, options, cancellationToken);

            public override Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(BlobDownloadOptions? options = null, CancellationToken cancellationToken = default)
                => store.DownloadStreamingAsync(name, options, cancellationToken);

            public override Task<Response<bool>> DeleteIfExistsAsync(DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None, BlobRequestConditions conditions = default!, CancellationToken cancellationToken = default)
                => store.DeleteIfExistsAsync(name, conditions, cancellationToken);
        }
    }

    private sealed record CreateCall(string Name, ETag IfMatch, ETag IfNoneMatch, string? ContentType, IDictionary<string, string> Metadata);

    private sealed record AppendCall(string Name, ETag IfMatch, ETag IfNoneMatch, byte[] Payload);

    private sealed record SealCall(string Name, ETag IfMatch);

    private sealed record SetMetadataCall(string Name, ETag IfMatch, ETag IfNoneMatch, IDictionary<string, string> Metadata);

    private sealed record DeleteCall(string Name, ETag IfMatch, ETag IfNoneMatch);

    private sealed record DownloadCall(string Name);

    private sealed record GetPropertiesCall(string Name, ETag IfMatch, ETag IfNoneMatch);

    private sealed record BlockUploadCall(string Name, ETag IfMatch, ETag IfNoneMatch, string? ContentType, IDictionary<string, string> Metadata, byte[] Payload);

    private sealed record BlockDownloadCall(string Name, ETag IfMatch);

    private sealed record BlockDeleteCall(string Name, ETag IfMatch, ETag IfNoneMatch);

    private sealed class StoredAppendBlob(
        byte[] content,
        ETag eTag,
        IDictionary<string, string> metadata,
        string? ContentType,
        int CommittedBlockCount,
        bool IsSealed)
    {
        public byte[] Content { get; set; } = content;

        public ETag ETag { get; set; } = eTag;

        public IDictionary<string, string> Metadata { get; set; } = metadata;

        public string? ContentType { get; } = ContentType;

        public int CommittedBlockCount { get; set; } = CommittedBlockCount;

        public bool IsSealed { get; set; } = IsSealed;
    }

    private sealed record StoredBlockBlob(byte[] Content, ETag ETag, IDictionary<string, string> Metadata, string? ContentType);

    private sealed class TestResponse : Response
    {
        public static TestResponse Instance { get; } = new();

        public override int Status => 200;

        public override string ReasonPhrase => "OK";

        public override Stream? ContentStream { get; set; }

        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders() => [];

        protected override bool TryGetHeader(string name, out string value)
        {
            value = string.Empty;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, out IEnumerable<string> values)
        {
            values = [];
            return false;
        }
    }
}
