using System.Runtime.CompilerServices;

namespace Orleans.Durable.Messaging.Tests.Support;

internal static class InboxTestAccess
{
    /// <summary>The dead-letter reason which recovery records for a message whose charged attempts exhaust its retry window.</summary>
    public const string InterruptedAttemptReason = "The activation stopped without recording the outcome of an attempt.";

    public static IEnumerable<InboxMessage> Messages(this Inbox inbox) => inbox.MessageState.Values.Select(static entry => entry.Message);

    public static int Count(this IOutbox outbox) => outbox switch
    {
        Outbox value => value.Count,
        JournaledTestOutbox value => value.Count,
        _ => throw new NotSupportedException(outbox.GetType().FullName)
    };

    public static IEnumerable<OutboxMessage> Messages(this IOutbox outbox) => outbox switch
    {
        Outbox value => value.MessageState.Values.Where(static entry => entry.Message is not null).Select(static entry => entry.Message!.Value),
        JournaledTestOutbox value => value.Messages,
        _ => throw new NotSupportedException(outbox.GetType().FullName)
    };

    public static int GetProcessedCount(Inbox inbox) => GetProcessed(inbox).Count;

    public static HashSet<MessageId> GetProcessedKeys(Inbox inbox) => [.. GetProcessed(inbox).Keys];

    public static void AddProcessed(Inbox inbox, MessageId messageId, DateTimeOffset sentAt) =>
        GetProcessed(inbox).Add(messageId, new() { MessageId = messageId, SentAt = sentAt });

    public static IReadOnlyDictionary<MessageId, InboxEntry> GetPendingMessages(Inbox inbox) => inbox.MessageState;

    public static DateTimeOffset GetProcessedSentAt(Inbox inbox, MessageId messageId) =>
        GetProcessed(inbox)[messageId].SentAt;

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_admissionFloor")]
    public static extern ref DateTimeOffset AdmissionFloor(Inbox inbox);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_durableAdmissionFloor")]
    public static extern ref DateTimeOffset DurableAdmissionFloor(Inbox inbox);

    public static InboxMessageState GetMessageState(Inbox inbox, MessageId messageId) =>
        inbox.MessageState[messageId].State;

    public static void StageAcceptance(Inbox inbox, InboxMessage message) =>
        Emit(inbox, new InboxCommand.Accept(message));

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "Emit")]
    public static extern void Emit(Inbox inbox, InboxCommand command);

    public static string? WakeupJobId(MessagingPump pump) => pump.NextWakeupJobId;

    public static string[] KnownWakeupIds(MessagingPump pump) => pump.KnownWakeupIds;

    public static bool IsWakeupRunning(MessagingPump pump, string jobId) => GetRunningJobs(pump).Contains(jobId);

    /// <summary>Gets the wake-up schedule which the pump started and which it may reuse.</summary>
    public static Task? Scheduling(MessagingPump pump) => GetScheduling(pump);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_scheduling")]
    private static extern ref Task<Orleans.Durable.Jobs.DurableJob>? GetScheduling(MessagingPump pump);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_messages")]
    private static extern ref Dictionary<MessageId, InboxEntry> GetMessages(Inbox inbox);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_processed")]
    private static extern ref Dictionary<MessageId, InboxProcessedEntry> GetProcessed(Inbox inbox);

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_runningJobs")]
    private static extern ref HashSet<string> GetRunningJobs(MessagingPump pump);
}
