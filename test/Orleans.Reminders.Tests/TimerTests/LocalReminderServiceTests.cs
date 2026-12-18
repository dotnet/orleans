using System.Diagnostics.Metrics;
using System.Linq;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Orleans.Hosting;
using Orleans.Reminders;
using Orleans.Runtime;
using Orleans.Runtime.ReminderService;
using Orleans.Runtime.Services;
using Orleans.Serialization.Invocation;
using Orleans.Testing.Reminders;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.TimerTests;

public class LocalReminderServiceTests
{
    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void CalculateFollowingTickTime_ReturnsNextScheduledOccurrence()
    {
        var period = TimeSpan.FromDays(60);
        var startAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var entry = CreateReminderEntry(startAt, period);

        var nextTick = LocalReminderService.CalculateFollowingTickTime(entry, startAt, startAt);

        Assert.Equal(startAt + period, nextTick);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void CalculateFollowingTickTime_SkipsMissedOccurrencesWithoutDrifting()
    {
        var period = TimeSpan.FromMinutes(10);
        var startAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var entry = CreateReminderEntry(startAt, period);

        var nextTick = LocalReminderService.CalculateFollowingTickTime(
            entry,
            startAt,
            startAt + TimeSpan.FromMinutes(25));

        Assert.Equal(startAt + TimeSpan.FromMinutes(30), nextTick);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    public void CalculateNextTickTime_PreservesCadenceAtOccurrenceBoundary(int offsetTicks, int expectedAdditionalPeriods)
    {
        var period = TimeSpan.FromMinutes(10);
        var startAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var boundary = startAt + (2 * period);
        var entry = CreateReminderEntry(startAt, period);

        var nextTick = LocalReminderService.CalculateNextTickTime(entry, boundary.AddTicks(offsetTicks));

        Assert.Equal(boundary + (expectedAdditionalPeriods * period), nextTick);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void CalculateNextTickTime_TreatsPersistedUnspecifiedTimestampAsUtc()
    {
        var persistedStartAt = new DateTime(2026, 1, 1, 0, 10, 0, DateTimeKind.Unspecified);
        var entry = CreateReminderEntry(persistedStartAt, TimeSpan.FromMinutes(10));
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var nextTick = LocalReminderService.CalculateNextTickTime(entry, now);

        Assert.Equal(DateTimeKind.Utc, nextTick.Kind);
        Assert.Equal(persistedStartAt.Ticks, nextTick.Ticks);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(-1, false)]
    [InlineData(0, true)]
    [InlineData(1, true)]
    public void IsReminderWithinLoadingWindow_UsesInclusiveBoundary(int millisecondsInsideWindow, bool expected)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var loadingWindow = TimeSpan.FromMinutes(10);
        var entry = CreateReminderEntry(now + loadingWindow + TimeSpan.FromMilliseconds(-millisecondsInsideWindow), TimeSpan.FromHours(1));

        var result = LocalReminderService.IsReminderWithinLoadingWindow(entry, now, loadingWindow, out _);

        Assert.Equal(expected, result);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(true, 0, true, true)]
    [InlineData(false, 0, true, false)]
    [InlineData(true, 0, false, false)]
    [InlineData(true, 1, true, false)]
    public void ShouldRetainFiredOccurrenceTombstone_RequiresMatchingFiredTickAndSchedule(
        bool hasFiredTick,
        int nextTickOffsetTicks,
        bool sameETag,
        bool expected)
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var localEntry = CreateReminderEntry(now, TimeSpan.FromMinutes(10));
        var tableEntry = CreateReminderEntry(now, TimeSpan.FromMinutes(10));
        if (!sameETag)
        {
            tableEntry.ETag = "updated-etag";
        }

        var result = LocalReminderService.ShouldRetainFiredOccurrenceTombstone(
            localEntry,
            tableEntry,
            hasFiredTick ? now : null,
            now.AddTicks(nextTickOffsetTicks));

        Assert.Equal(expected, result);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void ReminderOptions_DefaultLoadingWindowIsTwiceDefaultRefreshPeriod()
    {
        var options = new ReminderOptions();

        Assert.Equal(2 * options.RefreshReminderListPeriod, options.ReminderLoadingWindow);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void ReminderOptionsValidator_RejectsNonPositiveLoadingWindow()
    {
        var options = new ReminderOptions { ReminderLoadingWindow = TimeSpan.Zero };

        Assert.Throws<OrleansConfigurationException>(() => Validate(options));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(-1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public void ReminderOptionsValidator_RejectsLoadingWindowShorterThanRefreshPeriod(int differenceInSeconds, bool throws)
    {
        var refreshPeriod = TimeSpan.FromMinutes(5);
        var options = new ReminderOptions
        {
            RefreshReminderListPeriod = refreshPeriod,
            ReminderLoadingWindow = refreshPeriod + TimeSpan.FromSeconds(differenceInSeconds),
        };

        var exception = Record.Exception(() => Validate(options));

        Assert.Equal(throws, exception is OrleansConfigurationException);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public void AddReminders_RegistersReminderOptionsValidatorOnce_AndValidatesInvalidConfigurationThroughDI()
    {
        var services = new ServiceCollection();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.Configure<ReminderOptions>(options =>
        {
            options.RefreshReminderListPeriod = TimeSpan.FromMinutes(5);
            options.ReminderLoadingWindow = TimeSpan.FromMinutes(1);
        });

        // AddReminders must be idempotent: calling it twice must not register the validator twice.
        services.AddReminders();
        services.AddReminders();

        var validatorRegistrations = services.Where(descriptor => descriptor.ServiceType == typeof(IConfigurationValidator)).ToList();
        Assert.Single(validatorRegistrations);

        using var serviceProvider = services.BuildServiceProvider();
        var validators = serviceProvider.GetServices<IConfigurationValidator>().ToList();
        Assert.Single(validators);
        Assert.IsType<ReminderOptionsValidator>(validators[0]);

        // The invalid configuration must be rejected via the resolved IConfigurationValidator, not by
        // constructing ReminderOptionsValidator directly.
        var exception = Assert.Throws<OrleansConfigurationException>(() =>
        {
            foreach (IConfigurationValidator resolvedValidator in validators)
            {
                resolvedValidator.ValidateConfiguration();
            }
        });

        Assert.Contains(nameof(ReminderOptions.ReminderLoadingWindow), exception.Message);
        Assert.Contains(nameof(ReminderOptions.RefreshReminderListPeriod), exception.Message);
    }

    private static void Validate(ReminderOptions options)
    {
        var validator = new ReminderOptionsValidator(
            NullLogger<ReminderOptionsValidator>.Instance,
            Options.Create(options));
        validator.ValidateConfiguration();
    }

    private static ReminderEntry CreateReminderEntry(DateTime startAt, TimeSpan period)
    {
        return new ReminderEntry
        {
            GrainId = GrainId.Create("test", "grain"),
            ReminderName = "reminder",
            StartAt = startAt,
            Period = period,
            ETag = "etag",
        };
    }
}

public class LocalReminderServiceCompatibilityTests : IClassFixture<LocalReminderServiceCompatibilityTests.Fixture>, IAsyncLifetime
{
    private readonly Fixture fixture;

    public LocalReminderServiceCompatibilityTests(Fixture fixture)
    {
        this.fixture = fixture;
    }

    public async ValueTask InitializeAsync()
    {
        var service = Assert.Single(fixture.HostedCluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await service.TestOnlyWaitForRangeChangeReconciliation(TestContext.Current.CancellationToken);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateFullRange(), increased: true);
    }

    public async ValueTask DisposeAsync()
    {
        var service = Assert.Single(fixture.HostedCluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        // Relinquish all ownership so a failed read's cooldown cannot carry into the next test.
        var empty = RangeFactory.CreateRange([]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), empty, increased: false);
        await service.TestOnlyChangeRange(empty, RangeFactory.CreateFullRange(), increased: true);
    }

    private static Task DrainSchedulerAsync(LocalReminderService service)
    {
        var task = new Task(static () => { });
        service.Scheduler.QueueTask(task);
        return task;
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task UnregisterAfterOwnershipLoss_DoesNotRetainTombstone()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var services = Assert.Single(fixture.HostedCluster.Silos).ServiceProvider;
        var service = services.GetRequiredService<LocalReminderService>();
        var table = services.GetRequiredService<NullReturningReminderTable>();
        var meter = services.GetRequiredService<OrleansInstruments>().Meter;
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, observer) =>
        {
            if (instrument.Meter == meter && instrument.Name == "orleans-reminders-active")
            {
                observer.EnableMeasurementEvents(instrument);
            }
        };
        var count = -1;
        listener.SetMeasurementEventCallback<int>((_, value, _, _) => count = value);
        listener.Start();

        var reminder = new ReminderData(GrainId.Create("test", "moving"), "moving", "etag");
        var unregister = new Task<Task>(() => service.UnregisterReminder(reminder, cancellation.Token));
        service.Scheduler.QueueTask(unregister);
        await table.Removing.Task.WaitAsync(cancellation.Token);
        try
        {
            await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateRange([]), increased: false);
        }
        finally
        {
            table.Removed.TrySetResult(true);
        }

        await unregister.Unwrap().WaitAsync(cancellation.Token);
        await service.TestOnlyRefresh().WaitAsync(cancellation.Token);
        listener.RecordObservableInstruments();
        Assert.Equal(0, count);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_TreatsNullTableResultAsNoWork()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);

        var started = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        Assert.Equal([silo.SiloAddress], started);
        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        Assert.True(reminderTable.RangeReadCount > 0);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(10u, 20u, 10u, 20u)]
    [InlineData(10u, 20u, 12u, 18u)]
    [InlineData(10u, 20u, 10u, 30u, 20u, 30u)]
    [InlineData(10u, 20u, 5u, 20u, 5u, 10u)]
    [InlineData(10u, 20u, 0u, 0u, 20u, 10u)]
    [InlineData(0u, 0u, 10u, 20u)]
    [InlineData(uint.MaxValue - 10, 5u, uint.MaxValue - 20, 10u, 5u, 10u, uint.MaxValue - 20, uint.MaxValue - 10)]
    [InlineData(uint.MaxValue, 0u, uint.MaxValue - 1, 0u, uint.MaxValue - 1, uint.MaxValue)]
    public async Task OwnershipChanges_ReadOnlyAcquiredRanges(
        uint oldBegin, uint oldEnd, uint newBegin, uint newEnd, params uint[] expectedBounds)
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        var table = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(oldBegin, oldEnd);
        var newRange = RangeFactory.CreateRange(newBegin, newEnd);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);

        // A missing setup transition can also produce zero reads for unchanged or shrinking ranges.
        var before = table.RangeReadCount;
        await service.TestOnlyRefresh();
        Assert.Equal([(oldBegin, oldEnd)], table.RangeReads.Skip(before));
        var readCount = table.RangeReadCount;

        // The ring provider's increased flag is a hint; the actual range determines acquisitions.
        var notification = new Task<Task>(() => service.OnRangeChange(oldRange, newRange, increased: false));
        service.Scheduler.QueueTask(notification);
        await notification.Unwrap();

        var expected = expectedBounds.Chunk(2).Select(bounds => (bounds[0], bounds[1]));
        Assert.Equal(expected.OrderBy(r => r.Item1), table.RangeReads.Skip(readCount).OrderBy(r => r.Begin));
        if (expectedBounds.Length == 0)
        {
            await service.TestOnlyRefresh();
            Assert.Equal([(newBegin, newEnd)], table.RangeReads.Skip(readCount));
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task OwnershipChanges_HandleEmptyAndDisjointRanges()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        var table = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var empty = RangeFactory.CreateRange([]);
        var ranges = RangeFactory.CreateRange([RangeFactory.CreateRange(0, 10), RangeFactory.CreateRange(20, 30)]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), empty, increased: false);
        var readCount = table.RangeReadCount;

        await service.TestOnlyRefresh();
        Assert.Equal(readCount, table.RangeReadCount);
        await service.TestOnlyChangeRange(empty, ranges, increased: true);
        Assert.Equal([(0u, 10u), (20u, 30u)], table.RangeReads.Skip(readCount));

        readCount = table.RangeReadCount;
        await service.TestOnlyChangeRange(ranges, empty, increased: false);
        Assert.Equal(readCount, table.RangeReadCount);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task UnchangedOwnership_PreservesInFlightRead()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        var table = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        using var read = table.BlockNextRangeRead(cancellation.Token);
        var readCount = table.RangeReadCount;
        var refresh = service.TestOnlyRefresh();
        await read.WaitUntilBlockedAsync(cancellation.Token);
        var changes = Enumerable.Range(0, 20)
            .Select(_ => service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateFullRange(), increased: true))
            .ToArray();
        await DrainSchedulerAsync(service);
        var reconciled = service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.False(reconciled.IsCompleted);

        read.Release();
        await Task.WhenAll(changes.Append(refresh).Append(reconciled)).WaitAsync(cancellation.Token);

        Assert.Equal(readCount + 1, table.RangeReadCount);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(1)]
    public async Task FailedAcquisition_RetriesBeforeNextFullRefresh(int utcAdjustmentHours)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var time = new AdjustableWallClock(clock);
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, time);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);

        var oldRange = RangeFactory.CreateRange(0, 10);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var count = table.RangeReadCount;
        using var read = table.BlockNextRangeRead(cancellation.Token);
        var change = service.TestOnlyChangeRange(oldRange, RangeFactory.CreateRange(0, 20), increased: true);
        await read.WaitUntilBlockedAsync(cancellation.Token);
        read.Fail(new ControlledRangeReadException());
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => change);
        Assert.Equal(count + 1, table.RangeReadCount);

        // Only nine seconds of the 10-20 second cooldown have elapsed, regardless of the UTC adjustment.
        clock.Advance(TimeSpan.FromSeconds(9));
        time.Offset = TimeSpan.FromHours(utcAdjustmentHours);
        var expanded = RangeFactory.CreateRange(0, 20);
        for (var i = 0; i < 10; i++)
        {
            await service.TestOnlyChangeRange(expanded, expanded, increased: true);
        }

        await service.TestOnlyChangeRange(expanded, RangeFactory.CreateRange(0, 30), increased: true);
        Assert.Equal([(10u, 20u), (20u, 30u)], table.RangeReads.Skip(count));

        clock.Advance(TimeSpan.FromSeconds(12));
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.Equal([(10u, 20u), (20u, 30u), (10u, 20u)], table.RangeReads.Skip(count));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task FailedFullScan_ProbesOncePerBackoffUntilAReadSucceeds()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        var ranges = Enumerable.Range(0, 30).Select(i => RangeFactory.CreateRange((uint)i * 2, (uint)i * 2 + 1)).ToList();
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateRange(ranges), increased: false);

        var before = table.RangeReadCount;
        table.FailReads = true;
        clock.Advance(TimeSpan.FromMinutes(5));
        await clock.RetryScheduled.Task.WaitAsync(cancellation.Token);
        var afterScan = table.RangeReadCount;
        Assert.Equal(ranges.Count, afterScan - before);
        await FailProbeAsync(advanceSeconds: 21, expectedProbes: 1);
        await FailProbeAsync(advanceSeconds: 41, expectedProbes: 2);
        clock.Advance(TimeSpan.FromSeconds(39));
        await DrainSchedulerAsync(service);
        Assert.Equal(2, table.RangeReadCount - afterScan);

        table.FailReads = false;
        using var recovery = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(42));
        await recovery.WaitUntilBlockedAsync(cancellation.Token);
        recovery.Release();
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        await DrainDueTimersAsync();
        Assert.Equal(ranges.Count, table.RangeReads.Skip(afterScan + 2).Distinct().Count());
        Assert.Equal(1, table.MaximumConcurrentRangeReads);

        async Task FailProbeAsync(int advanceSeconds, int expectedProbes)
        {
            using var probe = table.BlockNextRangeRead(cancellation.Token);
            clock.Advance(TimeSpan.FromSeconds(advanceSeconds));
            await probe.WaitUntilBlockedAsync(cancellation.Token);
            probe.Fail(new ControlledRangeReadException());
            await Assert.ThrowsAsync<ControlledRangeReadException>(() => service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token));
            await DrainDueTimersAsync();
            Assert.Equal(expectedProbes, table.RangeReadCount - afterScan);
        }

        async Task DrainDueTimersAsync()
        {
            // Give every overdue range a chance to run, well before another backoff expires.
            for (var i = 0; i < ranges.Count; i++)
            {
                clock.Advance(TimeSpan.FromMilliseconds(10));
                await DrainSchedulerAsync(service);
            }
        }
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task FailedReads_RetryIndependentlyDuringAnOngoingScan()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        var ranges = RangeFactory.CreateRange([RangeFactory.CreateRange(0, 10), RangeFactory.CreateRange(20, 30), RangeFactory.CreateRange(40, 50)]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        var count = table.RangeReadCount;
        using var first = table.BlockNextRangeRead(cancellation.Token);
        var refresh = service.TestOnlyRefresh();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        first.Fail(new ControlledRangeReadException());
        await second.WaitUntilBlockedAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(21));
        second.Fail(new ControlledRangeReadException());
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => refresh);
        Assert.Equal([(0u, 10u), (20u, 30u), (0u, 10u), (40u, 50u)], table.RangeReads.Skip(count));

        using var retry = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(21));
        await retry.WaitUntilBlockedAsync(cancellation.Token);
        Assert.Equal((20u, 30u), table.RangeReads[^1]);
        retry.Release();
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.Equal(1, table.MaximumConcurrentRangeReads);
    }

    private static void BlockDelivery(InProcessTestClusterBuilder builder, GrainId grainId, TaskCompletionSource entered, Task release)
    {
        builder.ConfigureSilo((_, silo) => silo.AddOutgoingGrainCallFilter(async context =>
        {
            if (context.TargetId == grainId && context.InterfaceMethod.DeclaringType == typeof(IRemindable))
            {
                entered.TrySetResult();
                await release;
                context.Response = Response.Completed;
                return;
            }

            await context.Invoke();
        }));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RetryPublishesDeliveryDrainToReconciliationBarrier()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var grainId = GrainId.Create("test", "retry-drain");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        BlockDelivery(builder, grainId, entered, release.Task);
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        initial.Fail(new ControlledRangeReadException());
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);

        // Keep one failed portion so that the next timer tick drives a startup retry.
        var hash = grainId.GetUniformHashCode();
        var failed = RangeFactory.CreateRange(hash, unchecked(hash + 1));
        var expanded = RangeFactory.CreateRange(unchecked(hash - 1), unchecked(hash + 1));
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), failed, increased: false);
        await service.TestOnlyChangeRange(failed, expanded, increased: true);
        var register = new Task<Task>(() => service.RegisterOrUpdateReminder(
            grainId, "draining", TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        await register.Unwrap().WaitAsync(cancellation.Token);
        await DrainSchedulerAsync(service);
        using var retry = table.BlockNextRangeRead(cancellation.Token);
        try
        {
            clock.Advance(TimeSpan.FromSeconds(31));
            await retry.WaitUntilBlockedAsync(cancellation.Token);
            await entered.Task.WaitAsync(cancellation.Token);
            retry.Release(new ReminderTableData());
            await clock.WaitForPeriodicTimerAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
            Assert.True(service.TestOnlyIsStarted);
            var barrier = service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.False(barrier.IsCompleted);
            release.SetResult();
            await barrier.WaitAsync(cancellation.Token);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_AnnouncesReadinessWhileRemovedDeliveryDrains()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var grainId = GrainId.Create("test", "startup-drain");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new InProcessTestClusterBuilder(1);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable>(table)));
        BlockDelivery(builder, grainId, entered, release.Task);
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var silo = Assert.Single(cluster.Silos);
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var hash = grainId.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(unchecked(hash - 1), hash),
            RangeFactory.CreateRange(unchecked(hash + 1), unchecked(hash + 2))]);
        var change = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        first.Release(new ReminderTableData(new ReminderEntry
        {
            GrainId = grainId,
            ReminderName = "drain",
            StartAt = clock.UtcNow.UtcDateTime.AddSeconds(1),
            Period = TimeSpan.FromMinutes(1),
            ETag = "first",
        }));
        try
        {
            await second.WaitUntilBlockedAsync(cancellation.Token);
            await clock.DiagnosticObserver.WaitForLocalReminderScheduleAsync(grainId, "drain", cancellation.Token);
            await clock.AdvanceAsync(TimeSpan.FromSeconds(1), cancellation.Token);
            await entered.Task.WaitAsync(cancellation.Token);
            var refresh = service.TestOnlyRefresh();
            await DrainSchedulerAsync(service);
            using var reread = table.BlockNextRangeRead(cancellation.Token);
            second.Release();
            await reread.WaitUntilBlockedAsync(cancellation.Token);
            reread.Release(new ReminderTableData());
            await clock.DiagnosticObserver.WaitForReminderServiceStartedAsync(cancellation.Token, silo.SiloAddress)
                .WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
            Assert.False(change.IsCompleted);
            Assert.False(refresh.IsCompleted);

            // Startup has finished reading. A new worker can read the acquisition synchronously,
            // but neither it nor its reconciliation barrier can finish before the earlier drain.
            var count = table.RangeReadCount;
            var expand = new Task<Task>(() => service.OnRangeChange(ranges, RangeFactory.CreateFullRange(), increased: true));
            service.Scheduler.QueueTask(expand);
            var expanded = await expand.WaitAsync(cancellation.Token);
            var barrier = service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.True(table.RangeReadCount > count);
            Assert.False(expanded.IsCompleted);
            Assert.False(barrier.IsCompleted);
            release.SetResult();
            await Task.WhenAll(change, refresh, expanded, barrier).WaitAsync(cancellation.Token);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(true, false)]
    public async Task FailedFullRead_RetriesWhileRemovedDeliveryDrains(bool periodic, bool holdDelivery)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var grainId = GrainId.Create("test", "draining");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.AddReminders();
            silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            silo.Services.AddSingleton<IReminderTable>(table);
        });
        BlockDelivery(builder, grainId, entered, release.Task);

        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        var hash = grainId.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(unchecked(hash - 1), hash),
            RangeFactory.CreateRange(unchecked(hash + 1), unchecked(hash + 2))]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        var register = new Task<Task>(() => service.RegisterOrUpdateReminder(
            grainId, "drain", TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        await register.Unwrap().WaitAsync(cancellation.Token);
        await DrainSchedulerAsync(service);
        clock.Advance(TimeSpan.FromSeconds(1));
        try
        {
            await entered.Task.WaitAsync(cancellation.Token);
            if (!holdDelivery)
            {
                release.SetResult();
            }

            using var first = table.BlockNextRangeRead(cancellation.Token);
            Task? refresh = null;
            if (periodic)
            {
                clock.Advance(TimeSpan.FromMinutes(5));
            }
            else
            {
                refresh = service.TestOnlyRefresh();
            }

            await first.WaitUntilBlockedAsync(cancellation.Token);
            refresh ??= service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            using var second = table.BlockNextRangeRead(cancellation.Token);
            first.Release(new ReminderTableData());
            await second.WaitUntilBlockedAsync(cancellation.Token);
            var failure = new ControlledRangeReadException();
            second.Fail(failure);
            await clock.RetryScheduled.Task.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
            if (periodic)
            {
                await clock.WaitForPeriodicTimerAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
            }

            if (holdDelivery)
            {
                Assert.False(refresh.IsCompleted);
            }
            else
            {
                Assert.Same(failure, await Assert.ThrowsAsync<ControlledRangeReadException>(() => refresh));
            }

            using var retry = table.BlockNextRangeRead(cancellation.Token);
            clock.Advance(TimeSpan.FromSeconds(21));
            await retry.WaitUntilBlockedAsync(cancellation.Token);
            Assert.Equal((unchecked(hash + 1), unchecked(hash + 2)), table.RangeReads[^1]);
            retry.Release();
            release.TrySetResult();
            if (!periodic)
            {
                Assert.Same(failure, await Assert.ThrowsAsync<ControlledRangeReadException>(() => refresh));
            }
            else if (holdDelivery)
            {
                // The barrier follows the retry generation while the original delivery drains.
                await refresh.WaitAsync(cancellation.Token);
            }

            await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task FailedRangeRead_ContinuesWithRemainingCoverageAndRespectsBackoff()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        var table = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var oldRange = RangeFactory.CreateRange(0, 10);
        var newRange = RangeFactory.CreateRange(
            [oldRange, RangeFactory.CreateRange(20, 30), RangeFactory.CreateRange(40, 50), RangeFactory.CreateRange(60, 70)]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readCount = table.RangeReadCount;
        using var firstRead = table.BlockNextRangeRead(cancellation.Token);
        var change = service.TestOnlyChangeRange(oldRange, newRange, increased: true);
        await firstRead.WaitUntilBlockedAsync(cancellation.Token);
        using var failedRead = table.BlockNextRangeRead(cancellation.Token);
        firstRead.Release();
        await failedRead.WaitUntilBlockedAsync(cancellation.Token);
        var failure = new ControlledRangeReadException();
        failedRead.Fail(failure);
        Assert.Same(failure, await Assert.ThrowsAsync<ControlledRangeReadException>(() => change));
        await service.TestOnlyChangeRange(newRange, newRange, increased: true).WaitAsync(cancellation.Token);

        Assert.Equal([(20u, 30u), (40u, 50u), (60u, 70u)], table.RangeReads.Skip(readCount));
        Assert.Equal(1, table.MaximumConcurrentRangeReads);

        var beforeRefresh = table.RangeReadCount;
        await service.TestOnlyRefresh().WaitAsync(cancellation.Token);
        Assert.Equal([(0u, 10u), (20u, 30u), (60u, 70u)], table.RangeReads.Skip(beforeRefresh));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RangeReadGate_CompletionDisarmsPendingRangeRead(bool fail)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var reminderTable = new NullReturningReminderTable();
        using var completedRead = reminderTable.BlockNextRangeRead(cancellation.Token);

        if (fail)
        {
            var failure = new ControlledRangeReadException();
            completedRead.Fail(failure);
            var exception = await Assert.ThrowsAsync<ControlledRangeReadException>(
                () => completedRead.Task);
            Assert.Same(failure, exception);
        }
        else
        {
            completedRead.Release();
            Assert.Null(await completedRead.Task);
        }

        using var currentRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        var providerRead = reminderTable.ReadRows(0, uint.MaxValue);
        await currentRead.WaitUntilBlockedAsync(cancellation.Token);

        currentRead.Release();
        Assert.Null(await providerRead.WaitAsync(cancellation.Token));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RangeReadGate_CancellationDisarmsPendingRangeRead(bool cancelBeforeArming)
    {
        using var gateCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var reminderTable = new NullReturningReminderTable();
        if (cancelBeforeArming)
        {
            gateCancellation.Cancel();
        }

        using var canceledRead = reminderTable.BlockNextRangeRead(gateCancellation.Token);

        if (!cancelBeforeArming)
        {
            gateCancellation.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceledRead.Task);
        Assert.Null(await reminderTable.ReadRows(0, uint.MaxValue).WaitAsync(TestContext.Current.CancellationToken));

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        using var currentRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        var providerRead = reminderTable.ReadRows(0, uint.MaxValue);
        await currentRead.WaitUntilBlockedAsync(cancellation.Token);

        currentRead.Release();
        Assert.Null(await providerRead.WaitAsync(cancellation.Token));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RevisitsAnEarlyRangeBeforeItsExcludedTick()
    {
        await using var scan = new LongScan();
        await scan.StartAsync();
        await scan.ReadUntilAsync(second: 11);
        await scan.ExpectTickAsync(expectedCount: 1);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RetainsDeadlineWhenAnotherRangeIsReleased()
    {
        await using var scan = new LongScan();
        await scan.StartAsync();
        await scan.ReadUntilAsync(second: 1);
        await scan.ReleaseRangeAsync(index: 29);
        await scan.ReadUntilAsync(second: 11);
        await scan.ExpectTickAsync(expectedCount: 1);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RestoresDeadlineWhenRevisitIsDiscarded()
    {
        await using var scan = new LongScan();
        await scan.StartAsync();
        await scan.ReadUntilAsync(second: 7);
        Assert.True(scan.ReadingEarlyRange);
        await scan.ReleaseRangeAsync(index: 29);
        await scan.ReturnDiscardedSnapshotAsync();
        await scan.ReadUntilAsync(second: 11);
        await scan.ExpectTickAsync(expectedCount: 1);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_DropsDeadlineForReleasedRange()
    {
        await using var scan = new LongScan();
        await scan.StartAsync();
        await scan.ReadUntilAsync(second: 1);
        await scan.ReleaseRangeAsync(index: 0);
        await scan.ReadUntilAsync(second: 11);
        Assert.Equal(1, scan.EarlyRangeReads);
        Assert.Equal(0, scan.ActiveReminders);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RevisitsRegistrationAfterEmptyRead()
    {
        await using var scan = new LongScan();
        await scan.StartAsync();
        await scan.ReturnEmptyRangeAsync();
        await scan.RegisterAsync();
        await scan.ReadUntilAsync(second: 11);
        await scan.ExpectTickAsync(expectedCount: 1);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RevisitsEvictedRecurringReminder()
    {
        await using var scan = new LongScan(firstTickSeconds: 2, periodSeconds: 11);
        await scan.StartAsync();
        await scan.FireAndEvictAsync();
        await scan.ReadUntilAsync(second: 12);
        await scan.ExpectTickAsync(expectedCount: 2);
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RefreshAtFiredTickPreservesFollowingDeadline()
    {
        await using var scan = new LongScan(firstTickSeconds: 2, periodSeconds: 11);
        await scan.StartAsync();
        await scan.FireAndEvictAsync();
        await scan.RefreshAtCurrentTickAsync();
        await scan.ReadUntilAsync(second: 12);
        await scan.ExpectTickAsync(expectedCount: 2);
    }

    private sealed class LongScan : IAsyncDisposable
    {
        private readonly CancellationTokenSource _cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        private readonly NullReturningReminderTable _table = new();
        private readonly InProcessTestCluster _cluster;
        private readonly ReminderTestClock _clock;
        private readonly ReminderEntry _row;
        private readonly List<IRingRange> _parts;
        private LocalReminderService _service = null!;
        private RangeReadGate? _read;
        private Task _change = Task.CompletedTask;
        private int _second;

        public LongScan(int firstTickSeconds = 12, int periodSeconds = 60)
        {
            _cancellation.CancelAfter(TestConstants.InitTimeout);
            var builder = new InProcessTestClusterBuilder(1);
            _clock = builder.AddReminderTestClock(refreshReminderListPeriod: TimeSpan.FromSeconds(5));
            _row = new ReminderEntry
            {
                GrainId = GrainId.Create("test", "early"),
                ReminderName = "early",
                StartAt = _clock.UtcNow.UtcDateTime.AddSeconds(firstTickSeconds),
                Period = TimeSpan.FromSeconds(periodSeconds),
                ETag = "etag",
            };
            var hash = _row.GrainId.GetUniformHashCode();
            _parts = Enumerable.Range(0, 30).Select(i =>
                RangeFactory.CreateRange(unchecked(hash + 2u * (uint)i - 1), unchecked(hash + 2u * (uint)i))).ToList();
            builder.ConfigureSilo((_, silo) =>
            {
                silo.AddReminders().Configure<ReminderOptions>(options => options.ReminderLoadingWindow = TimeSpan.FromSeconds(10));
                silo.Services.AddSingleton<IReminderTable>(_table);
                silo.AddOutgoingGrainCallFilter(context =>
                {
                    if (context.TargetId != _row.GrainId || context.InterfaceMethod.DeclaringType != typeof(IRemindable))
                    {
                        return context.Invoke();
                    }

                    context.Response = Response.Completed;
                    return Task.CompletedTask;
                });
            });
            _cluster = builder.Build();
        }

        private CancellationToken Token => _cancellation.Token;
        public bool ReadingEarlyRange => _table.RangeReads[^1].End == _row.GrainId.GetUniformHashCode();
        public int EarlyRangeReads => _table.RangeReads.Count(range => range.End == _row.GrainId.GetUniformHashCode());
        public int ActiveReminders => _clock.DiagnosticObserver.GetActiveReminderCount(_row.GrainId, _row.ReminderName);

        public async Task StartAsync()
        {
            using var initial = _table.BlockNextRangeRead(Token);
            await _cluster.DeployAsync(Token);
            await initial.WaitUntilBlockedAsync(Token);
            _service = Assert.Single(_cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
            _change = _service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateRange(_parts), increased: false);
            await DrainSchedulerAsync(_service);
            _read = _table.BlockNextRangeRead(Token);
            initial.Release();
            await _read.WaitUntilBlockedAsync(Token);
        }

        public async Task ReleaseRangeAsync(int index)
        {
            var old = RangeFactory.CreateRange(_parts);
            _parts.RemoveAt(index);
            _change = Task.WhenAll(_change, _service.TestOnlyChangeRange(old, RangeFactory.CreateRange(_parts), increased: false));
            await DrainSchedulerAsync(_service);
        }

        public async Task RegisterAsync()
        {
            var register = new Task<Task>(() => _service.RegisterOrUpdateReminder(
                _row.GrainId, _row.ReminderName, _row.StartAt - _clock.UtcNow.UtcDateTime, _row.Period, Token));
            _service.Scheduler.QueueTask(register);
            await register.Unwrap().WaitAsync(Token);
        }

        public async Task FireAndEvictAsync()
        {
            await ReadUntilAsync(second: 1);
            await AdvanceSecondAsync();
            await _clock.DiagnosticObserver.WaitForTickCountAsync(_row.GrainId, 1, Token, _row.ReminderName);
            await _clock.DiagnosticObserver.WaitForReminderQuiescenceAsync(_row.GrainId, _row.ReminderName, Token);
        }

        public async Task RefreshAtCurrentTickAsync()
        {
            _change = Task.WhenAll(_change, _service.TestOnlyRefresh());
            await DrainSchedulerAsync(_service);
            await ReleaseReadAsync(new ReminderTableData());
            Assert.True(ReadingEarlyRange);
            await ReleaseReadAsync(new ReminderTableData(_row));
        }

        public async Task ReturnEmptyRangeAsync()
        {
            await AdvanceSecondAsync();
            await ReleaseReadAsync(new ReminderTableData());
        }

        public async Task ReturnDiscardedSnapshotAsync()
        {
            await AdvanceSecondAsync();
            await ReleaseReadAsync(new ReminderTableData(_row));
        }

        public async Task ReadUntilAsync(int second)
        {
            while (_second < second)
            {
                if (!ReadingEarlyRange)
                {
                    await ReturnEmptyRangeAsync();
                    continue;
                }

                await AdvanceSecondAsync();
                await ReleaseReadAsync(new ReminderTableData(_row));
                if (_row.StartAt <= _clock.UtcNow.UtcDateTime.AddSeconds(10))
                {
                    // Freeze time while the schedule transitions from loaded to armed.
                    await _clock.DiagnosticObserver.WaitForLocalReminderScheduleAsync(_row.GrainId, _row.ReminderName, Token)
                        .WaitAsync(TimeSpan.FromSeconds(5), Token);
                }
            }

            Assert.False(_change.IsCompleted);
            Assert.Equal(1, _table.MaximumConcurrentRangeReads);
        }

        public async Task ExpectTickAsync(int expectedCount)
        {
            Assert.Equal(1, ActiveReminders);
            var tick = _clock.DiagnosticObserver.WaitForAdditionalTickCountAsync(_row.GrainId, 1, Token, _row.ReminderName);
            await AdvanceSecondAsync();
            await tick.WaitAsync(TimeSpan.FromSeconds(5), Token);
            Assert.Equal(expectedCount, _clock.DiagnosticObserver.GetTickCount(_row.GrainId, _row.ReminderName));
            Assert.False(_change.IsCompleted);
        }

        private async Task AdvanceSecondAsync()
        {
            await _clock.AdvanceAsync(TimeSpan.FromSeconds(1), Token);
            _second++;
        }

        private async Task ReleaseReadAsync(ReminderTableData snapshot)
        {
            using var previous = _read!;
            _read = _table.BlockNextRangeRead(Token);
            previous.Release(snapshot);
            await _read.WaitUntilBlockedAsync(Token);
        }

        public async ValueTask DisposeAsync()
        {
            _read?.Dispose();
            try
            {
                await _change.WaitAsync(TestConstants.InitTimeout, TestContext.Current.CancellationToken);
            }
            finally
            {
                using var clock = _clock;
                using var cancellation = _cancellation;
                await _cluster.DisposeAsync();
            }
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task Refresh_RevisitsHealthyPortionWhileAcquisitionBacksOff()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.AddReminders().Configure<ReminderOptions>(options => options.ReminderLoadingWindow = TimeSpan.FromMinutes(5));
            silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            silo.Services.AddSingleton<IReminderTable>(table);
        });
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);

        var grain = GrainId.Create("test", "retained");
        var hash = grain.GetUniformHashCode();
        var start = unchecked(hash - 1);
        var end = unchecked(hash + 1);
        var retained = RangeFactory.CreateRange(start, hash);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), retained, increased: false);
        var before = table.RangeReadCount;
        using var acquisition = table.BlockNextRangeRead(cancellation.Token);
        var change = service.TestOnlyChangeRange(retained, RangeFactory.CreateRange(start, end), increased: true);
        await acquisition.WaitUntilBlockedAsync(cancellation.Token);

        // The write schedules a revisit of the merged range at 6 min minus half the 5 min window.
        var register = new Task<Task>(() => service.RegisterOrUpdateReminder(
            grain, "merged", TimeSpan.FromMinutes(6), TimeSpan.FromMinutes(10), cancellation.Token));
        service.Scheduler.QueueTask(register);
        await register.Unwrap().WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(209));
        acquisition.Fail(new ControlledRangeReadException());
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => change);

        using var revisit = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(2));
        await revisit.WaitUntilBlockedAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        revisit.Release();
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.Equal([(hash, end), (start, hash)], table.RangeReads.Skip(before));

        using var retry = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(21));
        await retry.WaitUntilBlockedAsync(cancellation.Token);
        retry.Release();
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.Equal([(hash, end), (start, hash), (hash, end)], table.RangeReads.Skip(before));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Refresh_RevisitsExcludedTickOnceUnlessAlreadyCovered(bool queueRefresh, bool expand)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.AddReminders().Configure<ReminderOptions>(options => options.ReminderLoadingWindow = TimeSpan.FromMinutes(5));
            silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            silo.Services.AddSingleton<IReminderTable>(table);
        });
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        var grainId = GrainId.Create("test", "late-range");
        var hash = grainId.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(unchecked(hash - 1), hash),
            RangeFactory.CreateRange(unchecked(hash + 1), unchecked(hash + 2))]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        var refresh = service.TestOnlyRefresh();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = queueRefresh ? table.BlockNextRangeRead(cancellation.Token) : null;
        first.Release(new ReminderTableData(new ReminderEntry
        {
            GrainId = grainId,
            ReminderName = "idle",
            StartAt = clock.GetUtcNow().UtcDateTime.AddMinutes(6),
            Period = TimeSpan.FromMinutes(10),
            ETag = "first",
        }));
        if (second is not null)
        {
            // Queue another full scan while the first range's deadline approaches.
            await second.WaitUntilBlockedAsync(cancellation.Token);
            refresh = Task.WhenAll(refresh, service.TestOnlyRefresh());
            await DrainSchedulerAsync(service);
        }
        else
        {
            await refresh.WaitAsync(cancellation.Token);
        }

        if (expand)
        {
            await service.TestOnlyChangeRange(ranges, RangeFactory.CreateFullRange(), increased: true);
            using var full = table.BlockNextRangeRead(cancellation.Token);
            var covering = service.TestOnlyRefresh();
            await full.WaitUntilBlockedAsync(cancellation.Token);
            full.Release(new ReminderTableData());
            await covering.WaitAsync(cancellation.Token);
            var before = table.RangeReadCount;
            clock.Advance(TimeSpan.FromMinutes(4));
            await DrainSchedulerAsync(service);
            Assert.Equal(before, table.RangeReadCount);
            return;
        }

        var count = table.RangeReadCount;
        using var revisit = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromMinutes(4));
        second?.Release();
        await revisit.WaitUntilBlockedAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.Equal((unchecked(hash - 1), hash), table.RangeReads[^1]);
        revisit.Release();
        await refresh.WaitAsync(cancellation.Token);
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.Single(table.RangeReads.Skip(count), range => range.End == hash);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialRead_ReleasedGrainStopsWaitingWhileOtherRangesLoad(bool failReleasedRead)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var builder = new InProcessTestClusterBuilder(1);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable>(table)));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var grainId = GrainId.Create("test", "released");
        var hash = grainId.GetUniformHashCode();
        var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
            grainId, "moving", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        var registration = await register.WaitAsync(cancellation.Token);
        Assert.False(registration.IsCompleted);
        var retained = failReleasedRead ? RangeFactory.CreateRange([]) : RangeFactory.CreateRange(hash, unchecked(hash + 1));
        var change = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), retained, increased: false);
        var result = await registration.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.Equal("moving", result.ReminderName);
        Assert.False(service.TestOnlyIsStarted);
        Assert.Equal(0, clock.DiagnosticObserver.GetActiveReminderCount(grainId, result.ReminderName));
        if (failReleasedRead)
        {
            initial.Fail(new ControlledRangeReadException());
        }
        else
        {
            initial.Release();
        }

        await change.WaitAsync(cancellation.Token);
        await clock.DiagnosticObserver.WaitForReminderServiceStartedAsync(cancellation.Token, Assert.Single(cluster.Silos).SiloAddress);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JoiningSilo_WaitsForReminderServiceStartBeforeWriting(bool unregister)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var gate = new BeforeGrainServicesStart();
        var clock = new RefreshClock();
        var table = new NullReturningReminderTable();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((options, silo) =>
        {
            silo.AddReminders();
            if (options.SiloName == "Silo_1")
            {
                silo.Services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(gate);
                silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
                silo.Services.AddSingleton<IReminderTable>(table);
            }
            else
            {
                silo.Services.AddSingleton<IReminderTable, NullReturningReminderTable>();
            }
        });
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var source = Assert.Single(cluster.Silos);
        var services = source.ServiceProvider;
        var membership = services.GetRequiredService<IClusterMembershipService>();
        var join = cluster.StartSilosAsync(1, cancellation.Token);
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        try
        {
            // Membership becomes visible during BecomeActive, before Active starts grain services.
            await foreach (var snapshot in membership.MembershipUpdates.WithCancellation(cancellation.Token))
            {
                if (snapshot.Members.Values.Count(member => member.Status == SiloStatus.Active) == 2) break;
            }

            var joining = Assert.Single(membership.CurrentSnapshot.Members.Keys, address => !address.Equals(source.SiloAddress));
            await services.GetRequiredService<LocalReminderService>().TestOnlyWaitForSiloStatusListeners(cancellation.Token);
            var client = new ReminderServiceClient(services);
            var grain = client.FindGrainOwnedBy(joining);
            var target = client.ForGrain(grain);
            Task request = unregister
                ? target.UnregisterReminder(new ReminderData(grain, "old", "etag"), cancellation.Token)
                : target.RegisterOrUpdateReminder(grain, "new", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cancellation.Token);
            var first = await Task.WhenAny(request, clock.WaitForStallTimerAsync(cancellation.Token));
            await first;
            Assert.False(request.IsCompleted);
            Assert.Equal(0, table.RangeReadCount);
            Assert.Null(table.LastUpsertStartAt);
            Assert.False(table.Removing.Task.IsCompleted);

            gate.Release.TrySetResult();
            await initial.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(request.IsCompleted);
            Assert.Null(table.LastUpsertStartAt);
            Assert.False(table.Removing.Task.IsCompleted);
            initial.Release();
            table.Removed.TrySetResult(true);
            await request.WaitAsync(cancellation.Token);
            Assert.Equal(unregister, table.Removing.Task.IsCompleted);
            Assert.Equal(!unregister, table.LastUpsertStartAt.HasValue);
        }
        finally
        {
            gate.Release.TrySetResult();
            initial.Release();
            table.Removed.TrySetResult(true);
            await join.WaitAsync(TestConstants.InitTimeout, TestContext.Current.CancellationToken);
        }
    }

    private sealed class BeforeGrainServicesStart : ILifecycleParticipant<ISiloLifecycle>
    {
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Participate(ISiloLifecycle lifecycle)
            => lifecycle.Subscribe(nameof(BeforeGrainServicesStart), ServiceLifecycleStage.BecomeActive,
                cancellationToken => Release.Task.WaitAsync(cancellationToken));
    }

    private sealed class ReminderServiceClient(IServiceProvider services) : GrainServiceClient<IReminderService>(services)
    {
        public IReminderService ForGrain(GrainId grainId) => GetGrainService(grainId);

        public GrainId FindGrainOwnedBy(SiloAddress address)
        {
            var destination = GetGrainService(address).GetGrainId();
            return Enumerable.Range(0, 1024).Select(i => GrainId.Create("test", $"joining-{i}"))
                .First(id => GetGrainService(id).GetGrainId() == destination);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_ContractionPreservesRetainedGrainStallDeadline()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var grain = GrainId.Create("test", "retained");
        var hash = grain.GetUniformHashCode();
        var register = new Task<Task>(() => service.RegisterOrUpdateReminder(
            grain, "retained", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        var write = await register.WaitAsync(cancellation.Token);
        await clock.WaitForStallTimerAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(10));
        var change = service.TestOnlyChangeRange(
            RangeFactory.CreateFullRange(), RangeFactory.CreateRange(unchecked(hash - 1), hash), increased: false);
        await clock.WaitForStallTimerAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(9));
        Assert.False(write.IsCompleted);
        clock.Advance(TimeSpan.FromSeconds(1));
        var error = await Assert.ThrowsAsync<OrleansException>(() => write.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.IsType<TimeoutException>(error.InnerException);
        initial.Release();
        await change.WaitAsync(cancellation.Token);
        Assert.Null(table.LastUpsertStartAt);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_CanceledAndTimedOutRegistrationsNeverReachStorage()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var builder = new InProcessTestClusterBuilder(1);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable>(table)));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        using var caller = new CancellationTokenSource();
        var canceled = await BeginRegistrationAsync("cancel", caller.Token);
        var stalled = await BeginRegistrationAsync("stall", cancellation.Token);

        await clock.AdvanceAsync(TimeSpan.FromSeconds(19), cancellation.Token);
        Assert.False(canceled.IsCompleted);
        Assert.False(stalled.IsCompleted);
        caller.Cancel();
        var canceledError = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => canceled.WaitAsync(cancellation.Token));
        Assert.Equal(caller.Token, canceledError.CancellationToken);

        await clock.AdvanceAsync(TimeSpan.FromSeconds(1), cancellation.Token);
        var timeout = await Assert.ThrowsAsync<OrleansException>(() => stalled.WaitAsync(cancellation.Token));
        Assert.IsType<TimeoutException>(timeout.InnerException);
        initial.Release();
        await clock.DiagnosticObserver.WaitForReminderServiceStartedAsync(cancellation.Token, cluster.Silos[0].SiloAddress);
        Assert.Null(table.LastUpsertStartAt);

        Task<Task<IGrainReminder>> BeginRegistrationAsync(string name, CancellationToken token)
        {
            var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
                GrainId.Create("test", name), name, TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), token));
            service.Scheduler.QueueTask(register);
            return register.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_AllowsUpdatesForLoadedRangeWhileNextReadIsBlocked()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var grainId = GrainId.Create("test", "early");
        var hash = grainId.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(unchecked(hash - 3), unchecked(hash - 2)),
            RangeFactory.CreateRange(unchecked(hash - 1), hash),
            RangeFactory.CreateRange(unchecked(hash + 1), unchecked(hash + 2))]);
        var change = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        var dueTime = TimeSpan.FromSeconds(5);
        var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
            grainId, "early", dueTime, TimeSpan.FromHours(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        var registration = await register.WaitAsync(cancellation.Token);
        Assert.False(registration.IsCompleted);
        await clock.WaitForStallTimerAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(10));
        using var target = table.BlockNextRangeRead(cancellation.Token);
        first.Release();
        await target.WaitUntilBlockedAsync(cancellation.Token);
        // Wait for the registration to rearm its timeout before crossing the original t=20 deadline.
        await clock.WaitForStallTimerAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(11));
        Assert.False(registration.IsCompleted);
        using var last = table.BlockNextRangeRead(cancellation.Token);
        target.Release();
        await last.WaitUntilBlockedAsync(cancellation.Token);
        var reminder = await registration.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.Equal("early", reminder.ReminderName);
        Assert.Equal(clock.GetUtcNow().UtcDateTime + dueTime, table.LastUpsertStartAt);
        Assert.False(service.TestOnlyIsStarted);
        Assert.False(change.IsCompleted);
        last.Release();
        await change.WaitAsync(cancellation.Token);
        Assert.True(service.TestOnlyIsStarted);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_PreservesReadinessOnlyForContinuouslyOwnedCoverage()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var builder = new InProcessTestClusterBuilder(1);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable>(table)));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();

        var retained = GrainId.Create("test", "retained");
        var reacquired = GrainId.Create("test", "reacquired");
        var start = unchecked(retained.GetUniformHashCode() - 1);
        var end = reacquired.GetUniformHashCode();
        var other = RangeFactory.CreateRange(unchecked(end + 1), unchecked(end + 2));
        var ranges = RangeFactory.CreateRange([RangeFactory.CreateRange(start, end), other]);
        var contracted = RangeFactory.CreateRange([RangeFactory.CreateRange(start, retained.GetUniformHashCode()), other]);
        var change = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        first.Release();
        await second.WaitUntilBlockedAsync(cancellation.Token);

        // Split the loaded range and reacquire the part we lost while the other read is still blocked.
        var shrink = service.TestOnlyChangeRange(ranges, contracted, increased: false);
        var expand = service.TestOnlyChangeRange(contracted, ranges, increased: true);
        var pending = await RegisterAsync(reacquired);
        var ready = await RegisterAsync(retained);
        await ready.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.False(pending.IsCompleted);
        Assert.False(service.TestOnlyIsStarted);

        using var reload = table.BlockNextRangeRead(cancellation.Token);
        second.Release();
        await reload.WaitUntilBlockedAsync(cancellation.Token);
        Assert.Equal((retained.GetUniformHashCode(), end), table.RangeReads[^1]);
        Assert.False(pending.IsCompleted);
        reload.Release();
        await Task.WhenAll(change, shrink, expand, pending).WaitAsync(cancellation.Token);
        await clock.DiagnosticObserver.WaitForReminderServiceStartedAsync(cancellation.Token, cluster.Silos[0].SiloAddress);

        Task<Task<IGrainReminder>> RegisterAsync(GrainId grainId)
        {
            var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
                grainId, "startup", TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1), cancellation.Token));
            service.Scheduler.QueueTask(register);
            return register.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_AlternatingFailuresCompleteStartupAndRetryTheFailedRefresh()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var ranges = RangeFactory.CreateRange([RangeFactory.CreateRange(0, 10), RangeFactory.CreateRange(20, 30)]);
        var scan = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        first.Fail(new ControlledRangeReadException());
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => scan);
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        Assert.False(service.TestOnlyIsStarted);

        // The first range now loads, but the refresh of the already loaded second range fails.
        using var retry = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await retry.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        retry.Release();
        await second.WaitUntilBlockedAsync(cancellation.Token);
        second.Fail(new ControlledRangeReadException());
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        Assert.Equal([(0u, 10u), (20u, 30u), (0u, 10u), (20u, 30u)], table.RangeReads.Skip(1));
        Assert.True(service.TestOnlyIsStarted);
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token));

        using var recovery = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(21));
        await recovery.WaitUntilBlockedAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        recovery.Release();
        await service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
        Assert.Equal([(20u, 30u)], table.RangeReads.Skip(5));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InitialRead_StartsWhenFailedCoverageIsReleased(bool releaseAfterScan)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var retained = RangeFactory.CreateRange(20, 30);
        var ranges = RangeFactory.CreateRange([RangeFactory.CreateRange(0, 10), retained]);
        var scan = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        first.Fail(new ControlledRangeReadException());
        await second.WaitUntilBlockedAsync(cancellation.Token);
        if (releaseAfterScan)
        {
            second.Release();
            await Assert.ThrowsAsync<ControlledRangeReadException>(() => scan);
            await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
            Assert.False(service.TestOnlyIsStarted);
        }

        var contraction = service.TestOnlyChangeRange(ranges, retained, increased: false);
        await DrainSchedulerAsync(service);
        if (!releaseAfterScan)
        {
            second.Release();
            await scan.WaitAsync(cancellation.Token);
        }

        await contraction.WaitAsync(cancellation.Token);
        Assert.True(service.TestOnlyIsStarted);
        Assert.Single(table.RangeReads, range => range == (0u, 10u));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_RepeatedCoverageDoesNotRenewAStalledWrite()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var builder = new InProcessTestClusterBuilder(1);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable>(table)));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        var stalled = GrainId.Create("test", "stalled");
        var hash = stalled.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(0, 10),
            RangeFactory.CreateRange(unchecked(hash - 1), hash),
            RangeFactory.CreateRange(20, 30)]);
        var scan = service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), ranges, increased: false);
        await DrainSchedulerAsync(service);
        using var first = table.BlockNextRangeRead(cancellation.Token);
        initial.Release();
        await first.WaitUntilBlockedAsync(cancellation.Token);
        using var second = table.BlockNextRangeRead(cancellation.Token);
        first.Release();
        await second.WaitUntilBlockedAsync(cancellation.Token);
        var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
            stalled, "stalled", TimeSpan.FromMinutes(1), TimeSpan.FromHours(1), cancellation.Token));
        service.Scheduler.QueueTask(register);
        var write = await register.WaitAsync(cancellation.Token);
        var refresh = service.TestOnlyRefresh();
        await DrainSchedulerAsync(service);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(10), cancellation.Token);
        using var repeat = table.BlockNextRangeRead(cancellation.Token);
        second.Fail(new ControlledRangeReadException());
        await repeat.WaitUntilBlockedAsync(cancellation.Token);
        Assert.Equal((0u, 10u), table.RangeReads[^1]);
        using var last = table.BlockNextRangeRead(cancellation.Token);
        repeat.Release();
        await last.WaitUntilBlockedAsync(cancellation.Token);
        await DrainSchedulerAsync(service);
        await clock.AdvanceAsync(TimeSpan.FromSeconds(11), cancellation.Token);
        var error = await Assert.ThrowsAsync<OrleansException>(() => write.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token));
        Assert.IsType<TimeoutException>(error.InnerException);
        last.Release();
        await Assert.ThrowsAsync<ControlledRangeReadException>(() => Task.WhenAll(scan, refresh));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(1)]
    [InlineData(3)]
    public async Task InitialRead_RetryKeepsLoadedRangeReady(int failures)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        using var initial = table.BlockNextRangeRead(cancellation.Token);
        await cluster.DeployAsync(cancellation.Token);
        await initial.WaitUntilBlockedAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        initial.Fail(new ControlledRangeReadException());
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        var delay = TimeSpan.FromSeconds(31);
        for (var attempt = 1; attempt < failures; attempt++)
        {
            using var read = table.BlockNextRangeRead(cancellation.Token);
            clock.Advance(delay);
            await read.WaitUntilBlockedAsync(cancellation.Token);
            read.Fail(new ControlledRangeReadException());
            await clock.WaitForPeriodicTimerAsync(cancellation.Token);
            delay = TimeSpan.FromMinutes(5);
        }

        var healthy = GrainId.Create("test", "healthy");
        var stalled = GrainId.Create("test", "stalled");
        var hash = healthy.GetUniformHashCode();
        var stalledHash = stalled.GetUniformHashCode();
        var ranges = RangeFactory.CreateRange([
            RangeFactory.CreateRange(unchecked(stalledHash - 1), stalledHash),
            RangeFactory.CreateRange(unchecked(hash - 1), hash)]);
        var count = table.RangeReadCount;
        var full = RangeFactory.CreateFullRange();
        await service.TestOnlyChangeRange(full, full, increased: false);
        Assert.Equal(count, table.RangeReadCount);
        var failed = RangeFactory.CreateRange(unchecked(stalledHash - 1), stalledHash);
        await service.TestOnlyChangeRange(full, failed, increased: false);
        await service.TestOnlyChangeRange(failed, ranges, increased: true);
        Assert.False(service.TestOnlyIsStarted);
        Assert.Equal((unchecked(hash - 1), hash), table.RangeReads[^1]);
        if (failures == 3)
        {
            await Assert.ThrowsAsync<OrleansException>(() => RegisterAsync(stalled));
            await RegisterAsync(healthy);
        }

        using var retry = table.BlockNextRangeRead(cancellation.Token);
        clock.Advance(delay);
        await retry.WaitUntilBlockedAsync(cancellation.Token);
        await RegisterAsync(healthy);
        Assert.False(service.TestOnlyIsStarted);
        retry.Release();
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        Assert.True(service.TestOnlyIsStarted);

        Task<IGrainReminder> RegisterAsync(GrainId id)
        {
            var register = new Task<Task<IGrainReminder>>(() => service.RegisterOrUpdateReminder(
                id, "startup", TimeSpan.FromHours(1), TimeSpan.FromHours(1), cancellation.Token));
            service.Scheduler.QueueTask(register);
            return register.Unwrap().WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task InitialRead_CompletesAfterQueuedContractionWithoutRereading()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        RangeReadGate? firstRead = null;
        NullReturningReminderTable? initialTable = null;
        var builder = new InProcessTestClusterBuilder(1);
        var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, siloBuilder) =>
        {
            var table = new NullReturningReminderTable();
            if (initialTable is null)
            {
                initialTable = table;
                firstRead = table.BlockNextRangeRead(cancellation.Token);
            }

            siloBuilder.AddReminders();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSingleton(table);
                services.AddSingleton<IReminderTable>(
                    static provider => provider.GetRequiredService<NullReturningReminderTable>());
            });
        });

        var cluster = builder.Build();
        InProcessSiloHandle? joinedSilo = null;
        try
        {
            await cluster.DeployAsync(cancellation.Token);
            var initialRead = Assert.IsType<RangeReadGate>(firstRead);
            await initialRead.WaitUntilBlockedAsync(cancellation.Token);
            var initialSilo = Assert.Single(cluster.Silos);
            var reminderService = initialSilo.ServiceProvider.GetRequiredService<LocalReminderService>();
            var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var releaseScheduler = new ManualResetEventSlim();
            var blockingTask = new Task(() =>
            {
                schedulerBlocked.TrySetResult();
                releaseScheduler.Wait(cancellation.Token);
            });
            reminderService.Scheduler.QueueTask(blockingTask);
            await schedulerBlocked.Task.WaitAsync(cancellation.Token);

            try
            {
                initialRead.Release();
                joinedSilo = Assert.Single(await cluster.StartSilosAsync(1, cancellation.Token));
                await reminderService.TestOnlyWaitForSiloStatusListeners(cancellation.Token);
                var started = clock.DiagnosticObserver.WaitForReminderServiceStartedAsync(
                    cancellation.Token,
                    initialSilo.SiloAddress);
                Assert.False(started.IsCompleted);

                releaseScheduler.Set();
                await blockingTask.WaitAsync(cancellation.Token);
                await started;
                Assert.Equal(1, Assert.IsType<NullReturningReminderTable>(initialTable).RangeReadCount);
            }
            finally
            {
                releaseScheduler.Set();
                initialRead.Dispose();
                await blockingTask.WaitAsync(cancellation.Token);
            }
        }
        finally
        {
            try
            {
                using var cleanupCancellation = new CancellationTokenSource(TestConstants.InitTimeout);
                if (joinedSilo is not null)
                {
                    await cluster.StopSiloAsync(joinedSilo, cleanupCancellation.Token);
                }

                await cluster.StopAllSilosAsync(cleanupCancellation.Token);
            }
            finally
            {
                try
                {
                    using var disposeCancellation = new CancellationTokenSource(TestConstants.InitTimeout);
                    await cluster.DisposeAsync().AsTask().WaitAsync(disposeCancellation.Token);
                }
                finally
                {
                    clock.Dispose();
                }
            }
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task SiloStatusListenerBarrier_WaitsForCurrentMembershipVersion()
    {
        var initialSilo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        using var listener = new BlockingSiloStatusListener(initialSilo.SiloAddress);
        var statusOracle = initialSilo.ServiceProvider.GetRequiredService<ISiloStatusOracle>();
        Assert.True(statusOracle.SubscribeToSiloStatusEvents(listener));
        Task<List<InProcessSiloHandle>>? startTask = null;
        InProcessSiloHandle? joinedSilo = null;
        try
        {
            startTask = fixture.HostedCluster.StartSilosAsync(1, cancellation.Token);
            await listener.WaitUntilBlockedAsync(cancellation.Token);

            var reminderService = initialSilo.ServiceProvider.GetRequiredService<LocalReminderService>();
            var barrier = reminderService.TestOnlyWaitForSiloStatusListeners(cancellation.Token);
            Assert.False(barrier.IsCompleted);

            listener.Release();
            joinedSilo = Assert.Single(await startTask.WaitAsync(cancellation.Token));
            await barrier;
        }
        finally
        {
            listener.Release();
            statusOracle.UnSubscribeFromSiloStatusEvents(listener);
            if (joinedSilo is null && startTask is not null)
            {
                using var startupCleanup = new CancellationTokenSource(TestConstants.InitTimeout);
                joinedSilo = Assert.Single(await startTask.WaitAsync(startupCleanup.Token));
            }

            if (joinedSilo is not null)
            {
                using var siloCleanup = new CancellationTokenSource(TestConstants.InitTimeout);
                await fixture.HostedCluster.StopSiloAsync(joinedSilo, siloCleanup.Token);
                await fixture.HostedCluster.WaitForLivenessToStabilizeAsync();
            }
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RangeChanges_CoalesceWhileReadIsInFlight()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var intermediateRange = RangeFactory.CreateRange(0, uint.MaxValue / 3);
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 2);
        await reminderService.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readCount = reminderTable.RangeReadCount;
        var firstReadGate = reminderTable.BlockNextRangeRead(cancellation.Token);
        RangeReadGate? secondReadGate = null;
        try
        {
            var firstRangeChangeTask = reminderService.TestOnlyChangeRange(oldRange, intermediateRange, increased: true);
            await firstReadGate.WaitUntilBlockedAsync(cancellation.Token);

            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.False(reconciliationTask.IsCompleted);

            secondReadGate = reminderTable.BlockNextRangeRead(cancellation.Token);
            var secondRangeChangeTask = reminderService.TestOnlyChangeRange(intermediateRange, newRange, increased: true);
            await DrainSchedulerAsync(reminderService);
            Assert.Equal(readCount + 1, reminderTable.RangeReadCount);
            Assert.False(secondRangeChangeTask.IsCompleted);
            firstReadGate.Release();
            await secondReadGate.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(reconciliationTask.IsCompleted);

            secondReadGate.Release();
            await Task.WhenAll(firstRangeChangeTask, secondRangeChangeTask, reconciliationTask).WaitAsync(cancellation.Token);
            Assert.Equal(1, reminderTable.MaximumConcurrentRangeReads);
            Assert.Equal(
                [(uint.MaxValue / 4, uint.MaxValue / 3), (uint.MaxValue / 4, uint.MaxValue / 2)],
                reminderTable.RangeReads.Skip(readCount));
        }
        finally
        {
            firstReadGate.Release();
            secondReadGate?.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task Refreshes_CoalesceBehindInFlightRead()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var readCount = reminderTable.RangeReadCount;
        var obsoleteRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        RangeReadGate? currentRead = null;
        try
        {
            var firstRefresh = reminderService.TestOnlyRefresh();
            await obsoleteRead.WaitUntilBlockedAsync(cancellation.Token);
            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);

            currentRead = reminderTable.BlockNextRangeRead(cancellation.Token);
            var refreshes = Enumerable.Range(0, 20).Select(_ => reminderService.TestOnlyRefresh()).ToArray();
            await DrainSchedulerAsync(reminderService);
            Assert.Equal(readCount + 1, reminderTable.RangeReadCount);
            obsoleteRead.Release();
            await currentRead.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(reconciliationTask.IsCompleted);

            currentRead.Release();
            await Task.WhenAll(refreshes.Append(firstRefresh).Append(reconciliationTask)).WaitAsync(cancellation.Token);
            Assert.Equal(readCount + 2, reminderTable.RangeReadCount);
            Assert.Equal(1, reminderTable.MaximumConcurrentRangeReads);
        }
        finally
        {
            obsoleteRead.Release();
            currentRead?.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task PeriodicRefresh_QueuedBeforeAcquisitionPreservesTheAcquisitionBarrier()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
        {
            services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            services.AddSingleton<IReminderTable>(table);
        }));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await clock.FirstTimer.Task.WaitAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellation.Token);
        var empty = RangeFactory.CreateRange([]);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), empty, increased: false);
        using var acquisition = table.BlockNextRangeRead(cancellation.Token);
        using var release = new ManualResetEventSlim();
        var blocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = new Task(() =>
        {
            blocked.SetResult();
            release.Wait(cancellation.Token);
        });
        service.Scheduler.QueueTask(blocker);
        await blocked.Task.WaitAsync(cancellation.Token);
        try
        {
            // The tick has no ranges to read. Queue the acquisition behind it before either can execute.
            await Task.Run(() => clock.Advance(TimeSpan.FromMinutes(5)), cancellation.Token);
            var change = service.TestOnlyChangeRange(empty, RangeFactory.CreateFullRange(), increased: true);
            release.Set();
            await acquisition.WaitUntilBlockedAsync(cancellation.Token);
            await clock.WaitForPeriodicTimerAsync(cancellation.Token).WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
            var barrier = service.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.False(barrier.IsCompleted);
            acquisition.Release();
            await Task.WhenAll(change, barrier).WaitAsync(cancellation.Token);
        }
        finally
        {
            release.Set();
            await blocker.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RefreshStartBarrier_CompletesBeforeReconciliation()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var readGate = reminderTable.BlockNextRangeRead(cancellation.Token);
        var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseScheduler = new ManualResetEventSlim();
        var blockingTask = new Task(() =>
        {
            schedulerBlocked.TrySetResult();
            releaseScheduler.Wait(cancellation.Token);
        });
        reminderService.Scheduler.QueueTask(blockingTask);
        await schedulerBlocked.Task.WaitAsync(cancellation.Token);
        try
        {
            var refreshStarted = reminderService.TestOnlyStartRefresh();
            var refresh = await refreshStarted.WaitAsync(cancellation.Token);
            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.False(refresh.IsCompleted);
            Assert.False(reconciliationTask.IsCompleted);

            releaseScheduler.Set();
            await blockingTask.WaitAsync(cancellation.Token);
            await readGate.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(reconciliationTask.IsCompleted);

            readGate.Release();
            await Task.WhenAll(refresh, reconciliationTask).WaitAsync(cancellation.Token);
        }
        finally
        {
            releaseScheduler.Set();
            readGate.Release();
            await blockingTask.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RangeContraction_ClipsQueuedRefresh()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateFullRange();
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseScheduler = new ManualResetEventSlim();
        var blockingTask = new Task(() =>
        {
            schedulerBlocked.TrySetResult();
            releaseScheduler.Wait(cancellation.Token);
        });
        reminderService.Scheduler.QueueTask(blockingTask);
        await schedulerBlocked.Task.WaitAsync(cancellation.Token);

        var refreshRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        RangeReadGate? rangeChangeRead = null;
        var readCount = reminderTable.RangeReadCount;
        try
        {
            var refresh = reminderService.TestOnlyRefresh();
            var queuedRefresh = reminderService.TestOnlyRefresh();
            var rangeChange = reminderService.TestOnlyChangeRange(oldRange, newRange, increased: false);
            var reconciliation = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.False(reconciliation.IsCompleted);

            releaseScheduler.Set();
            await blockingTask.WaitAsync(cancellation.Token);
            await refreshRead.WaitUntilBlockedAsync(cancellation.Token);
            await DrainSchedulerAsync(reminderService);
            Assert.Equal(readCount + 1, reminderTable.RangeReadCount);
            rangeChangeRead = reminderTable.BlockNextRangeRead(cancellation.Token);
            refreshRead.Release();
            await rangeChangeRead.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(reconciliation.IsCompleted);

            rangeChangeRead.Release();
            await Task.WhenAll(refresh, queuedRefresh, rangeChange, reconciliation).WaitAsync(cancellation.Token);
            Assert.Equal([(0u, 0u), (0u, uint.MaxValue / 4)], reminderTable.RangeReads.Skip(readCount));
        }
        finally
        {
            releaseScheduler.Set();
            refreshRead.Release();
            rangeChangeRead?.Release();
            await blockingTask.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RangeChangeBarrier_PropagatesCurrentProviderReadFailure()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 2);
        await reminderService.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readGate = reminderTable.BlockNextRangeRead(cancellation.Token);
        var failure = new ControlledRangeReadException();
        try
        {
            var rangeChangeTask = reminderService.TestOnlyChangeRange(oldRange, newRange, increased: false);
            await readGate.WaitUntilBlockedAsync(cancellation.Token);
            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);

            readGate.Fail(failure);

            var rangeChangeException = await Assert.ThrowsAsync<ControlledRangeReadException>(
                () => rangeChangeTask.WaitAsync(cancellation.Token));
            var reconciliationException = await Assert.ThrowsAsync<ControlledRangeReadException>(
                () => reconciliationTask.WaitAsync(cancellation.Token));
            Assert.Same(failure, rangeChangeException);
            Assert.Same(failure, reconciliationException);

            // An unchanged notification must respect the retry cooldown.
            var readCount = reminderTable.RangeReadCount;
            await reminderService.TestOnlyChangeRange(newRange, newRange, increased: false)
                .WaitAsync(cancellation.Token);
            await reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);
            Assert.Equal(readCount, reminderTable.RangeReadCount);
        }
        finally
        {
            readGate.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryRestart_UsesLatestScheduleAfterPausedRead(bool failedRefresh)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var grain = GrainId.Create("test", "paused");
        var healthy = GrainId.Create("test", "healthy");
        var builder = CreateDeliveryRestartBuilder(table, clock);
        using var observer = ReminderDiagnosticObserver.Create(builder);
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await PauseDeliveryAsync(service, clock, cancellation.Token);
        var now = clock.GetUtcNow().UtcDateTime;
        table.Rows = [Entry(grain, "old", now.AddSeconds(1))];
        await service.TestOnlyRefresh().WaitAsync(cancellation.Token);
        Assert.Equal(0, observer.GetLocalStartCount(grain, "paused"));
        if (failedRefresh)
        {
            // Only the cached grain's range is on cooldown when restart restores full ownership.
            var hash = grain.GetUniformHashCode();
            await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), RangeFactory.CreateRange(unchecked(hash - 1), hash), increased: false);
            table.FailReads = true;
            await Assert.ThrowsAsync<ControlledRangeReadException>(() => service.TestOnlyRefresh());
            table.FailReads = false;
        }

        var updated = Entry(grain, "updated", now.AddSeconds(30));
        var independent = Entry(healthy, "healthy", now.AddSeconds(2));
        table.Rows = [updated, independent];
        await QueueAsync(service, service.Start, cancellation.Token);
        var tick = observer.WaitForReminderTickAsync(grain, cancellation.Token, "paused");
        await observer.WaitForLocalReminderScheduleAsync(healthy, "paused", cancellation.Token);
        var healthyTick = observer.WaitForReminderTickAsync(healthy, cancellation.Token, "paused");
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.Equal(independent.StartAt, (await healthyTick.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token)).Status.CurrentTickTime);

        // By t=21 the failed range's 10-20 second cooldown has elapsed.
        clock.Advance(TimeSpan.FromSeconds(19));
        await observer.WaitForLocalReminderScheduleAsync(grain, "paused", cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(9));
        var delivered = await tick.WaitAsync(TimeSpan.FromSeconds(5), cancellation.Token);
        Assert.Equal(updated.StartAt, delivered.Status.FirstTickTime);
        Assert.Equal(updated.StartAt, delivered.Status.CurrentTickTime);
        Assert.Equal(1, observer.GetTickCount(grain, "paused"));

        static ReminderEntry Entry(GrainId id, string tag, DateTime startAt) => new()
        {
            GrainId = id,
            ReminderName = "paused",
            StartAt = startAt,
            Period = TimeSpan.FromMinutes(1),
            ETag = tag,
        };
    }

    private static InProcessTestClusterBuilder CreateDeliveryRestartBuilder(NullReturningReminderTable table, RefreshClock clock)
    {
        var builder = new InProcessTestClusterBuilder(1);
        builder.ConfigureSilo((_, silo) =>
        {
            silo.AddReminders();
            silo.Services.AddKeyedSingleton<TimeProvider>(ReminderTimeProviderNames.Reminders, clock);
            silo.Services.AddSingleton<IReminderTable>(table);
            silo.AddOutgoingGrainCallFilter(context =>
            {
                if (context.InterfaceMethod.DeclaringType != typeof(IRemindable))
                {
                    return context.Invoke();
                }

                context.Response = Response.Completed;
                return Task.CompletedTask;
            });
        });
        return builder;
    }

    private static async Task PauseDeliveryAsync(LocalReminderService service, RefreshClock clock, CancellationToken cancellationToken)
    {
        await clock.FirstTimer.Task.WaitAsync(cancellationToken);
        clock.Advance(TimeSpan.FromSeconds(31));
        await clock.WaitForPeriodicTimerAsync(cancellationToken);
        await QueueAsync(service, service.Stop, cancellationToken);
    }

    private static Task QueueAsync(LocalReminderService service, Func<Task> action, CancellationToken cancellationToken)
    {
        var task = new Task<Task>(action);
        service.Scheduler.QueueTask(task);
        return task.Unwrap().WaitAsync(cancellationToken);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task DeliveryRestart_DiscardsPausedSnapshotWithUnchangedOwnership()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var table = new NullReturningReminderTable();
        var clock = new RefreshClock();
        var grain = GrainId.Create("test", "restart");
        var builder = CreateDeliveryRestartBuilder(table, clock);
        using var observer = ReminderDiagnosticObserver.Create(builder);
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        var service = Assert.Single(cluster.Silos).ServiceProvider.GetRequiredService<LocalReminderService>();
        await PauseDeliveryAsync(service, clock, cancellation.Token);
        var now = clock.GetUtcNow().UtcDateTime;
        using var paused = table.BlockNextRangeRead(cancellation.Token);
        var refresh = service.TestOnlyRefresh();
        await paused.WaitUntilBlockedAsync(cancellation.Token);
        using var fresh = table.BlockNextRangeRead(cancellation.Token);
        await QueueAsync(service, service.Start, cancellation.Token);
        paused.Release(new ReminderTableData([Entry("updated", 1), Entry("deleted", 1)]));
        await fresh.WaitUntilBlockedAsync(cancellation.Token);
        clock.Advance(TimeSpan.FromSeconds(2));
        await DrainSchedulerAsync(service);
        Assert.Equal((0, 0), (observer.GetLocalStartCount(grain, "updated"), observer.GetLocalStartCount(grain, "deleted")));

        var updated = Entry("updated", 10);
        fresh.Release(new ReminderTableData(updated));
        await refresh.WaitAsync(cancellation.Token);
        await observer.WaitForLocalReminderScheduleAsync(grain, "updated", cancellation.Token);
        var tick = observer.WaitForReminderTickAsync(grain, cancellation.Token, "updated");
        clock.Advance(TimeSpan.FromSeconds(8));
        Assert.Equal(updated.StartAt, (await tick).Status.CurrentTickTime);
        Assert.Equal(1, observer.GetTickCount(grain, "updated"));
        Assert.Equal(0, observer.GetLocalStartCount(grain, "deleted"));

        ReminderEntry Entry(string name, int seconds) => new()
        {
            GrainId = grain,
            ReminderName = name,
            StartAt = now.AddSeconds(seconds),
            Period = TimeSpan.FromMinutes(1),
            ETag = $"{name}-{seconds}",
        };
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task DeliveryRestart_ReconcilesContractionBeforeApplyingAnOlderRead()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var builder = new InProcessTestClusterBuilder(2);
        using var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, silo) => silo.AddReminders().ConfigureServices(services =>
            services.AddSingleton<IReminderTable, NullReturningReminderTable>()));
        await using var cluster = builder.Build();
        await cluster.DeployAsync(cancellation.Token);
        await ReminderTopologyStabilizer.WaitForReconciledTopologyAsync(cluster, clock.DiagnosticObserver, cluster.Silos, cancellation.Token);
        var silo = cluster.Silos[0];
        var table = Assert.IsType<NullReturningReminderTable>(silo.ServiceProvider.GetRequiredService<IReminderTable>());
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var before = table.RangeReadCount;
        await service.TestOnlyRefresh().WaitAsync(cancellation.Token);
        var actual = RangeFactory.CreateRange(table.RangeReads.Skip(before)
            .Select(range => RangeFactory.CreateRange(range.Begin, range.End)).ToList());
        var grainId = Enumerable.Range(0, 1024).Select(i => GrainId.Create("test", $"released-{i}"))
            .First(id => !actual.InRange(id));

        // The provider already reports the contraction, but the service still owns its previous range.
        var full = RangeFactory.CreateFullRange();
        await service.TestOnlyChangeRange(actual, full, increased: true);
        using var read = table.BlockNextRangeRead(cancellation.Token);
        var refresh = service.TestOnlyRefresh();
        await read.WaitUntilBlockedAsync(cancellation.Token);
        var restart = new Task<Task>(async () =>
        {
            await service.Stop();
            await service.Start();
        });
        service.Scheduler.QueueTask(restart);
        await restart.Unwrap().WaitAsync(cancellation.Token);
        var contraction = service.TestOnlyChangeRange(full, actual, increased: false);
        await DrainSchedulerAsync(service);
        read.Release(new ReminderTableData(new ReminderEntry
        {
            GrainId = grainId,
            ReminderName = "released",
            StartAt = clock.UtcNow.UtcDateTime.AddMinutes(1),
            Period = TimeSpan.FromMinutes(1),
            ETag = "old",
        }));
        await Task.WhenAll(refresh, contraction).WaitAsync(cancellation.Token);
        Assert.Equal(0, clock.DiagnosticObserver.GetLocalStartCount(grainId, "released"));
    }

    [TestSuite("BVT"), TestProvider("None")]
    [Theory, TestCategory("BVT")]
    [InlineData(10u)]
    [InlineData(20u)]
    public async Task FailedAcquisition_OnlyBacksOffContinuouslyOwnedCoverage(uint retainedEnd)
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        var service = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var table = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var original = RangeFactory.CreateRange(0, 10);
        var expanded = RangeFactory.CreateRange(0, 30);
        var retained = RangeFactory.CreateRange(0, retainedEnd);
        await service.TestOnlyChangeRange(RangeFactory.CreateFullRange(), original, increased: false);
        var count = table.RangeReadCount;
        using var obsolete = table.BlockNextRangeRead(cancellation.Token);
        var acquire = service.TestOnlyChangeRange(original, expanded, increased: true);
        await obsolete.WaitUntilBlockedAsync(cancellation.Token);
        var shrink = service.TestOnlyChangeRange(expanded, retained, increased: false);
        var reacquire = service.TestOnlyChangeRange(retained, expanded, increased: true);
        await DrainSchedulerAsync(service);
        obsolete.Fail(new ControlledRangeReadException());
        var reconciliation = Task.WhenAll(acquire, shrink, reacquire).WaitAsync(cancellation.Token);
        if (retainedEnd == 10)
        {
            await reconciliation;
        }
        else
        {
            await Assert.ThrowsAsync<ControlledRangeReadException>(() => reconciliation);
        }

        Assert.Equal([(10u, 30u), (retainedEnd, 30u)], table.RangeReads.Skip(count));
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task FailedAcquisition_PreservesPendingCoverageAcrossChanges()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var intermediateRange = RangeFactory.CreateRange(0, uint.MaxValue / 3);
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 2);
        await reminderService.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readCount = reminderTable.RangeReadCount;
        var obsoleteRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        var failure = new ControlledRangeReadException();
        try
        {
            var obsoleteRangeChange = reminderService.TestOnlyChangeRange(oldRange, intermediateRange, increased: true);
            await obsoleteRead.WaitUntilBlockedAsync(cancellation.Token);
            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);

            var currentRangeChange = reminderService.TestOnlyChangeRange(intermediateRange, newRange, increased: true);
            await DrainSchedulerAsync(reminderService);

            obsoleteRead.Fail(failure);
            var obsoleteException = await Assert.ThrowsAsync<ControlledRangeReadException>(
                () => obsoleteRangeChange.WaitAsync(cancellation.Token));
            Assert.Same(failure, obsoleteException);
            Assert.Same(failure, await Assert.ThrowsAsync<ControlledRangeReadException>(() => currentRangeChange));
            Assert.Same(failure, await Assert.ThrowsAsync<ControlledRangeReadException>(() => reconciliationTask));
            await reminderService.TestOnlyChangeRange(newRange, newRange, increased: true).WaitAsync(cancellation.Token);
            Assert.Equal(
                [(uint.MaxValue / 4, uint.MaxValue / 3), (uint.MaxValue / 3, uint.MaxValue / 2)],
                reminderTable.RangeReads.Skip(readCount));
        }
        finally
        {
            obsoleteRead.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RangeChangeBarrier_StopsWaitingWhenCanceled()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 2);
        await reminderService.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readGate = reminderTable.BlockNextRangeRead(cancellation.Token);
        try
        {
            var rangeChangeTask = reminderService.TestOnlyChangeRange(oldRange, newRange, increased: false);
            await readGate.WaitUntilBlockedAsync(cancellation.Token);

            using var barrierCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            var reconciliationTask = reminderService.TestOnlyWaitForRangeChangeReconciliation(barrierCancellation.Token);
            Assert.False(reconciliationTask.IsCompleted);

            barrierCancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reconciliationTask);

            readGate.Release();
            await rangeChangeTask.WaitAsync(cancellation.Token);
        }
        finally
        {
            readGate.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task RangeChangeBarrier_DoesNotDependOnServiceSchedulerAvailability()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        _ = await fixture.ReminderHarness.WaitForServicesReadyAsync(
            [silo],
            TestConstants.InitTimeout,
            cancellation.Token);

        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        await reminderService.TestOnlyWaitForRangeChangeReconciliation(cancellation.Token);

        var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseScheduler = new ManualResetEventSlim();
        var blockingTask = new Task(() =>
        {
            schedulerBlocked.TrySetResult();
            releaseScheduler.Wait(cancellation.Token);
        });
        reminderService.Scheduler.QueueTask(blockingTask);
        await schedulerBlocked.Task.WaitAsync(cancellation.Token);

        try
        {
            using var barrierCancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
            barrierCancellation.CancelAfter(TimeSpan.FromSeconds(1));
            await reminderService.TestOnlyWaitForRangeChangeReconciliation(barrierCancellation.Token);
        }
        finally
        {
            releaseScheduler.Set();
            await blockingTask.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task StartupTopologyBarrier_UsesCompletedInitialLoadForSingleSilo()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [silo],
            cancellation.Token);

        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseScheduler = new ManualResetEventSlim();
        var blockingTask = new Task(() =>
        {
            schedulerBlocked.TrySetResult();
            releaseScheduler.Wait(cancellation.Token);
        });
        reminderService.Scheduler.QueueTask(blockingTask);
        await schedulerBlocked.Task.WaitAsync(cancellation.Token);

        try
        {
            await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
                fixture.HostedCluster,
                fixture.DiagnosticObserver,
                [silo],
                cancellation.Token);
        }
        finally
        {
            releaseScheduler.Set();
            await blockingTask.WaitAsync(cancellation.Token);
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task StableTopologyBarrier_DoesNotStartAnExtraRefresh()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [silo],
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var rangeReadCount = reminderTable.RangeReadCount;

        await ReminderTopologyStabilizer.WaitForStableTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [silo],
            cancellation.Token);

        Assert.Equal(rangeReadCount, reminderTable.RangeReadCount);
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task StartupTopologyBarrier_DoesNotRefreshStableMultiSiloTopology()
    {
        var builder = new InProcessTestClusterBuilder(2);
        var clock = builder.AddReminderTestClock();
        builder.ConfigureSilo((_, siloBuilder) =>
        {
            siloBuilder.AddReminders();
            siloBuilder.ConfigureServices(services =>
            {
                services.AddSingleton<NullReturningReminderTable>();
                services.AddSingleton<IReminderTable>(
                    static provider => provider.GetRequiredService<NullReturningReminderTable>());
            });
        });

        var cluster = builder.Build();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        try
        {
            await cluster.DeployAsync(cancellation.Token);
            await ReminderTopologyStabilizer.WaitForReconciledTopologyAsync(
                cluster,
                clock.DiagnosticObserver,
                cluster.Silos,
                cancellation.Token);
            var reminderTables = cluster.Silos
                .Select(silo => silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>())
                .ToArray();
            var rangeReadCounts = reminderTables.Select(table => table.RangeReadCount).ToArray();

            await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
                cluster,
                clock.DiagnosticObserver,
                cluster.Silos,
                cancellation.Token);

            Assert.Equal(rangeReadCounts, reminderTables.Select(table => table.RangeReadCount));
        }
        finally
        {
            try
            {
                using var cleanupCancellation = new CancellationTokenSource(TestConstants.InitTimeout);
                await cluster.StopAllSilosAsync(cleanupCancellation.Token);
            }
            finally
            {
                try
                {
                    using var disposeCancellation = new CancellationTokenSource(TestConstants.InitTimeout);
                    await cluster.DisposeAsync().AsTask().WaitAsync(disposeCancellation.Token);
                }
                finally
                {
                    clock.Dispose();
                }
            }
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task StableTopologyBarrier_WaitsForAcquiredMembershipRange()
    {
        var initialSilo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [initialSilo],
            cancellation.Token);

        var reminderTable = initialSilo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = initialSilo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var joinedSilo = Assert.Single(await fixture.HostedCluster.StartSilosAsync(1, cancellation.Token));
        await ReminderTopologyStabilizer.WaitForStableTopologyAsync(
            fixture.HostedCluster, fixture.DiagnosticObserver, [joinedSilo], cancellation.Token);
        var rangeRead = reminderTable.BlockNextRangeRead(cancellation.Token);
        var schedulerBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var releaseScheduler = new ManualResetEventSlim();
        var blockingTask = new Task(() =>
        {
            schedulerBlocked.TrySetResult();
            releaseScheduler.Wait(cancellation.Token);
        });
        reminderService.Scheduler.QueueTask(blockingTask);
        await schedulerBlocked.Task.WaitAsync(cancellation.Token);
        var stopped = false;
        try
        {
            await fixture.HostedCluster.StopSiloAsync(joinedSilo, cancellation.Token);
            stopped = true;
            await reminderService.TestOnlyWaitForSiloStatusListeners(cancellation.Token);

            var barrier = ReminderTopologyStabilizer.WaitForStableTopologyAsync(
                fixture.HostedCluster,
                fixture.DiagnosticObserver,
                [initialSilo],
                cancellation.Token);
            Assert.False(barrier.IsCompleted);

            releaseScheduler.Set();
            await blockingTask.WaitAsync(cancellation.Token);
            await rangeRead.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(barrier.IsCompleted);

            rangeRead.Release();
            await barrier;
        }
        finally
        {
            releaseScheduler.Set();
            rangeRead.Release();
            await blockingTask.WaitAsync(cancellation.Token);
            if (!stopped)
            {
                using var siloCleanup = new CancellationTokenSource(TestConstants.InitTimeout);
                await fixture.HostedCluster.StopSiloAsync(joinedSilo, siloCleanup.Token);
                await fixture.HostedCluster.WaitForLivenessToStabilizeAsync();
            }
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task ReconciledTopologyBarrier_WaitsForQueuedRangeChange()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [silo],
            cancellation.Token);

        var reminderTable = silo.ServiceProvider.GetRequiredService<NullReturningReminderTable>();
        var reminderService = silo.ServiceProvider.GetRequiredService<LocalReminderService>();
        var oldRange = RangeFactory.CreateRange(0, uint.MaxValue / 4);
        var newRange = RangeFactory.CreateRange(0, uint.MaxValue / 2);
        await reminderService.TestOnlyChangeRange(RangeFactory.CreateFullRange(), oldRange, increased: false);
        var readGate = reminderTable.BlockNextRangeRead(cancellation.Token);

        try
        {
            var rangeChange = reminderService.TestOnlyChangeRange(oldRange, newRange, increased: false);
            var barrier = ReminderTopologyStabilizer.WaitForReconciledTopologyAsync(
                fixture.HostedCluster,
                fixture.DiagnosticObserver,
                [silo],
                cancellation.Token);

            await readGate.WaitUntilBlockedAsync(cancellation.Token);
            Assert.False(barrier.IsCompleted);

            readGate.Release();
            await Task.WhenAll(rangeChange, barrier).WaitAsync(cancellation.Token);
        }
        finally
        {
            readGate.Release();
        }
    }

    [TestSuite("BVT")]
    [TestProvider("None")]
    [Fact, TestCategory("BVT")]
    public async Task ReconciledTopologyBarrier_ObservesStartedServiceWithLateObserver()
    {
        var silo = Assert.Single(fixture.HostedCluster.Silos);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TestConstants.InitTimeout);
        await ReminderTopologyStabilizer.WaitForStartupTopologyAsync(
            fixture.HostedCluster,
            fixture.DiagnosticObserver,
            [silo],
            cancellation.Token);

        using var lateObserver = ReminderDiagnosticObserver.Create(fixture.HostedCluster);
        await ReminderTopologyStabilizer.WaitForReconciledTopologyAsync(
            fixture.HostedCluster,
            lateObserver,
            [silo],
            cancellation.Token);
    }

    public sealed class Fixture : BaseInProcessTestClusterFixture
    {
        private ReminderTestClock? _clock;

        public ReminderLifecycleHarness ReminderHarness { get; } = new();
        public ReminderDiagnosticObserver DiagnosticObserver { get; private set; } = null!;

        protected override void ConfigureTestCluster(InProcessTestClusterBuilder builder)
        {
            builder.Options.InitialSilosCount = 1;
            _clock = builder.AddReminderTestClock();
            DiagnosticObserver = _clock.DiagnosticObserver;
            builder.ConfigureSilo((_, siloBuilder) =>
            {
                siloBuilder.AddReminders();
                siloBuilder.ConfigureServices(services =>
                {
                    services.AddSingleton<NullReturningReminderTable>();
                    services.AddSingleton<IReminderTable>(
                        static provider => provider.GetRequiredService<NullReturningReminderTable>());
                });
            });
        }

        public override async ValueTask DisposeAsync()
        {
            try
            {
                using var cleanupCancellation = new CancellationTokenSource(TestConstants.InitTimeout);
                await base.DisposeAsync().AsTask().WaitAsync(cleanupCancellation.Token);
            }
            finally
            {
                ReminderHarness.Dispose();
                _clock?.Dispose();
            }
        }
    }

    private sealed class BlockingSiloStatusListener(SiloAddress localSilo) : ISiloStatusListener, IDisposable
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _release = new();
        private int _hasBlocked;

        public void SiloStatusChangeNotification(SiloAddress updatedSilo, SiloStatus status)
        {
            if (updatedSilo.Equals(localSilo)
                || status != SiloStatus.Active
                || Interlocked.Exchange(ref _hasBlocked, 1) != 0)
            {
                return;
            }

            _blocked.TrySetResult();
            _release.Wait();
        }

        public Task WaitUntilBlockedAsync(CancellationToken cancellationToken)
            => _blocked.Task.WaitAsync(cancellationToken);

        public void Release() => _release.Set();

        public void Dispose() => _release.Dispose();
    }

    private sealed class AdjustableWallClock(TimeProvider elapsed) : TimeProvider
    {
        public TimeSpan Offset { get; set; }
        public override DateTimeOffset GetUtcNow() => elapsed.GetUtcNow() + Offset;
        public override long GetTimestamp() => elapsed.GetTimestamp();
        public override long TimestampFrequency => elapsed.TimestampFrequency;
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
            => elapsed.CreateTimer(callback, state, dueTime, period);
    }

    private sealed class RefreshClock : FakeTimeProvider
    {
        public TaskCompletionSource FirstTimer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource RetryScheduled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Channel<bool> _periodicTimers = Channel.CreateUnbounded<bool>();
        private readonly Channel<bool> _stallTimers = Channel.CreateUnbounded<bool>();

        public async Task WaitForPeriodicTimerAsync(CancellationToken cancellationToken)
            => await _periodicTimers.Reader.ReadAsync(cancellationToken);

        public async Task WaitForStallTimerAsync(CancellationToken cancellationToken)
            => await _stallTimers.Reader.ReadAsync(cancellationToken);

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = base.CreateTimer(callback, state, dueTime, period);
            if (!FirstTimer.TrySetResult() && dueTime >= TimeSpan.FromSeconds(10) && dueTime <= TimeSpan.FromSeconds(20))
            {
                RetryScheduled.TrySetResult();
            }

            if (dueTime == TimeSpan.FromMinutes(5))
            {
                _periodicTimers.Writer.TryWrite(true);
            }
            else if (dueTime == TimeSpan.FromSeconds(20) || dueTime == TimeSpan.FromSeconds(10))
            {
                _stallTimers.Writer.TryWrite(true);
            }

            return timer;
        }
    }

    private sealed class NullReturningReminderTable : IReminderTable
    {
        private int rangeReadCount;
        private readonly List<(uint Begin, uint End)> rangeReads = [];
        private int concurrentRangeReads;
        private RangeReadGate? nextRangeRead;

        public int RangeReadCount => Volatile.Read(ref rangeReadCount);
        public bool FailReads { get; set; }
        public ReminderEntry[]? Rows { get; set; }
        public int MaximumConcurrentRangeReads { get; private set; }
        public (uint Begin, uint End)[] RangeReads
        {
            get
            {
                lock (rangeReads)
                {
                    return rangeReads.ToArray();
                }
            }
        }

        public RangeReadGate BlockNextRangeRead(CancellationToken cancellationToken)
        {
            var gate = new RangeReadGate(this);
            if (Interlocked.CompareExchange(ref nextRangeRead, gate, null) is not null)
            {
                gate.Dispose();
                throw new InvalidOperationException("A range read is already blocked.");
            }

            gate.RegisterCancellation(cancellationToken);
            return gate;
        }

        internal void Remove(RangeReadGate gate)
            => Interlocked.CompareExchange(ref nextRangeRead, null, gate);

        public Task StartAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public async Task<ReminderTableData> ReadRows(uint begin, uint end)
        {
            Interlocked.Increment(ref rangeReadCount);
            lock (rangeReads)
            {
                rangeReads.Add((begin, end));
                MaximumConcurrentRangeReads = Math.Max(MaximumConcurrentRangeReads, ++concurrentRangeReads);
            }

            try
            {
                if (Interlocked.Exchange(ref nextRangeRead, null) is { } gate)
                {
                    gate.MarkBlocked();
                    return await gate.Task;
                }

                if (FailReads) throw new ControlledRangeReadException();

                if (Rows is { } rows)
                {
                    var range = RangeFactory.CreateRange(begin, end);
                    return new ReminderTableData(rows.Where(row => range.InRange(row.GrainId)));
                }

                // Simulate a provider binary compiled before the return value was annotated as non-null.
                return null!;
            }
            finally
            {
                lock (rangeReads)
                {
                    concurrentRangeReads--;
                }
            }
        }

        public Task<ReminderTableData> ReadRows(GrainId grainId) => throw new NotSupportedException();

        public Task<ReminderEntry?> ReadRow(GrainId grainId, string reminderName) => throw new NotSupportedException();

        public DateTime? LastUpsertStartAt { get; private set; }

        public Task<string?> UpsertRow(ReminderEntry entry)
        {
            LastUpsertStartAt = entry.StartAt;
            return Task.FromResult<string?>("etag");
        }

        public TaskCompletionSource Removing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource<bool> Removed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<bool> RemoveRow(GrainId grainId, string reminderName, string eTag)
        {
            Removing.TrySetResult();
            return Removed.Task;
        }

        public Task TestOnlyClearTable() => throw new NotSupportedException();
    }

    private sealed class RangeReadGate : IDisposable
    {
        private readonly NullReturningReminderTable owner;
        private readonly TaskCompletionSource blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<ReminderTableData> release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken cancellationToken;
        private CancellationTokenRegistration cancellationRegistration;
        private int completed;

        public RangeReadGate(NullReturningReminderTable owner)
        {
            this.owner = owner;
        }

        public void RegisterCancellation(CancellationToken cancellationToken)
        {
            this.cancellationToken = cancellationToken;
            cancellationRegistration = cancellationToken.Register(
                static state => ((RangeReadGate)state!).Cancel(),
                this);
        }

        public Task<ReminderTableData> Task => release.Task;

        public void MarkBlocked() => blocked.TrySetResult();

        public Task WaitUntilBlockedAsync(CancellationToken cancellationToken) => blocked.Task.WaitAsync(cancellationToken);

        public void Release(ReminderTableData? result = null) => Complete(() => release.TrySetResult(result!));

        public void Fail(Exception exception) => Complete(() => release.TrySetException(exception));

        public void Dispose()
        {
            Release();
            cancellationRegistration.Dispose();
        }

        private void Cancel() => Complete(() => release.TrySetCanceled(cancellationToken));

        private void Complete(Action complete)
        {
            if (Interlocked.Exchange(ref completed, 1) == 0)
            {
                owner.Remove(this);
                complete();
            }
        }
    }

    private sealed class ControlledRangeReadException : Exception;
}
