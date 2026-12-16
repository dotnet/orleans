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
    public async Task DisabledWarningsDoNotFormatTaskState()
    {
        var state = new ThrowingTaskState();
        var task = new Task<int>(_ => 42, state);

        await RunAndCaptureLogs(task, expectedWarning: null);

        Assert.Equal(0, state.FormatCount);
    }

    [Theory]
    [InlineData(0)] // Format the async state in the long-turn warning.
#if DEBUG
    [InlineData(1)] // Enqueue
    [InlineData(2)] // Add to run queue
    [InlineData(3)] // Start execution
#endif
    public async Task FormattingFailureDoesNotInterruptQueuedWork(int throwOnTrace)
    {
        var task = throwOnTrace == 0 ? new Task<int>(_ => 42, new ThrowingTaskState()) : new ThrowingTask(throwOnTrace);

        var failedType = task.AsyncState?.GetType() ?? task.GetType();
        var failure = $"{failedType} (ToString threw InvalidOperationException)";
        var values = await RunAndCaptureLogs(task, throwOnTrace == 0 ? failure : "custom task");

        if (throwOnTrace != 0)
        {
            Assert.Contains(values, value => Equals(value.Value, failure));
        }
    }

    private static async Task<(EventId EventId, string Template, object? Value)[]> RunAndCaptureLogs(Task<int> task, string? expectedWarning)
    {
        // The following turn can still log after its task completes, so keep its logger independent of service disposal.
        var logger = new TaskValueLogger(warningsEnabled: expectedWarning is not null);
        var context = Substitute.For<IGrainContext>();
        context.ActivationServices.GetService(typeof(ILogger<WorkItemGroup>)).Returns(logger);
        var group = SchedulingHelper.CreateWorkItemGroupForTesting(context, NullLoggerFactory.Instance, out var services);
        using var lifetime = (IDisposable)services;
        services.GetRequiredService<IOptions<SchedulingOptions>>().Value.TurnWarningLengthThreshold = TimeSpan.FromMilliseconds(-1);

        group.QueueTask(task);
        var followingTurn = Task.Factory.StartNew(logger.TaskValues.ToArray, TestContext.Current.CancellationToken,
            TaskCreationOptions.RunContinuationsAsynchronously, group.TaskScheduler);
        var values = await followingTurn.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(task.IsCompletedSuccessfully, task.Status.ToString());
        Assert.Equal(42, await task);
        Assert.All(values, value => Assert.IsType<string>(value.Value));
        var warnings = values.Where(value => value.EventId.Id == (int)ErrorCode.SchedulerTurnTooLong3);
        if (expectedWarning is null || Debugger.IsAttached)
        {
            Assert.Empty(warnings);
        }
        else
        {
            Assert.Equal(expectedWarning, Assert.Single(warnings).Value);
        }

        return values;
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
