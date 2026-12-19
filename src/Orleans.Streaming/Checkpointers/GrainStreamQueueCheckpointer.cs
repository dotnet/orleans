using System;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Orleans.Configuration;
using Orleans.Providers;
using Orleans.Runtime;

namespace Orleans.Streams
{
    /// <summary>
    /// Persists stream queue checkpoints using Orleans grains.
    /// </summary>
    public class GrainStreamQueueCheckpointer : IStreamQueueCheckpointer<string>
    {
        private const char KeySeparator = '-';
        private const string StorageProviderKeyPrefix = "__orleans_storage_provider__-";
        private readonly StreamQueueCheckpointer _inner;

        /// <summary>
        /// Initializes a new instance with default options.
        /// </summary>
        /// <param name="grain">The grain used to persist checkpoints.</param>
        public GrainStreamQueueCheckpointer(IStreamCheckpointerGrain grain)
            : this(grain, new GrainStreamQueueCheckpointerOptions())
        {
        }

        /// <summary>
        /// Initializes a new instance.
        /// </summary>
        /// <param name="grain">The grain used to persist checkpoints.</param>
        /// <param name="options">The checkpointer options.</param>
        public GrainStreamQueueCheckpointer(IStreamCheckpointerGrain grain, GrainStreamQueueCheckpointerOptions options)
        {
            ArgumentNullException.ThrowIfNull(grain);
            ArgumentNullException.ThrowIfNull(options);
            if (options.PersistInterval <= TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    options.PersistInterval,
                    $"{nameof(GrainStreamQueueCheckpointerOptions.PersistInterval)} must be greater than zero.");
            }

            if (string.IsNullOrWhiteSpace(options.StorageProviderName))
            {
                throw new ArgumentException(
                    $"{nameof(GrainStreamQueueCheckpointerOptions.StorageProviderName)} is required.",
                    nameof(options));
            }

            _inner = new StreamQueueCheckpointer(
                new StreamCheckpointStoreAdapter(grain),
                new StreamQueueCheckpointerOptions
                {
                    CheckpointComparer = options.CheckpointComparer,
                    PersistInterval = options.PersistInterval,
                });
        }

        /// <inheritdoc />
        public bool CheckpointExists => _inner.CheckpointExists;

        /// <summary>
        /// Creates and initializes a grain-based checkpointer with default options.
        /// </summary>
        [Obsolete("Use the overload which accepts a CancellationToken.")]
        public static async Task<IStreamQueueCheckpointer<string>> Create(string providerName, string partition, string serviceId, IClusterClient clusterClient)
            => await Create(providerName, partition, serviceId, clusterClient, CancellationToken.None);

        /// <summary>
        /// Creates and initializes a grain-based checkpointer with default options.
        /// </summary>
        public static async Task<IStreamQueueCheckpointer<string>> Create(
            string providerName,
            string partition,
            string serviceId,
            IClusterClient clusterClient,
            CancellationToken cancellationToken)
        {
            return await Create(
                providerName,
                partition,
                serviceId,
                clusterClient,
                new GrainStreamQueueCheckpointerOptions(),
                cancellationToken);
        }

        /// <summary>
        /// Creates and initializes a grain-based checkpointer.
        /// </summary>
        [Obsolete("Use the overload which accepts a CancellationToken.")]
        public static async Task<IStreamQueueCheckpointer<string>> Create(
            string providerName,
            string partition,
            string serviceId,
            IClusterClient clusterClient,
            GrainStreamQueueCheckpointerOptions options)
            => await Create(providerName, partition, serviceId, clusterClient, options, CancellationToken.None);

        /// <summary>
        /// Creates and initializes a grain-based checkpointer.
        /// </summary>
        public static async Task<IStreamQueueCheckpointer<string>> Create(
            string providerName,
            string partition,
            string serviceId,
            IClusterClient clusterClient,
            GrainStreamQueueCheckpointerOptions options,
            CancellationToken cancellationToken)
        {
            var grainKey = GetGrainKey(providerName, serviceId, partition, options.StorageProviderName);
            IStreamCheckpointerGrain grain = string.Equals(
                options.StorageProviderName,
                ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME,
                StringComparison.Ordinal)
                    ? clusterClient.GetGrain<IStreamCheckpointerGrain>(grainKey)
                    : clusterClient.GetGrain<IConfiguredStreamCheckpointerGrain>(grainKey);

            var checkpoint = new GrainStreamQueueCheckpointer(grain, options);
            _ = await checkpoint.Load(cancellationToken);

            return checkpoint;
        }

        internal static string GetGrainKey(
            string providerName,
            string serviceId,
            string partition,
            string storageProviderName)
        {
            var key = new StringBuilder();
            AppendKeyPart(key, serviceId);
            AppendKeyPart(key, providerName);
            AppendKeyPart(key, partition);
            if (string.Equals(
                storageProviderName,
                ProviderConstants.DEFAULT_PUBSUB_PROVIDER_NAME,
                StringComparison.Ordinal))
            {
                return key.ToString();
            }

            var encodedStorageProvider = Convert.ToBase64String(Encoding.UTF8.GetBytes(storageProviderName));
            return $"{StorageProviderKeyPrefix}{encodedStorageProvider}{KeySeparator}{key}";
        }

        private static void AppendKeyPart(StringBuilder key, string value)
            => key.Append(value.Length).Append(KeySeparator).Append(value);

        internal static string GetConfiguredStorageProviderName(ReadOnlySpan<byte> grainKey)
        {
            var key = Encoding.UTF8.GetString(grainKey);
            if (!key.StartsWith(StorageProviderKeyPrefix, StringComparison.Ordinal))
            {
                throw new InvalidOperationException("The configured checkpoint grain key has an invalid format.");
            }

            var providerNameEnd = key.IndexOf(KeySeparator, StorageProviderKeyPrefix.Length);
            if (providerNameEnd < 0)
            {
                throw new InvalidOperationException("The checkpoint grain key contains an invalid storage provider name.");
            }

            var encodedStorageProvider = key[StorageProviderKeyPrefix.Length..providerNameEnd];
            return Encoding.UTF8.GetString(Convert.FromBase64String(encodedStorageProvider));
        }

        /// <inheritdoc />
        [Obsolete("Use the overload which accepts a CancellationToken.")]
        public Task<string> Load() => Load(CancellationToken.None);

        /// <inheritdoc />
        public Task<string> Load(CancellationToken cancellationToken) => _inner.Load(cancellationToken);

        /// <inheritdoc />
        [Obsolete("Use the overload which accepts a CancellationToken.")]
        public void Update(string offset, DateTime utcNow)
            => Update(offset, utcNow, CancellationToken.None);

        /// <inheritdoc />
        public void Update(string offset, DateTime utcNow, CancellationToken cancellationToken)
            => _inner.Update(offset, utcNow, cancellationToken);

        /// <inheritdoc />
        public void Update(
            string offset,
            long? sequenceNumber,
            DateTime utcNow,
            CancellationToken cancellationToken)
            => _inner.Update(
                offset,
                sequenceNumber,
                utcNow,
                cancellationToken);

        /// <inheritdoc />
        public Task FlushAsync(CancellationToken cancellationToken)
            => _inner.FlushAsync(cancellationToken);

        private sealed class StreamCheckpointStoreAdapter(IStreamCheckpointerGrain grain) : IWatermarkStreamCheckpointStore
        {
            private readonly IWatermarkStreamCheckpointerGrain? _watermarkGrain = grain as IWatermarkStreamCheckpointerGrain
                ?? (grain is GrainReference grainReference ? grainReference.AsReference<IWatermarkStreamCheckpointerGrain>() : null);
            private volatile bool _watermarkUnsupported;

            public bool SupportsWatermark => !_watermarkUnsupported && _watermarkGrain is not null;

            public async ValueTask<StreamCheckpointStoreState> Load(CancellationToken cancellationToken)
            {
                var checkpoint = await grain.Load(cancellationToken).ConfigureAwait(false);
                return new(checkpoint, checkpoint);
            }

            public async ValueTask<StreamCheckpointStoreState> Update(
                string checkpoint,
                string expectedVersion,
                CancellationToken cancellationToken)
            {
                var persistedCheckpoint = await grain.Update(
                    checkpoint,
                    expectedVersion,
                    cancellationToken).ConfigureAwait(false);
                return new(persistedCheckpoint, persistedCheckpoint);
            }

            public async ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber)> LoadWithWatermark(
                CancellationToken cancellationToken)
            {
                if (!_watermarkUnsupported && _watermarkGrain is not null)
                {
                    try
                    {
                        var watermark = await _watermarkGrain.LoadWithWatermark(cancellationToken).ConfigureAwait(false);
                        return (new(watermark.Checkpoint, FormatVersion(watermark.Checkpoint, watermark.SequenceNumber)), watermark.SequenceNumber);
                    }
                    catch (Exception ex) when (IsWatermarkUnsupportedException(ex, cancellationToken))
                    {
                        _watermarkUnsupported = true;
                    }
                }

                var legacyState = await Load(cancellationToken).ConfigureAwait(false);
                return (new(legacyState.Checkpoint, FormatVersion(legacyState.Checkpoint, null)), null);
            }

            public async ValueTask<(StreamCheckpointStoreState State, long? SequenceNumber)> UpdateWithWatermark(
                string checkpoint,
                long? sequenceNumber,
                string expectedVersion,
                CancellationToken cancellationToken)
            {
                var (expectedCheckpoint, expectedSequenceNumber) = ParseVersion(expectedVersion);

                if (!_watermarkUnsupported && _watermarkGrain is not null)
                {
                    try
                    {
                        var watermark = await _watermarkGrain.UpdateWithWatermark(
                            checkpoint,
                            sequenceNumber,
                            expectedCheckpoint,
                            expectedSequenceNumber,
                            cancellationToken).ConfigureAwait(false);
                        return (new(watermark.Checkpoint, FormatVersion(watermark.Checkpoint, watermark.SequenceNumber)), watermark.SequenceNumber);
                    }
                    catch (Exception ex) when (IsWatermarkUnsupportedException(ex, cancellationToken))
                    {
                        _watermarkUnsupported = true;
                    }
                }

                var legacyState = await Update(checkpoint, expectedCheckpoint, cancellationToken).ConfigureAwait(false);
                return (new(legacyState.Checkpoint, FormatVersion(legacyState.Checkpoint, null)), null);
            }

            private static string FormatVersion(string checkpoint, long? sequenceNumber)
                => sequenceNumber.HasValue
                    ? $"1:{checkpoint.Length.ToString(System.Globalization.CultureInfo.InvariantCulture)}:{checkpoint}:{sequenceNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}"
                    : $"0:{checkpoint}";

            private static (string Checkpoint, long? SequenceNumber) ParseVersion(string version)
            {
                if (version.StartsWith("0:", StringComparison.Ordinal))
                {
                    return (version[2..], null);
                }

                if (version.StartsWith("1:", StringComparison.Ordinal))
                {
                    var secondColon = version.IndexOf(':', 2);
                    if (secondColon > 2
                        && int.TryParse(version.AsSpan(2, secondColon - 2), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var length))
                    {
                        var thirdColon = secondColon + 1 + length;
                        if (thirdColon < version.Length
                            && version[thirdColon] == ':'
                            && long.TryParse(version.AsSpan(thirdColon + 1), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var seq))
                        {
                            return (version.Substring(secondColon + 1, length), seq);
                        }
                    }
                }

                return (version, null);
            }

            private static bool IsWatermarkUnsupportedException(Exception ex, CancellationToken cancellationToken)
                => !cancellationToken.IsCancellationRequested
                && (ex is InvalidCastException or NotSupportedException or TypeLoadException
                    || (ex is InvalidOperationException && ex.Message.Contains("does not implement", StringComparison.Ordinal))
                    || (ex is OrleansException
                        && (ex.Message.Contains("No active nodes are compatible with grain", StringComparison.Ordinal)
                            || ex.Message.Contains("does not implement", StringComparison.Ordinal)
                            || ex.Message.Contains(nameof(IWatermarkStreamCheckpointerGrain), StringComparison.Ordinal))));
        }
    }
}
