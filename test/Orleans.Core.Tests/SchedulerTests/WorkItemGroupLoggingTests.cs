using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans.Configuration;
using Orleans.Runtime.Scheduler;
using UnitTests.TesterInternal;
using Xunit;

namespace UnitTests.SchedulerTests;

[TestCategory("BVT"), TestCategory("Scheduler")]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Runtime")]
public class WorkItemGroupLoggingTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StructuredTaskValuesAreStringsAndQueuedWorkCompletes(bool useTaskState)
    {
        var incomplete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var state = useTaskState ? incomplete.Task : null;
        var task = new Task<int>(_ => 42, state);

        var values = await RunAndCaptureLogs(task, (state ?? (object)task).ToString());

        Assert.False(incomplete.Task.IsCompleted);
#if DEBUG
        var traces = values.Where(value => Equals(value.Value, task.ToString()));
        Assert.Contains(traces, value => value.Template.StartsWith("EnqueueWorkItem ", StringComparison.Ordinal));
        Assert.Contains(traces, value => value.Template.StartsWith("Add to RunQueue ", StringComparison.Ordinal));
        Assert.Contains(traces, value => value.Template.StartsWith("About to execute task ", StringComparison.Ordinal));
#endif
    }

    [Fact]
    public async Task NullTaskStateStringLogsRuntimeTypeName()
    {
        var state = new NullStringTaskState();
        var task = new Task<int>(_ => 42, state);

        await RunAndCaptureLogs(task, state.GetType().ToString());
    }

    [Fact]
    public async Task DisabledWarningsDoNotFormatTaskState()
    {
        var state = new ThrowingTaskState();
        var task = new Task<int>(_ => 42, state);

        await RunAndCaptureLogs(task, expectedWarning: null);

        Assert.Equal(0, state.FormatCount);
    }

    [Theory]
    [InlineData(0, null, true)] // Format the async state in the long-turn warning.
#if DEBUG
    [InlineData(1, "EnqueueWorkItem ", false)]
    [InlineData(2, "Add to RunQueue ", false)]
    [InlineData(2, "About to execute task ", true)] // An already running group skips the run-queue trace.
#endif
    public async Task FormattingFailureDoesNotInterruptQueuedWork(int throwOnTrace, string? expectedTrace, bool queueTogether)
    {
        var task = throwOnTrace == 0 ? new Task<int>(_ => 42, new ThrowingTaskState()) : new ThrowingTask(throwOnTrace);

        var failedType = task.AsyncState?.GetType() ?? task.GetType();
        var failure = $"{failedType} (ToString threw InvalidOperationException)";
        var values = await RunAndCaptureLogs(task, throwOnTrace == 0 ? failure : "custom task", queueTogether);

        if (expectedTrace is not null)
        {
            Assert.Contains(values, value => value.Template.StartsWith(expectedTrace, StringComparison.Ordinal)
                && Equals(value.Value, failure));
        }
    }

    private static async Task<(EventId EventId, string Template, object? Value)[]> RunAndCaptureLogs(
        Task<int> task, string? expectedWarning, bool queueTogether = false)
    {
        // The following turn can still log after its task completes, so keep its logger independent of service disposal.
        var logger = new TaskValueLogger(warningsEnabled: expectedWarning is not null);
        var context = Substitute.For<IGrainContext>();
        context.ActivationServices.GetService(typeof(ILogger<WorkItemGroup>)).Returns(logger);
        var group = SchedulingHelper.CreateWorkItemGroupForTesting(context, NullLoggerFactory.Instance, out var services);
        using var lifetime = (IDisposable)services;
        services.GetRequiredService<IOptions<SchedulingOptions>>().Value.TurnWarningLengthThreshold = TimeSpan.FromMilliseconds(-1);

        var cancellationToken = TestContext.Current.CancellationToken;
        var factory = new TaskFactory(cancellationToken, TaskCreationOptions.RunContinuationsAsynchronously,
            TaskContinuationOptions.None, group.TaskScheduler);
        var queueTurns = () =>
        {
            group.QueueTask(task);
            return factory.StartNew(logger.TaskValues.ToArray);
        };

        // Queue both tasks in one turn so the follower is pending at task start and during the long-turn warning.
        // Queue directly for synchronous trace failures so the group transitions from idle to runnable.
        const string SetupTurn = "setup";
        var followingTurn = queueTogether
            ? factory.StartNew(_ => queueTurns(), SetupTurn).Unwrap()
            : queueTurns();
        var values = await followingTurn.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);

        Assert.True(task.IsCompletedSuccessfully, task.Status.ToString());
        Assert.Equal(42, await task);
        Assert.All(values, value => Assert.IsType<string>(value.Value));
        var warnings = values.Where(value => value.EventId.Id == (int)ErrorCode.SchedulerTurnTooLong3);
        if (expectedWarning is null || Debugger.IsAttached)
        {
            Assert.Empty(warnings);
        }
        else if (queueTogether)
        {
            Assert.Equal([SetupTurn, expectedWarning], warnings.Select(value => value.Value));
        }
        else
        {
            Assert.Equal(expectedWarning, Assert.Single(warnings).Value);
        }

        return values;
    }

    private sealed class NullStringTaskState
    {
        public override string? ToString() => null;
    }

    private sealed class ThrowingTask(int throwOnCall) : Task<int>(() => 42)
    {
        private int _calls;

        public override string ToString() => ++_calls == throwOnCall
            ? throw new InvalidOperationException()
            : "custom task";
    }

    private sealed class ThrowingTaskState
    {
        public int FormatCount;

        public override string ToString()
        {
            Interlocked.Increment(ref FormatCount);
            throw new InvalidOperationException();
        }
    }

    private sealed class TaskValueLogger(bool warningsEnabled) : ILogger<WorkItemGroup>
    {
        public ConcurrentQueue<(EventId EventId, string Template, object? Value)> TaskValues { get; } = new();

        public bool IsEnabled(LogLevel logLevel) => logLevel != LogLevel.Warning || warningsEnabled;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (state is not IEnumerable<KeyValuePair<string, object?>> properties)
            {
                return;
            }

            var values = properties.ToArray();
            var template = values.First(value => value.Key == "{OriginalFormat}").Value as string ?? "";
            foreach (var value in values)
            {
                if (value.Key == "Task")
                {
                    TaskValues.Enqueue((eventId, template, value.Value));
                }
            }
        }
    }
}
