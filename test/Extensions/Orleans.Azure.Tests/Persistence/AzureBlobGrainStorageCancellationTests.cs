#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Azure;
using Azure.Core;
using Azure.Core.Pipeline;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Orleans;
using Orleans.Configuration;
using Orleans.Providers.Azure;
using Orleans.Serialization;
using Orleans.Serialization.Serializers;
using Orleans.Storage;
using TestExtensions;
using Xunit;

namespace Tester.AzureUtils.Persistence;

[TestCategory("BVT"), TestCategory("Persistence"), TestCategory("AzureStorage")]
[TestSuite("Unit")]
[TestProvider("AzureStorage")]
[TestArea("Persistence")]
public sealed class AzureBlobGrainStorageCancellationTests : IDisposable
{
    private const string GrainType = "test-grain";
    private const string InitialETag = "\"initial-etag\"";
    private const string StoredETag = "\"stored-etag\"";
    private static readonly GrainId TestGrainId = GrainId.Create(GrainType, "cancellation");
    private readonly ServiceProvider _services = new ServiceCollection().AddSerializer().BuildServiceProvider();
    private readonly TestBlobClient _blob = new();
    private readonly TestLogger _logger = new();

    public void Dispose() => _services.Dispose();

    [Theory]
    [InlineData(Operation.Read)]
    [InlineData(Operation.Write)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Overwrite)]
    public async Task Operations_ForwardCallerToken_AndUpdateStateOnSuccess(Operation operation)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = CreateStorage(operation, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        await RunAsync(storage, state, operation, cancellation.Token);

        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        AssertSuccessfulState(state, original, operation);
        Assert.Empty(_logger.Errors);
        if (operation != Operation.Read)
        {
            Assert.Equal(new ETag(InitialETag), _blob.Conditions!.IfMatch);
        }

        if (operation == Operation.Overwrite)
        {
            Assert.Empty(_blob.UploadedContent!.ToArray());
        }
    }

    [Theory]
    [InlineData(Operation.Read)]
    [InlineData(Operation.Write)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Overwrite)]
    public async Task LegacyOverloads_ForwardNone_AndUpdateStateOnSuccess(Operation operation)
    {
        var storage = CreateStorage(operation, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        await RunAsync(storage, state, operation);

        Assert.Equal(CancellationToken.None, Assert.Single(_blob.RequestTokens));
        AssertSuccessfulState(state, original, operation);
    }

    [Theory]
    [InlineData(Operation.Read, false)]
    [InlineData(Operation.Write, false)]
    [InlineData(Operation.Delete, false)]
    [InlineData(Operation.Overwrite, false)]
    [InlineData(Operation.Read, true)]
    [InlineData(Operation.Write, true)]
    public async Task PreCanceledOperations_PreserveState_WithoutAccessingStorageOrSerializer(Operation operation, bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out var factory);
        var state = CreateState();
        var original = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunAsync(storage, state, operation, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        AssertUnchanged(state, original);
        Assert.Equal(0, factory.AccessCount);
        Assert.Equal(0, serializer.CallCount);
        Assert.Empty(_blob.RequestTokens);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(Operation.Read, false)]
    [InlineData(Operation.Write, false)]
    [InlineData(Operation.Delete, false)]
    [InlineData(Operation.Overwrite, false)]
    [InlineData(Operation.Read, true)]
    [InlineData(Operation.Write, true)]
    public async Task InFlightSdkCancellation_PropagatesOriginalException_AndPreservesState(Operation operation, bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new OperationCanceledException(cancellation.Token);
        _blob.OnRequest = token => AwaitCancellationAsync(token, cancellation.Token, started, expected);
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out _);
        var state = CreateState();
        var original = state.State;

        var pending = RunAsync(storage, state, operation, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Same(expected, actual);
        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        AssertUnchanged(state, original);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingSerializers_ForwardCallerToken(bool read)
    {
        using var cancellation = new CancellationTokenSource();
        var serializer = new StreamingSerializer();
        var operation = read ? Operation.Read : Operation.Write;
        var storage = CreateStorage(operation, serializer, out _);
        var state = CreateState();
        var original = state.State;

        await RunAsync(storage, state, operation, cancellation.Token);

        Assert.Equal(cancellation.Token, Assert.Single(serializer.Tokens));
        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        AssertSuccessfulState(state, original, operation);
        if (!read)
        {
            Assert.Equal(123, _blob.UploadedContent!.ToObjectFromJson<TestState>()!.Value);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamingSerializerCancellation_PropagatesOriginalException_AndPreservesState(bool read)
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new OperationCanceledException(cancellation.Token);
        var serializer = new StreamingSerializer
        {
            OnOperation = token => AwaitCancellationAsync(token, cancellation.Token, started, expected),
        };
        var operation = read ? Operation.Read : Operation.Write;
        var storage = CreateStorage(operation, serializer, out _);
        var state = CreateState();
        var original = state.State;

        var pending = RunAsync(storage, state, operation, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Same(expected, actual);
        Assert.Equal(cancellation.Token, Assert.Single(serializer.Tokens));
        Assert.Equal(read ? 1 : 0, _blob.RequestTokens.Count);
        AssertUnchanged(state, original);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentReads_ForwardCallerToken_InPooledAndLargePayloadPaths(bool largePayload)
    {
        using var cancellation = new CancellationTokenSource();
        using var content = new TokenTrackingStream();
        _blob.Content = content;
        _blob.ContentLength = largePayload ? (long)int.MaxValue + 1 : content.Length;
        var storage = CreateStorage(Operation.Read, new BinarySerializer(), out _);
        var state = CreateState();

        await storage.ReadStateAsync(GrainType, TestGrainId, state, cancellation.Token);

        Assert.NotEmpty(content.Tokens);
        Assert.All(content.Tokens, token => Assert.Equal(cancellation.Token, token));
        Assert.True(content.Disposed);
        Assert.NotNull(state.State);
        Assert.Equal(7, state.State.Value);
        Assert.Equal(StoredETag, state.ETag);
        Assert.True(state.RecordExists);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContentReadCancellation_PropagatesOriginalException_AndPreservesState(bool largePayload)
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new OperationCanceledException(cancellation.Token);
        using var content = new TokenTrackingStream
        {
            OnRead = token => AwaitCancellationAsync(token, cancellation.Token, started, expected),
        };
        _blob.Content = content;
        _blob.ContentLength = largePayload ? (long)int.MaxValue + 1 : content.Length;
        var storage = CreateStorage(Operation.Read, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        var pending = storage.ReadStateAsync(GrainType, TestGrainId, state, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Same(expected, actual);
        Assert.All(content.Tokens, token => Assert.Equal(cancellation.Token, token));
        Assert.True(content.Disposed);
        AssertUnchanged(state, original);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerCreationAndRetry_ForwardCallerToken(bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        _blob.FailFirstUploadWithMissingContainer = true;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Write, serializer, out var factory);
        var state = CreateState();
        var original = state.State;

        await storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token);

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.All(_blob.RequestTokens, token => Assert.Equal(cancellation.Token, token));
        Assert.Equal(cancellation.Token, Assert.Single(factory.Container.CreateTokens));
        if (serializer is StreamingSerializer streamSerializer)
        {
            Assert.Equal(2, streamSerializer.Tokens.Count);
            Assert.All(streamSerializer.Tokens, token => Assert.Equal(cancellation.Token, token));
        }

        AssertSuccessfulState(state, original, Operation.Write);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContainerCreationCancellation_PropagatesOriginalException_WithoutRetryOrStateMutation(bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var expected = new OperationCanceledException(cancellation.Token);
        _blob.FailFirstUploadWithMissingContainer = true;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Write, serializer, out var factory);
        factory.Container.OnCreate = token => AwaitCancellationAsync(token, cancellation.Token, started, expected);
        var state = CreateState();
        var original = state.State;

        var pending = storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(pending.IsCompleted);
        cancellation.Cancel();
        var actual = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);

        Assert.Same(expected, actual);
        Assert.Equal(cancellation.Token, Assert.Single(factory.Container.CreateTokens));
        Assert.Single(_blob.RequestTokens);
        AssertUnchanged(state, original);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancellationBeforeRetry_PreventsSecondUpload(bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        _blob.FailFirstUploadWithMissingContainer = true;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Write, serializer, out var factory);
        factory.Container.OnCreate = _ =>
        {
            cancellation.Cancel();
            return Task.CompletedTask;
        };
        var state = CreateState();
        var original = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        Assert.Equal(cancellation.Token, Assert.Single(factory.Container.CreateTokens));
        Assert.Equal(1, serializer.CallCount);
        AssertUnchanged(state, original);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task IdempotentWrites_RecoverCommittedUpload(bool streaming, bool create)
    {
        using var cancellation = new CancellationTokenSource();
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Write, serializer, out _, enableIdempotentWrites: true);
        var state = CreateState();
        if (create)
        {
            state.ETag = null;
            state.RecordExists = false;
        }

        _blob.FailFirstUploadAfterCommit = true;
        await storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token);

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.All(_blob.RequestTokens, token => Assert.Equal(cancellation.Token, token));
        Assert.Equal(StoredETag, state.ETag);
        Assert.True(state.RecordExists);
        Assert.NotNull(_blob.StoredMetadata);
        Assert.True(_blob.StoredMetadata.ContainsKey("OrleansUpdateToken"));
        Assert.True(_blob.StoredMetadata.ContainsKey("ContentSha256"));
        Assert.Equal(
            Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(_blob.UploadedContent!.ToMemory().Span)),
            _blob.StoredMetadata["ContentSha256"]);
        Assert.Empty(_logger.Errors);
        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal((int)AzureProviderErrorCode.AzureBlobProvider_IdempotentRetryResolved, warning.EventId.Id);
        Assert.Contains("write", warning.Message);
        Assert.Contains(create ? "409" : "412", warning.Message);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4_096 * 3 + 137)]
    public async Task IdempotentWrites_RecoverCommittedStreamingUploadPayloads(int payloadLength)
    {
        var payload = new byte[payloadLength];
        for (var i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 251);
        }

        var serializer = new StreamingSerializer(payload);
        var storage = CreateStorage(Operation.Write, serializer, out _, enableIdempotentWrites: true);
        var state = CreateState();
        _blob.FailFirstUploadAfterCommit = true;

        await storage.WriteStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken);

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.Equal(payload, _blob.UploadedContent!.ToArray());
        Assert.NotNull(_blob.StoredMetadata);
        Assert.Equal(
            Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(payload)),
            _blob.StoredMetadata["ContentSha256"]);
        Assert.Equal(StoredETag, state.ETag);
        Assert.True(state.RecordExists);
        Assert.Empty(_logger.Errors);
        Assert.Single(_logger.Warnings);
    }

    [Theory]
    [InlineData(Operation.Write, false, false)]
    [InlineData(Operation.Write, false, true)]
    [InlineData(Operation.Write, true, false)]
    [InlineData(Operation.Overwrite, false, false)]
    public async Task IdempotentWrites_RecoverCommittedUploadThroughSdkRetryPipeline(Operation operation, bool streaming, bool create)
    {
        using var handler = new IdempotentRetryHttpHandler();
        using var httpClient = new HttpClient(handler);
        var clientOptions = new BlobClientOptions
        {
            Transport = new HttpClientTransport(httpClient),
            Retry = { Mode = RetryMode.Fixed, MaxRetries = 1, Delay = TimeSpan.Zero, MaxDelay = TimeSpan.Zero },
        };
        var container = new BlobContainerClient(new Uri("https://unit.test/container"), clientOptions);
        byte[]? streamingPayload = null;
        if (streaming)
        {
            streamingPayload = new byte[4_096 * 3 + 137];
            for (var i = 0; i < streamingPayload.Length; i++)
            {
                streamingPayload[i] = (byte)(i % 251);
            }
        }

        var storage = new AzureBlobGrainStorage(
            "cancellation-tests",
            new AzureBlobStorageOptions
            {
                GrainStorageSerializer = streaming ? new StreamingSerializer(streamingPayload) : new BinarySerializer(),
                DeleteStateOnClear = operation != Operation.Overwrite,
                EnableIdempotentWrites = true,
            },
            new RetryTestContainerFactory(container),
            _services.GetRequiredService<IActivatorProvider>(),
            _logger);
        var state = CreateState();
        var original = state.State;
        if (create)
        {
            state.ETag = null;
            state.RecordExists = false;
        }

        await RunAsync(storage, state, operation, TestContext.Current.CancellationToken);

        Assert.Equal(2, handler.UploadRequests.Count);
        Assert.Equal(1, handler.HeadRequestCount);
        if (create)
        {
            Assert.All(handler.UploadRequests, request => Assert.Equal("*", request.IfNoneMatch));
        }
        else
        {
            Assert.All(handler.UploadRequests, request => Assert.Equal(InitialETag, request.IfMatch));
        }

        Assert.NotNull(handler.UploadRequests[0].UpdateToken);
        Assert.Equal(handler.UploadRequests[0].UpdateToken, handler.UploadRequests[1].UpdateToken);
        Assert.Equal(handler.UploadRequests[0].ContentHash, handler.UploadRequests[1].ContentHash);
        Assert.Equal(handler.UploadRequests[0].Body, handler.UploadRequests[1].Body);
        Assert.Equal(
            Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(handler.UploadRequests[0].Body)),
            handler.UploadRequests[0].ContentHash);
        if (streamingPayload is not null)
        {
            Assert.Equal(streamingPayload, handler.UploadRequests[0].Body);
        }

        Assert.Equal(IdempotentRetryHttpHandler.CommittedETag, state.ETag);
        Assert.Equal(operation == Operation.Write, state.RecordExists);
        if (operation == Operation.Overwrite)
        {
            Assert.Empty(handler.UploadRequests[0].Body);
            Assert.NotSame(original, state.State);
            Assert.Equal(0, state.State!.Value);
        }

        Assert.Empty(_logger.Errors);
        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal((int)AzureProviderErrorCode.AzureBlobProvider_IdempotentRetryResolved, warning.EventId.Id);
    }

    [Fact]
    public async Task IdempotentWrites_RejectSameProviderStaleWriter()
    {
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var currentState = CreateState();
        await storage.WriteStateAsync(GrainType, TestGrainId, currentState, TestContext.Current.CancellationToken);

        var staleETag = currentState.ETag;
        var staleState = new GrainState<TestState>
        {
            ETag = staleETag,
            RecordExists = true,
            State = new TestState { Value = currentState.State!.Value },
        };
        await storage.WriteStateAsync(GrainType, TestGrainId, currentState, TestContext.Current.CancellationToken);

        var currentETag = currentState.ETag;
        Assert.NotEqual(staleETag, currentETag);
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        _blob.NextUploadException = conflict;
        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, staleState, TestContext.Current.CancellationToken));

        Assert.Equal(4, _blob.RequestTokens.Count);
        Assert.Same(conflict, exception.InnerException);
        Assert.Equal(staleETag, staleState.ETag);
        Assert.True(staleState.RecordExists);
    }

    [Theory]
    [InlineData(Operation.Write, false)]
    [InlineData(Operation.Write, true)]
    [InlineData(Operation.Overwrite, false)]
    public async Task IdempotentWrites_RejectHashMismatchForCurrentToken(Operation operation, bool streaming)
    {
        _blob.FailFirstUploadAfterCommit = true;
        _blob.CorruptStoredHashAfterCommit = true;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => RunAsync(storage, state, operation, TestContext.Current.CancellationToken));

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.Equal(412, Assert.IsType<RequestFailedException>(exception.InnerException).Status);
        AssertUnchanged(state, originalState);
    }

    [Theory]
    [InlineData(Operation.Write, false)]
    [InlineData(Operation.Write, true)]
    [InlineData(Operation.Overwrite, false)]
    public async Task IdempotentWrites_DefaultsOffAndOmitsMetadata(Operation operation, bool streaming)
    {
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out _);
        var state = CreateState();

        await RunAsync(storage, state, operation, TestContext.Current.CancellationToken);

        Assert.Null(_blob.StoredMetadata);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotentTombstoneClear_RecoversCommittedUpload(bool create)
    {
        var storage = CreateStorage(Operation.Overwrite, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var original = state.State;
        if (create)
        {
            state.ETag = null;
            state.RecordExists = false;
        }

        _blob.FailFirstUploadAfterCommit = true;

        await storage.ClearStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken);

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.Equal(StoredETag, state.ETag);
        Assert.False(state.RecordExists);
        Assert.NotSame(original, state.State);
        Assert.Equal(0, state.State!.Value);
        Assert.Empty(_blob.UploadedContent!.ToArray());
        Assert.NotNull(_blob.StoredMetadata);
        Assert.True(_blob.StoredMetadata.ContainsKey("OrleansUpdateToken"));
        Assert.Equal(Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(ReadOnlySpan<byte>.Empty)), _blob.StoredMetadata["ContentSha256"]);
        Assert.Empty(_logger.Errors);
        var warning = Assert.Single(_logger.Warnings);
        Assert.Equal((int)AzureProviderErrorCode.AzureBlobProvider_IdempotentRetryResolved, warning.EventId.Id);
        Assert.Contains("clear", warning.Message);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task IdempotentWrites_RejectNullMetadataOrDefaultETagDuringVerification(bool nullMetadata, bool defaultETag)
    {
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        _blob.FailFirstUploadAfterCommit = !nullMetadata;
        _blob.NextUploadException = nullMetadata ? conflict : null;
        _blob.ReturnNullMetadataOnGetProperties = nullMetadata;
        _blob.ReturnDefaultETagOnGetProperties = defaultETag;
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken));

        Assert.Equal(2, _blob.RequestTokens.Count);
        if (nullMetadata)
        {
            Assert.Same(conflict, exception.InnerException);
        }
        else
        {
            Assert.Equal(412, Assert.IsType<RequestFailedException>(exception.InnerException).Status);
        }

        AssertUnchanged(state, originalState);
    }

    [Fact]
    public async Task IdempotentWrites_RecoverWithLowercaseMetadataKeys()
    {
        _blob.FailFirstUploadAfterCommit = true;
        _blob.ReturnLowercaseMetadataOnGetProperties = true;
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();

        await storage.WriteStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken);

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.Equal(StoredETag, state.ETag);
        Assert.True(state.RecordExists);
        Assert.Empty(_logger.Errors);
        Assert.Single(_logger.Warnings);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotentWrites_HandleNotFoundDuringVerification(bool callerCanceled)
    {
        using var cancellation = new CancellationTokenSource();
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        var notFound = new RequestFailedException(404, "Blob not found.", "BlobNotFound", null);
        _blob.NextUploadException = conflict;
        _blob.OnRequest = _ =>
        {
            if (_blob.RequestTokens.Count == 2)
            {
                if (callerCanceled)
                {
                    cancellation.Cancel();
                }

                return Task.FromException(notFound);
            }

            return Task.CompletedTask;
        };
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        if (callerCanceled)
        {
            var canceled = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token));
            Assert.Equal(cancellation.Token, canceled.CancellationToken);
            Assert.Empty(_logger.Errors);
        }
        else
        {
            var exception = await Assert.ThrowsAsync<InconsistentStateException>(
                () => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token));
            Assert.Same(conflict, exception.InnerException);
        }

        Assert.Equal(2, _blob.RequestTokens.Count);
        Assert.All(_blob.RequestTokens, token => Assert.Equal(cancellation.Token, token));
        AssertUnchanged(state, originalState);
    }

    [Theory]
    [InlineData(Operation.Write, false)]
    [InlineData(Operation.Write, true)]
    [InlineData(Operation.Overwrite, false)]
    public async Task IdempotentWrites_PreserveOriginalConflictWhenVerificationFails(Operation operation, bool streaming)
    {
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        var verificationFailure = new RequestFailedException(403, "Access denied.", "AuthorizationFailure", null);
        _blob.NextUploadException = conflict;
        _blob.GetPropertiesException = verificationFailure;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => RunAsync(storage, state, operation, TestContext.Current.CancellationToken));

        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Contains(operation == Operation.Overwrite ? "clear" : "write", aggregate.Message);
        Assert.Contains(conflict, aggregate.InnerExceptions);
        Assert.Contains(verificationFailure, aggregate.InnerExceptions);
        AssertUnchanged(state, originalState);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotentWrites_PreserveOriginalConflictWhenTransportVerificationFails(bool sdkTimeout)
    {
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        Exception verificationFailure = sdkTimeout
            ? new TaskCanceledException("SDK timeout")
            : new HttpRequestException("Transport failed.");
        _blob.NextUploadException = conflict;
        _blob.GetPropertiesException = verificationFailure;
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken));

        var aggregate = Assert.IsType<AggregateException>(exception.InnerException);
        Assert.Contains(conflict, aggregate.InnerExceptions);
        Assert.Contains(verificationFailure, aggregate.InnerExceptions);
        AssertUnchanged(state, originalState);
    }

    [Fact]
    public async Task IdempotentWrites_PropagateCallerCancellationDuringVerification()
    {
        using var cancellation = new CancellationTokenSource();
        var conflict = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        _blob.NextUploadException = conflict;
        _blob.OnRequest = _ =>
        {
            if (_blob.RequestTokens.Count == 2)
            {
                cancellation.Cancel();
                return Task.FromException(new HttpRequestException("Transport stopped."));
            }

            return Task.CompletedTask;
        };
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.All(_blob.RequestTokens, token => Assert.Equal(cancellation.Token, token));
        AssertUnchanged(state, originalState);
        Assert.Empty(_logger.Errors);
    }

    [Fact]
    public async Task IdempotentWrites_PropagateInFlightCallerCancellationDuringVerification()
    {
        using var cancellation = new CancellationTokenSource();
        var expected = new OperationCanceledException("Caller canceled verification.", cancellation.Token);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _blob.NextUploadException = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        _blob.OnRequest = token => _blob.RequestTokens.Count == 2
            ? AwaitCancellationAsync(token, cancellation.Token, started, expected)
            : Task.CompletedTask;
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var writeTask = storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(writeTask.IsCompleted);
        cancellation.Cancel();

        var actual = await Assert.ThrowsAsync<OperationCanceledException>(() => writeTask);
        Assert.Same(expected, actual);
        Assert.All(_blob.RequestTokens, token => Assert.Equal(cancellation.Token, token));
        AssertUnchanged(state, originalState);
        Assert.Empty(_logger.Errors);
    }

    [Fact]
    public async Task IdempotentWrites_DoNotVerifyWhenCallerCancelsBeforeVerificationLookup()
    {
        using var cancellation = new CancellationTokenSource();
        _blob.FailFirstUploadAfterCommit = true;
        _blob.OnRequest = _ =>
        {
            if (_blob.RequestTokens.Count == 1)
            {
                cancellation.Cancel();
            }

            return Task.CompletedTask;
        };
        var storage = CreateStorage(Operation.Write, new BinarySerializer(), out _, enableIdempotentWrites: true);
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Single(_blob.RequestTokens);
        AssertUnchanged(state, originalState);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(Operation.Delete, false)]
    [InlineData(Operation.Overwrite, false)]
    [InlineData(Operation.Overwrite, true)]
    public async Task ClearState_CancellationAfterClientResolution_PreventsBlobRequest(Operation operation, bool enableIdempotentWrites)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = CreateStorage(operation, new BinarySerializer(), out var factory, enableIdempotentWrites: enableIdempotentWrites);
        factory.Container.OnGetBlobClient = cancellation.Cancel;
        var state = CreateState();
        var originalState = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => storage.ClearStateAsync(GrainType, TestGrainId, state, cancellation.Token));

        Assert.Equal(cancellation.Token, exception.CancellationToken);
        Assert.Empty(_blob.RequestTokens);
        AssertUnchanged(state, originalState);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(Operation.Write, false, true, 409, "LeaseIdMissing")]
    [InlineData(Operation.Write, true, true, 409, "LeaseIdMissing")]
    [InlineData(Operation.Overwrite, false, true, 409, "LeaseIdMissing")]
    [InlineData(Operation.Write, false, false, 409, "BlobAlreadyExists")]
    [InlineData(Operation.Write, false, false, 404, "BlobNotFound")]
    [InlineData(Operation.Delete, false, false, 412, "ConditionNotMet")]
    public async Task IdempotentWrites_DoNotVerifyNonRecoverableConflicts(
        Operation operation,
        bool streaming,
        bool create,
        int status,
        string errorCode)
    {
        var conflict = new RequestFailedException(status, "Conflict.", errorCode, null);
        _blob.NextUploadException = conflict;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(operation, serializer, out var factory, enableIdempotentWrites: true);
        var state = CreateState();
        if (create)
        {
            state.ETag = null;
            state.RecordExists = false;
        }

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => RunAsync(storage, state, operation, TestContext.Current.CancellationToken));

        Assert.Same(conflict, exception.InnerException);
        Assert.Single(_blob.RequestTokens);
        Assert.Empty(factory.Container.CreateTokens);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdempotentWrites_ContainerNotFoundRetry_PreservesTokenAndRecovers(bool streaming)
    {
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Write, serializer, out var factory, enableIdempotentWrites: true);
        var state = CreateState();
        state.ETag = null;
        state.RecordExists = false;
        _blob.FailFirstUploadWithMissingContainer = true;
        _blob.FailFirstUploadAfterCommit = true;

        await storage.WriteStateAsync(GrainType, TestGrainId, state, TestContext.Current.CancellationToken);

        Assert.Single(factory.Container.CreateTokens);
        Assert.Equal(3, _blob.RequestTokens.Count);
        Assert.Equal(2, _blob.ObservedUpdateTokens.Count);
        Assert.False(string.IsNullOrEmpty(_blob.ObservedUpdateTokens[0]));
        Assert.Equal(_blob.ObservedUpdateTokens[0], _blob.ObservedUpdateTokens[1]);
        Assert.Equal(StoredETag, state.ETag);
        Assert.True(state.RecordExists);
        Assert.NotNull(_blob.StoredMetadata);
        Assert.Equal(_blob.ObservedUpdateTokens[0], _blob.StoredMetadata["OrleansUpdateToken"]);
        Assert.Equal(
            Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(_blob.UploadedContent!.ToMemory().Span)),
            _blob.StoredMetadata["ContentSha256"]);
        Assert.Empty(_logger.Errors);
        Assert.Single(_logger.Warnings);
    }

    [Theory]
    [InlineData(Operation.Write)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Overwrite)]
    public async Task OptimisticConcurrencyFailure_PreservesState_AndReportsConflict(Operation operation)
    {
        using var cancellation = new CancellationTokenSource();
        var expected = new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);
        _blob.OnRequest = _ => Task.FromException(expected);
        var storage = CreateStorage(operation, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        var exception = await Assert.ThrowsAsync<InconsistentStateException>(
            () => RunAsync(storage, state, operation, cancellation.Token));

        Assert.Same(expected, exception.InnerException);
        Assert.Equal(InitialETag, exception.CurrentEtag);
        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        AssertUnchanged(state, original);
        Assert.Same(exception, Assert.Single(_logger.Errors));
    }

    [Theory]
    [InlineData(Operation.Read)]
    [InlineData(Operation.Write)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Overwrite)]
    public async Task SdkCancellationWithoutCallerCancellation_PreservesState_AndReportsError(Operation operation)
    {
        using var cancellation = new CancellationTokenSource();
        var expected = new OperationCanceledException("SDK cancellation");
        _blob.OnRequest = _ => Task.FromException(expected);
        var storage = CreateStorage(operation, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        var exception = await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => RunAsync(storage, state, operation, cancellation.Token));

        Assert.Same(expected, exception);
        AssertUnchanged(state, original);
        Assert.Same(expected, Assert.Single(_logger.Errors));
    }

    [Theory]
    [InlineData("BlobNotFound")]
    [InlineData("ContainerNotFound")]
    public async Task ReadMissingBlobOrContainer_ResetsState(string errorCode)
    {
        using var cancellation = new CancellationTokenSource();
        _blob.OnRequest = _ => Task.FromException(new RequestFailedException(404, "Missing.", errorCode, null));
        var storage = CreateStorage(Operation.Read, new BinarySerializer(), out _);
        var state = CreateState();
        var original = state.State;

        await storage.ReadStateAsync(GrainType, TestGrainId, state, cancellation.Token);

        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        Assert.NotNull(state.State);
        Assert.NotSame(original, state.State);
        Assert.Equal(0, state.State.Value);
        Assert.Null(state.ETag);
        Assert.False(state.RecordExists);
        Assert.Empty(_logger.Errors);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadEmptyBlob_PreservesStoredETag_AndDisposesContent(bool streaming)
    {
        using var cancellation = new CancellationTokenSource();
        using var content = new TokenTrackingStream();
        content.SetLength(0);
        _blob.Content = content;
        var serializer = streaming ? new StreamingSerializer() : new BinarySerializer();
        var storage = CreateStorage(Operation.Read, serializer, out _);
        var state = CreateState();
        var original = state.State;

        await storage.ReadStateAsync(GrainType, TestGrainId, state, cancellation.Token);

        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        Assert.NotNull(state.State);
        Assert.NotSame(original, state.State);
        Assert.Equal(0, state.State.Value);
        Assert.Equal(StoredETag, state.ETag);
        Assert.False(state.RecordExists);
        Assert.Equal(0, serializer.CallCount);
        Assert.True(content.Disposed);
    }

    [Theory]
    [InlineData(Operation.Write)]
    [InlineData(Operation.Delete)]
    [InlineData(Operation.Overwrite)]
    public async Task UpdatesWithoutETag_UseIfNoneMatch(Operation operation)
    {
        using var cancellation = new CancellationTokenSource();
        var storage = CreateStorage(operation, new BinarySerializer(), out _);
        var state = CreateState();
        state.ETag = null;
        state.RecordExists = false;
        var original = state.State;

        await RunAsync(storage, state, operation, cancellation.Token);

        Assert.Equal(cancellation.Token, Assert.Single(_blob.RequestTokens));
        Assert.Equal(ETag.All, _blob.Conditions!.IfNoneMatch);
        AssertSuccessfulState(state, original, operation);
    }

    private IGrainStorage CreateStorage(Operation operation, IGrainStorageSerializer serializer, out TestContainerFactory factory, bool enableIdempotentWrites = false)
    {
        factory = new TestContainerFactory(new TestContainerClient(_blob));
        return new AzureBlobGrainStorage(
            "cancellation-tests",
            new AzureBlobStorageOptions
            {
                GrainStorageSerializer = serializer,
                DeleteStateOnClear = operation != Operation.Overwrite,
                EnableIdempotentWrites = enableIdempotentWrites,
            },
            factory,
            _services.GetRequiredService<IActivatorProvider>(),
            _logger);
    }

    private static GrainState<TestState> CreateState() => new()
    {
        State = new TestState { Value = 123 },
        ETag = InitialETag,
        RecordExists = true,
    };

    private static Task RunAsync(IGrainStorage storage, GrainState<TestState> state, Operation operation, CancellationToken? token = null)
        => (operation, token) switch
        {
            (Operation.Read, { } cancellation) => storage.ReadStateAsync(GrainType, TestGrainId, state, cancellation),
            (Operation.Write, { } cancellation) => storage.WriteStateAsync(GrainType, TestGrainId, state, cancellation),
            (_, { } cancellation) => storage.ClearStateAsync(GrainType, TestGrainId, state, cancellation),
            (Operation.Read, null) => storage.ReadStateAsync(GrainType, TestGrainId, state),
            (Operation.Write, null) => storage.WriteStateAsync(GrainType, TestGrainId, state),
            _ => storage.ClearStateAsync(GrainType, TestGrainId, state),
        };

    private static void AssertUnchanged(GrainState<TestState> state, TestState? original)
    {
        Assert.NotNull(original);
        Assert.NotNull(state.State);
        Assert.Same(original, state.State);
        Assert.Equal(123, state.State.Value);
        Assert.Equal(InitialETag, state.ETag);
        Assert.True(state.RecordExists);
    }

    private static void AssertSuccessfulState(GrainState<TestState> state, TestState? original, Operation operation)
    {
        Assert.NotNull(original);
        Assert.NotNull(state.State);
        Assert.Equal(operation == Operation.Delete ? null : StoredETag, state.ETag);
        Assert.Equal(operation is Operation.Read or Operation.Write, state.RecordExists);
        Assert.Equal(operation switch { Operation.Read => 7, Operation.Write => 123, _ => 0 }, state.State.Value);
        if (operation == Operation.Write)
        {
            Assert.Same(original, state.State);
        }
        else
        {
            Assert.NotSame(original, state.State);
        }
    }

    private static async Task AwaitCancellationAsync(
        CancellationToken actualToken,
        CancellationToken expectedToken,
        TaskCompletionSource started,
        OperationCanceledException exception)
    {
        Assert.Equal(expectedToken, actualToken);
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = actualToken.Register(() => completion.SetException(exception));
        started.SetResult();
        await completion.Task;
    }

    public enum Operation { Read, Write, Delete, Overwrite }

    public sealed class TestState
    {
        public int Value { get; set; }
    }

    private class BinarySerializer : IGrainStorageSerializer
    {
        public int CallCount { get; protected set; }

        public BinaryData Serialize<T>(T? input)
        {
            CallCount++;
            return BinaryData.FromObjectAsJson(input);
        }

        public T? Deserialize<T>(BinaryData input)
        {
            CallCount++;
            return input.ToObjectFromJson<T>();
        }
    }

    private sealed class StreamingSerializer(byte[]? serializedPayload = null) : BinarySerializer, IGrainStorageStreamingSerializer
    {
        public List<CancellationToken> Tokens { get; } = [];

        public Func<CancellationToken, Task>? OnOperation { get; init; }

        public async ValueTask SerializeAsync<T>(T? input, Stream destination, CancellationToken cancellationToken = default)
        {
            CallCount++;
            Tokens.Add(cancellationToken);
            if (OnOperation is { } operation)
            {
                await operation(cancellationToken);
            }

            if (serializedPayload is { } payload)
            {
                await destination.WriteAsync(payload.AsMemory(), cancellationToken);
            }
            else
            {
                await destination.WriteAsync(BinaryData.FromObjectAsJson(input).ToMemory(), cancellationToken);
            }
        }

        public async ValueTask<T?> DeserializeAsync<T>(Stream input, CancellationToken cancellationToken = default)
        {
            CallCount++;
            Tokens.Add(cancellationToken);
            if (OnOperation is { } operation)
            {
                await operation(cancellationToken);
            }

            return (await BinaryData.FromStreamAsync(input, cancellationToken)).ToObjectFromJson<T>();
        }
    }

    private sealed class TestContainerFactory(TestContainerClient container) : IBlobContainerFactory
    {
        public TestContainerClient Container => container;

        public int AccessCount { get; private set; }

        public BlobContainerClient GetBlobContainerClient(GrainId grainId)
        {
            Assert.Equal(TestGrainId, grainId);
            AccessCount++;
            return container;
        }

        public Task InitializeAsync(BlobServiceClient client) => throw new NotSupportedException();
    }

    private sealed class RetryTestContainerFactory(BlobContainerClient container) : IBlobContainerFactory
    {
        public BlobContainerClient GetBlobContainerClient(GrainId grainId)
        {
            Assert.Equal(TestGrainId, grainId);
            return container;
        }

        public Task InitializeAsync(BlobServiceClient client) => throw new NotSupportedException();
    }

    private sealed class IdempotentRetryHttpHandler : HttpMessageHandler
    {
        public const string CommittedETag = "\"committed-etag\"";

        private string? _committedUpdateToken;
        private string? _committedContentHash;

        public List<(string? UpdateToken, string? ContentHash, string? IfMatch, string? IfNoneMatch, byte[] Body)> UploadRequests { get; } = [];

        public int HeadRequestCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Method == HttpMethod.Put)
            {
                var updateToken = GetHeader(request, "x-ms-meta-orleansupdatetoken");
                var contentHash = GetHeader(request, "x-ms-meta-contentsha256");
                var ifMatch = GetHeader(request, "If-Match");
                var ifNoneMatch = GetHeader(request, "If-None-Match");
                var body = request.Content is { } content
                    ? await content.ReadAsByteArrayAsync(cancellationToken)
                    : [];
                UploadRequests.Add((updateToken, contentHash, ifMatch, ifNoneMatch, body));

                if (UploadRequests.Count == 1)
                {
                    _committedUpdateToken = updateToken;
                    _committedContentHash = contentHash;
                    return new HttpResponseMessage(HttpStatusCode.InternalServerError)
                    {
                        Content = new StringContent("<Error><Code>InternalError</Code><Message>Internal error.</Message></Error>", System.Text.Encoding.UTF8, "application/xml"),
                    };
                }

                var isCreate = ifNoneMatch == "*";
                var status = isCreate ? HttpStatusCode.Conflict : HttpStatusCode.PreconditionFailed;
                var errorCode = isCreate ? "BlobAlreadyExists" : "ConditionNotMet";
                var conflict = new HttpResponseMessage(status)
                {
                    Content = new StringContent($"<Error><Code>{errorCode}</Code><Message>{errorCode}</Message></Error>", System.Text.Encoding.UTF8, "application/xml"),
                };
                conflict.Headers.TryAddWithoutValidation("x-ms-error-code", errorCode);
                conflict.Headers.TryAddWithoutValidation("x-ms-request-id", "retry-conflict");
                return conflict;
            }

            if (request.Method == HttpMethod.Head)
            {
                HeadRequestCount++;
                var properties = new HttpResponseMessage(HttpStatusCode.OK);
                properties.Headers.TryAddWithoutValidation("ETag", CommittedETag);
                if (_committedUpdateToken is { } updateToken)
                {
                    properties.Headers.TryAddWithoutValidation("x-ms-meta-orleansupdatetoken", updateToken);
                }

                if (_committedContentHash is { } contentHash)
                {
                    properties.Headers.TryAddWithoutValidation("x-ms-meta-contentsha256", contentHash);
                }

                return properties;
            }

            throw new InvalidOperationException($"Unexpected Azure Blob request: {request.Method} {request.RequestUri}");
        }

        private static string? GetHeader(HttpRequestMessage request, string name)
        {
            if (request.Headers.TryGetValues(name, out var values))
            {
                return string.Join(",", values);
            }

            if (request.Content is { } content && content.Headers.TryGetValues(name, out values))
            {
                return string.Join(",", values);
            }

            return null;
        }
    }

    private sealed class TestContainerClient(TestBlobClient blob) : BlobContainerClient
    {
        public override string Name => "test-container";

        public List<CancellationToken> CreateTokens { get; } = [];

        public Func<CancellationToken, Task>? OnCreate { get; set; }

        public Action? OnGetBlobClient { get; set; }

        public override BlobClient GetBlobClient(string blobName)
        {
            Assert.Equal($"{GrainType}-{TestGrainId}.json", blobName);
            OnGetBlobClient?.Invoke();
            return blob;
        }

        public override async Task<Response<BlobContainerInfo>> CreateIfNotExistsAsync(
            PublicAccessType publicAccessType = PublicAccessType.None,
            IDictionary<string, string>? metadata = null,
            BlobContainerEncryptionScopeOptions? encryptionScopeOptions = null,
            CancellationToken cancellationToken = default)
        {
            CreateTokens.Add(cancellationToken);
            if (OnCreate is { } create)
            {
                await create(cancellationToken);
            }

            return Response.FromValue(BlobsModelFactory.BlobContainerInfo(new ETag(StoredETag), default), null!);
        }
    }

    private sealed class TestBlobClient : BlobClient
    {
        public override string Name => "test-blob";

        public override string BlobContainerName => "test-container";

        public List<CancellationToken> RequestTokens { get; } = [];

        public Func<CancellationToken, Task>? OnRequest { get; set; }

        public bool FailFirstUploadWithMissingContainer { get; set; }

        public bool FailFirstUploadAfterCommit { get; set; }

        public bool CorruptStoredHashAfterCommit { get; set; }

        public bool ReturnNullMetadataOnGetProperties { get; set; }

        public bool ReturnLowercaseMetadataOnGetProperties { get; set; }

        public bool ReturnDefaultETagOnGetProperties { get; set; }

        public RequestFailedException? NextUploadException { get; set; }

        public Exception? GetPropertiesException { get; set; }

        public IDictionary<string, string>? StoredMetadata { get; private set; }

        public List<string?> ObservedUpdateTokens { get; } = [];

        private string CurrentETag { get; set; } = StoredETag;

        private int UploadCount { get; set; }

        public Stream? Content { get; set; }

        public long? ContentLength { get; set; }

        public BlobRequestConditions? Conditions { get; private set; }

        public BinaryData? UploadedContent { get; private set; }

        public override async Task<Response<BlobProperties>> GetPropertiesAsync(
            BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
        {
            await ObserveRequestAsync(cancellationToken);
            if (GetPropertiesException is { } exception)
            {
                throw exception;
            }

            var etag = ReturnDefaultETagOnGetProperties ? default : new ETag(CurrentETag);
            IDictionary<string, string>? metadata = ReturnNullMetadataOnGetProperties ? null : StoredMetadata;
            if (ReturnLowercaseMetadataOnGetProperties && metadata is not null)
            {
                var lowercase = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var entry in metadata)
                {
                    lowercase[entry.Key.ToLowerInvariant()] = entry.Value;
                }

                metadata = lowercase;
            }

            return Response.FromValue(BlobsModelFactory.BlobProperties(eTag: etag, metadata: metadata), null!);
        }

        public override async Task<Response<BlobDownloadStreamingResult>> DownloadStreamingAsync(
            BlobDownloadOptions? options = null,
            CancellationToken cancellationToken = default)
        {
            await ObserveRequestAsync(cancellationToken);
            var content = Content ?? new MemoryStream(BinaryData.FromObjectAsJson(new TestState { Value = 7 }).ToArray());
            var details = BlobsModelFactory.BlobDownloadDetails(
                contentLength: ContentLength ?? content.Length,
                eTag: new ETag(CurrentETag));
            return Response.FromValue(BlobsModelFactory.BlobDownloadStreamingResult(content, details), null!);
        }

        public override async Task<Response<BlobContentInfo>> UploadAsync(
            BinaryData content,
            BlobUploadOptions options,
            CancellationToken cancellationToken = default)
        {
            Conditions = options.Conditions;
            RecordObservedUpdateToken(options);
            await ObserveRequestAsync(cancellationToken);
            ThrowIfContainerMissing();
            if (NextUploadException is { } exception)
            {
                NextUploadException = null;
                throw exception;
            }

            var response = CommitUpload(content, options);
            if (FailFirstUploadAfterCommit)
            {
                FailFirstUploadAfterCommit = false;
                throw CreateCommitConflict(options.Conditions);
            }

            return response;
        }

        public override async Task<Response<BlobContentInfo>> UploadAsync(
            Stream content,
            BlobUploadOptions options,
            CancellationToken cancellationToken = default)
        {
            Conditions = options.Conditions;
            RecordObservedUpdateToken(options);
            await ObserveRequestAsync(cancellationToken);
            ThrowIfContainerMissing();
            if (NextUploadException is { } exception)
            {
                NextUploadException = null;
                throw exception;
            }

            var uploadedContent = await BinaryData.FromStreamAsync(content, cancellationToken);
            var response = CommitUpload(uploadedContent, options);
            if (FailFirstUploadAfterCommit)
            {
                FailFirstUploadAfterCommit = false;
                throw CreateCommitConflict(options.Conditions);
            }

            return response;
        }

        private void RecordObservedUpdateToken(BlobUploadOptions options)
        {
            string? token = null;
            options.Metadata?.TryGetValue("OrleansUpdateToken", out token);
            ObservedUpdateTokens.Add(token);
        }

        public override async Task<Response<bool>> DeleteIfExistsAsync(
            DeleteSnapshotsOption snapshotsOption = DeleteSnapshotsOption.None,
            BlobRequestConditions? conditions = null,
            CancellationToken cancellationToken = default)
        {
            Conditions = conditions;
            await ObserveRequestAsync(cancellationToken);
            if (NextUploadException is { } exception)
            {
                NextUploadException = null;
                throw exception;
            }

            return Response.FromValue(true, null!);
        }

        private async Task ObserveRequestAsync(CancellationToken cancellationToken)
        {
            RequestTokens.Add(cancellationToken);
            if (OnRequest is { } request)
            {
                await request(cancellationToken);
            }
        }

        private void ThrowIfContainerMissing()
        {
            if (FailFirstUploadWithMissingContainer)
            {
                FailFirstUploadWithMissingContainer = false;
                throw new RequestFailedException(404, "Container missing.", "ContainerNotFound", null);
            }
        }

        private static RequestFailedException CreateCommitConflict(BlobRequestConditions? conditions)
            => conditions?.IfNoneMatch == ETag.All
                ? new RequestFailedException(409, "Blob already exists.", "BlobAlreadyExists", null)
                : new RequestFailedException(412, "Condition failed.", "ConditionNotMet", null);

        private Response<BlobContentInfo> CommitUpload(BinaryData content, BlobUploadOptions options)
        {
            UploadedContent = content;
            StoredMetadata = options.Metadata;
            var uploadCount = ++UploadCount;
            CurrentETag = uploadCount == 1 ? StoredETag : $"\"stored-etag-{uploadCount}\"";

            if (CorruptStoredHashAfterCommit && StoredMetadata is not null)
            {
                StoredMetadata = new Dictionary<string, string>(StoredMetadata)
                {
                    ["ContentSha256"] = "invalid-hash",
                };
            }

            return Response.FromValue(BlobsModelFactory.BlobContentInfo(new ETag(CurrentETag), default, null, null, null, null, 0), null!);
        }
    }

    private sealed class TokenTrackingStream() : MemoryStream(BinaryData.FromObjectAsJson(new TestState { Value = 7 }).ToArray())
    {
        public List<CancellationToken> Tokens { get; } = [];

        public Func<CancellationToken, Task>? OnRead { get; init; }

        public bool Disposed { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await ObserveReadAsync(cancellationToken);
            return await base.ReadAsync(buffer, cancellationToken);
        }

        public override async Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            await ObserveReadAsync(cancellationToken);
            await base.CopyToAsync(destination, bufferSize, cancellationToken);
        }

        private async Task ObserveReadAsync(CancellationToken cancellationToken)
        {
            Tokens.Add(cancellationToken);
            if (OnRead is { } read)
            {
                await read(cancellationToken);
            }
        }

        protected override void Dispose(bool disposing)
        {
            Disposed = true;
            base.Dispose(disposing);
        }
    }

    private sealed class TestLogger : ILogger<AzureBlobGrainStorage>
    {
        public List<Exception> Errors { get; } = [];

        public List<(EventId EventId, string Message)> Warnings { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel == LogLevel.Error)
            {
                Assert.NotNull(exception);
                Errors.Add(exception);
            }
            else if (logLevel == LogLevel.Warning)
            {
                Warnings.Add((eventId, formatter(state, exception)));
            }
        }
    }
}
