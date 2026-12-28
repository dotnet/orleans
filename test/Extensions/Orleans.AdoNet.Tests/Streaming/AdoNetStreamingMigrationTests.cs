using System.Security.Cryptography;
using System.Text;
using MySql.Data.MySqlClient;
using Orleans.Streaming.AdoNet;
using Orleans.Tests.SqlUtils;
using UnitTests.General;
using RelationalOrleansQueries = Orleans.Streaming.AdoNet.Storage.RelationalOrleansQueries;

namespace Tester.AdoNet.Streaming;

/// <summary>
/// Verifies that the streaming setup script creates and upgrades databases while preserving queued data.
/// </summary>
[TestSuite("Functional")]
[TestArea("Streaming")]
public sealed class AdoNetStreamingMigrationTests
{
    private const string ServiceId = "migration-service";
    private const string ProviderId = "migration-provider";
    private const string QueueId = "migration-queue";
    private const int RemovalTimeout = 600;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [TestProvider("MySql")]
    public async Task MySql_Setup_CreatesAndUpgradesStreamProcedures(bool upgrade)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (database, queries) = await CreateMigratedDatabaseAsync(upgrade, cancellationToken);

        var confirmed = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [1], 600);
        var released = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [2], 600);
        var failed = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [3], 600);

        // A negative expiry places the message already past due, because eviction compares against whole seconds.
        var expired = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [4], -1);

        // Eviction is due on every dequeue, so each dequeue also runs EvictStreamMessages and EvictStreamDeadLetters.
        var dequeued = await GetMessagesAsync(queries);
        var releasedAcks = await queries.ReleaseStreamMessagesAsync(ServiceId, ProviderId, QueueId, [new(released.MessageId, 1)]);
        var redelivered = Assert.Single(await GetMessagesAsync(queries));
        var confirmedAcks = await queries.ConfirmStreamMessagesAsync(ServiceId, ProviderId, QueueId, [new(confirmed.MessageId, 1), new(released.MessageId, 2)]);
        await queries.FailStreamMessageAsync(ServiceId, ProviderId, QueueId, failed.MessageId, 1, -1);
        var deadLetters = await ReadDeadLettersAsync(database, QueueId);
        Assert.Empty(await GetMessagesAsync(queries));

        Assert.Equal([confirmed.MessageId, released.MessageId, failed.MessageId], dequeued.Select(static message => message.MessageId));
        Assert.Equal([released.MessageId], releasedAcks.Select(static ack => ack.MessageId));
        Assert.Equal(released.MessageId, redelivered.MessageId);
        Assert.Equal(2, redelivered.Dequeued);
        Assert.Equal([confirmed.MessageId, released.MessageId], confirmedAcks.Select(static ack => ack.MessageId).Order());
        Assert.Equal([failed.MessageId, expired.MessageId], deadLetters.Select(static message => message.MessageId));
        var evicted = Assert.Single(await ReadDeadLettersAsync(database, QueueId));
        Assert.Equal(expired.MessageId, evicted.MessageId);
        Assert.Equal(TimeSpan.FromSeconds(RemovalTimeout), evicted.RemoveOn - evicted.DeadOn);
        Assert.Empty(await database.Storage.ReadAsync<AdoNetStreamMessage>("SELECT * FROM OrleansStreamMessage", cancellationToken));
    }

    /// <summary>
    /// Dequeues evict messages which exhausted their attempts and move at most one eviction batch per run.
    /// </summary>
    /// <remarks>
    /// The maximum attempts and eviction batch size differ so that passing either in the other's position fails.
    /// </remarks>
    [Fact]
    [TestProvider("MySql")]
    public async Task MySql_Setup_EvictsByRetryLimitAndBatchSize()
    {
        const int maxAttempts = 2;
        const int evictionBatchSize = 3;
        const string retryQueueId = "retry-queue";
        const string batchQueueId = "batch-queue";
        var cancellationToken = TestContext.Current.CancellationToken;
        var (database, queries) = await CreateMigratedDatabaseAsync(upgrade: true, cancellationToken);

        // A negative visibility timeout makes each attempt visible again immediately.
        Task<IList<AdoNetStreamMessage>> DequeueAsync(string queueId) =>
            queries.GetStreamMessagesAsync(ServiceId, ProviderId, queueId, 10, maxAttempts, -2, RemovalTimeout, 0, evictionBatchSize);

        var exhausted = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, retryQueueId, [1], 600);
        var attempts = new List<int>();
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            attempts.Add(Assert.Single(await DequeueAsync(retryQueueId)).Dequeued);
        }

        Assert.Empty(await DequeueAsync(retryQueueId));

        // The first dequeue creates the eviction schedule, so the next dequeue runs exactly one eviction batch.
        Assert.Empty(await DequeueAsync(batchQueueId));
        for (var i = 0; i < evictionBatchSize + 2; i++)
        {
            await queries.QueueStreamMessageAsync(ServiceId, ProviderId, batchQueueId, [(byte)i], -2);
        }

        Assert.Empty(await DequeueAsync(batchQueueId));

        Assert.Equal([1, 2], attempts);
        var retryDeadLetter = Assert.Single(await ReadDeadLettersAsync(database, retryQueueId));
        Assert.Equal(exhausted.MessageId, retryDeadLetter.MessageId);
        Assert.Equal(maxAttempts, retryDeadLetter.Dequeued);
        Assert.Equal(evictionBatchSize, (await ReadDeadLettersAsync(database, batchQueueId)).Count);
        Assert.Equal(2, (await database.Storage.ReadAsync<AdoNetStreamMessage>("SELECT * FROM OrleansStreamMessage", cancellationToken)).Count());
    }

    [Fact]
    [TestProvider("MySql")]
    public async Task MySql_DequeueAndEviction_SkipLockedMessagesUntilReleased()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (database, queries) = await CreateMigratedDatabaseAsync(upgrade: true, cancellationToken);
        // Initialize the schedule so the competing receiver advances it even with changed-row counts.
        Assert.Empty(await GetMessagesAsync(queries));
        var locked = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [1], 600);
        var lockedExpired = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [2], -2);
        var available = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [3], 600);
        var expired = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [4], -2);

        // Lock by the full primary key so the later eligible rows remain available to the competing receiver.
        await using var connection = new MySqlConnection(database.CurrentConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            SELECT MessageId FROM OrleansStreamMessage
            WHERE ServiceId = @service AND ProviderId = @provider AND QueueId = @queue AND MessageId = @id
            FOR UPDATE
            """;
        command.Parameters.AddWithValue("@service", ServiceId);
        command.Parameters.AddWithValue("@provider", ProviderId);
        command.Parameters.AddWithValue("@queue", QueueId);
        var id = command.Parameters.Add("@id", MySqlDbType.Int64);
        foreach (var messageId in new[] { locked.MessageId, lockedExpired.MessageId })
        {
            id.Value = messageId;
            Assert.Equal(messageId, await command.ExecuteScalarAsync(cancellationToken));
        }

        var first = Assert.Single(await GetMessagesAsync(queries));
        Assert.Equal(available.MessageId, first.MessageId);
        Assert.Equal(1, first.Dequeued);
        Assert.Equal(expired.MessageId, Assert.Single(await ReadDeadLettersAsync(database, QueueId)).MessageId);

        await transaction.RollbackAsync(cancellationToken);
        var second = Assert.Single(await GetMessagesAsync(queries));
        Assert.Equal(locked.MessageId, second.MessageId);
        Assert.Equal(1, second.Dequeued);
        Assert.Equal([lockedExpired.MessageId, expired.MessageId], (await ReadDeadLettersAsync(database, QueueId)).Select(m => m.MessageId));
    }

    [Fact]
    [TestProvider("MySql")]
    public async Task MySql_FailedEviction_RollsBackAndLeavesSessionReusable()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        var (database, queries) = await CreateMigratedDatabaseAsync(upgrade: true, cancellationToken);
        var expired = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, QueueId, [1], -2);

        // Keep the physical session across calls, as happens when a pool reuses it without resetting it.
        await using var connection = new MySqlConnection(database.CurrentConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            CREATE TRIGGER InterruptEviction BEFORE DELETE ON OrleansStreamMessage
            FOR EACH ROW SIGNAL SQLSTATE '45000' SET MESSAGE_TEXT = 'Interrupted eviction'
            """;
        await command.ExecuteNonQueryAsync(cancellationToken);

        const string evict = "CALL EvictStreamMessages(@service, @provider, @queue, 10, 5, 600)";
        command.Parameters.AddWithValue("@service", ServiceId);
        command.Parameters.AddWithValue("@provider", ProviderId);
        command.Parameters.AddWithValue("@queue", QueueId);
        command.CommandText = evict;
        var error = await Assert.ThrowsAsync<MySqlException>(() => command.ExecuteNonQueryAsync(cancellationToken));
        Assert.Equal(1644, error.Number);

        // Inspect the same session before any DDL can implicitly commit a partially copied batch.
        command.CommandText = "SELECT COUNT(*) FROM OrleansStreamDeadLetter";
        Assert.Equal(0L, await command.ExecuteScalarAsync(cancellationToken));
        command.CommandText = "DROP TRIGGER InterruptEviction";
        await command.ExecuteNonQueryAsync(cancellationToken);
        // Dequeue can inherit the failed eviction's session before the next scheduled eviction.
        command.CommandText = "CALL GetStreamMessages(@service, @provider, @queue, 10, 5, 600, 600, 3600, 10)";
        Assert.Null(await command.ExecuteScalarAsync(cancellationToken));
        command.CommandText = evict;
        await command.ExecuteNonQueryAsync(cancellationToken);
        Assert.Equal(expired.MessageId, Assert.Single(await ReadDeadLettersAsync(database, QueueId)).MessageId);
        Assert.Empty(await database.Storage.ReadAsync<AdoNetStreamMessage>("SELECT * FROM OrleansStreamMessage", cancellationToken));
    }

    // src/AdoNet/Orleans.Streaming.AdoNet/MySQL-Streaming.sql from 845672b8d84813859aa54245efd0eebb8f0233e2,
    // frozen before MySQL 8.4 support. The hash normalizes checkout line endings.
    private static async Task<(RelationalStorageForTesting Database, RelationalOrleansQueries Queries)> CreateMigratedDatabaseAsync(bool upgrade, CancellationToken cancellationToken)
    {
        var fixturePath = Path.Combine(AppContext.BaseDirectory, "StreamingUpgradeFixtures", "MySQL-Streaming.sql");
        var original = await File.ReadAllTextAsync(fixturePath, cancellationToken);
        Assert.Equal(
            "B349B59063190EC34AF69702EF32FFC76BF1FF396690572469B894D3F56A49A2",
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(original.Replace("\r\n", "\n")))));

        var mainPath = Path.Combine(AppContext.BaseDirectory, "MySQL-Main.sql");
        var script = await File.ReadAllTextAsync(mainPath, cancellationToken)
            + await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "MySQL-Streaming.sql"), cancellationToken);
        var database = await RelationalStorageForTesting.SetupInstance(
            AdoNetInvariants.InvariantNameMySql,
            $"StreamingMigration_{Guid.NewGuid():N}",
            cancellationToken: cancellationToken,
            setupSqlScriptFileNames: upgrade ? [mainPath, fixturePath] : []);
        if (!upgrade)
        {
            await MySqlStorageForTesting.ExecuteClientScriptAsync(database.CurrentConnectionString, script, cancellationToken);
        }

        // Seed all persistent tables without invoking the legacy batch procedures rejected by MySQL 8.4.
        await database.Storage.ExecuteAsync(
            """
            UPDATE OrleansStreamMessageSequence SET MessageId = 42;
            INSERT INTO OrleansStreamMessage
                (ServiceId, ProviderId, QueueId, MessageId, Dequeued, VisibleOn, ExpiresOn, CreatedOn, ModifiedOn, Payload)
            VALUES ('preserved-service', 'preserved-provider', 'preserved-queue', 41, 2,
                '2030-01-02 03:04:05', '2030-01-03 03:04:05', '2030-01-01 03:04:05', '2030-01-02 03:04:05', X'0102');
            INSERT INTO OrleansStreamDeadLetter
                (ServiceId, ProviderId, QueueId, MessageId, Dequeued, VisibleOn, ExpiresOn, CreatedOn, ModifiedOn, DeadOn, RemoveOn, Payload)
            VALUES ('preserved-service', 'preserved-provider', 'preserved-queue', 42, 3,
                '2030-01-02 03:04:05', '2030-01-03 03:04:05', '2030-01-01 03:04:05', '2030-01-02 03:04:05',
                '2030-01-04 03:04:05', '2030-01-05 03:04:05', X'0304');
            INSERT INTO OrleansStreamControl (ServiceId, ProviderId, QueueId, EvictOn)
            VALUES ('preserved-service', 'preserved-provider', 'preserved-queue', '2030-01-06 03:04:05');
            """,
            cancellationToken);
        var before = await ReadPreservedDataAsync();
        Assert.Equal(4, before.Length);

        await MySqlStorageForTesting.ExecuteClientScriptAsync(database.CurrentConnectionString, script, cancellationToken);
        Assert.Equal(before, await ReadPreservedDataAsync());
        await MySqlStorageForTesting.ExecuteClientScriptAsync(database.CurrentConnectionString, script, cancellationToken);
        Assert.Equal(before, await ReadPreservedDataAsync());

        // The sequence continues after both the queued message and dead letter across repeated upgrades.
        var queries = await RelationalOrleansQueries.CreateInstance(AdoNetInvariants.InvariantNameMySql, database.CurrentConnectionString);
        var next = await queries.QueueStreamMessageAsync(ServiceId, ProviderId, "sequence-check", [5], 600);
        Assert.Equal(43, next.MessageId);
        await database.Storage.ExecuteAsync("DELETE FROM OrleansStreamMessage; DELETE FROM OrleansStreamDeadLetter;", cancellationToken);
        return (database, queries);

        async Task<string[]> ReadPreservedDataAsync() =>
            (await database.Storage.ReadAsync(
                """
                SELECT CONCAT_WS('|', ServiceId, ProviderId, QueueId, MessageId, Dequeued, VisibleOn, ExpiresOn,
                    CreatedOn, ModifiedOn, HEX(Payload)) AS Value
                FROM OrleansStreamMessage
                UNION ALL
                SELECT CONCAT_WS('|', ServiceId, ProviderId, QueueId, MessageId, Dequeued, VisibleOn, ExpiresOn,
                    CreatedOn, ModifiedOn, DeadOn, RemoveOn, HEX(Payload))
                FROM OrleansStreamDeadLetter
                UNION ALL
                SELECT CONCAT_WS('|', ServiceId, ProviderId, QueueId, EvictOn) FROM OrleansStreamControl
                UNION ALL
                SELECT CAST(MessageId AS CHAR) FROM OrleansStreamMessageSequence
                ORDER BY Value
                """,
                record => record.GetString(0), null, cancellationToken)).ToArray();
    }

    private static Task<IList<AdoNetStreamMessage>> GetMessagesAsync(RelationalOrleansQueries queries) =>
        queries.GetStreamMessagesAsync(ServiceId, ProviderId, QueueId, 10, 5, 600, RemovalTimeout, 0, 10);

    private static async Task<List<AdoNetStreamDeadLetter>> ReadDeadLettersAsync(RelationalStorageForTesting database, string queueId) =>
        (await database.Storage.ReadAsync<AdoNetStreamDeadLetter>("SELECT * FROM OrleansStreamDeadLetter", TestContext.Current.CancellationToken))
            .Where(message => message.QueueId == queueId)
            .OrderBy(static message => message.MessageId)
            .ToList();
}
