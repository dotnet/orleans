using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Microsoft.Extensions.Logging;
using Orleans.Configuration;
using Orleans.Streaming.EventHubs;

namespace Orleans.Streams
{
    /// <summary>
    /// Persists stream queue checkpoints using Azure Table Storage.
    /// </summary>
    public partial class AzureTableStreamQueueCheckpointer : IStreamQueueCheckpointer<string>
    {
        private const int MaxConflictRetries = 3;
        private readonly AzureTableDataManager<StreamQueueCheckpointEntity> _dataManager;
        private readonly ILogger _logger;
        private readonly TimeSpan _persistInterval;
        private readonly IComparer<string>? _checkpointComparer;
        private readonly object _lock = new();

        private StreamQueueCheckpointEntity _entity;
        private Task _inProgressSave = Task.CompletedTask;
        private DateTime? _throttleSavesUntilUtc;
        private string _latestCheckpoint = string.Empty;
        private string _persistedCheckpoint = string.Empty;
        private long _loadVersion;

        private AzureTableStreamQueueCheckpointer(
            AzureTableStreamCheckpointerOptions options,
            string streamProviderName,
            string partition,
            string serviceId,
            ILoggerFactory loggerFactory,
            IComparer<string>? defaultComparer = null,
            string? partitionKeyPrefix = null)
        {
            ArgumentNullException.ThrowIfNull(options);
            ArgumentException.ThrowIfNullOrWhiteSpace(streamProviderName);
            ArgumentException.ThrowIfNullOrWhiteSpace(partition);
            ArgumentNullException.ThrowIfNull(loggerFactory);
            if (options.PersistInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    options.PersistInterval,
                    $"{nameof(AzureTableStreamCheckpointerOptions.PersistInterval)} must be greater than zero.");
            }

            _persistInterval = options.PersistInterval;
            _checkpointComparer = options.CheckpointComparer ?? defaultComparer;
            _logger = loggerFactory.CreateLogger<AzureTableStreamQueueCheckpointer>();
            _dataManager = new AzureTableDataManager<StreamQueueCheckpointEntity>(
                options,
                loggerFactory.CreateLogger<StreamQueueCheckpointEntity>());
            _entity = StreamQueueCheckpointEntity.Create(
                partitionKeyPrefix ?? options.PartitionKeyPrefix,
                streamProviderName,
                serviceId,
                partition);
            LogCreatingCheckpointer(
                _logger,
                partition,
                streamProviderName,
                serviceId);
        }

        /// <inheritdoc />
        public bool CheckpointExists
        {
            get
            {
                lock (_lock)
                {
                    return !string.IsNullOrEmpty(_latestCheckpoint);
                }
            }
        }

        /// <summary>
        /// Creates and initializes an Azure Table stream queue checkpointer.
        /// </summary>
        public static Task<IStreamQueueCheckpointer<string>> Create(
            AzureTableStreamCheckpointerOptions options,
            string streamProviderName,
            string partition,
            string serviceId,
            ILoggerFactory loggerFactory)
        {
            return Create(options, streamProviderName, partition, serviceId, loggerFactory, defaultComparer: null);
        }

        internal static async Task<IStreamQueueCheckpointer<string>> Create(
            AzureTableStreamCheckpointerOptions options,
            string streamProviderName,
            string partition,
            string serviceId,
            ILoggerFactory loggerFactory,
            IComparer<string>? defaultComparer,
            string? partitionKeyPrefix = null)
        {
            var checkpointer = new AzureTableStreamQueueCheckpointer(
                options,
                streamProviderName,
                partition,
                serviceId,
                loggerFactory,
                defaultComparer,
                partitionKeyPrefix);
            await checkpointer._dataManager.InitTableAsync();
            return checkpointer;
        }

        /// <inheritdoc />
        public async Task<string> Load()
        {
            var result = await _dataManager.ReadSingleTableEntryAsync(_entity.PartitionKey, _entity.RowKey);
            var checkpoint = result.Entity?.Offset ?? string.Empty;
            ValidateStoredCheckpoint(checkpoint);
            lock (_lock)
            {
                _loadVersion++;
                _entity = result.Entity ?? new StreamQueueCheckpointEntity
                {
                    PartitionKey = _entity.PartitionKey,
                    RowKey = _entity.RowKey
                };

                _latestCheckpoint = checkpoint;
                _persistedCheckpoint = checkpoint;
            }

            return checkpoint;
        }

        /// <inheritdoc />
        public void Update(string offset, DateTime utcNow)
        {
            ArgumentNullException.ThrowIfNull(offset);
            if (!IsValidCheckpoint(offset)) return;

            lock (_lock)
            {
                if (string.Equals(_latestCheckpoint, offset, StringComparison.Ordinal)
                    || (_checkpointComparer is { } comparer
                        && !string.IsNullOrEmpty(_latestCheckpoint)
                        && comparer.Compare(offset, _latestCheckpoint) <= 0))
                {
                    return;
                }

                _latestCheckpoint = offset;
                if (_throttleSavesUntilUtc.HasValue
                    && (_throttleSavesUntilUtc.Value > utcNow || !_inProgressSave.IsCompleted))
                {
                    return;
                }

                _throttleSavesUntilUtc = utcNow + _persistInterval;
                _inProgressSave = Save(offset);
                _inProgressSave.Ignore();
            }
        }

        /// <inheritdoc />
        public async Task FlushAsync(CancellationToken cancellationToken)
        {
            var retryingSave = false;
            while (true)
            {
                Task inProgressSave;
                lock (_lock)
                {
                    inProgressSave = _inProgressSave;
                }

                if (retryingSave)
                {
                    await inProgressSave.WaitAsync(cancellationToken);
                }
                else
                {
                    try
                    {
                        await inProgressSave.WaitAsync(cancellationToken);
                    }
                    catch (Exception) when (!cancellationToken.IsCancellationRequested)
                    {
                    }

                    cancellationToken.ThrowIfCancellationRequested();
                }

                lock (_lock)
                {
                    if (!ReferenceEquals(inProgressSave, _inProgressSave))
                    {
                        retryingSave = false;
                        continue;
                    }

                    if (string.Equals(_persistedCheckpoint, _latestCheckpoint, StringComparison.Ordinal))
                    {
                        return;
                    }

                    _inProgressSave = Save(_latestCheckpoint);
                    retryingSave = true;
                }
            }
        }

        private async Task Save(string checkpoint)
        {
            // Saves are serialized by _inProgressSave. Keep the entity local since
            // Load can replace _entity while this save is awaiting storage.
            var entity = _entity;
            var loadVersion = _loadVersion;
            entity.Offset = checkpoint;
            var attempts = 0;
            try
            {
                // A caller can cancel its FlushAsync wait independently of this save.
                // Bound conflict recovery so background writes cannot retry indefinitely.
                for (var attempt = 0; ; attempt++)
                {
                    try
                    {
                        attempts++;
                        var eTag = entity.ETag == default
                            ? await _dataManager.CreateTableEntryAsync(entity)
                            : await _dataManager.UpdateTableEntryAsync(entity, entity.ETag);
                        entity.ETag = new ETag(eTag);
                        break;
                    }
                    catch (RequestFailedException exception) when (
                        exception.Status == 412
                        || (exception.Status == 409 && exception.ErrorCode == "EntityAlreadyExists")
                        || (entity.ETag != default && exception.Status == 404
                            && exception.ErrorCode is "ResourceNotFound" or "EntityNotFound"))
                    {
                        if (attempt == MaxConflictRetries)
                        {
                            throw;
                        }

                        var result = await _dataManager.ReadSingleTableEntryAsync(entity.PartitionKey, entity.RowKey);
                        var stored = result.Entity;
                        if (stored is not null && !string.IsNullOrEmpty(stored.Offset))
                        {
                            ValidateStoredCheckpoint(stored.Offset);
                            if (string.Equals(stored.Offset, checkpoint, StringComparison.Ordinal)
                                || (_checkpointComparer is { } comparer && comparer.Compare(stored.Offset, checkpoint) >= 0))
                            {
                                entity = stored;
                                checkpoint = stored.Offset;
                                break;
                            }

                            // Without an ordering, refreshing the ETag and retrying could
                            // overwrite a newer opaque checkpoint. Leave the conflict visible.
                            if (_checkpointComparer is null)
                            {
                                throw;
                            }
                        }

                        entity = stored ?? new StreamQueueCheckpointEntity
                        {
                            PartitionKey = entity.PartitionKey,
                            RowKey = entity.RowKey
                        };
                        entity.Offset = checkpoint;
                    }
                }

                lock (_lock)
                {
                    // A later Load owns the cached ETag and checkpoint. A delayed save
                    // response must not replace them or discard updates made after that Load.
                    if (_loadVersion != loadVersion) return;
                    _entity = entity;
                    _persistedCheckpoint = checkpoint;
                    if (_checkpointComparer is { } comparer && comparer.Compare(checkpoint, _latestCheckpoint) >= 0)
                    {
                        _latestCheckpoint = checkpoint;
                    }
                }
            }
            catch (Exception exception)
            {
                LogCheckpointPersistenceFailed(_logger, exception, entity.PartitionKey, entity.RowKey, attempts);
                throw;
            }
        }

        private bool IsValidCheckpoint(string checkpoint) =>
            !ReferenceEquals(_checkpointComparer, StreamCheckpointComparers.Numeric)
            || BigInteger.TryParse(checkpoint, NumberStyles.Integer, CultureInfo.InvariantCulture, out _);

        private void ValidateStoredCheckpoint(string checkpoint)
        {
            if (!string.IsNullOrEmpty(checkpoint) && !IsValidCheckpoint(checkpoint))
            {
                throw new InvalidDataException("The stored checkpoint is not a valid numeric checkpoint.");
            }
        }

        [LoggerMessage(
            Level = LogLevel.Warning,
            Message = "Checkpoint persistence failed for partition {PartitionKey}, row {RowKey} after {Attempts} write attempts. The latest checkpoint remains pending.")]
        private static partial void LogCheckpointPersistenceFailed(ILogger logger, Exception exception, string partitionKey, string rowKey, int attempts);

        [LoggerMessage(
            Level = LogLevel.Information,
            Message = "Creating Azure Table checkpointer for partition {Partition} of stream provider {StreamProviderName} with service ID {ServiceId}.")]
        private static partial void LogCreatingCheckpointer(
            ILogger logger,
            string partition,
            string streamProviderName,
            string serviceId);
    }
}
