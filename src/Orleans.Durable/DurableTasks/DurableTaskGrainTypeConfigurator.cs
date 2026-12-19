using Microsoft.Extensions.DependencyInjection;
using Orleans.Durable.Tasks.Protocol;
using Orleans.Durable.Tasks.Storage;
using Orleans.Durable.Journaling;
using Orleans.Durable.Messaging;
using Orleans.Metadata;
using Orleans.Runtime;

namespace Orleans.Durable.Tasks.Runtime;

/// <summary>
/// Binds the durable task runtime, and messaging, to activations of durable grain types.
/// </summary>
/// <remarks>
/// <para>
/// Applies to grain classes deriving from <see cref="DurableGrain"/>. Activation setup resolves the grain's inbox and
/// outbox, which enables messaging for the grain, and runs before journal recovery, so the runtime's journal hook, inbox
/// sink, handler, and wake-up delay, and outbox message source are registered before recovered state or recovered
/// messages are processed.
/// </para>
/// <para>
/// The runtime's lifecycle stage follows <see cref="GrainLifecycleStage.Activate"/>, at which messaging starts the
/// grain's inbox and outbox, which in turn follows <see cref="GrainLifecycleStage.SetupState"/>, at which the journal
/// recovers. The runtime therefore recovers task state once the journal, inbox, and outbox are ready, and stops before
/// messaging and the journal stop, so the executions it drains can still commit and send. Recovered executions start once
/// the grain's <c>OnActivateAsync</c> has completed, and running executions are signaled to abort before its
/// <c>OnDeactivateAsync</c> runs; see <see cref="DurableTaskActivationObserver"/>.
/// </para>
/// <para>
/// Task state lives in the grain's journal, which is the source of truth for the grain's executions, so activation
/// setup requires the grain's journaled state manager and the journal-backed task storage, and fails the activation
/// when either is missing.
/// </para>
/// </remarks>
internal sealed class DurableTaskGrainTypeConfigurator(GrainClassMap grainClasses) : IConfigureGrainTypeComponents
{
    public void Configure(GrainType grainType, GrainProperties properties, GrainTypeSharedContext shared)
    {
        if (!grainClasses.TryGetGrainClass(grainType, out var grainClass)
            || !typeof(DurableGrain).IsAssignableFrom(grainClass))
        {
            return;
        }

        shared.AddActivationSetup(static context =>
        {
            var services = context.ActivationServices;
            ValidateJournaledStorage(services, context.GrainId);
            var runtime = services.GetRequiredService<DurableTaskGrainRuntime>();
            services.GetRequiredService<IJournaledStateManager>()
                .RegisterStateMachine(DurableTaskGrainRuntime.StateMachineName, runtime);
            var handler = services.GetRequiredService<DurableTaskMessageHandler>();
            var inbox = services.GetRequiredService<IInbox>();
            inbox
                .Register((IInboxMessageSink)handler)
                .Register((IInboxHandler)handler)
                .RegisterWakeup(runtime.GetWakeupDelay);
            if (inbox is Inbox messagingInbox) runtime.OnWorkEnded(messagingInbox.OnWakeupSourceChanged);
            services.GetRequiredService<IOutbox>().Register(runtime);
            context.ObservableLifecycle.Subscribe(
                nameof(DurableTaskGrainRuntime),
                GrainLifecycleStage.Activate + 1,
                runtime.RecoverAsync,
                runtime.StopAsync);
            runtime.InitializeForActivation(context);
        });
    }

    /// <summary>
    /// Ensures that the activation whose services are <paramref name="services"/> stores its task state in its journal.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The activation has no journaled state manager, or its task storage isn't the journal-backed storage.
    /// </exception>
    internal static void ValidateJournaledStorage(IServiceProvider services, GrainId grainId)
    {
        if (services.GetService<IJournaledStateManager>() is null)
        {
            throw new InvalidOperationException(
                $"Durable Tasks stores task state in the grain's journal, and grain '{grainId}' has no journaled state manager. Configure journaling and journal storage on the silo builder.");
        }

        if (services.GetService<IDurableTaskGrainStorage>() is not DurableTaskGrainStorage)
        {
            throw new InvalidOperationException(
                $"Durable Tasks stores task state in the grain's journal, and grain '{grainId}' has no journal-backed task storage. Call AddDurableTasks on the silo builder.");
        }
    }
}
