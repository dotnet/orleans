---
title: Journaling runtime behavior and consistency
description: Understand Orleans Journaling activation, write, recovery, compaction, concurrency, and failure semantics.
ms.date: 10/19/2026
ms.topic: conceptual
---

# Journaling runtime behavior and consistency

Orleans Journaling assigns one <xref:Orleans.Durable.Journaling.JournalId> to each grain identity and one journal stream to each named durable state. The state manager serializes recovery and storage work for that journal.

## Activation and recovery

The standard grain-scoped <xref:Orleans.Durable.Journaling.IDurableStateManager> registered by <xref:Orleans.Durable.Journaling.JournalingHostingExtensions.AddJournaling*> enrolls itself in the grain lifecycle when constructed with the activation's <xref:Orleans.Runtime.IGrainContext>, before resolution returns. Resolving a keyed durable state also resolves this manager. Each activation shares one manager across its injected states and features. Its registry owns state creation and binding, so compatible requests through <xref:Orleans.Durable.Journaling.IDurableStateManager.GetOrAddState*>, its typed extension helpers, or keyed injection return the same instance.

Constructor injection registers durable states before lifecycle startup. Orleans completes the grain constructor and assigns <xref:Orleans.Runtime.IGrainContext.GrainInstance>, then runs any shared activation setup actions before calling the grain object's `Participate` method and starting the lifecycle. A feature can first resolve the manager, declare additional activation-scoped states, and enroll its own participant in those synchronous actions. All subscriptions are established before lifecycle startup.

The standard manager participates once, supporting ordinary <xref:Orleans.Grain> subclasses, application-owned bases, <xref:Orleans.IGrainBase> implementations, and the <xref:Orleans.Durable.Journaling.DurableGrain> convenience base. Its grain-bound constructor subscribes through the existing lifecycle participation mechanism. Resolve grain-owned managers and declare their states during construction or synchronous activation setup so subscriptions are established before lifecycle startup. If lifecycle subscription fails, the constructor disposes the failed manager and its writer, then propagates the failure.

During <xref:Orleans.Runtime.GrainLifecycleStage.SetupState>, the manager:

1. Reads the journal as an ordered byte stream.
1. Selects the reader named by the stored format metadata.
1. Rebuilds the state-name directory.
1. Resets and replays each registered durable state.
1. Completes activation setup after replay finishes.

<xref:Orleans.Grain.OnActivateAsync*> and requests observe recovered durable state after setup succeeds, whether the grain derives directly from <xref:Orleans.Grain>, from an application-owned base, or from <xref:Orleans.Durable.Journaling.DurableGrain>. A storage read, format, codec, or malformed-data failure fails activation and preserves the stored journal for diagnosis and recovery.

Provider registration makes Journaling services available. Per-grain journal I/O begins only for activations which resolve the manager, directly or through durable-state dependencies. Grains which use other persistence models keep their existing activation behavior.

Lifecycle stages execute in order, with callbacks at the same stage eligible to run concurrently. A feature which reads recovered state subscribes after `SetupState`; a feature which must finish before `OnActivateAsync` subscribes before <xref:Orleans.Runtime.GrainLifecycleStage.Activate>. Shared setup actions execute after construction and are reused concurrently across activations, so they resolve scoped state through the supplied context. See [Shared activation setup](../grain-lifecycle.md#shared-activation-setup).

State creation belongs to setup before initialization. After initialization begins, `GetOrAddState` can resolve existing registrations; adding a missing name fails immediately before changing the registry. <xref:Orleans.Durable.Journaling.IDurableStateManager.TryGetState*> provides lookup without creation. Application reads and mutations use the reconstructed state after initialization succeeds.

Storage providers can split reads at arbitrary byte boundaries. The journal format buffers incomplete entries and only applies complete ordered records.

### Custom and caller-owned managers

Grain-scoped managers are enrolled before resolution returns. The standard manager establishes this in its grain-bound constructor and implements both the grain-facing `IDurableStateManager` and the independent journal-owner <xref:Orleans.Durable.Journaling.IJournaledStateManager>. Custom grain manager replacements provide both contracts and their registrations as appropriate. They establish enrollment in their constructor or registration factory by enrolling their <xref:Orleans.ILifecycleParticipant`1> for <xref:Orleans.Runtime.IGrainLifecycle>, or subscribing initialization and shutdown callbacks directly. This gives ordinary grains, application-owned bases, and `DurableGrain` the same recovery and shutdown lifecycle for their injected managers.

Managers created through <xref:Orleans.Durable.Journaling.IJournaledStateManagerFactory.CreateStandalone*> with an explicit <xref:Orleans.Durable.Journaling.JournalId>, and managers constructed directly from storage without a grain context, retain caller-owned initialization and disposal. This applies inside grain calls as well as outside the runtime. Construct state machine components with their dependencies, register them with <xref:Orleans.Durable.Journaling.IJournaledStateManager.RegisterStateMachine*>, and await <xref:Orleans.Durable.Journaling.IJournaledStateManager.InitializeAsync*> with the operation's cancellation token before using recovered state. Look up registered components with <xref:Orleans.Durable.Journaling.IJournaledStateManager.TryGetStateMachine*>. A caller can deliberately assign lifecycle ownership by enrolling the owner in a grain-scoped registration factory. Standalone creation keeps failure handling independent of the ambient activation, including after such enrollment.

Grain-owned managers use the existing activation scope for `GetOrAddState` and keyed component resolution. The runtime-owned scope controls disposal of the DI-created state components, their dependencies, and the manager. <xref:Orleans.Durable.Journaling.JournalingHostingExtensions.AddStateMachine*> registers application state components for this grain-facing path.

Standalone journal owners orchestrate manually registered components and never create or dispose DI scopes. Their callers supply component dependencies and manage their lifetimes, including any caller-owned scopes. Replay uses the configured shared journal services when it needs a codec for a stored format. Disposing the owner stops journal processing and releases journal resources; component and dependency disposal remains the caller's responsibility. Durable Jobs shards use this ownership model for their explicitly supplied state.

## Mutation and write acknowledgement

Durable collections encode their operation before applying it to the in-memory collection. A codec failure therefore leaves both the journal buffer and collection unchanged.

<xref:Orleans.Durable.Journaling.IDurableStateManager.WriteStateAsync*> gathers pending entries from all named states and queues one storage operation. The protected `DurableGrain.WriteStateAsync` helper forwards to that same manager:

- **Append** adds the encoded operation batch atomically.
- **Snapshot replacement** writes the current state of every registered stream and atomically publishes it as the new journal generation.

Concurrent calls made while a write is queued share that queued operation. A storage compaction
request or a pending migration selects a snapshot; the requirement remains until a snapshot succeeds.
Each caller observes its completion or failure. Calls made after a storage operation starts are
processed by a later operation.

> [!IMPORTANT]
> In-memory mutation is visible before storage acknowledgement. Return success to a caller only after the required `WriteStateAsync` completes. Recovery reconstructs durable state in a new activation.

## Safe-to-commit staging

All interleaved callers share the manager's pending journal. Prepare fallible work, external acknowledgements,
and proposed output in operation-local data. After the final preparation await, check the relevant
preconditions and apply the complete safe-to-commit update synchronously, then request an ordinary write.
Orleans executes that synchronous block on a single activation thread. Another grain turn can run when
the operation awaits, so keep shared state safe to commit at each await. Any caller's write can include
staged mutations from other calls.

State implementations establish asynchronous persistence prerequisites through
<xref:Orleans.Durable.Journaling.IStateMachine.PrepareWriteAsync*>. The manager invokes this
callback before append or snapshot capture. Preparation is idempotent: prepared
prerequisites complete synchronously and remain valid through capture. After an
asynchronous completion, the manager rechecks all states to include mutations staged
on interleaved turns. A complete synchronous ready pass flows directly into capture.
The <xref:Orleans.Durable.Journaling.IStateMachine.OnWriteCompleted> callback then publishes
effects which depend on storage acknowledgement.

A failed preparation reports <xref:Orleans.Durable.Journaling.JournaledStatePreCommitException>
with the original failure as its inner exception. Pending state is retained, the manager
stays usable, and a later write retries preparation. Shutdown closes work admission and
cancels queued operations while the current operation drains to its actual storage outcome.

## Consistency and competing writers

Orleans grain placement normally supplies a single active writer for a grain identity. Journal storage providers also use optimistic concurrency to protect the journal when a stale or competing writer reaches storage.

Each storage instance establishes its write precondition with its first successful read or creation, then advances it through its own writes. That precondition includes an absent journal: a writer which recovered an empty journal can create it, and fails if another writer created it first.

An append, replacement, or delete with stale storage metadata throws <xref:Orleans.Storage.InconsistentStateException>. The state manager permanently fences further operations, faults queued work, and requests grain deactivation. The failed operation reports its original exception. A new activation replays the stored journal to determine the durable outcome.

Design commands to tolerate retries at the application boundary. Use operation identifiers when a caller can repeat a command after an uncertain network outcome.

## Journal storage contract

The journal is the source of truth for durable state, so every <xref:Orleans.Durable.Journaling.IJournalStorage> provider guarantees the following, and the provider conformance suite in the Orleans repository verifies each guarantee for every provider:

- **All-or-nothing writes.** An append makes its whole segment visible after every earlier segment, or none of it. A replacement makes its whole value the journal's only segment, or the journal keeps its earlier content. This holds across process and storage crashes, timeouts, conflicts, and retries inside the provider.
- **Whole-call limit failures.** A segment which exceeds a provider limit fails the call with an exception, and nothing of it becomes visible.
- **Failure outcomes.** A definitively rejected write leaves the earlier content in place. A write with an indeterminate outcome, such as a timeout after the request was sent, applied its whole segment or none of it. A retry can report a precondition conflict after the original request committed; recovery determines the outcome.
- **Whole, ordered reads.** A successful read returns one version of the journal: every segment written up to that version, whole and in write order. Callers discard data from a failed read and recover from the beginning.
- **Write preconditions.** A storage instance writes after it reads or creates the journal, and a write through an instance which has done neither throws <xref:System.InvalidOperationException>. Writes and subsequent reads succeed only if the journal still matches that precondition; after an observed absence, the journal must still be absent. Metadata operations preserve the content precondition.

Direct storage callers await each operation before starting another through the same instance. Separate instances coordinate through storage preconditions.

Subsequent reads provide history for an active writer while validating its precondition. A content change by another writer produces <xref:Orleans.Storage.InconsistentStateException>. Recovery after a conflict uses a fresh storage instance.

Appends contain at least one byte. An empty append throws <xref:System.ArgumentOutOfRangeException> before touching storage. A replacement accepts an empty value to publish an empty journal.

Each provider documents its limits:

| Provider | Largest append | Largest replacement |
| --- | --- | --- |
| Azure Blob Storage | 100 MiB (one append block) | Azure block blob limits |
| Azure Table Storage | 2 MiB (one entity group transaction) | Partition capacity; rows publish through one header update |
| Redis | The whole journal string, including the append, fits the server's string limit (512 MB by default) | The server's string limit |
| Amazon S3 | 5 GB per request; conditional-rewrite appends keep the whole WAL within 5 GB | 5 GB |
| Volatile (development) | Process memory | Process memory |

## Storage failures

A failed append, snapshot replacement, or delete permanently fences that manager instance.
Queued operations fault, and later write, delete, registration, and initialization requests fail explicitly.
Existing in-memory state remains available to in-flight calls until deactivation completes. The grain runtime
starts deactivation as part of handling the failure.

A storage operation can commit before its acknowledgement is lost. Treat a failed write as an uncertain
application outcome and reconcile in a new activation using an operation identifier or another idempotency
mechanism.

Owners of standalone managers created through <xref:Orleans.Durable.Journaling.IJournaledStateManagerFactory>
dispose the failed manager and create a new one for the same <xref:Orleans.Durable.Journaling.JournalId>.
Construct fresh state machine components with caller-supplied dependencies and register them using
<xref:Orleans.Durable.Journaling.IJournaledStateManager.RegisterStateMachine*>, then initialize before resuming
processing. The caller also retires the failed components and their dependencies according to their
assigned lifetimes.

Cancelling a write's cancellation token stops the caller's wait. An already queued write continues to its
storage outcome, so the caller reconciles that outcome before retrying the command.

An initialization failure reports its error to that attempt's callers and leaves the manager uninitialized.
The caller can retry <xref:Orleans.Durable.Journaling.IJournaledStateManager.InitializeAsync*> after a transient
failure or after restoring the required format, codec, or backing data. Each attempt resets recovery
bookkeeping and replays the journal from the beginning using the same registered state machines.
Concurrent callers share the active attempt; writes and deletion become available after initialization
succeeds. State registration stays closed once initialization has begun.
One work-loop task owns recovery attempts and subsequent journal work for the manager's lifetime.
After a failed attempt it waits for an explicit initialization request before retrying.

Owner shutdown which cancels initial recovery cancels all initialization waiters and leaves the manager
stopped. Disposal waits for the owned read to finish before releasing journal resources. Cancelling an
individual initialization caller's token ends only its wait; owned recovery continues for other callers.

## Custom state lifecycle

Custom <xref:Orleans.Durable.Journaling.IStateMachine> implementations share the manager's single logical execution thread.
Supply command codecs as constructor dependencies. The registration factory selects codecs keyed by the
same write-format key used to configure the journal owner. Activation-owned state factories resolve those
dependencies from the activation's services; standalone callers supply codecs with the appropriate lifetime.
The codec is available when the state is constructed, including for an empty journal.
During replay, <xref:Orleans.Durable.Journaling.JournalReplayContext.GetRequiredCommandCodec*> selects the codec
for each entry's stored format.

States synchronously encode their pending changes through <xref:Orleans.Durable.Journaling.IStateMachine.WritePendingEntries*>
or their current contents through <xref:Orleans.Durable.Journaling.IStateMachine.WriteSnapshot*>.
After storage acknowledges captured bytes, <xref:Orleans.Durable.Journaling.IStateMachine.OnWriteCompleted*>
performs durable-completion bookkeeping. A zero-byte write completes without this callback.

The journal owner keeps feature operations quiescent through deletion's storage and reset outcome,
including when a caller cancels its wait. Successful deletion calls <xref:Orleans.Durable.Journaling.IStateMachine.Reset*>
before completing deletion waiters.

The manager records the first write or delete failure, fences further persistence, faults current
and queued manager waiters, and requests grain deactivation. Features observe their write failures and
complete their own operation waiters and resource cleanup through their operation and lifecycle ownership.
Standalone callers own that cleanup explicitly. A previously captured write retains its actual storage
outcome and acknowledgement bookkeeping. Owner-canceled initial recovery and idle shutdown complete
through normal shutdown; admitted write/delete storage cancellation remains terminal.

### Durable Jobs shard retirement

When a shard runner terminates, including after an unexpected executor failure, the local Durable Jobs
manager withdraws its writable and cached references and retains responsibility for cleanup until
disposal finishes. Journaled shard retirement closes mutation admission and waits for previously
accepted operations at a queued completion barrier. Ownership cleanup then samples the drained job
count, releases populated shards for discovery, and deletes empty shard journals.

Scheduling calls which retained a retiring instance retry against a writable replacement. Queued jobs
acknowledged before retirement remain in the journal and recover through a fresh canonical
instance on discovery. Discovery retains distinct replacement instances while an old runner finishes
cleanup. Canonical lookups skip retiring instances, and local publication and activation check the
instance lifetime again when delayed creation or discovery results arrive. A later sweep opens a fresh
instance after eviction. Cleanup removes tracking entries by instance identity.

Cleanup failures are logged, and an unexpected executor failure remains the runner's failure. A prior
journal I/O failure fences deletion, preserving the persisted journal for recovery in a fresh instance.
Failed closure or ownership cleanup also evicts and disposes the retired local instance. Investigate
the logged storage or metadata failure and allow a fresh discovery sweep to recover persisted work.

## Compaction

The journaled state manager checks the [shared append-count and byte budgets](configuration.md#configure-compaction) and each provider's storage-specific compaction request. When either requests compaction, the next `WriteStateAsync`:

1. Builds a snapshot containing the state directory and every active durable state.
1. Atomically replaces the published journal with the snapshot.
1. Clears the compaction request after storage acknowledges the replacement.

Compaction bounds replay work and storage growth according to the configured budgets. Each successful storage append counts as one batch, regardless of its logical entry count or physical row count. Snapshot size still scales with the complete durable state owned by the grain, so capacity tests must include hot and large grain identities.

## Retire a named state

Recovery preserves streams whose names are no longer registered by the current grain type. The manager starts a retirement grace period for each such state. The default minimum is seven days, configured with <xref:Orleans.Durable.Journaling.JournaledStateManagerOptions.RetirementGracePeriod>.

Reintroducing the same state name during the grace period replays its preserved entries into the new state instance. After the grace period has elapsed, a later compaction removes the retired stream. Permanent removal can therefore occur later than the configured period.

This behavior supports staged deployments and rollback. Keep the previous format codecs available while retired streams remain. A format migration pauses when an unregistered stream can't be decoded into a snapshot.

Declare every state to retain on each activation, even when that activation never accesses its contents. Setup declarations determine which streams remain active. Omitting a declaration starts retirement; register that same name during setup on a later activation to recover it within the grace period.

## Deactivation and shutdown

Grain deactivation stops the lifecycle-bound state manager's work loop, and activation-scope disposal releases its resources. Completed writes are the durability barrier. Await every required write during the grain call which made the mutation, and size host shutdown grace periods for writes already in progress. Owners of explicit-journal or standalone managers arrange their own shutdown and disposal.
