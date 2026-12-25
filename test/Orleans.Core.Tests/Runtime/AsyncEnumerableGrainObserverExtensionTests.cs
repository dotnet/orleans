using System.Runtime.CompilerServices;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Orleans.Configuration;
using Xunit;
using static Orleans.InvokableObjectManager;

namespace UnitTests.Runtime;

[TestSuite("BVT")]
[TestCategory("BVT")]
[TestProvider("None")]
[TestArea("Runtime")]
public class AsyncEnumerableGrainObserverExtensionTests
{
    private static AsyncEnumerableGrainObserverExtension CreateExtension()
    {
        var context = Substitute.For<IGrainContext>();
        var timeProvider = TimeProvider.System;
        var messagingOptions = Options.Create(new SiloMessagingOptions { ResponseTimeout = TimeSpan.FromSeconds(30) });
        var logger = NullLogger<AsyncEnumerableGrainObserverExtension>.Instance;

        return new AsyncEnumerableGrainObserverExtension(context, timeProvider, messagingOptions, logger);
    }

    private static TestAsyncEnumerableRequest<int> CreateRequest(params int[] values) =>
        new(() => IterateAsync(values));

    private static TestAsyncEnumerableRequest<int> CreateGateableRequest(
        TaskCompletionSource started, TaskCompletionSource finallyStarted, TaskCompletionSource release) =>
        new(() => GatedIterateAsync(started, finallyStarted, release), maxBatchSize: 2);

    private static async IAsyncEnumerable<int> IterateAsync(IEnumerable<int> values)
    {
        foreach (var val in values)
        {
            yield return val;
            await Task.Yield();
        }
    }

    // Iterates one value then parks on cancellation. The producer observes the [EnumeratorCancellation] token
    // so teardown can reach the finally block by cancelling ClientTokenSource. finallyStarted signals that the
    // producer is inside finally (i.e. teardown is blocked waiting for it), and release unblocks teardown.
    private static async IAsyncEnumerable<int> GatedIterateAsync(
        TaskCompletionSource started,
        TaskCompletionSource finallyStarted,
        TaskCompletionSource release,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        try
        {
            yield return 1;
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        finally
        {
            finallyStarted.TrySetResult();
            await release.Task;
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task StartEnumeration_InvalidBatchSize_Throws(int maxBatchSize)
    {
        await using var extension = CreateExtension();
        var request = CreateRequest(1, 2);
        request.MaxBatchSize = maxBatchSize;

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(async () =>
            await extension.StartEnumeration(Guid.NewGuid(), request, CancellationToken.None));
    }

    [Fact]
    public async Task StartEnumeration_DuplicateId_Throws()
    {
        await using var extension = CreateExtension();
        var requestId = Guid.NewGuid();

        await extension.StartEnumeration(requestId, CreateRequest(1), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await extension.StartEnumeration(requestId, CreateRequest(2), CancellationToken.None));
    }

    [Fact]
    public async Task MoveNext_UnknownId_ReturnsMissingEnumerator()
    {
        await using var extension = CreateExtension();
        var result = await extension.MoveNext<int>(Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(EnumerationResult.MissingEnumeratorError, result.Status);
    }

    [Fact]
    public async Task MoveNext_WrongType_ThrowsAndKeepsEnumerator()
    {
        await using var extension = CreateExtension();
        var requestId = Guid.NewGuid();

        // We start as int, but then pull as string.
        await extension.StartEnumeration(requestId, CreateRequest(1, 2), CancellationToken.None);

        await Assert.ThrowsAsync<InvalidCastException>(async () =>
            await extension.MoveNext<string>(requestId, CancellationToken.None));

        // A pull with the right element type continues the same enumeration.
        var result = await extension.MoveNext<int>(requestId, CancellationToken.None);
        Assert.Equal(EnumerationResult.Element, result.Status);
        Assert.Equal(2, result.Value);
    }

    [Fact]
    public async Task StartEnumeration_SynchronousThrowAfterBufferedElement_DeliversPrefixBeforeError()
    {
        await using var extension = CreateExtension();
        var requestId = Guid.NewGuid();
        var expectedError = new InvalidOperationException("boom");
        var enumerator = new SynchronousThrowAfterFirstEnumerator(expectedError);
        var request = new TestAsyncEnumerableRequest<int>(() => enumerator, maxBatchSize: 10);

        var first = await extension.StartEnumeration(requestId, request, CancellationToken.None);
        Assert.Equal(EnumerationResult.Element, first.Status);
        Assert.Equal(1, first.Value);

        var second = await extension.MoveNext<int>(requestId, CancellationToken.None);
        Assert.Equal(EnumerationResult.Error, second.Status);
        Assert.Same(expectedError, second.Value);
    }

    private sealed class SynchronousThrowAfterFirstEnumerator(Exception error) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private int _step;

        public int Current => 1;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default) => this;

        public ValueTask<bool> MoveNextAsync()
        {
            if (_step++ == 0)
            {
                return ValueTask.FromResult(true);
            }

            throw error;
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task StartEnumeration_AfterDispose_Throws()
    {
        await using var extension = CreateExtension();

        await extension.DisposeAsync();

        await Assert.ThrowsAsync<ObserverNotReachableException>(async () =>
            await extension.StartEnumeration(Guid.NewGuid(), CreateRequest(1), CancellationToken.None));
    }

    [Fact]
    public async Task MoveNext_ConcurrentCalls_SerializeEnumerator()
    {
        var timeProvider = new TrackingTimeProvider();
        await using var extension = CreateExtension(timeProvider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enumerator = new TrackingAsyncEnumerator(started, release);
        var requestId = Guid.NewGuid();
        var request = new TestAsyncEnumerableRequest<int>(() => enumerator);

        var first = await extension.StartEnumeration(requestId, request, CancellationToken.None);
        Assert.Equal((EnumerationResult.Element, 1), (first.Status, first.Value));

        try
        {
            var second = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await timeProvider.LongPollTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Second call holds the per-enumerator gate in its long-poll; third must queue on the gate.
            var third = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            Assert.False(third.IsCompleted);

            release.TrySetResult(true);

            var secondResult = await second.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var thirdResult = await third.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal((EnumerationResult.Element, 2), (secondResult.Status, secondResult.Value));
            Assert.Equal((EnumerationResult.Element, 3), (thirdResult.Status, thirdResult.Value));
            Assert.Equal(1, enumerator.MaxConcurrentOperations);
            Assert.Equal(3, enumerator.MoveNextCallCount);
        }
        finally
        {
            release.TrySetResult(false);
        }
    }

    [Fact]
    public async Task MoveNext_ConcurrentWaiterBehindCompletingCall_DoesNotAdvanceCompletedEnumerator()
    {
        var timeProvider = new TrackingTimeProvider();
        await using var extension = CreateExtension(timeProvider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var enumerator = new TrackingAsyncEnumerator(started, release);
        var requestId = Guid.NewGuid();
        var request = new TestAsyncEnumerableRequest<int>(() => enumerator);

        var first = await extension.StartEnumeration(requestId, request, CancellationToken.None);
        Assert.Equal((EnumerationResult.Element, 1), (first.Status, first.Value));

        try
        {
            var completing = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await timeProvider.LongPollTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Queue a second MoveNext while the first holds the gate and will terminate the enumerator.
            var waiter = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            Assert.False(waiter.IsCompleted);

            release.TrySetResult(false);

            var completingResult = await completing.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var waiterResult = await waiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(EnumerationResult.Completed, completingResult.Status);
            Assert.Equal(EnumerationResult.MissingEnumeratorError, waiterResult.Status);
            Assert.Equal(1, enumerator.MaxConcurrentOperations);
            Assert.Equal(2, enumerator.MoveNextCallCount);
        }
        finally
        {
            release.TrySetResult(false);
        }
    }

    [Fact]
    public async Task MoveNext_StaleWaiterAfterRequestIdReuse_ReturnsMissingEnumeratorWithoutAdvancingReplacement()
    {
        var timeProvider = new TrackingTimeProvider();
        await using var extension = CreateExtension(timeProvider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstEnumerator = new TrackingAsyncEnumerator(started, release, cancelable: true);
        var requestId = Guid.NewGuid();
        var firstRequest = new TestAsyncEnumerableRequest<int>(() => firstEnumerator);

        var first = await extension.StartEnumeration(requestId, firstRequest, CancellationToken.None);
        Assert.Equal((EnumerationResult.Element, 1), (first.Status, first.Value));

        try
        {
            var activeMoveNext = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await timeProvider.LongPollTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Queue a stale waiter against the first enumerator while the active pull holds its gate.
            var staleWaiter = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            Assert.False(staleWaiter.IsCompleted);

            // Dispose the first enumerator completely so the request ID can be reused.
            await extension.DisposeAsync(requestId, CancellationToken.None).AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            // Immediately reuse the same request ID for a replacement enumerator.
            var replacementEnumerator = new TrackingAsyncEnumerator(
                new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously),
                new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously),
                synchronousValues: [10, 20]);
            var replacementRequest = new TestAsyncEnumerableRequest<int>(() => replacementEnumerator);
            var replacementStart = await extension.StartEnumeration(requestId, replacementRequest, CancellationToken.None);
            Assert.Equal((EnumerationResult.Element, 10), (replacementStart.Status, replacementStart.Value));

            var activeResult = await activeMoveNext.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var staleResult = await staleWaiter.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(EnumerationResult.MissingEnumeratorError, activeResult.Status);
            Assert.Equal(EnumerationResult.MissingEnumeratorError, staleResult.Status);

            // The stale waiter must not have advanced the replacement enumerator.
            Assert.Equal(1, replacementEnumerator.MoveNextCallCount);
            var replacementNext = await extension.MoveNext<int>(requestId, CancellationToken.None);
            Assert.Equal((EnumerationResult.Element, 20), (replacementNext.Status, replacementNext.Value));
            Assert.Equal(2, replacementEnumerator.MoveNextCallCount);
            Assert.Equal(1, firstEnumerator.MaxConcurrentOperations);
            Assert.Equal(1, replacementEnumerator.MaxConcurrentOperations);
        }
        finally
        {
            release.TrySetResult(false);
        }
    }

    [Fact]
    public async Task MoveNext_AfterExtensionDisposalStarts_ReturnsMissingEnumerator()
    {
        await using var extension = CreateExtension();
        var requestId = Guid.NewGuid();
        await extension.StartEnumeration(requestId, CreateRequest(1, 2), CancellationToken.None);

        var disposal = extension.DisposeAsync();
        var result = await extension.MoveNext<int>(requestId, CancellationToken.None);

        Assert.Equal(EnumerationResult.MissingEnumeratorError, result.Status);
        await disposal;
    }

    private sealed class TrackingAsyncEnumerator(
        TaskCompletionSource secondCallStarted,
        TaskCompletionSource<bool> releaseSecondCall,
        bool cancelable = false,
        int[]? synchronousValues = null) : IAsyncEnumerable<int>, IAsyncEnumerator<int>
    {
        private int _activeOperations;
        private int _maxConcurrentOperations;
        private int _moveNextCallCount;
        private int _current;
        private CancellationToken _cancellationToken;

        public int MaxConcurrentOperations => Volatile.Read(ref _maxConcurrentOperations);
        public int MoveNextCallCount => Volatile.Read(ref _moveNextCallCount);
        public int Current => _current;

        public IAsyncEnumerator<int> GetAsyncEnumerator(CancellationToken cancellationToken = default)
        {
            _cancellationToken = cancellationToken;
            return this;
        }

        public ValueTask<bool> MoveNextAsync()
        {
            var active = Interlocked.Increment(ref _activeOperations);
            UpdateMax(active);
            var call = Interlocked.Increment(ref _moveNextCallCount);

            if (synchronousValues is not null)
            {
                try
                {
                    if (call <= synchronousValues.Length)
                    {
                        _current = synchronousValues[call - 1];
                        return ValueTask.FromResult(true);
                    }

                    return ValueTask.FromResult(false);
                }
                finally
                {
                    Interlocked.Decrement(ref _activeOperations);
                }
            }

            if (call == 1)
            {
                _current = 1;
                Interlocked.Decrement(ref _activeOperations);
                return ValueTask.FromResult(true);
            }

            if (call == 2)
            {
                return WaitForSecondAsync();
            }

            if (call == 3)
            {
                _current = 3;
                Interlocked.Decrement(ref _activeOperations);
                return ValueTask.FromResult(true);
            }

            Interlocked.Decrement(ref _activeOperations);
            return ValueTask.FromResult(false);
        }

        private async ValueTask<bool> WaitForSecondAsync()
        {
            try
            {
                secondCallStarted.TrySetResult();
                var hasValue = cancelable
                    ? await releaseSecondCall.Task.WaitAsync(_cancellationToken).ConfigureAwait(false)
                    : await releaseSecondCall.Task.ConfigureAwait(false);
                if (hasValue)
                {
                    _current = 2;
                }

                return hasValue;
            }
            finally
            {
                Interlocked.Decrement(ref _activeOperations);
            }
        }

        public ValueTask DisposeAsync()
        {
            var active = Interlocked.Increment(ref _activeOperations);
            UpdateMax(active);
            Interlocked.Decrement(ref _activeOperations);
            return ValueTask.CompletedTask;
        }

        private void UpdateMax(int active)
        {
            int currentMax;
            while (active > (currentMax = Volatile.Read(ref _maxConcurrentOperations)))
            {
                if (Interlocked.CompareExchange(ref _maxConcurrentOperations, active, currentMax) == currentMax)
                {
                    break;
                }
            }
        }
    }

    [Fact]
    public async Task DisposeAsync_JoinsProducerTeardown()
    {
        await using var extension = CreateExtension();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finallyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = Guid.NewGuid();

        Task disposeTask;
        try
        {
            await extension.StartEnumeration(requestId, CreateGateableRequest(started, finallyStarted, release), CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            disposeTask = extension.DisposeAsync(requestId, CancellationToken.None).AsTask();
            await finallyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(disposeTask.IsCompleted, "DisposeAsync must not complete before producer teardown finishes.");
        }
        finally
        {
            release.TrySetResult();
        }

        await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    [Fact]
    public async Task DisposeAsync_ProducerIgnoresCancellation_WaitsForProducerAndCleanup()
    {
        var responseTimeout = TimeSpan.FromMilliseconds(100);
        var extension = new AsyncEnumerableGrainObserverExtension(
            Substitute.For<IGrainContext>(),
            TimeProvider.System,
            Options.Create(new SiloMessagingOptions { ResponseTimeout = responseTimeout }),
            NullLogger<AsyncEnumerableGrainObserverExtension>.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var canceled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseProducer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tokenUsed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var request = new TestAsyncEnumerableRequest<int>(
            () => IgnoreCancellationSequence(started, canceled, releaseProducer, tokenUsed, cleanupStarted, releaseCleanup),
            maxBatchSize: 2);

        try
        {
            var result = await extension.StartEnumeration(Guid.NewGuid(), request, CancellationToken.None);
            Assert.Equal((EnumerationResult.Element, 1), (result.Status, result.Value));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            var shutdown = extension.DisposeAsync().AsTask();
            await canceled.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<TimeoutException>(() => shutdown.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

            releaseProducer.TrySetResult();
            await tokenUsed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.False(shutdown.IsCompleted);

            releaseCleanup.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseProducer.TrySetResult();
            releaseCleanup.TrySetResult();
            await extension.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    private static async IAsyncEnumerable<int> IgnoreCancellationSequence(
        TaskCompletionSource started,
        TaskCompletionSource canceled,
        TaskCompletionSource releaseProducer,
        TaskCompletionSource tokenUsed,
        TaskCompletionSource cleanupStarted,
        TaskCompletionSource releaseCleanup,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        using var registration = cancellationToken.Register(() => canceled.TrySetResult());
        try
        {
            yield return 1;
            started.TrySetResult();
            await releaseProducer.Task;
            _ = cancellationToken.WaitHandle;
            tokenUsed.TrySetResult();
        }
        finally
        {
            cleanupStarted.TrySetResult();
            await releaseCleanup.Task;
        }
    }

    [Fact]
    public async Task DisposeAsync_EnumeratorCleanupIsSlow_WaitsForCleanup()
    {
        var extension = new AsyncEnumerableGrainObserverExtension(
            Substitute.For<IGrainContext>(),
            TimeProvider.System,
            Options.Create(new SiloMessagingOptions { ResponseTimeout = TimeSpan.FromMilliseconds(100) }),
            NullLogger<AsyncEnumerableGrainObserverExtension>.Instance);
        var cleanupStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseCleanup = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var enumerator = Substitute.For<IAsyncEnumerator<int>>();
        enumerator.MoveNextAsync().Returns(new ValueTask<bool>(true));
        enumerator.Current.Returns(1);
        enumerator.DisposeAsync().Returns(_ =>
        {
            cleanupStarted.TrySetResult();
            return new ValueTask(releaseCleanup.Task);
        });
        var enumerable = Substitute.For<IAsyncEnumerable<int>>();
        enumerable.GetAsyncEnumerator(Arg.Any<CancellationToken>()).Returns(enumerator);
        var request = new TestAsyncEnumerableRequest<int>(() => enumerable);

        try
        {
            var result = await extension.StartEnumeration(Guid.NewGuid(), request, CancellationToken.None);
            Assert.Equal((EnumerationResult.Element, 1), (result.Status, result.Value));
            var shutdown = extension.DisposeAsync().AsTask();
            await cleanupStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<TimeoutException>(() => shutdown.WaitAsync(TimeSpan.FromSeconds(1), TestContext.Current.CancellationToken));

            releaseCleanup.TrySetResult();
            await shutdown.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            releaseCleanup.TrySetResult();
            await extension.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
    }

    [Fact]
    public async Task DisposeAsync_RepliesBeforeCallerTimeoutWhenTeardownIsBlocked()
    {
        var timeProvider = new FakeTimeProvider();
        var responseTimeout = TimeSpan.FromSeconds(30);
        await using var extension = new AsyncEnumerableGrainObserverExtension(
            Substitute.For<IGrainContext>(),
            timeProvider,
            Options.Create(new SiloMessagingOptions { ResponseTimeout = responseTimeout }),
            NullLogger<AsyncEnumerableGrainObserverExtension>.Instance);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finallyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = Guid.NewGuid();

        try
        {
            await extension.StartEnumeration(requestId, CreateGateableRequest(started, finallyStarted, release), CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            var disposeTask = extension.DisposeAsync(requestId, CancellationToken.None).AsTask();
            await finallyStarted.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.False(disposeTask.IsCompleted);

            // The producer's teardown stays blocked, but the reply must not wait for the caller's full response timeout.
            timeProvider.Advance(responseTimeout / 2);
            await disposeTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
        }
        finally
        {
            release.TrySetResult();
        }
    }

    [Fact]
    public async Task CleanupLoop_ReusesTimerAcrossConsecutiveEnumerations()
    {
        var timeProvider = new TrackingTimeProvider();
        await using var extension = CreateExtension(timeProvider);
        var firstId = Guid.NewGuid();

        await extension.StartEnumeration(firstId, CreateRequest(1, 2), CancellationToken.None);
        await extension.DisposeAsync(firstId, CancellationToken.None);
        await extension.StartEnumeration(Guid.NewGuid(), CreateRequest(3, 4), CancellationToken.None);

        Assert.Equal(1, timeProvider.PeriodicTimerCount);
    }

    [Fact]
    public async Task DisposeAsync_AfterIdleCleanupLoopStops_Completes()
    {
        var timeProvider = new TrackingTimeProvider();
        var extension = CreateExtension(timeProvider);
        var requestId = Guid.NewGuid();

        await extension.StartEnumeration(requestId, CreateRequest(1, 2), CancellationToken.None);
        await extension.DisposeAsync(requestId, CancellationToken.None);
        timeProvider.Clock.Advance(TimeSpan.FromSeconds(30));
        await timeProvider.TimerDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

        await extension.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task DisposeAsync_CancelsPendingLongPollTimer()
    {
        var timeProvider = new TrackingTimeProvider();
        await using var extension = CreateExtension(timeProvider);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finallyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = Guid.NewGuid();

        Task disposal;
        try
        {
            await extension.StartEnumeration(requestId, CreateGateableRequest(started, finallyStarted, release), CancellationToken.None);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var moveNext = extension.MoveNext<int>(requestId, CancellationToken.None).AsTask();
            await timeProvider.LongPollTimerCreated.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);

            disposal = extension.DisposeAsync().AsTask();
            var result = await moveNext.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            Assert.Equal(EnumerationResult.MissingEnumeratorError, result.Status);
            await timeProvider.LongPollTimerDisposed.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        }
        finally
        {
            release.TrySetResult();
        }

        await disposal.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
    }

    private static AsyncEnumerableGrainObserverExtension CreateExtension(TimeProvider timeProvider) =>
        new(
            Substitute.For<IGrainContext>(),
            timeProvider,
            Options.Create(new SiloMessagingOptions { ResponseTimeout = TimeSpan.FromSeconds(30) }),
            NullLogger<AsyncEnumerableGrainObserverExtension>.Instance);

    private sealed class TrackingTimeProvider : TimeProvider
    {
        private int _periodicTimerCount;
        public FakeTimeProvider Clock { get; } = new();
        public TaskCompletionSource TimerDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LongPollTimerCreated { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource LongPollTimerDisposed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int PeriodicTimerCount => Volatile.Read(ref _periodicTimerCount);
        public override DateTimeOffset GetUtcNow() => Clock.GetUtcNow();
        public override long GetTimestamp() => Clock.GetTimestamp();
        public override long TimestampFrequency => Clock.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var timer = Clock.CreateTimer(callback, state, dueTime, period);
            if (period != Timeout.InfiniteTimeSpan)
            {
                Interlocked.Increment(ref _periodicTimerCount);
                return new TrackingTimer(timer, TimerDisposed);
            }

            if (dueTime == TimeSpan.FromSeconds(15))
            {
                LongPollTimerCreated.TrySetResult();
                return new TrackingTimer(timer, LongPollTimerDisposed);
            }

            return timer;
        }

        private sealed class TrackingTimer(ITimer inner, TaskCompletionSource disposed) : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => inner.Change(dueTime, period);

            public void Dispose()
            {
                inner.Dispose();
                disposed.TrySetResult();
            }

            public async ValueTask DisposeAsync()
            {
                await inner.DisposeAsync();
                disposed.TrySetResult();
            }
        }
    }

    [Fact]
    public async Task MoveNext_ClientTokenCanceledWhileParked_ReturnsCanceled()
    {
        await using var extension = CreateExtension();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finallyStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var requestId = Guid.NewGuid();
        using var cts = new CancellationTokenSource();

        try
        {
            // First pull returns element 1 and parks the producer, so state.MoveNextTask is pending.
            var startResult = await extension.StartEnumeration(requestId, CreateGateableRequest(started, finallyStarted, release), CancellationToken.None);
            Assert.Equal(EnumerationResult.Element, startResult.Status);
            Assert.Equal(1, startResult.Value);
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);

            // Second pull with a cancellable token observes the pending producer task and parks in WaitAsync.
            var moveNextTask = extension.MoveNext<int>(requestId, cts.Token).AsTask();
            cts.Cancel();

            var result = await moveNextTask.WaitAsync(TimeSpan.FromSeconds(5), CancellationToken.None);
            Assert.Equal(EnumerationResult.Canceled, result.Status);
        }
        finally
        {
            release.TrySetResult();
        }
    }
}
