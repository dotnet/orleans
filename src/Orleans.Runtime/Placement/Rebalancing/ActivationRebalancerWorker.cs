using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Orleans.Configuration;
using Orleans.Metadata;
using Orleans.Placement;
using Orleans.Placement.Rebalancing;
using Orleans.Runtime.Diagnostics;


namespace Orleans.Runtime.Placement.Rebalancing;

// See: https://www.ledjonbehluli.com/posts/orleans_adaptive_rebalancing/

[KeepAlive, Immovable]
internal sealed partial class ActivationRebalancerWorker(
    DeploymentLoadPublisher loadPublisher,
    ILoggerFactory loggerFactory,
    ISiloStatusOracle siloStatusOracle,
    IClusterManifestProvider clusterManifestProvider,
    IInternalGrainFactory grainFactory,
    ILocalSiloDetails localSiloDetails,
    IOptions<ActivationRebalancerOptions> options,
    IFailedSessionBackoffProvider backoffProvider)
        : Grain, IActivationRebalancerWorker, ISiloStatisticsChangeListener, IGrainMigrationParticipant
{
    private readonly record struct ResourceStatistics(long MemoryUsage, int ActivationCount);

    private readonly record struct GroupLoad(
        Dictionary<SiloAddress, ResourceStatistics> Statistics, int TotalActivations, double MeanMemoryUsage, double Entropy)
    {
        public double MaximumEntropy => Math.Log(Statistics.Count);
        public double NormalizedEntropy => Entropy / MaximumEntropy;
    }

    [GenerateSerializer, Immutable, Alias("RebalancerState")]
    internal readonly record struct RebalancerState(
        int StagnantCycles, int FailedSessions,
        int RebalancingCycle, double LatestEntropy, double EntropyDeviation,
        TimeSpan? SuspensionDuration, ImmutableArray<RebalancingStatistics> Statistics);

    private enum StopReason
    {
        /// <summary>
        /// A new session is about to start.
        /// </summary>
        SessionStarting,
        /// <summary>
        /// Current session has stagnated.
        /// </summary>
        SessionStagnated,
        /// <summary>
        /// Current session has completed successfully till end
        /// </summary>
        SessionCompleted,
        /// <summary>
        /// Rebalancer was asked to suspend activity.
        /// </summary>
        RebalancerSuspended
    }

    private const string StateKey = "REBALANCER_STATE";

    private int _stagnantCycles;
    private int _failedSessions;
    private int _rebalancingCycle;
    private double _previousEntropy;
    private double _entropyDeviation;
    private Dictionary<GrainManifest, double> _previousGroupEntropies = [];
    private long _suspendedUntilTs;
    private IGrainTimer? _sessionTimer;
    private IGrainTimer? _triggerTimer;
    private IGrainTimer? _monitorTimer;

    private readonly ActivationRebalancerOptions _options = options.Value;
    private readonly Dictionary<SiloAddress, ResourceStatistics> _siloStatistics = [];
    private readonly Dictionary<SiloAddress, RebalancingStatistics> _rebalancingStatistics = [];
    private readonly ILogger<ActivationRebalancerWorker> _logger = loggerFactory.CreateLogger<ActivationRebalancerWorker>();

    private TimeSpan? RemainingSuspensionDuration => Runtime.TimeProvider.GetElapsedTime(Runtime.TimeProvider.GetTimestamp(), _suspendedUntilTs) switch
    {
        { } result when result > TimeSpan.Zero => result,
        _ => null
    };

    public override Task OnActivateAsync(CancellationToken cancellationToken)
    {
        _monitorTimer = this.RegisterGrainTimer(ReportAllMonitors, new()
        {
            DueTime = TimeSpan.Zero,
            Period = IActivationRebalancerMonitor.WorkerReportPeriod,
        });

        _triggerTimer = this.RegisterGrainTimer(TriggerRebalancing, new()
        {
            Interleave = true,
            Period = 0.5 * _options.SessionCyclePeriod, // Make trigger-period half that of the session cycle-period.
            DueTime = _options.RebalancerDueTime
        });

        LogScheduledToStart(_options.RebalancerDueTime);

        loadPublisher.SubscribeToStatisticsChangeEvents(this);

        return Task.CompletedTask;
    }

    public override Task OnDeactivateAsync(DeactivationReason reason, CancellationToken cancellationToken)
    {
        loadPublisher.UnsubscribeStatisticsChangeEvents(this);
        return Task.CompletedTask;
    }

    public void OnDehydrate(IDehydrationContext context)
    {
        context.TryAddValue<RebalancerState>(StateKey,
            new(_stagnantCycles, _failedSessions, _rebalancingCycle,
                _previousEntropy, _entropyDeviation, RemainingSuspensionDuration, [.. _rebalancingStatistics.Values]));
    }

    public void OnRehydrate(IRehydrationContext context)
    {
        if (context.TryGetValue<RebalancerState>(StateKey, out var rebalancerState) &&
            rebalancerState is { } state)
        {
            _rebalancingCycle = state.RebalancingCycle;
            _stagnantCycles = state.StagnantCycles;
            _failedSessions = state.FailedSessions;
            _previousEntropy = state.LatestEntropy;
            _entropyDeviation = state.EntropyDeviation;

            foreach (var statistics in state.Statistics)
            {
                if (siloStatusOracle.IsDeadSilo(statistics.SiloAddress))
                {
                    continue;
                }

                _rebalancingStatistics.TryAdd(statistics.SiloAddress, statistics);
            }

            if (state.SuspensionDuration is { } value)
            {
                SuspendFor(value);
            }
        }
    }

    void ISiloStatisticsChangeListener.RemoveSilo(SiloAddress silo)
    {
        GrainContext.Scheduler.QueueAction(() =>
        {
            _siloStatistics.Remove(silo);
            _rebalancingStatistics.Remove(silo); // Remove that silo's rebalancing stats, as it has been removed.
        });
    }

    void ISiloStatisticsChangeListener.SiloStatisticsChangeNotification(SiloAddress address, SiloRuntimeStatistics statistics)
    {
        GrainContext.Scheduler.QueueAction(()
            => _siloStatistics[address] = new(statistics.EnvironmentStatistics.FilteredMemoryUsageBytes, statistics.ActivationCount));
    }

    public ValueTask<RebalancingReport> GetReport(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return new(BuildReport());
    }

    public async Task ResumeRebalancing(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StartSession();
        await ReportAllMonitors(cancellationToken);
    }

    public async Task SuspendRebalancing(TimeSpan? duration, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        StopSession(StopReason.RebalancerSuspended, duration);

        if (duration.HasValue)
        {
            LogSuspendedFor(duration.Value);
        }
        else
        {
            LogSuspended();
        }

        await ReportAllMonitors(cancellationToken);
    }

    private async Task ReportAllMonitors(CancellationToken cancellationToken)
    {
        var tasks = new List<Task>();
        var report = BuildReport();

        foreach (var silo in siloStatusOracle.GetActiveSilos())
        {
            tasks.Add(grainFactory.GetSystemTarget<IActivationRebalancerMonitor>
                (Constants.ActivationRebalancerMonitorType, silo).Report(report, cancellationToken));
        }

        await Task.WhenAll(tasks).WaitAsync(cancellationToken);
    }

    private RebalancingReport BuildReport()
    {
        var suspensionRemaining = RemainingSuspensionDuration;

        return new RebalancingReport()
        {
            Host = localSiloDetails.SiloAddress,
            Status = suspensionRemaining is { } ? RebalancerStatus.Suspended : RebalancerStatus.Executing,
            SuspensionDuration = suspensionRemaining,
            ClusterImbalance = _entropyDeviation,
            Statistics = [.. _rebalancingStatistics.Values]
        };
    }

    private Task TriggerRebalancing()
    {
        if (_sessionTimer != null)
        {
            return Task.CompletedTask;
        }

        if (RemainingSuspensionDuration.HasValue)
        {
            return Task.CompletedTask;
        }

        StartSession();
        return Task.CompletedTask;
    }

    private async Task RunRebalancingCycle(CancellationToken cancellationToken)
    {
        var siloCount = siloStatusOracle.GetActiveSilos().Length;
        if (siloCount < 2)
        {
            LogNotEnoughSilos();
            return;
        }

        var snapshot = _siloStatistics.ToDictionary();
        if (snapshot.Count < 2)
        {
            LogNotEnoughStatistics();
            return;
        }

        if (snapshot.Any(x => x.Value.MemoryUsage == 0))
        {
            LogInvalidSiloMemory();
            return;
        }

        _rebalancingCycle++;
        var cycleNumber = _rebalancingCycle;
        var activationsMigrated = 0;
        var cycleStopwatch = ValueStopwatch.StartNew();
        ActivationRebalancerEvents.EmitCycleStart(localSiloDetails.SiloAddress, cycleNumber);

        if (_stagnantCycles >= _options.MaxStagnantCycles)
        {
            LogMaxStagnantCyclesReached(_stagnantCycles);
            cycleStopwatch.Stop();
            ActivationRebalancerEvents.EmitCycleStop(localSiloDetails.SiloAddress, cycleNumber, activationsMigrated, _entropyDeviation, cycleStopwatch.Elapsed, sessionCompleted: false);
            StopSession(StopReason.SessionStagnated);

            return;
        }

        var clusterLoad = ComputeLoad(snapshot);
        var maximumEntropy = Math.Log(siloCount);
        var currentEntropy = clusterLoad.Entropy;
        var entropyDeviation = (maximumEntropy - currentEntropy) / maximumEntropy;
        _entropyDeviation = entropyDeviation;

        // Keep the reported imbalance cluster-wide, but only compare loads among interchangeable silos.
        // The worker knows aggregate counts, not which types contribute to each silo's load.
        var manifests = clusterManifestProvider.Current.Silos;
        var groupEntropies = new Dictionary<GrainManifest, double>();
        var unbalancedGroups = new List<GroupLoad>();
        var hasNewUnbalancedGroup = false;
        var largestChange = 0d;
        foreach (var group in snapshot.GroupBy(entry => manifests.GetValueOrDefault(entry.Key)))
        {
            if (group.Key is not { } manifest || group.Count() < 2)
            {
                continue;
            }

            var load = group.Count() == snapshot.Count ? clusterLoad : ComputeLoad(group.ToDictionary());
            var normalizedEntropy = load.NormalizedEntropy;
            groupEntropies.Add(manifest, normalizedEntropy);
            var allowedDeviation = ComputeAllowedEntropyDeviation(load.TotalActivations);
            if (1 - normalizedEntropy < allowedDeviation)
            {
                LogMaxEntropyDeviationReached(1 - normalizedEntropy, load.Entropy, load.MaximumEntropy, allowedDeviation);
                continue;
            }

            unbalancedGroups.Add(load);
            if (_previousGroupEntropies.TryGetValue(manifest, out var previous))
            {
                largestChange = Math.Max(largestChange, Math.Abs(normalizedEntropy - previous));
            }
            else
            {
                // Stagnation requires two observations, even when the initial entropy is near zero.
                hasNewUnbalancedGroup = true;
            }
        }

        _previousGroupEntropies = groupEntropies;
        if (unbalancedGroups.Count == 0)
        {
            cycleStopwatch.Stop();
            ActivationRebalancerEvents.EmitCycleStop(localSiloDetails.SiloAddress, cycleNumber, activationsMigrated, entropyDeviation, cycleStopwatch.Elapsed, sessionCompleted: true);
            StopSession(StopReason.SessionCompleted);
            return;
        }

        if (!hasNewUnbalancedGroup && largestChange < _options.EntropyQuantum)
        {
            LogInsufficientEntropyQuantum(largestChange, _options.EntropyQuantum);

            _stagnantCycles++;
            _previousEntropy = currentEntropy;
            cycleStopwatch.Stop();
            ActivationRebalancerEvents.EmitCycleStop(localSiloDetails.SiloAddress, cycleNumber, activationsMigrated, entropyDeviation, cycleStopwatch.Elapsed, sessionCompleted: false);

            return;
        }

        if (_stagnantCycles > 0)
        {
            _stagnantCycles = 0;
            LogStagnantCyclesReset();
        }

        if (_failedSessions > 0)
        {
            _failedSessions = 0;
            LogFailedSessionsReset();
        }

        // The quantum controls the session. A capped move can be below it for an individual group.
        var migrationTasks = new List<Task>();
        foreach (var load in unbalancedGroups)
        {
            activationsMigrated += MigrateGroup(load, migrationTasks, cancellationToken);
        }

        if (migrationTasks.Count > 0)
        {
            await Task.WhenAll(migrationTasks).WaitAsync(cancellationToken);
        }

        LogCycleOutcome(_rebalancingCycle, _stagnantCycles, _previousEntropy, currentEntropy, maximumEntropy, entropyDeviation);
        _previousEntropy = currentEntropy;
        cycleStopwatch.Stop();
        ActivationRebalancerEvents.EmitCycleStop(localSiloDetails.SiloAddress, cycleNumber, activationsMigrated, entropyDeviation, cycleStopwatch.Elapsed, sessionCompleted: false);
    }

    private static GroupLoad ComputeLoad(Dictionary<SiloAddress, ResourceStatistics> statistics)
    {
        var totalActivations = statistics.Sum(x => x.Value.ActivationCount);
        var meanMemoryUsage = ComputeHarmonicMean(statistics.Values);
        return new(statistics, totalActivations, meanMemoryUsage, ComputeEntropy(statistics.Values, totalActivations, meanMemoryUsage));
    }

    private int MigrateGroup(GroupLoad load, List<Task> migrationTasks, CancellationToken cancellationToken)
    {
        var activationsMigrated = 0;
        var scalingFactor = load.NormalizedEntropy * ComputeAdaptiveScaling(load.Statistics.Count, _rebalancingCycle);
        var sorted = load.Statistics.OrderBy(x => x.Value.ActivationCount).ToArray();
        for (var i = 0; i < sorted.Length / 2; i++)
        {
            var (lowSilo, low) = sorted[i];
            var (highSilo, high) = sorted[^(i + 1)];
            var difference = Math.Abs((low.ActivationCount - IdealCount(low)) - (high.ActivationCount - IdealCount(high)));
            var lowCount = low.ActivationCount;
            var highCount = high.ActivationCount;
            var delta = Math.Min((int)(scalingFactor * (difference / 2)), Math.Min(highCount, _options.ActivationMigrationCountLimit));
            if (delta == 0)
            {
                continue;
            }

            migrationTasks.Add(grainFactory
                .GetSystemTarget<ISiloControl>(Constants.SiloControlType, highSilo)
                .MigrateRandomActivations(lowSilo, delta, cancellationToken));

            activationsMigrated += delta;
            UpdateStatistics(lowSilo, highSilo, delta);
            LogSiloMigrations(delta, lowSilo, lowCount, lowCount + delta, highSilo, highCount, highCount - delta);
        }

        return activationsMigrated;

        double IdealCount(ResourceStatistics silo) => ((double)load.TotalActivations / load.Statistics.Count) * (load.MeanMemoryUsage / silo.MemoryUsage);
    }

    private void UpdateStatistics(SiloAddress lowSilo, SiloAddress highSilo, int delta)
    {
        Debug.Assert(delta > 0);
        var now = Runtime.TimeProvider.GetUtcNow().DateTime;

        ref var lowStats = ref CollectionsMarshal.GetValueRefOrAddDefault(_rebalancingStatistics, lowSilo, out _);
        lowStats = new()
        {
            TimeStamp = now,
            SiloAddress = lowSilo,
            DispersedActivations = lowStats.DispersedActivations,
            AcquiredActivations = lowStats.AcquiredActivations + (ulong)delta
        };

        ref var highStats = ref CollectionsMarshal.GetValueRefOrAddDefault(_rebalancingStatistics, highSilo, out _);
        highStats = new()
        {
            TimeStamp = now,
            SiloAddress = highSilo,
            DispersedActivations = highStats.DispersedActivations + (ulong)delta,
            AcquiredActivations = highStats.AcquiredActivations
        };
    }

    private static double ComputeEntropy(
        Dictionary<SiloAddress, ResourceStatistics>.ValueCollection values,
        int totalActivations, double meanMemoryUsage)
    {
        Debug.Assert(totalActivations > 0);
        Debug.Assert(meanMemoryUsage > 0);

        var ratiosSum = 0d;
        foreach (var statistics in values)
        {
            ratiosSum += GetRatio(statistics);
        }

        const double epsilon = 1e-10d;
        var entropySum = 0d;
        foreach (var statistics in values)
        {
            var value = Math.Max(GetRatio(statistics) / ratiosSum, epsilon);
            entropySum += value * Math.Log(value);
        }

        var entropy = -entropySum;
        Debug.Assert(entropy > 0);

        return entropy;

        // p_i = (n_i / N) * (m_i / M_m)
        double GetRatio(ResourceStatistics statistics)
            => ((double)statistics.ActivationCount / totalActivations) * (statistics.MemoryUsage / meanMemoryUsage);
    }

    private static double ComputeHarmonicMean(Dictionary<SiloAddress, ResourceStatistics>.ValueCollection values)
    {
        var result = 0d;

        foreach (var value in values)
        {
            var count = value.ActivationCount;
            Debug.Assert(count > 0);
            result += 1.0 / count;
        }

        return values.Count / result;
    }

    private double ComputeAllowedEntropyDeviation(int totalActivations)
    {
        if (!_options.ScaleAllowedEntropyDeviation || totalActivations < _options.ScaledEntropyDeviationActivationThreshold)
        {
            return _options.AllowedEntropyDeviation;
        }

        Debug.Assert(totalActivations > 0);

        var logFactor = (int)Math.Log10(totalActivations / _options.ScaledEntropyDeviationActivationThreshold);
        var adjustedDeviation = _options.AllowedEntropyDeviation * Math.Pow(10, logFactor);

        return Math.Min(adjustedDeviation, ActivationRebalancerOptions.MAX_SCALED_ENTROPY_DEVIATION);
    }

    private double ComputeAdaptiveScaling(int siloCount, int rebalancingCycle)
    {
        Debug.Assert(rebalancingCycle > 0);

        var cycleFactor = 1 - Math.Exp(-_options.CycleNumberWeight * rebalancingCycle);
        var siloFactor = 1 / (1 + _options.SiloNumberWeight * (siloCount - 1));

        return (double)(cycleFactor * siloFactor);
    }

    private void StartSession()
    {
        StopSession(StopReason.SessionStarting);

        _sessionTimer = this.RegisterGrainTimer(RunRebalancingCycle, new()
        {
            DueTime = TimeSpan.Zero,
            Period = _options.SessionCyclePeriod
        });

        ActivationRebalancerEvents.EmitSessionStart(localSiloDetails.SiloAddress);
        LogSessionStarted();
    }

    private void StopSession(StopReason reason, TimeSpan? duration = null)
    {
        var hadSession = _sessionTimer is not null;
        var totalCycles = _rebalancingCycle;
        _previousEntropy = 0;
        _previousGroupEntropies.Clear();
        _rebalancingCycle = 0;
        _stagnantCycles = 0;
        _sessionTimer?.Dispose();
        _sessionTimer = null;

        switch (reason)
        {
            case StopReason.SessionStarting:
                {
                    _failedSessions = 0;
                    _suspendedUntilTs = 0;
                }
                break;
            case StopReason.SessionStagnated:
                {
                    _failedSessions++;
                    SuspendFor(backoffProvider.Next(_failedSessions));
                }
                break;
            case StopReason.SessionCompleted:
                {
                    _failedSessions = 0;
                    SuspendFor(_options.SessionCyclePeriod);
                }
                break;
            case StopReason.RebalancerSuspended:
                {
                    _failedSessions = 0;
                    if (duration.HasValue)
                    {
                        SuspendFor(duration.Value);
                    }
                    else
                    {
                        _suspendedUntilTs = long.MaxValue;
                    }
                }
                break;
        }

        LogSessionStopped();

        if (hadSession)
        {
            ActivationRebalancerEvents.EmitSessionStop(localSiloDetails.SiloAddress, reason.ToString(), totalCycles);
        }
    }

    private void SuspendFor(TimeSpan duration)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(duration, TimeSpan.Zero);
        var now = Runtime.TimeProvider.GetTimestamp();
        var suspendUntil = now + (long)(Runtime.TimeProvider.TimestampFrequency * duration.TotalSeconds);
        if (suspendUntil < now)
        {
            // Clamp overflow at max value.
            suspendUntil = long.MaxValue;
        }

        _suspendedUntilTs = suspendUntil;
    }
}
