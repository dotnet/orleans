using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using Orleans.Hosting;
using Orleans.Runtime;
using Orleans.Runtime.ConsistentRing;
using Orleans.Runtime.MembershipService;
using Orleans.Services;
using Orleans.TestingHost;
using TestExtensions;
using Xunit;

namespace UnitTests.Runtime;

/// <summary>
/// A silo whose start fails or is interrupted stops the lifecycle stages which had already started (#11674).
/// </summary>
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Runtime")]
[TestCategory("BVT"), TestCategory("Lifecycle")]
public class SiloStartFailureTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(30);

    public enum EarlyStopMode
    {
        StopAsync,
        DisposeAsync,
        Dispose,
    }

    [Fact]
    public async Task FailedStart_StopsTheStartedStagesBeforeRethrowing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false);
        var laterStage = new RecordingParticipant(ServiceLifecycleStage.Active);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo.ConfigureServices(services =>
            {
                services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(participant);
                services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(laterStage);
            }));
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(cancellationToken)).WaitAsync(TestTimeout, cancellationToken);

        Assert.Same(participant.Failure, exception);
        Assert.Equal(1, participant.StartCount);
        Assert.Equal(1, participant.StopCount);
        Assert.False(participant.StopTokenWasCancelledAtEntry);
        Assert.Equal(0, laterStage.StartCount);
        Assert.Equal(0, laterStage.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);

        // Stopping the host afterwards completes instead of throwing, and restarting is rejected.
        await host.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
        await Assert.ThrowsAsync<InvalidOperationException>(() => silo.StartAsync(cancellationToken));
    }

    [Fact]
    public async Task StartCancelledExternally_StopsTheStartedStagesBeforeRethrowing()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: true);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var start = host.StartAsync(startCts.Token);
        await participant.Blocked.WaitAsync(TestTimeout, cancellationToken);
        Assert.Equal(SiloStatus.Joining, membership.LocalSiloStatus);
        Assert.True(await CanConnectAsync(siloPort, cancellationToken));

        startCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.Equal(1, participant.StopCount);
        Assert.False(participant.StopTokenWasCancelledAtEntry);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StartCancelledDuringServiceLifecycleStartedCallback_RollsBackAndTerminates(bool viaStopAsync)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var enteredStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(siloPort, gatewayPort, static _ => { });
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();
        var serviceLifecycle = host.Services.GetRequiredService<IServiceLifecycle>();

        using var registration = serviceLifecycle.Started.Register(async (_, ct) =>
        {
            enteredStarted.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct);
        });

        using var startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var start = host.StartAsync(startCts.Token);
        await enteredStarted.Task.WaitAsync(TestTimeout, cancellationToken);

        if (viaStopAsync)
        {
            await host.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
        }
        else
        {
            startCts.Cancel();
        }

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task PreCancelledStart_TerminatesWithoutStartingStages()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => silo.StartAsync(new CancellationToken(canceled: true))).WaitAsync(TestTimeout, cancellationToken);

        Assert.Equal(0, participant.StartCount);
        Assert.Equal(0, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
        await Assert.ThrowsAsync<InvalidOperationException>(() => silo.StartAsync(cancellationToken));
        await silo.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
        await silo.DisposeAsync().AsTask().WaitAsync(TestTimeout, cancellationToken);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringStart_CancelsTheStartAndStopsTheStartedStages(bool dispose)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var startCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participant = new StartParticipant(blockUntilCancelled: true, startCleanup: startCleanup.Task);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var start = host.StartAsync(cancellationToken);
        var startObservedTermination = false;
        var observedStart = Task.Run(async () =>
        {
            try
            {
                await start.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                startObservedTermination = silo.SiloTerminated.IsCompletedSuccessfully;
                throw;
            }
        }, CancellationToken.None);

        Task stop = Task.CompletedTask;
        try
        {
            await participant.Blocked.WaitAsync(TestTimeout, cancellationToken);
            Assert.Equal(SiloStatus.Joining, membership.LocalSiloStatus);
            Assert.True(await CanConnectAsync(siloPort, cancellationToken));

            stop = dispose
                ? silo.DisposeAsync().AsTask()
                : host.StopAsync(cancellationToken);

            // OnStart must finish exiting before OnStop begins.
            await participant.StartCancelled.WaitAsync(TestTimeout, cancellationToken);
            Assert.Equal(0, participant.StopCount);
            Assert.False(stop.IsCompleted);
            Assert.False(start.IsCompleted);
        }
        finally
        {
            startCleanup.TrySetResult();
        }

        await stop.WaitAsync(TestTimeout, cancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => observedStart).WaitAsync(TestTimeout, cancellationToken);

        Assert.True(startObservedTermination);
        Assert.Equal(1, participant.StopCount);
        Assert.False(participant.StopObservedInFlightStart);
        Assert.Equal(dispose, participant.StopTokenWasCancelledAtEntry);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopBeforeRuntimeInitialize_CancelsCleanlyAndStopsBoundListeners()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: true, stage: ServiceLifecycleStage.RuntimeInitialize - 1);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();

        var start = host.StartAsync(cancellationToken);
        await participant.Blocked.WaitAsync(TestTimeout, cancellationToken);

        await host.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);

        Assert.Equal(1, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task FailureBeforeRuntimeInitialize_StopsBoundListenersAndTerminates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false, stage: ServiceLifecycleStage.RuntimeInitialize - 1);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(cancellationToken)).WaitAsync(TestTimeout, cancellationToken);

        Assert.Same(participant.Failure, exception);
        Assert.Equal(1, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopDuringBecomeActive_DoesNotRevertStatusToRunning()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var startCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participant = new StartParticipant(blockUntilCancelled: true, startCleanup: startCleanup.Task);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();

        var start = host.StartAsync(cancellationToken);
        Task stop = Task.CompletedTask;
        try
        {
            await participant.Blocked.WaitAsync(TestTimeout, cancellationToken);
            stop = host.StopAsync(cancellationToken);
            await participant.StartCancelled.WaitAsync(TestTimeout, cancellationToken);
            Assert.Equal(SystemStatus.ShuttingDown, silo.SystemStatus);

            // Simulate Silo.OnBecomeActiveStart reaching its status transition after StopAsync claimed ShuttingDown.
            await silo.OnBecomeActiveStart(CancellationToken.None);
            Assert.Equal(SystemStatus.ShuttingDown, silo.SystemStatus);

            await Assert.ThrowsAsync<OperationCanceledException>(() => silo.OnBecomeActiveStart(new CancellationToken(canceled: true)));
            Assert.Equal(SystemStatus.ShuttingDown, silo.SystemStatus);
        }
        finally
        {
            startCleanup.TrySetResult();
        }

        await stop.WaitAsync(TestTimeout, cancellationToken);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);

        Assert.Equal(1, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task FailedStart_RollbackBlockedInAStopObserver_IsHurriedByALaterDispose()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false, blockStopUntilCancelled: true);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var start = host.StartAsync(cancellationToken);
        await participant.StopBlocked.WaitAsync(TestTimeout, cancellationToken);
        Assert.False(start.IsCompleted);

        // DisposeAsync passes a cancelled token, which cancels the rollback's stop token.
        await silo.DisposeAsync().AsTask().WaitAsync(TestTimeout, cancellationToken);

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.Same(participant.Failure, exception);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task FailedStart_RollbackBlockedInAStopObserver_TimesOutUsingHostShutdownTimeout()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false, blockStopUntilCancelled: true);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo.ConfigureServices(services =>
            {
                services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromMilliseconds(200));
                services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(participant);
            }));
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(cancellationToken)).WaitAsync(TestTimeout, cancellationToken);

        Assert.Same(participant.Failure, exception);
        Assert.True(participant.StopBlocked.IsCompletedSuccessfully);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeDuringFailedStartRollback_WaitsForTheRollbackToComplete(bool disposeAsync)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cleanupBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participant = new StartParticipant(blockUntilCancelled: false, blockStopUntilCancelled: true, stopCleanup: cleanupBarrier.Task);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var start = host.StartAsync(cancellationToken);
        var cleanupReleased = false;
        var disposeObservedCleanupReleased = false;
        var disposeObservedTerminated = false;
        Task? dispose = null;
        try
        {
            await participant.StopBlocked.WaitAsync(TestTimeout, cancellationToken);

            // Disposal hurries the rollback, whose stop observer then runs its cleanup until the barrier is released.
            dispose = Task.Run(async () =>
            {
                if (disposeAsync)
                {
                    await silo.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    silo.Dispose();
                }

                disposeObservedCleanupReleased = Volatile.Read(ref cleanupReleased);
                disposeObservedTerminated = silo.SiloTerminated.IsCompletedSuccessfully;
            }, CancellationToken.None);

            await participant.StopCancelled.WaitAsync(TestTimeout, cancellationToken);

            // The rollback has not reached the membership and listener stages yet, so disposal must still be pending.
            Assert.False(dispose.IsCompleted);
            Assert.False(silo.SiloTerminated.IsCompleted);
            Assert.True(await CanConnectAsync(siloPort, cancellationToken));

            Volatile.Write(ref cleanupReleased, true);
            cleanupBarrier.TrySetResult();

            await dispose.WaitAsync(TestTimeout, cancellationToken);
        }
        finally
        {
            // Also released when a wait or assertion above fails, so that disposing the host does not hang the test.
            Volatile.Write(ref cleanupReleased, true);
            cleanupBarrier.TrySetResult();
            if (dispose is not null)
            {
                await dispose.WaitAsync(TestTimeout, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }

        Assert.True(disposeObservedCleanupReleased);
        Assert.True(disposeObservedTerminated);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.Same(participant.Failure, exception);
    }

    [Fact]
    public async Task ConcurrentStopDuringRollback_WaitsAndCancellingMidWaitHurriesRollback()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(
            blockUntilCancelled: false,
            blockStopUntilCancelled: true,
            throwOnStopCancellation: true);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var start = host.StartAsync(cancellationToken);
        await participant.StopBlocked.WaitAsync(TestTimeout, cancellationToken);

        // One joining StopAsync waits without cancelling; a second joining StopAsync cancels mid-wait to hurry rollback.
        var waitingStop = silo.StopAsync(cancellationToken);
        using var hurryingCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hurryingStop = silo.StopAsync(hurryingCts.Token);

        // A throwing stop-cancellation callback must not escape out of the caller's CancellationTokenSource.Cancel().
        hurryingCts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => hurryingStop).WaitAsync(TestTimeout, cancellationToken);
        await waitingStop.WaitAsync(TestTimeout, cancellationToken);
        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => start).WaitAsync(TestTimeout, cancellationToken);

        Assert.Same(participant.Failure, exception);
        Assert.Equal(1, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopDuringGrainServiceInit_CancelsTheWaitAndStopsTheService()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var initProbe = new GrainServiceProbe(useCleanupBarrier: true);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<BlockedInitGrainService>()
                .ConfigureServices(services => services.AddSingleton(initProbe)));
        var silo = host.Services.GetRequiredService<Silo>();

        // Without cancellation, the start would wait for Init until MaxJoinAttemptTime (5 minutes by default).
        var start = host.StartAsync(cancellationToken);
        Task stop = Task.CompletedTask;
        try
        {
            await initProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

            stop = host.StopAsync(cancellationToken);
            await initProbe.StopObserved.Task.WaitAsync(TestTimeout, cancellationToken);

            // Graceful stop waits for Init to finish cleanup before completing SiloTerminated.
            Assert.False(stop.IsCompleted);
            Assert.False(silo.SiloTerminated.IsCompleted);
        }
        finally
        {
            initProbe.CleanupBarrier.TrySetResult();
        }

        await stop.WaitAsync(TestTimeout, cancellationToken);

        // The stop reached the service, whose Init ended before the silo terminated.
        Assert.True(initProbe.Ended.Task.IsCompletedSuccessfully);
        Assert.Equal(1, initProbe.StopCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisposeDuringGrainServiceInit_WaitsForInterruptedInitAndFinalStopToComplete(bool disposeAsync)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var initProbe = new GrainServiceProbe(useCleanupBarrier: true);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<BlockedInitGrainService>()
                .ConfigureServices(services => services.AddSingleton(initProbe)));
        var silo = host.Services.GetRequiredService<Silo>();

        var start = host.StartAsync(cancellationToken);
        var cleanupReleased = false;
        var disposeObservedCleanupReleased = false;
        var disposeObservedEnded = false;
        var disposeObservedStopped = false;
        Task? dispose = null;
        try
        {
            await initProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

            dispose = Task.Run(async () =>
            {
                if (disposeAsync)
                {
                    await silo.DisposeAsync().ConfigureAwait(false);
                }
                else
                {
                    silo.Dispose();
                }

                disposeObservedCleanupReleased = Volatile.Read(ref cleanupReleased);
                disposeObservedEnded = initProbe.Ended.Task.IsCompletedSuccessfully;
                disposeObservedStopped = initProbe.Stopped.Task.IsCompletedSuccessfully;
            }, CancellationToken.None);

            await initProbe.StopObserved.Task.WaitAsync(TestTimeout, cancellationToken);
            await silo.SiloTerminated.WaitAsync(TestTimeout, cancellationToken);

            // Disposal must not return while the interrupted Init cleanup and final Stop() are still pending.
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, initProbe.StopCount);

            Volatile.Write(ref cleanupReleased, true);
            initProbe.CleanupBarrier.TrySetResult();

            await dispose.WaitAsync(TestTimeout, cancellationToken);
        }
        finally
        {
            Volatile.Write(ref cleanupReleased, true);
            initProbe.CleanupBarrier.TrySetResult();
            if (dispose is not null)
            {
                await dispose.WaitAsync(TestTimeout, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }

        Assert.True(disposeObservedCleanupReleased);
        Assert.True(disposeObservedEnded);
        Assert.True(disposeObservedStopped);
        Assert.Equal(1, initProbe.StopCount);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task NonGracefulStopFollowedByDisposeDuringGrainServiceInit_DrainsDeferredCleanupOnAlreadyTerminatedPath()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var initProbe = new GrainServiceProbe(useCleanupBarrier: true);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<BlockedInitGrainService>()
                .ConfigureServices(services => services.AddSingleton(initProbe)));
        var silo = host.Services.GetRequiredService<Silo>();

        var start = host.StartAsync(cancellationToken);
        Task? dispose = null;
        try
        {
            await initProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

            // Non-graceful StopAsync completes once the silo terminates without blocking on Init's cleanup barrier.
            await silo.StopAsync(new CancellationToken(canceled: true)).WaitAsync(TestTimeout, cancellationToken);
            Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
            await initProbe.StopObserved.Task.WaitAsync(TestTimeout, cancellationToken);

            // Even though SiloTerminated is already completed, DisposeAsync must still drain the deferred cleanup.
            dispose = silo.DisposeAsync().AsTask();
            Assert.False(dispose.IsCompleted);
            Assert.Equal(0, initProbe.StopCount);

            initProbe.CleanupBarrier.TrySetResult();
            await dispose.WaitAsync(TestTimeout, cancellationToken);
        }
        finally
        {
            initProbe.CleanupBarrier.TrySetResult();
            if (dispose is not null)
            {
                await dispose.WaitAsync(TestTimeout, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }

        Assert.True(initProbe.Ended.Task.IsCompletedSuccessfully);
        Assert.True(initProbe.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, initProbe.StopCount);
        Assert.True(silo.DisposeAsync().IsCompletedSuccessfully);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task FailedStart_WithMaxValueShutdownTimeout_StillRollsBackAndTerminates()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo.ConfigureServices(services =>
            {
                services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.MaxValue);
                services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(participant);
            }));
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => host.StartAsync(cancellationToken)).WaitAsync(TestTimeout, cancellationToken);

        Assert.Same(participant.Failure, exception);
        Assert.Equal(1, participant.StopCount);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StopDuringGrainServiceStart_CancelsTheWaitAndStopsOnce(bool dispose)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var startProbe = new GrainServiceProbe(useCleanupBarrier: false);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<BlockedStartGrainService>()
                .ConfigureServices(services => services.AddSingleton(startProbe)));
        var silo = host.Services.GetRequiredService<Silo>();
        var ringProvider = host.Services.GetRequiredService<IConsistentRingProvider>();

        var start = host.StartAsync(cancellationToken);
        await startProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

        if (dispose)
        {
            await silo.DisposeAsync().AsTask().WaitAsync(TestTimeout, cancellationToken);
        }
        else
        {
            await host.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
        }

        var service = Assert.Single(host.Services.GetServices<IGrainService>().OfType<BlockedStartGrainService>());

        Assert.True(startProbe.Ended.Task.IsCompletedSuccessfully);
        Assert.True(startProbe.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, startProbe.StopCount);
        Assert.True(service.IsStopped);
        Assert.False(ringProvider.UnSubscribeFromRangeChangeEvents(service));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopDuringGrainServiceStart_WhenEarlierServiceStopThrows_StillStopsAndSettlesInterruptedService()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var throwingProbe = new ThrowingStopProbe();
        var startProbe = new GrainServiceProbe(useCleanupBarrier: false);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<ThrowingStopGrainService>()
                .AddGrainService<BlockedStartGrainService>()
                .ConfigureServices(services =>
                {
                    services.AddSingleton(throwingProbe);
                    services.AddSingleton(startProbe);
                }));
        var silo = host.Services.GetRequiredService<Silo>();
        var ringProvider = host.Services.GetRequiredService<IConsistentRingProvider>();

        var start = host.StartAsync(cancellationToken);
        await startProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

        await host.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);

        var blockedService = Assert.Single(host.Services.GetServices<IGrainService>().OfType<BlockedStartGrainService>());
        Assert.Equal(1, throwingProbe.StopCount);
        Assert.True(startProbe.Ended.Task.IsCompletedSuccessfully);
        Assert.True(startProbe.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, startProbe.StopCount);
        Assert.True(blockedService.IsStopped);
        Assert.False(ringProvider.UnSubscribeFromRangeChangeEvents(blockedService));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopDuringGrainServiceStart_WhenGatewayNotificationFails_FallbackSettlesStartupBeforeStopping()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        var startProbe = new GrainServiceProbe(useCleanupBarrier: true);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .Configure<SiloMessagingOptions>(o => o.ClientGatewayShutdownNotificationTimeout = TimeSpan.FromMilliseconds(-2))
                .AddGrainService<BlockedStartGrainService>()
                .ConfigureServices(services => services.AddSingleton(startProbe)));
        var silo = host.Services.GetRequiredService<Silo>();
        var ringProvider = host.Services.GetRequiredService<IConsistentRingProvider>();

        var start = host.StartAsync(cancellationToken);
        Task stop = Task.CompletedTask;
        try
        {
            await startProbe.Blocked.Task.WaitAsync(TestTimeout, cancellationToken);

            // Gateway.SendStopSendMessages throws before OnActiveStop reaches grain-service cleanup;
            // OnRuntimeGrainServicesStop must still settle the interrupted Start before calling Stop().
            stop = host.StopAsync(cancellationToken);
            await startProbe.StopObserved.Task.WaitAsync(TestTimeout, cancellationToken);

            Assert.False(stop.IsCompleted);
            Assert.False(silo.SiloTerminated.IsCompleted);
            Assert.Equal(0, startProbe.StopCount);
        }
        finally
        {
            startProbe.CleanupBarrier.TrySetResult();
        }

        await stop.WaitAsync(TestTimeout, cancellationToken);

        var service = Assert.Single(host.Services.GetServices<IGrainService>().OfType<BlockedStartGrainService>());
        Assert.True(startProbe.Ended.Task.IsCompletedSuccessfully);
        Assert.True(startProbe.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, startProbe.StopCount);
        Assert.True(service.IsStopped);
        Assert.False(ringProvider.UnSubscribeFromRangeChangeEvents(service));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task FailedStartAfterActive_HurriedDuringGrainServiceStop_DrainsInFlightStopOnDisposeWithoutStoppingLaterServices()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var participant = new StartParticipant(blockUntilCancelled: false, stage: ServiceLifecycleStage.Active + 1);
        var blockingStopProbe = new GrainServiceProbe(useCleanupBarrier: true);
        var secondServiceProbe = new CountingStopProbe();
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(
            siloPort,
            gatewayPort,
            silo => silo
                .AddGrainService<BlockingStopGrainService>()
                .AddGrainService<CountingStopGrainService>()
                .ConfigureServices(services =>
                {
                    services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(participant);
                    services.AddSingleton(blockingStopProbe);
                    services.AddSingleton(secondServiceProbe);
                }));
        var silo = host.Services.GetRequiredService<Silo>();

        var start = host.StartAsync(cancellationToken);
        Task? dispose = null;
        try
        {
            // Startup completes Active (so pendingGrainServiceStart is null) and fails at Active + 1,
            // entering OnActiveStop with signalOnCancellation: false and blocking inside the first service's Stop().
            await blockingStopProbe.StopObserved.Task.WaitAsync(TestTimeout, cancellationToken);

            // Hurry the rollback so OnActiveStop's wait on the in-flight Stop() is cancelled.
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => silo.StopAsync(new CancellationToken(canceled: true))).WaitAsync(TestTimeout, cancellationToken);

            var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => start).WaitAsync(TestTimeout, cancellationToken);
            Assert.Same(participant.Failure, exception);
            Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
            Assert.Equal(0, secondServiceProbe.StopCount);
            Assert.False(blockingStopProbe.Stopped.Task.IsCompleted);

            // Even though SiloTerminated has completed, disposal must drain the already-running Stop()
            // without starting shutdown of additional services.
            dispose = silo.DisposeAsync().AsTask();
            Assert.False(dispose.IsCompleted);

            blockingStopProbe.CleanupBarrier.TrySetResult();
            await dispose.WaitAsync(TestTimeout, cancellationToken);
        }
        finally
        {
            blockingStopProbe.CleanupBarrier.TrySetResult();
            if (dispose is not null)
            {
                await dispose.WaitAsync(TestTimeout, cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }
        }

        Assert.True(blockingStopProbe.Stopped.Task.IsCompletedSuccessfully);
        Assert.Equal(1, blockingStopProbe.StopCount);
        Assert.Equal(0, secondServiceProbe.StopCount);
        Assert.True(silo.DisposeAsync().IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Fact]
    public async Task StopDuringStart_WithAThrowingCancellationCallback_StillStopsTheStartedStages()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var cleanupBarrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var participant = new StartParticipant(
            blockUntilCancelled: true, throwOnStartCancellation: true, startCleanup: cleanupBarrier.Task);
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(participant, siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();
        var membership = host.Services.GetRequiredService<IMembershipManager>();

        var start = host.StartAsync(cancellationToken);
        Task stop;
        try
        {
            await participant.Blocked.WaitAsync(TestTimeout, cancellationToken);
            stop = silo.StopAsync(cancellationToken);
            await participant.StartCancelled.WaitAsync(TestTimeout, cancellationToken);
            // Keep the throwing registration alive while Cancel traverses its callbacks.
            // Without this barrier, the canceled delay can unwind and dispose it first.
            Assert.False(stop.IsCompleted);
            Assert.False(silo.SiloTerminated.IsCompleted);
        }
        finally
        {
            cleanupBarrier.TrySetResult();
        }

        // The callback's exception reaches the caller which cancelled the start, but only after the silo has stopped.
        var exception = await Assert.ThrowsAsync<AggregateException>(() => stop).WaitAsync(TestTimeout, cancellationToken);
        Assert.Contains(participant.CancellationCallbackFailure, exception.Flatten().InnerExceptions);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start).WaitAsync(TestTimeout, cancellationToken);
        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        Assert.Equal(SiloStatus.Dead, membership.LocalSiloStatus);
        AssertPortsNotListening(siloPort, gatewayPort);
    }

    [Theory]
    [InlineData(EarlyStopMode.StopAsync)]
    [InlineData(EarlyStopMode.DisposeAsync)]
    [InlineData(EarlyStopMode.Dispose)]
    public async Task StopBeforeStart_TerminatesTheSilo(EarlyStopMode mode)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var portAllocator = new TestClusterPortAllocator();
        var (siloPort, gatewayPort) = portAllocator.AllocateConsecutivePortPairs(1);
        using var host = BuildHost(new StartParticipant(blockUntilCancelled: false), siloPort, gatewayPort);
        var silo = host.Services.GetRequiredService<Silo>();

        switch (mode)
        {
            case EarlyStopMode.StopAsync:
                await silo.StopAsync(cancellationToken).WaitAsync(TestTimeout, cancellationToken);
                break;
            case EarlyStopMode.DisposeAsync:
                await silo.DisposeAsync().AsTask().WaitAsync(TestTimeout, cancellationToken);
                break;
            case EarlyStopMode.Dispose:
                silo.Dispose();
                break;
        }

        Assert.True(silo.SiloTerminated.IsCompletedSuccessfully);
        Assert.Equal(SystemStatus.Terminated, silo.SystemStatus);
        await Assert.ThrowsAsync<InvalidOperationException>(() => silo.StartAsync(cancellationToken));
    }

    private static IHost BuildHost(StartParticipant participant, int siloPort, int gatewayPort) =>
        BuildHost(
            siloPort,
            gatewayPort,
            silo => silo.ConfigureServices(services => services.AddSingleton<ILifecycleParticipant<ISiloLifecycle>>(participant)));

    private static IHost BuildHost(int siloPort, int gatewayPort, Action<ISiloBuilder> configure) =>
        new HostBuilder()
            .ConfigureLogging(logging => logging.ClearProviders())
            .UseOrleans(silo =>
            {
                silo.UseLocalhostClustering(siloPort, gatewayPort);
                configure(silo);
            })
            .Build();

    private static void AssertPortsNotListening(int siloPort, int gatewayPort)
    {
        var activePorts = IPGlobalProperties.GetIPGlobalProperties()
            .GetActiveTcpListeners()
            .Where(ep => ep.Address.Equals(IPAddress.Loopback) || ep.Address.Equals(IPAddress.Any) || ep.Address.Equals(IPAddress.IPv6Any))
            .Select(ep => ep.Port)
            .ToHashSet();

        Assert.DoesNotContain(siloPort, activePorts);
        Assert.DoesNotContain(gatewayPort, activePorts);
    }

    private static async Task<bool> CanConnectAsync(int port, CancellationToken cancellationToken)
    {
        using var client = new TcpClient();
        try
        {
            await client.ConnectAsync(IPAddress.Loopback, port, cancellationToken);
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionRefused)
        {
            return false;
        }
    }

    public interface IBlockedInitGrainService : IGrainService
    {
    }

    public interface IBlockedStartGrainService : IGrainService
    {
    }

    public interface IThrowingStopGrainService : IGrainService
    {
    }

    public interface IBlockingStopGrainService : IGrainService
    {
    }

    public interface ICountingStopGrainService : IGrainService
    {
    }

    public sealed class ThrowingStopProbe
    {
        private int _stopCount;

        public int StopCount => Volatile.Read(ref _stopCount);

        public void RecordStop() => Interlocked.Increment(ref _stopCount);
    }

    public sealed class CountingStopProbe
    {
        private int _stopCount;

        public int StopCount => Volatile.Read(ref _stopCount);

        public void RecordStop() => Interlocked.Increment(ref _stopCount);
    }

    public sealed class GrainServiceProbe(bool useCleanupBarrier)
    {
        private int _stopCount;

        public TaskCompletionSource Blocked { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource StopObserved { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource CleanupBarrier { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Ended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Stopped { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public bool UseCleanupBarrier { get; } = useCleanupBarrier;

        public int StopCount => Volatile.Read(ref _stopCount);

        public void RecordStop() => Interlocked.Increment(ref _stopCount);
    }

    /// <summary>A grain service whose <see cref="GrainService.Stop"/> always throws.</summary>
    public sealed class ThrowingStopGrainService(GrainId id, Silo silo, ILoggerFactory loggerFactory, ThrowingStopProbe probe)
        : GrainService(id, silo, loggerFactory), IThrowingStopGrainService
    {
        public override Task Stop()
        {
            probe.RecordStop();
            throw new InvalidOperationException("Earlier grain service stop failed.");
        }
    }

    /// <summary>A grain service whose <see cref="GrainService.Stop"/> waits on a cleanup barrier.</summary>
    public sealed class BlockingStopGrainService(GrainId id, Silo silo, ILoggerFactory loggerFactory, GrainServiceProbe probe)
        : GrainService(id, silo, loggerFactory), IBlockingStopGrainService
    {
        public override async Task Stop()
        {
            probe.RecordStop();
            probe.StopObserved.TrySetResult();
            await probe.CleanupBarrier.Task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);
            await base.Stop();
            probe.Stopped.TrySetResult();
        }
    }

    /// <summary>A grain service that records how many times <see cref="GrainService.Stop"/> was called.</summary>
    public sealed class CountingStopGrainService(GrainId id, Silo silo, ILoggerFactory loggerFactory, CountingStopProbe probe)
        : GrainService(id, silo, loggerFactory), ICountingStopGrainService
    {
        public override Task Stop()
        {
            probe.RecordStop();
            return base.Stop();
        }
    }

    /// <summary>A grain service whose <see cref="GrainService.Init"/> runs until the service is stopped.</summary>
    public sealed class BlockedInitGrainService(GrainId id, Silo silo, ILoggerFactory loggerFactory, GrainServiceProbe probe)
        : GrainService(id, silo, loggerFactory), IBlockedInitGrainService
    {
        public override async Task Init(IServiceProvider serviceProvider)
        {
            probe.Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, StoppedCancellationTokenSource.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            probe.StopObserved.TrySetResult();
            if (probe.UseCleanupBarrier)
            {
                await probe.CleanupBarrier.Task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);
            }

            probe.Ended.TrySetResult();
        }

        public override async Task Stop()
        {
            probe.RecordStop();
            await base.Stop();
            probe.Stopped.TrySetResult();
        }
    }

    /// <summary>A grain service whose <see cref="GrainService.Start"/> runs until the service is stopped.</summary>
    public sealed class BlockedStartGrainService(GrainId id, Silo silo, ILoggerFactory loggerFactory, GrainServiceProbe probe)
        : GrainService(id, silo, loggerFactory), IBlockedStartGrainService
    {
        public bool IsStopped => Status == GrainServiceStatus.Stopped;

        public override async Task Start()
        {
            probe.Blocked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, StoppedCancellationTokenSource.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            probe.StopObserved.TrySetResult();
            if (probe.UseCleanupBarrier)
            {
                await probe.CleanupBarrier.Task.ConfigureAwait(ConfigureAwaitOptions.ContinueOnCapturedContext);
            }

            probe.Ended.TrySetResult();
            await base.Start();
        }

        public override async Task Stop()
        {
            probe.RecordStop();
            await base.Stop();
            probe.Stopped.TrySetResult();
        }
    }

    private sealed class RecordingParticipant(int stage) : ILifecycleParticipant<ISiloLifecycle>
    {
        private int _startCount;
        private int _stopCount;

        public int StartCount => Volatile.Read(ref _startCount);

        public int StopCount => Volatile.Read(ref _stopCount);

        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(
                nameof(RecordingParticipant),
                stage,
                _ =>
                {
                    Interlocked.Increment(ref _startCount);
                    return Task.CompletedTask;
                },
                _ =>
                {
                    Interlocked.Increment(ref _stopCount);
                    return Task.CompletedTask;
                });
    }

    /// <summary>
    /// Runs at the specified lifecycle stage (default <see cref="ServiceLifecycleStage.ApplicationServices"/>, after the
    /// silo listener has started and the silo has written its <see cref="SiloStatus.Joining"/> row), and either fails or
    /// blocks until the start is cancelled.
    /// </summary>
    private sealed class StartParticipant(
        bool blockUntilCancelled,
        bool blockStopUntilCancelled = false,
        Task? stopCleanup = null,
        bool throwOnStartCancellation = false,
        bool throwOnStopCancellation = false,
        Task? startCleanup = null,
        int stage = ServiceLifecycleStage.ApplicationServices) : ILifecycleParticipant<ISiloLifecycle>
    {
        private readonly TaskCompletionSource _blocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _startCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopBlocked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _stopCancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _startCount;
        private int _stopCount;
        private int _inFlightStart;
        private bool _stopObservedInFlightStart;
        private bool _stopTokenWasCancelledAtEntry;

        public InvalidOperationException Failure { get; } = new("Start failed after the silo started joining.");

        public InvalidOperationException CancellationCallbackFailure { get; } = new("Start cancellation callback failed.");

        public InvalidOperationException StopCancellationCallbackFailure { get; } = new("Stop cancellation callback failed.");

        public int StartCount => Volatile.Read(ref _startCount);

        public int StopCount => Volatile.Read(ref _stopCount);

        public bool StopObservedInFlightStart => Volatile.Read(ref _stopObservedInFlightStart);

        public bool StopTokenWasCancelledAtEntry => Volatile.Read(ref _stopTokenWasCancelledAtEntry);

        public Task Blocked => _blocked.Task;

        public Task StartCancelled => _startCancelled.Task;

        public Task StopBlocked => _stopBlocked.Task;

        public Task StopCancelled => _stopCancelled.Task;

        public void Participate(ISiloLifecycle lifecycle) =>
            lifecycle.Subscribe(nameof(StartParticipant), stage, OnStart, OnStop);

        private async Task OnStop(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _stopCount);
            if (Volatile.Read(ref _inFlightStart) != 0)
            {
                Volatile.Write(ref _stopObservedInFlightStart, true);
            }

            Volatile.Write(ref _stopTokenWasCancelledAtEntry, cancellationToken.IsCancellationRequested);

            if (blockStopUntilCancelled)
            {
                using var registration = throwOnStopCancellation
                    ? cancellationToken.Register(() => throw StopCancellationCallbackFailure)
                    : default;
                _stopBlocked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (stopCleanup is not null)
                {
                    // Cleanup which still has to finish after the stop is hurried.
                    _stopCancelled.TrySetResult();
                    await stopCleanup;
                }
            }
        }

        private async Task OnStart(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _startCount);
            Interlocked.Increment(ref _inFlightStart);
            try
            {
                if (!blockUntilCancelled)
                {
                    throw Failure;
                }

                using var registration = throwOnStartCancellation
                    ? cancellationToken.Register(() => throw CancellationCallbackFailure)
                    : default;
                _blocked.TrySetResult();
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                }
                catch (OperationCanceledException) when (startCleanup is not null)
                {
                    _startCancelled.TrySetResult();
                    await startCleanup;
                    throw;
                }
            }
            finally
            {
                Interlocked.Decrement(ref _inFlightStart);
            }
        }
    }
}
