using System.Buffers;
using Orleans.Storage;
using Xunit;

namespace Orleans.Durable.Journaling.Tests;

internal static class JournalStorageTestExtensions
{
    // Storage instances write only after reading the journal, as the journaled state manager does when it recovers.
    public static async Task<T> ReadForWriteAsync<T>(this T storage) where T : IJournalStorage
    {
        await storage.ReadAsync(new DiscardingConsumer(), TestContext.Current.CancellationToken);
        return storage;
    }

    private sealed class DiscardingConsumer : IJournalStorageConsumer
    {
        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata) => buffer.Skip(buffer.Length);
    }
}

internal static class JournalStorageContractTests
{
    public static async Task StatisticsTrackSuccessfulBatchesAcrossRecoveryAndReset(Func<IJournalStorage> create)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(0, 0), storage.GetStatistics());
        Assert.True(await storage.CreateIfNotExistsAsync(cancellationToken: token));
        Assert.Equal(new JournalStorageStatistics(0, 0), storage.GetStatistics());

        await storage.AppendAsync(new ReadOnlySequence<byte>([1, 2]), token);
        Assert.Equal(new JournalStorageStatistics(1, 2), storage.GetStatistics());
        await storage.AppendAsync(new ReadOnlySequence<byte>([3, 4, 5]), token);
        Assert.Equal(new JournalStorageStatistics(2, 5), storage.GetStatistics());

        var recovered = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(2, 5), recovered.GetStatistics());
        Assert.False(await recovered.CreateIfNotExistsAsync(cancellationToken: token));
        Assert.NotNull(await recovered.UpdateMetadataAsync(
            new Dictionary<string, string> { ["owner"] = "statistics" }, cancellationToken: token));
        Assert.NotNull(await recovered.GetMetadataAsync(token));
        Assert.Equal(new JournalStorageStatistics(2, 5), recovered.GetStatistics());
        recovered = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(2, 5), recovered.GetStatistics());

        await recovered.ReplaceAsync(new ReadOnlySequence<byte>(new byte[1024]), token);
        Assert.Equal(new JournalStorageStatistics(0, 0), recovered.GetStatistics());
        recovered = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(0, 0), recovered.GetStatistics());
        await recovered.AppendAsync(new ReadOnlySequence<byte>([6, 7]), token);
        Assert.Equal(new JournalStorageStatistics(1, 2), recovered.GetStatistics());
        recovered = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(1, 2), recovered.GetStatistics());

        await recovered.DeleteAsync(token);
        Assert.Equal(new JournalStorageStatistics(0, 0), recovered.GetStatistics());
        recovered = await create().ReadForWriteAsync();
        Assert.Equal(new JournalStorageStatistics(0, 0), recovered.GetStatistics());
        Assert.True(await recovered.CreateIfNotExistsAsync(cancellationToken: token));
        await recovered.AppendAsync(new ReadOnlySequence<byte>([8, 9, 10]), token);
        Assert.Equal(new JournalStorageStatistics(1, 3), recovered.GetStatistics());
        Assert.Equal(new JournalStorageStatistics(1, 3), (await create().ReadForWriteAsync()).GetStatistics());
    }

    public static async Task ObservedAbsenceFencesCompetingCreation(Func<IJournalStorage> create, string operation)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = create();
        await storage.ReadAsync(new Consumer(), token);

        await (await create().ReadForWriteAsync()).AppendAsync(new ReadOnlySequence<byte>([1]), token);

        await Assert.ThrowsAsync<InconsistentStateException>(() => Mutate(storage, operation).AsTask());
        await Assert.ThrowsAsync<InconsistentStateException>(() => Mutate(storage, operation).AsTask());
        var consumer = new Consumer();
        await create().ReadAsync(consumer, token);
        Assert.Equal([1], consumer.Bytes);
        Assert.True(consumer.Completed);
    }

    public static async Task MetadataPreservesStalePrecondition(Func<IJournalStorage> create, string operation)
    {
        var token = TestContext.Current.CancellationToken;
        var storage = await create().ReadForWriteAsync();
        await storage.AppendAsync(new ReadOnlySequence<byte>([1]), token);
        Assert.Equal(new JournalStorageStatistics(1, 1), storage.GetStatistics());
        await (await create().ReadForWriteAsync()).AppendAsync(new ReadOnlySequence<byte>([2]), token);
        // Volatile instances share live counters; remote providers retain the last successful observation.
        var observedStatistics = storage.GetStatistics();

        Assert.NotNull(await storage.GetMetadataAsync(token));
        Assert.False(await storage.CreateIfNotExistsAsync(cancellationToken: token));
        Assert.NotNull(await storage.UpdateMetadataAsync(
            new Dictionary<string, string> { ["owner"] = "test" }, cancellationToken: token));
        Assert.NotNull(await storage.UpdateMetadataAsync(cancellationToken: token));
        Assert.Equal(observedStatistics, storage.GetStatistics());

        await Assert.ThrowsAsync<InconsistentStateException>(() => Mutate(storage, operation).AsTask());
        Assert.Equal(observedStatistics, storage.GetStatistics());
        var consumer = new Consumer();
        var recovered = create();
        await recovered.ReadAsync(consumer, token);
        Assert.Equal(new JournalStorageStatistics(2, 2), recovered.GetStatistics());
        Assert.Equal([1, 2], consumer.Bytes);
        Assert.True(consumer.Completed);
    }

    private static ValueTask Mutate(IJournalStorage storage, string operation) => operation switch
    {
        "append" => storage.AppendAsync(new ReadOnlySequence<byte>([9]), TestContext.Current.CancellationToken),
        "replace" => storage.ReplaceAsync(new ReadOnlySequence<byte>([9]), TestContext.Current.CancellationToken),
        "delete" => storage.DeleteAsync(TestContext.Current.CancellationToken),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private sealed class Consumer : IJournalStorageConsumer
    {
        public List<byte> Bytes { get; } = [];
        public bool Completed { get; private set; }

        public void Read(JournalBufferReader buffer, IJournalMetadata? metadata)
        {
            Bytes.AddRange(buffer.ToArray());
            buffer.Skip(buffer.Length);
            Completed = buffer.IsCompleted;
        }
    }
}
