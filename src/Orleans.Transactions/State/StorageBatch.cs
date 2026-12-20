using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Orleans.Transactions.Abstractions;

namespace Orleans.Transactions
{
    /// <summary>
    /// Receives transactional state changes which are accumulated into a storage batch.
    /// </summary>
    /// <typeparam name="TState">The transactional state type.</typeparam>
    public interface ITransactionalStateStorageEvents<TState> where TState : class, new()
    {
        /// <summary>
        /// Adds or replaces a prepared state version.
        /// </summary>
        /// <param name="sequenceNumber">The local sequence number assigned to the transaction.</param>
        /// <param name="transactionId">The transaction identifier.</param>
        /// <param name="timestamp">The transaction commit timestamp.</param>
        /// <param name="transactionManager">The transaction manager coordinating the transaction.</param>
        /// <param name="state">The state produced by the transaction.</param>
        void Prepare(long sequenceNumber, Guid transactionId, DateTime timestamp, ParticipantId transactionManager, TState state);

        /// <summary>
        /// Records a read at the specified logical timestamp.
        /// </summary>
        /// <param name="timestamp">The logical timestamp of the read.</param>
        void Read(DateTime timestamp);

        /// <summary>
        /// Cancels the prepared state version with the specified sequence number and excludes that version and later prepared versions from the batch.
        /// </summary>
        /// <param name="sequenceNumber">The sequence number to cancel.</param>
        void Cancel(long sequenceNumber);

        /// <summary>
        /// Confirms committed state through the specified sequence number.
        /// </summary>
        /// <param name="sequenceNumber">The confirmed sequence number.</param>
        void Confirm(long sequenceNumber);

        /// <summary>
        /// Records a committed transaction for recovery.
        /// </summary>
        /// <param name="transactionId">The transaction identifier.</param>
        /// <param name="timestamp">The transaction commit timestamp.</param>
        /// <param name="writeResources">The participants which wrote during the transaction.</param>
        void Commit(Guid transactionId, DateTime timestamp, List<ParticipantId> writeResources);

        /// <summary>
        /// Removes the recovery record for the specified transaction.
        /// </summary>
        /// <param name="transactionId">The transaction identifier.</param>
        void Collect(Guid transactionId);
    }

    /// <summary>
    /// Accumulates storage events, for submitting them to storage as a batch.
    /// </summary>
    /// <typeparam name="TState"></typeparam>
    internal class StorageBatch<TState> : ITransactionalStateStorageEvents<TState>
        where TState : class, new()
    {
        // watermarks for commit, prepare, abort
        private long confirmUpTo;
        private long cancelAbove;
        private long abortAfter;
        private readonly long cancelAboveStart;

        // prepare records
        private readonly SortedDictionary<long, PendingTransactionState<TState>> prepares;
        private readonly List<Guid> committedTransactionIds;

        // follow-up actions, to be executed when this batch completes
        private readonly List<Action<bool>> followUpActions;
        private readonly List<Func<Task<bool>>> storeConditions;
        private int completionInvoked;

        // counters for each type of event
        private int total = 0;
        private int prepare = 0;
        private int read = 0;
        private int commit = 0;
        private int confirm = 0;
        private int collect = 0;
        private int cancel = 0;

        public TransactionalStateMetaData MetaData { get; private set; }

        public string? ETag { get; set; }

        public int BatchSize => total;

        public int CommitCount => commit;

        public ImmutableArray<Guid> CommittedTransactionIds => [.. committedTransactionIds];

        public override string ToString()
        {
            return $"batchsize={total} [{read}r {prepare}p {commit}c {confirm}cf {collect}cl {cancel}cc]";
        }

        public StorageBatch(TransactionalStateMetaData metaData, string? etag, long confirmUpTo, long cancelAbove)
        {
            this.MetaData = metaData ?? throw new ArgumentNullException(nameof(metaData));
            this.ETag = etag;
            this.confirmUpTo = confirmUpTo;
            this.cancelAbove = cancelAbove;
            this.abortAfter = cancelAbove;
            this.cancelAboveStart = cancelAbove;
            this.followUpActions = new List<Action<bool>>();
            this.storeConditions = new List<Func<Task<bool>>>();
            this.prepares = new SortedDictionary<long, PendingTransactionState<TState>>();
            this.committedTransactionIds = new List<Guid>();
        }

        public StorageBatch(StorageBatch<TState> previous)
            : this(previous.MetaData, previous.ETag, previous.confirmUpTo, previous.cancelAbove)
        {
        }

        public StorageBatch(TransactionalStorageLoadResponse<TState> loadresponse)
            : this(
                loadresponse.Metadata,
                loadresponse.ETag,
                loadresponse.CommittedSequenceId,
                loadresponse.PendingStates.Count > 0
                    ? Math.Max(loadresponse.CommittedSequenceId, loadresponse.PendingStates.Max(ps => ps.SequenceId))
                    : loadresponse.CommittedSequenceId)
        {
        }

        public async Task<string> Store(ITransactionalStateStorage<TState> storage)
        {
            List<PendingTransactionState<TState>> list = this.prepares.Values.ToList();
            long effectiveAbortAfter = this.abortAfter;
            while (effectiveAbortAfter < this.cancelAboveStart && this.prepares.ContainsKey(effectiveAbortAfter + 1))
            {
                effectiveAbortAfter++;
            }

            return await storage.Store(ETag, this.MetaData, list,
                (confirm > 0) ? confirmUpTo : (long?)null,
                (effectiveAbortAfter < cancelAboveStart) ? effectiveAbortAfter : (long?)null);
        }

        public void Complete(bool success)
        {
            if (Interlocked.Exchange(ref this.completionInvoked, 1) != 0)
            {
                return;
            }

            foreach (var action in followUpActions)
            {
                action(success);
            }
        }

        public void Read(DateTime timestamp)
        {
            read++;
            total++;

            if (MetaData.TimeStamp < timestamp)
            {
                MetaData.TimeStamp = timestamp;
            }
        }

        public void Prepare(long sequenceNumber, Guid transactionId, DateTime timestamp,
          ParticipantId transactionManager, TState state)
        {
            prepare++;
            total++;

            if (MetaData.TimeStamp < timestamp)
                MetaData.TimeStamp = timestamp;

            this.prepares[sequenceNumber] = new PendingTransactionState<TState>
            {
                SequenceId = sequenceNumber,
                TransactionId = transactionId.ToString(),
                TimeStamp = timestamp,
                TransactionManager = transactionManager,
                State = state
            };

            if (cancelAbove < sequenceNumber)
            {
                cancelAbove = sequenceNumber;
            }
        }

        public void Cancel(long sequenceNumber)
        {
            cancel++;
            total++;

            if (this.prepares.Count > 0)
            {
                List<long>? toRemove = null;
                foreach (var key in this.prepares.Keys)
                {
                    if (key >= sequenceNumber)
                    {
                        toRemove ??= new List<long>();
                        toRemove.Add(key);
                    }
                }

                if (toRemove is not null)
                {
                    foreach (var key in toRemove)
                    {
                        this.prepares.Remove(key);
                    }
                }
            }

            if (cancelAbove > sequenceNumber - 1)
            {
                cancelAbove = sequenceNumber - 1;
            }

            if (abortAfter > sequenceNumber - 1)
            {
                abortAfter = sequenceNumber - 1;
            }
        }

        public void Confirm(long sequenceNumber)
        {
            confirm++;
            total++;

            confirmUpTo = sequenceNumber;

            // remove all redundant prepare records that are superseded by a later confirmed state
            while (true)
            {
                long? first = this.prepares.Values.FirstOrDefault()?.SequenceId;

                if (first.HasValue && first < confirmUpTo)
                {
                    this.prepares.Remove(first.Value);
                }
                else
                {
                    break;
                }
            }
        }

        public void Commit(Guid transactionId, DateTime timestamp, List<ParticipantId> WriteParticipants)
        {
            commit++;
            total++;
            committedTransactionIds.Add(transactionId);

            MetaData.CommitRecords.Add(transactionId, new CommitRecord()
            {
                Timestamp = timestamp,
                WriteParticipants = WriteParticipants
            });
        }

        public void Collect(Guid transactionId)
        {
            collect++;
            total++;

            MetaData.CommitRecords.Remove(transactionId);
        }

        public void FollowUpAction(Action<bool> action)
        {
            followUpActions.Add(action);
        }

        public void AddStorePreCondition(Func<Task<bool>> action)
        {
            this.storeConditions.Add(action);
        }

        public async ValueTask<bool> CheckStorePreConditions()
        {
            if (this.storeConditions.Count == 0)
                return true;

            bool[] results = await Task.WhenAll(this.storeConditions.Select(a => a.Invoke()));
            return results.All(b => b);
        }
    }
}
