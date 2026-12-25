using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Orleans.Runtime.Diagnostics;
using Orleans.Serialization.Invocation;

namespace Orleans.Runtime;

internal partial class StatelessWorkerGrainContext : IGrainContext, IAsyncDisposable, IActivationLifecycleObserver, IGrainCallCancellationExtension
{
    private static readonly object CollectIdleWorkersSentinel = new();
    private readonly StatelessWorkerGrainTypeSharedContext _shared;
    private readonly IGrainContextActivator _innerActivator;
    private readonly List<ActivationData> _workers = [];
    private readonly ConcurrentQueue<(WorkItemType Type, object State)> _workItems = new();
    private readonly SingleWaiterAutoResetEvent _workSignal = new() { RunContinuationsAsynchronously = false };
    private readonly TaskCompletionSource _disposalTask = new(TaskCreationOptions.RunContinuationsAsynchronously);

#pragma warning disable IDE0052 // Remove unread private members
    /// <summary>
    /// The <see cref="Task"/> representing the <see cref="RunMessageLoop"/> invocation.
    /// This is written once but never otherwise accessed. The purpose of retaining this field is for
    /// debugging, where being able to identify the message loop task corresponding to an activation can
    /// be useful.
    /// </summary>
    private readonly Task _messageLoopTask;
#pragma warning restore IDE0052 // Remove unread private members

    private bool _terminated;

    // Idle worker removal fields
    [SuppressMessage("Usage", "CA2213:Disposable fields should be disposed",
        Justification = "DisposeAsyncInternal clears this field and awaits Timer.DisposeAsync before completing context disposal.")]
    private Timer? _inspectionTimer;
    private double _previousError;
    private double _integralTerm;
    private int _detectedIdleCyclesCount;

    public StatelessWorkerGrainContext(
        GrainAddress address,
        StatelessWorkerGrainTypeSharedContext sharedContext,
        IGrainContextActivator innerActivator,
        IConfigureGrainContext[] configureActions)
    {
        Address = address;
        _shared = sharedContext;
        _innerActivator = innerActivator;

        foreach (var configure in configureActions)
        {
            configure.Configure(this);
        }

        if (_shared.RemoveIdleWorkers)
        {
            _inspectionTimer = new Timer(
                static state => ((StatelessWorkerGrainContext)state!).EnqueueWorkItem(WorkItemType.CollectIdleWorkers, CollectIdleWorkersSentinel),
                this,
                _shared.IdleWorkersInspectionPeriod,
                _shared.IdleWorkersInspectionPeriod);
        }

        _messageLoopTask = Task.Run(RunMessageLoop);
    }

    public GrainReference GrainReference => field ??= _shared.Shared.GrainReferenceActivator.CreateReference(GrainId, default);

    public GrainId GrainId => Address.GrainId;

    public object? GrainInstance => null;

    public ActivationId ActivationId => Address.ActivationId;

    public GrainAddress Address { get; }

    public IServiceProvider ActivationServices => throw new NotImplementedException();

    public IGrainLifecycle ObservableLifecycle => throw new NotImplementedException();

    public IWorkItemScheduler Scheduler => throw new NotImplementedException();

    public PlacementStrategy PlacementStrategy => _shared.Shared.PlacementStrategy;

    internal GrainTypeMetrics GrainTypeMetrics => _shared.Shared.GrainTypeMetrics;

    public Task Deactivated
    {
        get
        {
            var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            EnqueueWorkItem(WorkItemType.DeactivatedTask, new DeactivatedTaskWorkItemState(completion));
            return completion.Task;
        }
    }

    public void Activate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken) { }

    public void ReceiveMessage(object message) => EnqueueWorkItem(WorkItemType.Message, message);

    public void Deactivate(DeactivationReason deactivationReason, CancellationToken cancellationToken) =>
        EnqueueWorkItem(WorkItemType.Deactivate, new DeactivateWorkItemState(deactivationReason, cancellationToken));

    public async ValueTask DisposeAsync()
    {
        EnqueueWorkItem(WorkItemType.DisposeAsync, DisposeAsyncWorkItemState.Instance);
        await _disposalTask.Task;
    }

    private void EnqueueWorkItem(WorkItemType type, object state)
    {
        _workItems.Enqueue(new(type, state));
        _workSignal.Signal();
    }

    public bool Equals([AllowNull] IGrainContext other) => other is not null && ActivationId.Equals(other.ActivationId);

    public object? GetComponent(Type componentType)
    {
        if (componentType.IsAssignableFrom(GetType())) return this;
        return _shared.Shared.GetComponent(componentType);
    }

    public void SetComponent<TComponent>(TComponent? instance) where TComponent : class
    {
        if (typeof(TComponent) != typeof(GrainCanInterleave))
        {
            throw new ArgumentException($"Cannot set a component of type '{typeof(TComponent)}' on a {nameof(StatelessWorkerGrainContext)}");
        }

        _shared.Shared.SetComponent(instance);
    }

    public object? GetTarget() => throw new NotImplementedException();

    private async Task RunMessageLoop()
    {
        while (true)
        {
            try
            {
                while (_workItems.TryDequeue(out var workItem))
                {
                    switch (workItem.Type)
                    {
                        case WorkItemType.Message:
                            ReceiveMessageInternal(workItem.State);
                            break;
                        case WorkItemType.Deactivate:
                            {
                                var state = (DeactivateWorkItemState)workItem.State;
                                DeactivateInternal(state.DeactivationReason, state.CancellationToken);
                                break;
                            }
                        case WorkItemType.DeactivatedTask:
                            {
                                var state = (DeactivatedTaskWorkItemState)workItem.State;
                                _ = DeactivatedTaskInternal(state.Completion);
                                break;
                            }
                        case WorkItemType.DisposeAsync:
                            {
                                _ = DisposeAsyncInternal();
                                break;
                            }
                        case WorkItemType.OnDestroyActivation:
                            {
                                var grainContext = (ActivationData)workItem.State;
                                _workers.Remove(grainContext);

                                Debug.Assert(!_terminated, "OnDestroyActivation should only terminate the context once.");
                                TerminateIfEmpty();
                                break;
                            }
                        case WorkItemType.CollectIdleWorkers:
                            CollectIdleWorkers();
                            break;
                        case WorkItemType.GetWorkers:
                            ((TaskCompletionSource<ActivationData[]>)workItem.State).SetResult(_workers.ToArray());
                            break;
                        default:
                            throw new NotSupportedException($"Work item of type {workItem.Type} is not supported");
                    }
                }

                await _workSignal.WaitAsync();
            }
            catch (Exception exception)
            {
                LogErrorInMessageLoop(_shared.Shared.Logger, exception);
            }
        }
    }

    private void TerminateIfEmpty()
    {
        if (_workers.Count > 0 || _terminated) return;

        _terminated = true;
        _shared.Shared.InternalRuntime.Catalog.UnregisterMessageTarget(this);
        StatelessWorkerEvents.EmitContextTerminated(this, _workers.Count);
        if (_shared.RemoveIdleWorkers)
        {
            EnqueueWorkItem(WorkItemType.DisposeAsync, DisposeAsyncWorkItemState.Instance);
        }
    }

    private void CollectIdleWorkers()
    {
        // These parameter values were tuned using a genetic algorithm, for potential re-tuning see:
        // https://github.com/ledjon-behluli/Orleans.FullyAdaptiveStatelessWorkerSimulations/blob/main/Orleans.FullyAdaptiveStatelessWorkerSimulations/Program.cs

        // For more info see:
        // https://www.ledjonbehluli.com/posts/orleans_adaptive_stateless_worker/

        const double Kp = 0.433;
        const double Ki = 0.468;
        const double Kd = 0.480;

        var totalWaitingCount = 0L;
        foreach (var worker in _workers)
        {
            totalWaitingCount += worker.GetRequestStatus().WaitingCount;
        }

        var averageWaitingCount = _workers.Count > 0 ? (double)totalWaitingCount / _workers.Count : 0d;
        var error = -averageWaitingCount; // Our target is 0 waiting count: 0 - avgWC = -avgWC

        _integralTerm += error;
        var derivativeTerm = error - _previousError;
        _previousError = error;

        var controlSignal = Kp * error + Ki * _integralTerm + Kd * derivativeTerm;

        _detectedIdleCyclesCount = controlSignal < 0 ? ++_detectedIdleCyclesCount : 0;

        if (_detectedIdleCyclesCount >= _shared.MinIdleCyclesBeforeRemoval)
        {
            var inactiveWorkers = _workers.Where(static worker => worker.GetRequestStatus().IsInactive).ToImmutableArray();
            if (inactiveWorkers.Length > 0)
            {
                var worker = inactiveWorkers[Random.Shared.Next(inactiveWorkers.Length)];
                worker.Deactivate(new(DeactivationReasonCode.RuntimeRequested, "Worker deactivated due to inactivity."));

                var antiWindUpFactor = (double)(inactiveWorkers.Length - 1) / inactiveWorkers.Length;

                _integralTerm *= antiWindUpFactor;
                _detectedIdleCyclesCount = 0;
            }
        }
    }

    private void ReceiveMessageInternal(object message)
    {
        // Identify cancellations from the header so normal requests retain lazy body decoding.
        if (message is Message { Direction: Message.Directions.OneWay } cancellation
            && cancellation.InterfaceType == _shared.CancellationInterfaceType)
        {
            _ = ForwardCancellationAsync(cancellation);
            return;
        }

        IGrainContext? destination;
        try
        {
            destination = _terminated ? GetReplacementContext((Message)message) : GetWorker(message);
        }
        catch (Exception exception) when (message is Message msg)
        {
            _shared.Shared.InternalRuntime.MessageCenter.RejectMessage(
                msg,
                Message.RejectionTypes.Transient,
                exception,
                "Exception while creating grain context");
            return;
        }

        if (destination is null)
        {
            _shared.Shared.InternalRuntime.MessageCenter.RejectMessage(
                (Message)message, Message.RejectionTypes.Transient, null, "The silo is no longer creating activations.");
            return;
        }

        // Ownership transfers on this call, including if the destination reports a failure.
        destination.ReceiveMessage(message);
    }

    async ValueTask IGrainCallCancellationExtension.CancelRequestAsync(
        GrainId senderGrainId, CorrelationId messageId, CancellationToken cancellationToken)
    {
        await foreach (var worker in FindRequestWorkersAsync(senderGrainId, messageId, cancellationToken))
        {
            // Ownership may have changed between the header scan and this turn.
            if (await worker.TryCancelRequestAsync(senderGrainId, messageId, cancellationToken))
            {
                return;
            }
        }
    }

    private async Task ForwardCancellationAsync(Message message)
    {
        var cancellationId = message.Id;
        IInvokable? request = null;
        var forwarded = false;
        try
        {
            // A cancellation can be the only delivery. Without a worker there is no destruction callback to unregister us.
            TerminateIfEmpty();
            request = message.BodyObject as IInvokable;
            if (request is null)
            {
                throw new NotSupportedException($"Cancellation message body is not invokable: {message}.");
            }

            await foreach (var worker in FindRequestWorkersAsync(
                (GrainId)request.GetArgument(0)!, (CorrelationId)request.GetArgument(1)!, CancellationToken.None))
            {
                // Invoke on the owning activation's scheduler through the normal message path.
                forwarded = true;
                worker.ReceiveMessage(message);
                return;
            }
        }
        catch (Exception exception)
        {
            LogCancellationForwardingFailed(_shared.Shared.Logger, exception, GrainId, cancellationId);
        }
        finally
        {
            if (!forwarded)
            {
                message.Dispose();
                request?.Dispose();
            }
        }
    }

    private async IAsyncEnumerable<ActivationData> FindRequestWorkersAsync(
        GrainId senderGrainId, CorrelationId messageId, [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        // Late delivery can create a replacement after the last worker exits. Follow the current
        // registration on every attempt without creating a context just for cancellation.
        var runtime = _shared.Shared.InternalRuntime;
        for (var attempt = 0; ; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (runtime.Catalog.TryGetGrainContext(GrainId, out var current) && current is StatelessWorkerGrainContext context)
            {
                // Scan off both the dispatch loop and the cancellation manager's scheduler, even for a ready snapshot.
                var completion = new TaskCompletionSource<ActivationData[]>(TaskCreationOptions.RunContinuationsAsynchronously);
                context.EnqueueWorkItem(WorkItemType.GetWorkers, completion);
                foreach (var worker in await completion.Task.ConfigureAwait(ConfigureAwaitOptions.ForceYielding))
                {
                    if (worker.HasRequest(senderGrainId, messageId))
                    {
                        yield return worker;
                        break;
                    }
                }
            }

            if (attempt == ActivationData.CancellationRetryCount) yield break;
            await Task.Delay(ActivationData.CancellationRetryDelay, runtime.RuntimeClient.TimeProvider, cancellationToken);
        }
    }

    private ActivationData GetWorker(object message)
    {
        if (_workers.Count == 0)
        {
            return CreateWorker(message);
        }

        ActivationData? minimumWaitingCountWorker = null;
        var minimumWaitingCount = int.MaxValue;
        for (var i = 0; i < _workers.Count; i++)
        {
            var candidate = _workers[i];
            var status = candidate.GetRequestStatus();
            if (status.IsInactive)
            {
                return candidate;
            }

            if (status.WaitingCount < minimumWaitingCount)
            {
                minimumWaitingCount = status.WaitingCount;
                minimumWaitingCountWorker = candidate;
            }
        }

        return _workers.Count >= _shared.MaxLocalWorkers ? minimumWaitingCountWorker! : CreateWorker(message);
    }

    private IGrainContext? GetReplacementContext(Message message)
    {
        // The catalog cannot return this context because we set _terminated before
        // unregistering it, and a terminated context is never re-registered.
        // A replacement returned by the catalog is a fresh context for the same grain id.
        Debug.Assert(_terminated);
        var replacement = _shared.Shared.InternalRuntime.Catalog.GetOrCreateActivation(
            GrainId,
            message.RequestContextData ?? []);
        Debug.Assert(!ReferenceEquals(replacement, this), "Catalog must not resolve to a terminated stateless worker context.");
        if (replacement is not null)
        {
            StatelessWorkerEvents.EmitMessageForwarded(this, replacement, message);
        }

        return replacement;
    }

    private ActivationData CreateWorker(object? message)
    {
        Debug.Assert(!_terminated, "CreateWorker must not be called on a terminated stateless worker context.");
        var address = GrainAddress.GetAddress(Address.SiloAddress, Address.GrainId, ActivationId.NewId());
        var newWorker = (ActivationData)_innerActivator.CreateContext(address, []);

        // Observe the create/destroy lifecycle of the activation
        newWorker.SetComponent<IActivationLifecycleObserver>(this);

        // If this is a new worker and there is a message in scope, try to get the request context and activate the worker
        var requestContext = (message as Message)?.RequestContextData ?? [];
        // ActivationData owns and disposes the activation timeout.
        newWorker.Activate(requestContext, CancellationToken.None);
        _workers.Add(newWorker);
        StatelessWorkerEvents.EmitWorkerCreated(this, newWorker, _workers.Count);

        return newWorker;
    }

    private void DeactivateInternal(DeactivationReason reason, CancellationToken cancellationToken)
    {
        foreach (var worker in _workers)
        {
            worker.Deactivate(reason, cancellationToken);
        }
    }

    private async Task DeactivatedTaskInternal(TaskCompletionSource completion)
    {
        try
        {
            var tasks = new List<Task>(_workers.Count);
            foreach (var worker in _workers)
            {
                tasks.Add(worker.Deactivated);
            }

            await Task.WhenAll(tasks);
            completion.TrySetResult();
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }
    }

    private async Task DisposeAsyncInternal()
    {
        try
        {
            if (_inspectionTimer is { } inspectionTimer)
            {
                _inspectionTimer = null;
                await inspectionTimer.DisposeAsync().AsTask()
                    .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing | ConfigureAwaitOptions.ContinueOnCapturedContext);
            }

            var tasks = new List<Task>(_workers.Count);
            var deactivationReason = new DeactivationReason(DeactivationReasonCode.RuntimeRequested, "Stateless worker grain context is being disposed.");
            foreach (var worker in _workers)
            {
                try
                {
                    worker.Deactivate(deactivationReason);
                    tasks.Add(worker.Deactivated);
                }
                catch (Exception exception)
                {
                    tasks.Add(Task.FromException(exception));
                }
            }

            await Task.WhenAll(tasks);
            _disposalTask.TrySetResult();
        }
        catch (Exception exception)
        {
            LogErrorInDisposeAsync(_shared.Shared.Logger, exception);
            _disposalTask.TrySetException(exception);
        }
    }

    public void OnCreateActivation(IGrainContext grainContext)
    {
    }

    public void OnDestroyActivation(IGrainContext grainContext) =>
        EnqueueWorkItem(WorkItemType.OnDestroyActivation, grainContext);

    public void Rehydrate(IRehydrationContext context) =>
        // Migration is not supported, but we need to dispose of the context if it's provided
        (context as IDisposable)?.Dispose();

    public void Migrate(Dictionary<string, object>? requestContext, CancellationToken cancellationToken)
    {
        // Migration is not supported. Do nothing: the contract is that this method attempts migration, but does not guarantee it will occur.
    }

    private enum WorkItemType
    {
        Message,
        Deactivate,
        DeactivatedTask,
        DisposeAsync,
        OnDestroyActivation,
        CollectIdleWorkers,
        GetWorkers
    }

    private record ActivateWorkItemState(Dictionary<string, object>? RequestContext, CancellationToken CancellationToken);
    private record DeactivateWorkItemState(DeactivationReason DeactivationReason, CancellationToken CancellationToken);
    private record DeactivatedTaskWorkItemState(TaskCompletionSource Completion);
    private record DisposeAsyncWorkItemState { public static readonly DisposeAsyncWorkItemState Instance = new(); }

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Error in stateless worker message loop."
    )]
    private static partial void LogErrorInMessageLoop(ILogger logger, Exception exception);

    [LoggerMessage(
        Level = LogLevel.Error,
        Message = "Failed to forward cancellation message {MessageId} for stateless worker grain {GrainId}."
    )]
    private static partial void LogCancellationForwardingFailed(ILogger logger, Exception exception, GrainId grainId, CorrelationId messageId);

    [LoggerMessage(
        Level = LogLevel.Warning,
        Message = "Error disposing stateless worker."
    )]
    private static partial void LogErrorInDisposeAsync(ILogger logger, Exception exception);
}
