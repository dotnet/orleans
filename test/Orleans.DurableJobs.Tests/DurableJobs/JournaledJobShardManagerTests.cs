using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Diagnostics.Metrics;
using System.Net;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans.Configuration.Internal;
using Orleans.Durable.Jobs;
using Orleans.Hosting;
using Orleans.Durable.Journaling;
using Orleans.Durable.Journaling.Json;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Xunit;

namespace Tester.DurableJobs;

[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("DurableJobs")]
[TestCategory("BVT"), TestCategory("DurableJobs")]
public partial class JournaledJobShardManagerTests
{
    [Fact]
    public async Task ReleasedShard_IsClaimedClosedAndReplayedFromJournal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5000), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5001), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var end = start.AddHours(1);
        var shard = await manager1.CreateShardAsync(
            start,
            end,
            new Dictionary<string, string> { ["Purpose"] = "JournaledManagerTest" },
            cancellationToken);

        var scheduled = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target"),
            JobName = "job",
            DueTime = DateTimeOffset.UtcNow.AddSeconds(-1),
            Metadata = new Dictionary<string, string> { ["Kind"] = "Replay" }
        }, cancellationToken);
        Assert.NotNull(scheduled);

        await manager1.UnregisterShardAsync(shard, cancellationToken);

        var claimed = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        var claimedShard = Assert.Single(claimed);
        Assert.True(claimedShard.IsAddingCompleted);
        Assert.Equal("JournaledManagerTest", claimedShard.Metadata!["Purpose"]);

        var rejected = await claimedShard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target2"),
            JobName = "new-job",
            DueTime = DateTimeOffset.UtcNow,
            Metadata = null
        }, cancellationToken);
        Assert.Null(rejected);

        var consumed = new List<IJobRunContext>();
        await foreach (var jobContext in claimedShard.ConsumeDurableJobsAsync().WithCancellation(cancellationToken))
        {
            consumed.Add(jobContext);
            await claimedShard.RemoveJobAsync(jobContext.Job.Id, cancellationToken);
        }

        var replayed = Assert.Single(consumed);
        Assert.Equal(scheduled.Id, replayed.Job.Id);
        Assert.Equal("Replay", replayed.Job.Metadata!["Kind"]);
        Assert.Equal(1, replayed.DequeueCount);

        await manager2.UnregisterShardAsync(claimedShard, cancellationToken);
        Assert.Empty(await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RetryExhaustion_RemovesJobAcrossShardTakeover(bool missingTarget)
    {
        var token = TestContext.Current.CancellationToken;
        using var services = CreateServices(new VolatileJournalStorageProvider());
        var membership = new TestClusterMembershipService();
        var first = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5000), 0);
        var second = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5001), 0);
        membership.SetSiloStatus(first, SiloStatus.Active);
        membership.SetSiloStatus(second, SiloStatus.Active);
        var writer = CreateManager(services, membership, first);
        var reader = CreateManager(services, membership, second);
        var now = DateTimeOffset.UtcNow;
        var shard = await writer.CreateShardAsync(now.AddMinutes(-1), now.AddHours(1), new Dictionary<string, string>(), token);
        var job = await ScheduleJobAsync(shard, "exhausted", token);
        await writer.UnregisterShardAsync(shard, token);
        var claimed = Assert.Single(await reader.AssignJobShardsAsync(now.AddHours(1), int.MaxValue, token));
        var factory = Substitute.For<IInternalGrainFactory>();
        var receiver = Substitute.For<IDurableJobReceiverExtension>();
        factory.GetGrain<IDurableJobReceiverExtension>(job.TargetGrainId).Returns(receiver);
        var failure = new InvalidOperationException("Delivery failed.");
        receiver.HandleDurableJobAsync(Arg.Any<IJobRunContext>(), Arg.Any<CancellationToken>())
            .Returns(_ => missingTarget
                ? ValueTask.FromException<DurableJobRunResult>(failure)
                : ValueTask.FromResult(DurableJobRunResult.Failed(failure)));
        var attempts = new List<int>();
        var options = Options.Create(new DurableJobsOptions
        {
            ShouldRetry = (context, exception) =>
            {
                Assert.Same(failure, exception);
                attempts.Add(context.DequeueCount);
                return context.DequeueCount == 1 ? now : null;
            }
        });
        var executor = new ShardExecutor(factory, options, Substitute.For<IOverloadDetector>(), NullLogger<ShardExecutor>.Instance);
        await executor.RunShardAsync(claimed, token).WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.Equal(new[] { 1, 2 }, attempts);
        Assert.Equal(0, await claimed.GetJobCountAsync());
        await reader.UnregisterShardAsync(claimed, token);
        Assert.Empty(await writer.AssignJobShardsAsync(now.AddHours(1), int.MaxValue, token));
    }

    [Fact]
    public async Task EmptyShard_IsDeletedWhenUnregistered()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5010), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);

        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var shard = await manager.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "EmptyShardDelete" },
            cancellationToken);
        var storageId = ((JournaledJobShard)shard).StorageId;

        Assert.NotNull(await storageProvider.CreateStorage(storageId).GetMetadataAsync(cancellationToken));

        await manager.UnregisterShardAsync(shard, cancellationToken);

        Assert.Null(await storageProvider.CreateStorage(storageId).GetMetadataAsync(cancellationToken));
        Assert.Empty(await ToListAsync(storageProvider.ListAsync(
            new() { Prefix = JobShardId.StoragePrefix },
            cancellationToken), cancellationToken));
    }

    [Fact]
    public async Task AssignJobShardsAsync_OpensOnlyShardNamespaceDescendants()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new CountingJournalStorageProvider(delayAppends: false);
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5011), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(services, membership, silo);
        var start = new DateTimeOffset(2026, 9, 9, 0, 0, 0, TimeSpan.Zero);
        var shard = await manager.CreateShardAsync(start, start.AddHours(1), new Dictionary<string, string>(), cancellationToken);
        foreach (var id in new[] { "jobs/shards", "jobs/shards-extra/unrelated", "jobs/shards2/unrelated" })
        {
            await storageProvider.CreateStorage(new(id)).CreateIfNotExistsAsync(cancellationToken: cancellationToken);
        }

        storageProvider.OpenedJournalIds.Clear();
        var assigned = await manager.AssignJobShardsAsync(start.AddHours(1), int.MaxValue, cancellationToken);

        Assert.Same(shard, Assert.Single(assigned));
        Assert.Equal(JobShardId.StoragePrefix.Value + "/", storageProvider.LastListPrefix.Value);
        Assert.Empty(storageProvider.OpenedJournalIds);
        await manager.UnregisterShardAsync(shard, cancellationToken);
    }

    [Fact]
    public async Task ClosedLocalShard_CanStillPersistRemovals()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5015), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);

        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "ClosedLocalShard" },
            cancellationToken);
        var scheduled = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target"),
            JobName = "closed-local-job",
            DueTime = DateTimeOffset.UtcNow.AddSeconds(-1),
            Metadata = null
        }, cancellationToken);
        Assert.NotNull(scheduled);

        await shard.MarkAsCompleteAsync(cancellationToken);
        await manager.UnregisterShardAsync(shard, cancellationToken);

        var reopenedManager = CreateManager(services, membership, silo);
        var reopened = await reopenedManager.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        shard = Assert.Single(reopened);
        Assert.True(shard.IsAddingCompleted);

        var rejected = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target2"),
            JobName = "rejected-job",
            DueTime = DateTimeOffset.UtcNow,
            Metadata = null
        }, cancellationToken);
        Assert.Null(rejected);

        await foreach (var jobContext in shard.ConsumeDurableJobsAsync().WithCancellation(cancellationToken))
        {
            Assert.Equal(scheduled.Id, jobContext.Job.Id);
            Assert.Equal(
                DurableJobMutationResult.Applied,
                await shard.RemoveJobAsync(jobContext.Job.Id, cancellationToken));
        }

        Assert.Equal(0, await shard.GetJobCountAsync());
        await reopenedManager.UnregisterShardAsync(shard, cancellationToken);
    }

    [Fact]
    public async Task ConcurrentSchedules_ArePersistedInStorageBatches()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        const int JobCount = 32;
        var storageProvider = new CountingJournalStorageProvider(delayAppends: true);
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5016), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var end = start.AddHours(1);
        var shard = await manager.CreateShardAsync(
            start,
            end,
            new Dictionary<string, string> { ["Purpose"] = "ConcurrentBatching" },
            cancellationToken);
        var observedBatchSizes = new ConcurrentBag<long>();
        using var listener = CreateStorageBatchSizeListener(observedBatchSizes);

        var scheduleTasks = Enumerable.Range(0, JobCount)
            .Select(index => shard.TryScheduleJobAsync(new()
            {
                Target = GrainId.Create("type", $"target-{index}"),
                JobName = $"batched-job-{index}",
                DueTime = start.AddSeconds(1),
                Metadata = null
            }, cancellationToken))
            .ToArray();

        await storageProvider.AppendStarted.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        storageProvider.AllowAppends();
        var scheduledJobs = await Task.WhenAll(scheduleTasks).WaitAsync(
            TimeSpan.FromSeconds(5),
            cancellationToken);

        Assert.All(scheduledJobs, job => Assert.NotNull(job));
        Assert.True(
            storageProvider.AppendCount < JobCount,
            $"Expected fewer storage appends than scheduled jobs, but saw {storageProvider.AppendCount} appends for {JobCount} jobs.");
        Assert.Contains(observedBatchSizes, size => size > 1);

        await manager.UnregisterShardAsync(shard, cancellationToken);

        var reopenedManager = CreateManager(services, membership, silo);
        var reopened = await reopenedManager.AssignJobShardsAsync(end, int.MaxValue, cancellationToken);
        var reopenedShard = Assert.Single(reopened);
        var consumed = new List<IJobRunContext>();
        await foreach (var jobContext in reopenedShard.ConsumeDurableJobsAsync().WithCancellation(cancellationToken))
        {
            consumed.Add(jobContext);
            await reopenedShard.RemoveJobAsync(jobContext.Job.Id, cancellationToken);
        }

        Assert.Equal(JobCount, consumed.Count);
        Assert.Subset(
            consumed.Select(context => context.Job.Id).ToHashSet(StringComparer.Ordinal),
            scheduledJobs.Select(job => job!.Id).ToHashSet(StringComparer.Ordinal));

        await reopenedManager.UnregisterShardAsync(reopenedShard, cancellationToken);
    }

    [Fact]
    public async Task ConcurrentSchedules_WhenOneRequestIsInvalid_PersistsOtherRequests()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        const int JobCount = 8;
        const int InvalidIndex = 3;
        var storageProvider = new CountingJournalStorageProvider(delayAppends: true);
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5017), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var end = start.AddHours(1);
        var shard = await manager.CreateShardAsync(
            start,
            end,
            new Dictionary<string, string> { ["Purpose"] = "ConcurrentBatchingInvalidItem" },
            cancellationToken);

        var scheduleTasks = Enumerable.Range(0, JobCount)
            .Select(index => shard.TryScheduleJobAsync(new()
            {
                Target = GrainId.Create("type", $"target-{index}"),
                JobName = $"batched-job-{index}",
                DueTime = index == InvalidIndex ? end.AddSeconds(1) : start.AddSeconds(1),
                Metadata = null
            }, cancellationToken))
            .ToArray();

        await storageProvider.AppendStarted.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        storageProvider.AllowAppends();
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => scheduleTasks[InvalidIndex].WaitAsync(
            TimeSpan.FromSeconds(5),
            cancellationToken));
        var scheduledJobs = await Task.WhenAll(scheduleTasks.Where((_, index) => index != InvalidIndex)).WaitAsync(
            TimeSpan.FromSeconds(5),
            cancellationToken);

        Assert.All(scheduledJobs, job => Assert.NotNull(job));
        Assert.True(
            storageProvider.AppendCount < JobCount,
            $"Expected fewer storage appends than scheduled jobs, but saw {storageProvider.AppendCount} appends for {JobCount - 1} valid jobs.");

        await manager.UnregisterShardAsync(shard, cancellationToken);

        var reopenedManager = CreateManager(services, membership, silo);
        var reopened = await reopenedManager.AssignJobShardsAsync(end, int.MaxValue, cancellationToken);
        var reopenedShard = Assert.Single(reopened);
        var consumed = new List<IJobRunContext>();
        await foreach (var jobContext in reopenedShard.ConsumeDurableJobsAsync().WithCancellation(cancellationToken))
        {
            consumed.Add(jobContext);
            await reopenedShard.RemoveJobAsync(jobContext.Job.Id, cancellationToken);
        }

        Assert.Equal(JobCount - 1, consumed.Count);
        await reopenedManager.UnregisterShardAsync(reopenedShard, cancellationToken);
    }

    [Fact]
    public async Task AttemptReservation_WaitsForPrecedingRemovalToPersist()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new CountingJournalStorageProvider(delayAppends: false);
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5018), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(
            services,
            membership,
            silo,
            new DurableJobsOptions { ShardBatchLingerDelay = TimeSpan.FromMilliseconds(100) });
        var start = DateTimeOffset.UtcNow.AddMinutes(-1);
        var shard = await manager.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "AttemptReservationPersistence" },
            cancellationToken);
        var scheduled = await ScheduleJobAsync(shard, "attempt-reservation-persistence", cancellationToken);
        await using var enumerator = shard.ConsumeDurableJobsAsync().GetAsyncEnumerator(cancellationToken);
        Assert.True(await enumerator.MoveNextAsync());
        var jobContext = enumerator.Current;

        storageProvider.BlockAppends();
        var removeTask = shard.RemoveJobAsync(scheduled.Id, cancellationToken);
        var startAttemptTask = shard.TryStartAttemptAsync(jobContext, cancellationToken);

        await storageProvider.AppendStarted.WaitAsync(TimeSpan.FromSeconds(5), cancellationToken);
        Assert.False(startAttemptTask.IsCompleted);

        storageProvider.AllowAppends();
        Assert.Equal(DurableJobMutationResult.Applied, await removeTask);
        Assert.Equal(DurableJobMutationResult.JobNotFound, await startAttemptTask);

        await manager.UnregisterShardAsync(shard, cancellationToken);
    }

    [Fact]
    public async Task DeadOwnerShard_IsAdoptedClosedAndReplayedFromJournal()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5020), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5021), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager1.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "DeadOwnerAdoption" },
            cancellationToken);
        var scheduled = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target"),
            JobName = "dead-owner-job",
            DueTime = DateTimeOffset.UtcNow.AddSeconds(-1),
            Metadata = new Dictionary<string, string> { ["Kind"] = "Adopted" }
        }, cancellationToken);
        Assert.NotNull(scheduled);

        membership.SetSiloStatus(silo1, SiloStatus.Dead);

        var claimed = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        var claimedShard = Assert.Single(claimed);
        Assert.True(claimedShard.IsAddingCompleted);
        Assert.Equal("DeadOwnerAdoption", claimedShard.Metadata!["Purpose"]);
        Assert.Equal(silo2, await manager2.GetShardOwnerAsync(claimedShard.Id, cancellationToken));

        var consumed = new List<IJobRunContext>();
        await foreach (var jobContext in claimedShard.ConsumeDurableJobsAsync().WithCancellation(cancellationToken))
        {
            consumed.Add(jobContext);
            await claimedShard.RemoveJobAsync(jobContext.Job.Id, cancellationToken);
        }

        var replayed = Assert.Single(consumed);
        Assert.Equal(scheduled.Id, replayed.Job.Id);
        Assert.Equal("Adopted", replayed.Job.Metadata!["Kind"]);
        Assert.Equal(1, replayed.DequeueCount);

        await manager2.UnregisterShardAsync(claimedShard, cancellationToken);
        await shard.DisposeAsync();
    }

    [Fact]
    public async Task DeadOwnerShard_IsPoisonedAfterAdoptionLimitExceeded()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5030), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5031), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2, new DurableJobsOptions { MaxAdoptedCount = 0 });
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager1.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "PoisonedShard" },
            cancellationToken);
        var scheduled = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", "target"),
            JobName = "poisoned-job",
            DueTime = DateTimeOffset.UtcNow.AddSeconds(-1),
            Metadata = null
        }, cancellationToken);
        Assert.NotNull(scheduled);

        membership.SetSiloStatus(silo1, SiloStatus.Dead);

        Assert.Empty(await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken));
        Assert.Null(await manager2.GetShardOwnerAsync(shard.Id, cancellationToken));
        Assert.Empty(await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken));

        await shard.DisposeAsync();
    }

    [Fact]
    public async Task LiveLocalShard_IsReturnedAndRemainsWritable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5040), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);

        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "LiveShard" },
            cancellationToken);

        await ScheduleJobAsync(shard, "first-live-job", cancellationToken);

        var assigned = await manager.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        var assignedShard = Assert.Single(assigned);
        Assert.Equal(shard.Id, assignedShard.Id);
        Assert.False(assignedShard.IsAddingCompleted);
        Assert.Equal("LiveShard", assignedShard.Metadata!["Purpose"]);

        await ScheduleJobAsync(assignedShard, "second-live-job", cancellationToken);
        Assert.Equal(2, await assignedShard.GetJobCountAsync());

        await DrainAndUnregisterAsync(manager, assignedShard, cancellationToken, expectedJobs: 2);
    }

    [Fact]
    public async Task ShardCreatedFromCallerScheduler_PersistsOnThreadPool()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var appendSchedulers = new ConcurrentQueue<TaskScheduler>();
        var storageProvider = new CountingJournalStorageProvider(delayAppends: false, _ =>
        {
            appendSchedulers.Enqueue(TaskScheduler.Current);
            return ValueTask.CompletedTask;
        });
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5045), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(services, membership, silo);
        var callerScheduler = new ConcurrentExclusiveSchedulerPair().ExclusiveScheduler;
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);

        var shard = await Task.Factory.StartNew(
            () => manager.CreateShardAsync(start, start.AddHours(1), new Dictionary<string, string>(), cancellationToken),
            cancellationToken,
            TaskCreationOptions.None,
            callerScheduler).Unwrap();
        await ScheduleJobAsync(shard, "caller-scheduler-job", cancellationToken);

        Assert.NotEmpty(appendSchedulers);
        Assert.All(appendSchedulers, scheduler => Assert.Same(TaskScheduler.Default, scheduler));
        await DrainAndUnregisterAsync(manager, shard, cancellationToken, expectedJobs: 1);
    }

    [Fact]
    public async Task ShardCreatedWithCallerAsyncLocal_ProcessesOperationsWithoutCallerExecutionContext()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new CountingJournalStorageProvider(delayAppends: false);
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5046), 0);
        membership.SetSiloStatus(silo, SiloStatus.Active);
        var manager = CreateManager(services, membership, silo);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var callerValue = new object();
        var callerAsyncLocal = new AsyncLocal<object?>();
        var processorValues = new ConcurrentQueue<object?>();
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Microsoft.Orleans" && instrument.Name == "orleans-durablejobs-storage-batch-size")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, _, _, _) => processorValues.Enqueue(callerAsyncLocal.Value));
        listener.Start();

        var shard = await Task.Run(
            () =>
            {
                callerAsyncLocal.Value = callerValue;
                return manager.CreateShardAsync(start, start.AddHours(1), new Dictionary<string, string>(), cancellationToken);
            },
            cancellationToken);
        await ScheduleJobAsync(shard, "caller-async-local-job", cancellationToken);

        Assert.NotEmpty(processorValues);
        Assert.All(processorValues, Assert.Null);
        await DrainAndUnregisterAsync(manager, shard, cancellationToken, expectedJobs: 1);
    }

    [Fact]
    public async Task ActiveRemoteOwnerShard_IsNotClaimedUntilOwnerDies()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5050), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5051), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager1.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string> { ["Purpose"] = "ActiveOwner" },
            cancellationToken);
        await ScheduleJobAsync(shard, "active-owner-job", cancellationToken);

        Assert.Empty(await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken));
        Assert.Equal(silo1, await manager2.GetShardOwnerAsync(shard.Id, cancellationToken));

        membership.SetSiloStatus(silo1, SiloStatus.Dead);

        var adopted = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        var adoptedShard = Assert.Single(adopted);
        Assert.True(adoptedShard.IsAddingCompleted);
        Assert.Equal("ActiveOwner", adoptedShard.Metadata!["Purpose"]);
        Assert.Equal(silo2, await manager2.GetShardOwnerAsync(adoptedShard.Id, cancellationToken));

        await DrainAndUnregisterAsync(manager2, adoptedShard, cancellationToken);
        await shard.DisposeAsync();
    }

    [Fact]
    public async Task ShardMetadata_RoundTripsKeysRequiringEncoding()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5060), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5061), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        var shard = await manager1.CreateShardAsync(
            start,
            start.AddHours(1),
            new Dictionary<string, string>
            {
                ["key/with/slashes"] = "slash-value",
                ["key+with=base64"] = "base64-value"
            },
            cancellationToken);
        await ScheduleJobAsync(shard, "metadata-job", cancellationToken);
        await manager1.UnregisterShardAsync(shard, cancellationToken);

        var assigned = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        var assignedShard = Assert.Single(assigned);
        Assert.Equal("slash-value", assignedShard.Metadata!["key/with/slashes"]);
        Assert.Equal("base64-value", assignedShard.Metadata["key+with=base64"]);

        await DrainAndUnregisterAsync(manager2, assignedShard, cancellationToken);
    }

    [Fact]
    public async Task SlowStart_LimitsOrphanedShardClaims()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var storageProvider = new VolatileJournalStorageProvider();
        using var services = CreateServices(storageProvider);
        var membership = new TestClusterMembershipService();
        var silo1 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5070), 0);
        var silo2 = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5071), 0);
        membership.SetSiloStatus(silo1, SiloStatus.Active);
        membership.SetSiloStatus(silo2, SiloStatus.Active);

        var manager1 = CreateManager(services, membership, silo1);
        var manager2 = CreateManager(services, membership, silo2);
        var start = DateTimeOffset.UtcNow.AddSeconds(-5);
        for (var i = 0; i < 3; i++)
        {
            var shard = await manager1.CreateShardAsync(
                start,
                start.AddHours(1),
                new Dictionary<string, string> { ["Index"] = i.ToString() },
                cancellationToken);
            await ScheduleJobAsync(shard, $"orphaned-job-{i}", cancellationToken);
            await manager1.UnregisterShardAsync(shard, cancellationToken);
        }

        Assert.Empty(await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), maxNewClaims: 0, cancellationToken));

        var firstClaim = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), maxNewClaims: 1, cancellationToken);
        var firstShard = Assert.Single(firstClaim);
        await DrainAndUnregisterAsync(manager2, firstShard, cancellationToken);

        var remainingClaims = await manager2.AssignJobShardsAsync(DateTimeOffset.UtcNow.AddHours(1), int.MaxValue, cancellationToken);
        Assert.Equal(2, remainingClaims.Count);
        foreach (var shard in remainingClaims)
        {
            await DrainAndUnregisterAsync(manager2, shard, cancellationToken);
        }
    }

    private static ServiceProvider CreateServices(IJournalStorageProvider storageProvider, TimeProvider? timeProvider = null, IJournalStorageCatalog? catalog = null)
    {
        var builder = new TestSiloBuilder();
        builder.AddJournaling();
        builder.UseJsonJournalFormat(options => options.AddTypeInfoResolver(DurableJobsJsonContext.Default));
        builder.Services.AddLogging();
        builder.Services.AddSingleton(timeProvider ?? TimeProvider.System);
        builder.Services.AddKeyedSingleton<TimeProvider>(KeyedService.AnyKey, static (sp, _) => sp.GetRequiredService<TimeProvider>());
        builder.Services.AddSingleton<IJournalStorageProvider>(storageProvider);
        builder.Services.AddSingleton(catalog ?? (IJournalStorageCatalog)storageProvider);
        return builder.Services.BuildServiceProvider();
    }

    private static MeterListener CreateStorageBatchSizeListener(ConcurrentBag<long> observedBatchSizes)
    {
        var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, meterListener) =>
        {
            if (instrument.Meter.Name == "Microsoft.Orleans" && instrument.Name == "orleans-durablejobs-storage-batch-size")
            {
                meterListener.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>((_, measurement, _, _) => observedBatchSizes.Add(measurement));
        listener.Start();
        return listener;
    }

    private sealed class CountingJournalStorageProvider : IJournalStorageProvider, IJournalStorageCatalog
    {
        public ConcurrentQueue<JournalId> MetadataReads { get; } = new();
        public ConcurrentQueue<(JournalId Id, string? ExpectedETag)> MetadataUpdates { get; } = new();
        public ConcurrentQueue<JournalId> JournalReads { get; } = new();
        public ConcurrentQueue<JournalId> JournalAppends { get; } = new();
        public ConcurrentQueue<JournalId> JournalDeletes { get; } = new();
        public ConcurrentQueue<JournalId> JournalReplacements { get; } = new();
        public List<JournalCatalogListOptions?> ListRequests { get; } = [];
        public Func<JournalCatalogListOptions?, CancellationToken, IAsyncEnumerable<JournalCatalogEntry>>? ListOverride { get; set; }
        public Func<JournalId, CancellationToken, ValueTask>? BeforeMetadataRead { get; set; }
        public Func<JournalId, IJournalMetadata?, CancellationToken, ValueTask>? AfterMetadataUpdate { get; set; }
        public bool OmitMetadataETags { get; set; }
        private readonly VolatileJournalStorageProvider _inner = new();
        private readonly Func<CancellationToken, ValueTask>? _onAppend;
        private readonly object _appendGate = new();
        private bool _delayAppends;
        private TaskCompletionSource _appendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource _allowAppends = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _appendCount;

        public CountingJournalStorageProvider(bool delayAppends, Func<CancellationToken, ValueTask>? onAppend = null)
        {
            _delayAppends = delayAppends;
            _onAppend = onAppend;
        }

        public Task AppendStarted
        {
            get
            {
                lock (_appendGate)
                {
                    return _appendStarted.Task;
                }
            }
        }

        public int AppendCount => Volatile.Read(ref _appendCount);

        public ConcurrentBag<JournalId> OpenedJournalIds { get; } = new();
        public JournalId LastListPrefix { get; private set; }

        public void BlockAppends()
        {
            lock (_appendGate)
            {
                _appendStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _allowAppends = new(TaskCreationOptions.RunContinuationsAsynchronously);
                _delayAppends = true;
            }
        }

        public void AllowAppends()
        {
            lock (_appendGate)
            {
                _delayAppends = false;
                _allowAppends.TrySetResult();
            }
        }

        public IJournalStorage CreateStorage(JournalId journalId)
        {
            OpenedJournalIds.Add(journalId);
            return new CountingJournalStorage(this, journalId, _inner.CreateStorage(journalId));
        }

        public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default)
        {
            ListRequests.Add(options);
            LastListPrefix = options?.Prefix ?? default;
            return ListOverride?.Invoke(options, cancellationToken) ?? _inner.ListAsync(options, cancellationToken);
        }

        private async ValueTask OnAppendAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _appendCount);
            Task? waitTask;
            lock (_appendGate)
            {
                _appendStarted.TrySetResult();
                waitTask = _delayAppends ? _allowAppends.Task : null;
            }

            if (waitTask is not null)
            {
                await waitTask.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            if (_onAppend is { } onAppend)
            {
                await onAppend(cancellationToken).ConfigureAwait(false);
            }
        }

        private sealed class CountingJournalStorage(CountingJournalStorageProvider owner, JournalId journalId, IJournalStorage inner) : IJournalStorage
        {
            public bool IsCompactionRequested => inner.IsCompactionRequested;

            public ValueTask<bool> CreateIfNotExistsAsync(IReadOnlyDictionary<string, string>? metadata = null, CancellationToken cancellationToken = default)
                => inner.CreateIfNotExistsAsync(metadata, cancellationToken);

            public async ValueTask<IJournalMetadata?> GetMetadataAsync(CancellationToken cancellationToken = default)
            {
                owner.MetadataReads.Enqueue(journalId);
                if (owner.BeforeMetadataRead is { } beforeRead)
                {
                    await beforeRead(journalId, cancellationToken);
                }

                var metadata = await inner.GetMetadataAsync(cancellationToken);
                return owner.OmitMetadataETags && metadata is not null
                    ? new JournalMetadata(metadata.FormatKey, properties: metadata.Properties)
                    : metadata;
            }

            public async ValueTask<IJournalMetadata?> UpdateMetadataAsync(
                IReadOnlyDictionary<string, string>? set = null,
                IEnumerable<string>? remove = null,
                string? expectedETag = null,
                CancellationToken cancellationToken = default)
            {
                owner.MetadataUpdates.Enqueue((journalId, expectedETag));
                var metadata = await inner.UpdateMetadataAsync(set, remove, expectedETag, cancellationToken);
                if (owner.AfterMetadataUpdate is { } afterUpdate)
                {
                    await afterUpdate(journalId, metadata, cancellationToken);
                }

                return metadata;
            }

            public ValueTask ReadAsync(IJournalStorageConsumer consumer, CancellationToken cancellationToken)
            {
                owner.JournalReads.Enqueue(journalId);
                return inner.ReadAsync(consumer, cancellationToken);
            }

            public async ValueTask AppendAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
            {
                owner.JournalAppends.Enqueue(journalId);
                await owner.OnAppendAsync(cancellationToken).ConfigureAwait(false);
                await inner.AppendAsync(value, cancellationToken).ConfigureAwait(false);
            }

            public ValueTask ReplaceAsync(ReadOnlySequence<byte> value, CancellationToken cancellationToken)
            {
                owner.JournalReplacements.Enqueue(journalId);
                return inner.ReplaceAsync(value, cancellationToken);
            }

            public ValueTask DeleteAsync(CancellationToken cancellationToken)
            {
                owner.JournalDeletes.Enqueue(journalId);
                return inner.DeleteAsync(cancellationToken);
            }
        }
    }

    private sealed class DiscoveryFixture : IAsyncDisposable
    {
        private readonly ServiceProvider _services;
        private readonly HashSet<IJobShard> _opened = [];

        public DiscoveryFixture(bool useStorageCatalog = false)
        {
            Catalog = new ScriptedCatalog();
            _services = CreateServices(Storage, catalog: useStorageCatalog ? Storage : Catalog);
            Membership.SetSiloStatus(Silo, SiloStatus.Active);
            Manager = CreateManager(_services, Membership, Silo);
        }

        public DateTimeOffset Now { get; } = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        public DateTimeOffset Horizon => Now.AddHours(1);
        public SiloAddress Silo { get; } = SiloAddress.New(new IPEndPoint(IPAddress.Loopback, 5100), 0);
        public CountingJournalStorageProvider Storage { get; } = new(delayAppends: false);
        public ScriptedCatalog Catalog { get; }
        public TestClusterMembershipService Membership { get; } = new();
        public JournaledJobShardManager Manager { get; }

        public async Task<JournalId> AddShardAsync(string name, DateTimeOffset start, SiloAddress? owner = null, bool poisoned = false)
        {
            var timestampedId = JobShardId.New(start);
            var id = new JobShardId(timestampedId.Value[..^32] + name).ToJournalId();
            var properties = new Dictionary<string, string>
            {
                ["DurableJobsMinDueTime"] = start.ToString("O"),
                ["DurableJobsMaxDueTime"] = start.AddHours(1).ToString("O"),
                ["DurableJobsPoisoned"] = poisoned.ToString(),
                ["DurableJobsClosed"] = bool.TrueString
            };
            if (owner is not null)
            {
                properties["DurableJobsOwner"] = owner.ToParsableString();
            }

            await Storage.CreateStorage(id).CreateIfNotExistsAsync(properties, TestContext.Current.CancellationToken);
            return id;
        }

        public Task<List<IJobShard>> DiscoverAsync(int maxNewClaims = int.MaxValue, DateTimeOffset? horizon = null)
            => DiscoverWithCancellationAsync(TestContext.Current.CancellationToken, maxNewClaims, horizon);

        public async Task<List<IJobShard>> DiscoverWithCancellationAsync(CancellationToken cancellationToken, int maxNewClaims = int.MaxValue, DateTimeOffset? horizon = null)
        {
            var result = new List<IJobShard>();
            await foreach (var shard in DiscoverStreamAsync(cancellationToken, maxNewClaims, horizon))
            {
                result.Add(shard);
            }

            return result;
        }

        public async IAsyncEnumerable<IJobShard> DiscoverStreamAsync(
            [EnumeratorCancellation] CancellationToken cancellationToken,
            int maxNewClaims = int.MaxValue,
            DateTimeOffset? horizon = null)
        {
            await foreach (var shard in Manager.DiscoverJobShardsAsync(horizon ?? Horizon, maxNewClaims, cancellationToken))
            {
                _opened.Add(shard);
                yield return shard;
            }
        }

        public async Task<List<IJobShard>> AssignAsync()
        {
            var result = await Manager.AssignJobShardsAsync(Horizon, 0, TestContext.Current.CancellationToken);
            _opened.UnionWith(result);
            return result;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                await Task.WhenAll(_opened.Select(shard => shard.DisposeAsync().AsTask()));
            }
            finally
            {
                await _services.DisposeAsync();
            }
        }
    }

    private sealed class ScriptedCatalog : IJournalStorageCatalog
    {
        public List<JournalId> Ids { get; } = [];
        public Dictionary<JournalId, IJournalMetadata> Metadata { get; } = [];
        public Func<int, CancellationToken, ValueTask>? BeforeMoveNext { get; set; }
        public Func<ValueTask>? OnDispose { get; set; }
        public int ListCalls { get; private set; }
        public int MoveNextCalls { get; private set; }
        public int DisposeCalls { get; private set; }
        public int YieldedIds { get; private set; }
        public List<(JournalId Prefix, JournalId MaxId)> Requests { get; } = [];
        public bool ExpectUnbounded { get; set; }

        public IAsyncEnumerable<JournalCatalogEntry> ListAsync(JournalCatalogListOptions? options = null, CancellationToken cancellationToken = default)
        {
            Assert.NotNull(options);
            Assert.Equal(JobShardId.StoragePrefix.Value + "/", options.Prefix.Value);
            Assert.Equal(ExpectUnbounded, options.MaxId.IsDefault);
            Assert.True(options.IncludeMetadata);
            ListCalls++;
            var prefix = options.Prefix;
            var maxId = options.MaxId;
            Requests.Add((prefix, maxId));
            return Enumerate(prefix, maxId, cancellationToken);
        }

        private async IAsyncEnumerable<JournalCatalogEntry> Enumerate(
            JournalId prefix,
            JournalId maxId,
            [EnumeratorCancellation] CancellationToken cancellationToken)
        {
            var snapshot = Ids.Where(id => id.Value.StartsWith(prefix.Value, StringComparison.Ordinal)
                && (maxId.IsDefault || StringComparer.Ordinal.Compare(id.Value, maxId.Value) <= 0)).ToArray();
            try
            {
                for (var index = 0; ; index++)
                {
                    MoveNextCalls++;
                    cancellationToken.ThrowIfCancellationRequested();
                    if (BeforeMoveNext is { } beforeMoveNext)
                    {
                        await beforeMoveNext(index, cancellationToken);
                    }

                    if (index == snapshot.Length)
                    {
                        yield break;
                    }

                    YieldedIds++;
                    var id = snapshot[index];
                    Metadata.TryGetValue(id, out var metadata);
                    yield return new JournalCatalogEntry(id, metadata);
                }
            }
            finally
            {
                DisposeCalls++;
                if (OnDispose is { } onDispose)
                {
                    await onDispose();
                }
            }
        }
    }

    private static JournaledJobShardManager CreateManager(
        IServiceProvider services,
        TestClusterMembershipService membership,
        SiloAddress siloAddress,
        DurableJobsOptions? options = null,
        IJournaledStateManagerFactory? stateManagerFactory = null)
        => new(
            new TestLocalSiloDetails(siloAddress),
            stateManagerFactory ?? services.GetRequiredService<IJournaledStateManagerFactory>(),
            services.GetRequiredService<IJournalStorageProvider>(),
            services.GetRequiredService<IJournalStorageCatalog>(),
            membership,
            services,
            Options.Create(options ?? new DurableJobsOptions()),
            services.GetRequiredService<IOptions<JournaledStateManagerOptions>>());

    private static async Task<DurableJob> ScheduleJobAsync(IJobShard shard, string jobName, CancellationToken cancellationToken)
    {
        var scheduled = await shard.TryScheduleJobAsync(new()
        {
            Target = GrainId.Create("type", jobName),
            JobName = jobName,
            DueTime = DateTimeOffset.UtcNow.AddSeconds(-1),
            Metadata = null
        }, cancellationToken);
        Assert.NotNull(scheduled);
        return scheduled;
    }

    private static async Task DrainAndUnregisterAsync(
        JournaledJobShardManager manager,
        IJobShard shard,
        CancellationToken cancellationToken,
        int expectedJobs = 1)
    {
        var consumed = 0;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));
        await foreach (var jobContext in shard.ConsumeDurableJobsAsync().WithCancellation(cts.Token))
        {
            consumed++;
            Assert.Equal(
                DurableJobMutationResult.Applied,
                await shard.RemoveJobAsync(jobContext.Job.Id, cts.Token));
            if (consumed == expectedJobs)
            {
                break;
            }
        }

        Assert.Equal(expectedJobs, consumed);
        Assert.Equal(0, await shard.GetJobCountAsync());
        await manager.UnregisterShardAsync(shard, cancellationToken);
    }

    private static async Task<List<T>> ToListAsync<T>(IAsyncEnumerable<T> source, CancellationToken cancellationToken)
    {
        var result = new List<T>();
        await foreach (var item in source.WithCancellation(cancellationToken))
        {
            result.Add(item);
        }

        return result;
    }

    private sealed class TestSiloBuilder : ISiloBuilder
    {
        public IServiceCollection Services { get; } = new ServiceCollection();

        public IConfiguration Configuration { get; } = new ConfigurationBuilder().Build();
    }

    private sealed class TestLocalSiloDetails(SiloAddress siloAddress) : ILocalSiloDetails
    {
        public string Name => SiloAddress.ToParsableString();

        public string ClusterId => "TestCluster";

        public string DnsHostName => SiloAddress.ToParsableString();

        public SiloAddress SiloAddress { get; } = siloAddress;

        public SiloAddress GatewayAddress => SiloAddress;
    }

    private sealed class TestClusterMembershipService : IClusterMembershipService
    {
        private ImmutableDictionary<SiloAddress, ClusterMember> _members = ImmutableDictionary<SiloAddress, ClusterMember>.Empty;
        private long _version;

        public ClusterMembershipSnapshot CurrentSnapshot => new(_members, new MembershipVersion(_version));

        public IAsyncEnumerable<ClusterMembershipSnapshot> MembershipUpdates => GetMembershipUpdates();

        public void SetSiloStatus(SiloAddress siloAddress, SiloStatus status)
        {
            _members = _members.SetItem(siloAddress, new ClusterMember(siloAddress, status, siloAddress.ToParsableString()));
            _version++;
        }

        public void RemoveSilo(SiloAddress siloAddress)
        {
            _members = _members.Remove(siloAddress);
            _version++;
        }

        public ValueTask Refresh(MembershipVersion minimumVersion = default, CancellationToken cancellationToken = default) => ValueTask.CompletedTask;

        public Task<bool> TryKill(SiloAddress siloAddress) => Task.FromResult(false);

        private static async IAsyncEnumerable<ClusterMembershipSnapshot> GetMembershipUpdates()
        {
            await Task.CompletedTask;
            yield break;
        }
    }
}
