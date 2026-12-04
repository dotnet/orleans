using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Linq;
using System.Reflection;
using System.Net;
using System.Net.Sockets;
using System.IO;
using System.Security.Cryptography.X509Certificates;
using System.Threading.Channels;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using Orleans.Configuration;
using Orleans.Connections;
using Orleans.Connections.Transport;
using Orleans.Connections.Transport.Streams;
using Orleans.Connections.Transport.Sockets;
using Orleans.Connections.Transport.Security;
using Orleans.Messaging;
using Orleans.Placement.Repartitioning;
using Orleans.Runtime;
using Orleans.Runtime.Messaging;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Cloning;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Session;
using TestExtensions;
using Xunit;
using SslApplicationProtocol = System.Net.Security.SslApplicationProtocol;
using SslClientAuthenticationOptions = System.Net.Security.SslClientAuthenticationOptions;
using SslStream = System.Net.Security.SslStream;

namespace Orleans.Core.Tests.Networking;

[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Runtime")]
[TestCategory("BVT")]
public class MessageTransportLifecycleTests
{
    [Fact]
    public void ConnectionOptions_CloseConnectionTimeout_HasCorrectDefault()
    {
        var options = new ConnectionOptions();
        Assert.Equal(TimeSpan.FromSeconds(30), options.CloseConnectionTimeout);
    }

    [Fact]
    public void ConnectionOptions_CloseConnectionTimeout_CanBeModified()
    {
        var options = new ConnectionOptions();
        var customTimeout = TimeSpan.FromSeconds(60);

        options.CloseConnectionTimeout = customTimeout;

        Assert.Equal(customTimeout, options.CloseConnectionTimeout);
    }

    [Fact]
    public void ConnectionOptions_CloseConnectionTimeout_CanBeSetToShortValue()
    {
        var options = new ConnectionOptions();
        var shortTimeout = TimeSpan.FromMilliseconds(100);

        options.CloseConnectionTimeout = shortTimeout;

        Assert.Equal(shortTimeout, options.CloseConnectionTimeout);
    }

    [Fact]
    public void ConnectionClosedException_HasProperMessage()
    {
        var message = "Test close reason";
        var exception = new ConnectionClosedException(message);

        Assert.Equal(message, exception.Message);
    }

    [Fact]
    public void ConnectionClosedException_PreservesInnerException()
    {
        var innerException = new InvalidOperationException("Inner error");
        var exception = new ConnectionClosedException("Outer", innerException);

        Assert.Equal(innerException, exception.InnerException);
    }

    [Fact]
    public void ConnectionAbortedException_HasProperMessage()
    {
        var message = "Test abort reason";
        var exception = new ConnectionAbortedException(message);

        Assert.Equal(message, exception.Message);
    }

    [Fact]
    public void ConnectionAbortedException_PreservesInnerException()
    {
        var innerException = new InvalidOperationException("Inner error");
        var exception = new ConnectionAbortedException("Outer", innerException);

        Assert.Equal(innerException, exception.InnerException);
    }

    [Fact]
    public void ConnectionOptions_DEFAULT_CLOSECONNECTION_TIMEOUT_HasCorrectValue()
    {
        Assert.Equal(TimeSpan.FromSeconds(30), ConnectionOptions.DEFAULT_CLOSECONNECTION_TIMEOUT);
    }

    [Fact]
    public void MessageSerializer_Write_PreservesBufferedRawResponseForRetry()
    {
        using var serviceProvider = CreateServiceProvider();
        var sessionPool = serviceProvider.GetRequiredService<SerializerSessionPool>();
        var serializer = new MessageSerializer(sessionPool, new SiloMessagingOptions());
        var shared = CreateMessageHandlerShared(serviceProvider);
        using var bodyWriter = new ArcBufferWriter();
        byte[] bodyBytes = [1, 2, 3, 4];
        bodyWriter.Write(bodyBytes);

        var readRequest = new MessageReadRequest(shared);
        readRequest._originalResponseType = Message.ResponseTypes.Success;
        readRequest.Body = bodyWriter.ConsumeSlice(bodyBytes.Length);
        typeof(MessageReadRequest).GetField("_bodyLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, bodyBytes.Length);

        var message = new Message
        {
            Direction = Message.Directions.Response,
            Result = Message.ResponseTypes.Success,
            BodyObject = readRequest
        };

        using var firstOutput = new ArcBufferWriter();
        using var secondOutput = new ArcBufferWriter();
        var firstLengths = serializer.Write(firstOutput, message);
        var secondLengths = serializer.Write(secondOutput, message);

        Assert.Equal(bodyBytes.Length, firstLengths.BodyLength);
        Assert.Equal(firstLengths, secondLengths);
        var firstBytes = new byte[firstOutput.Length];
        var secondBytes = new byte[secondOutput.Length];
        firstOutput.Peek(firstBytes);
        secondOutput.Peek(secondBytes);
        Assert.Equal(firstBytes, secondBytes);
        Assert.Equal(bodyBytes, firstBytes[firstLengths.HeaderLength..(firstLengths.HeaderLength + firstLengths.BodyLength)]);
        Assert.Same(readRequest, message._bodyObject);
        message.Dispose();
    }

    [Fact]
    public void MessageSerializer_ReadCacheInvalidationHeaders_ConsumesAllEntriesAndRetainsLimit()
    {
        using var serviceProvider = CreateServiceProvider();
        var serializer = new MessageSerializer(serviceProvider.GetRequiredService<SerializerSessionPool>(), new SiloMessagingOptions());
        var entries = Enumerable.Range(0, Message.MaxCacheInvalidationHeaderEntries + 2)
            .Select(static i =>
            {
                var grainId = GrainId.Create("test", i.ToString());
                return new GrainAddressCacheUpdate(
                    new GrainAddress
                    {
                        GrainId = grainId,
                        ActivationId = ActivationId.NewId(),
                        SiloAddress = SiloAddress.New(IPAddress.Loopback, 10_000 + i, i + 1)
                    },
                    validAddress: null);
            })
            .ToList();
        var message = new Message { CacheInvalidationHeader = entries };
        using var buffer = new ArcBufferWriter();
        var (headerLength, _) = serializer.Write(buffer, message);
        var shared = CreateMessageHandlerShared(serviceProvider);
        var readRequest = new MessageReadRequest(shared);
        readRequest.Headers = buffer.ConsumeSlice(headerLength);
        typeof(MessageReadRequest).GetField("_headerLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, headerLength);

        serializer.ReadHeaders(readRequest, out var deserialized);

        var invalidationHeader = Assert.IsType<List<GrainAddressCacheUpdate>>(deserialized.CacheInvalidationHeader);
        Assert.Equal(Message.MaxCacheInvalidationHeaderEntries, invalidationHeader.Count);
        Assert.Equal(entries.Take(Message.MaxCacheInvalidationHeaderEntries).Select(static entry => entry.GrainId),
            invalidationHeader.Select(static entry => entry.GrainId));
        readRequest.Reset();
    }

    public static TheoryData<string> WellKnownRequestContextKeys =>
    [
        "traceparent",
        "tracestate",
        "baggage",
        RequestContext.CALL_CHAIN_REENTRANCY_HEADER,
        RequestContext.PING_APPLICATION_HEADER,
    ];

    [Theory]
    [MemberData(nameof(WellKnownRequestContextKeys))]
    public void MessageSerializer_ReadHeaders_ReusesWellKnownRequestContextKeys(string key)
    {
        // Write a copy, so that only a key reused by the reader is the same instance.
        var deserialized = RoundTripRequestContext(new() { [new string(key.AsSpan())] = "value" });

        Assert.Same(key, Assert.Single(deserialized).Key);
    }

    [Theory]
    [InlineData("traceparenx")]
    [InlineData("#CCX")]
    [InlineData("#CCRx")]
    [InlineData("custom")]
    [InlineData("custom-request-context-key")]
    [InlineData("")]
    public void MessageSerializer_ReadHeaders_ReadsOtherRequestContextKeys(string key)
    {
        var deserialized = RoundTripRequestContext(new() { [key] = "value" });

        Assert.Equal(key, Assert.Single(deserialized).Key);
    }

    [Fact]
    public void MessageSerializer_ReadHeaders_ReadsWellKnownRequestContextKeyAcrossSegments()
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        using var message = new Message { RequestContextData = new() { [new string("traceparent".AsSpan())] = "value" } };
        using var frame = new ArcBufferWriter();
        MessageFrames.Write(services.GetRequiredService<MessageSerializer>(), frame, message);
        byte[] frameBytes;
        using (var slice = frame.ConsumeSlice(frame.Length))
        {
            frameBytes = slice.ToArray();
        }

        var keyIndex = frameBytes.AsSpan().IndexOf("traceparent"u8);
        Assert.True(keyIndex > 0);
        var splitOffset = keyIndex + 5;
        var padding = ArcBufferWriter.MinimumPageSize - splitOffset;

        using var multiSegment = new ArcBufferWriter();
        multiSegment.Write(new byte[padding]);
        multiSegment.AdvanceReader(padding);
        multiSegment.Write(frameBytes);

        using var deserialized = MessageFrames.Read(shared, multiSegment);
        var entry = Assert.Single(Assert.IsType<Dictionary<string, object>>(deserialized.RequestContextData));
        Assert.Equal("traceparent", entry.Key);
        Assert.Equal("value", entry.Value);
    }

    [Fact]
    public void MessageSerializer_ReadHeaders_RejectsNullRequestContextKey()
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        using var frame = CreateMalformedRequestContextKeyFrame(services, rawKeyLength: 0);

        Assert.Throws<InvalidMessageFrameException>(() => MessageFrames.Read(shared, frame));
    }

    [Theory]
    [InlineData((uint)int.MaxValue)]
    [InlineData(0x8000_0001u)]
    public void MessageSerializer_ReadHeaders_RejectsOverflowingRequestContextKeyLength(uint rawKeyLength)
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        using var frame = CreateMalformedRequestContextKeyFrame(services, rawKeyLength);

        Assert.Throws<IndexOutOfRangeException>(() => MessageFrames.Read(shared, frame));
    }

    private static Dictionary<string, object> RoundTripRequestContext(Dictionary<string, object> requestContext)
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        using var message = new Message { RequestContextData = requestContext };
        using var frame = new ArcBufferWriter();
        MessageFrames.Write(services.GetRequiredService<MessageSerializer>(), frame, message);

        using var deserialized = MessageFrames.Read(shared, frame);
        return Assert.IsType<Dictionary<string, object>>(deserialized.RequestContextData);
    }

    private static ArcBufferWriter CreateMalformedRequestContextKeyFrame(IServiceProvider services, uint rawKeyLength)
    {
        var serializer = services.GetRequiredService<MessageSerializer>();
        using var emptyContextMessage = new Message { RequestContextData = new() };
        using var rawHeader = new ArcBufferWriter();
        var (emptyHeaderLength, _) = serializer.Write(rawHeader, emptyContextMessage);
        byte[] headerPrefix;
        using (var headerSlice = rawHeader.ConsumeSlice(emptyHeaderLength))
        {
            var headerBytes = headerSlice.ToArray();
            // RequestContext is written last; an empty dictionary ends with VarUInt32(0) == 0x01.
            Assert.Equal(1, headerBytes[^1]);
            headerPrefix = headerBytes[..^1];
        }

        using var malformedHeader = new ArcBufferWriter();
        malformedHeader.Write(headerPrefix);
        using var session = services.GetRequiredService<SerializerSessionPool>().GetSession();
        var writer = Writer.Create(malformedHeader, session);
        writer.WriteVarUInt32(1);
        writer.WriteVarUInt32(rawKeyLength);
        writer.Commit();

        var frame = new ArcBufferWriter();
        var framing = frame.GetSpan(Message.LENGTH_HEADER_SIZE);
        BinaryPrimitives.WriteInt32LittleEndian(framing, malformedHeader.Length);
        BinaryPrimitives.WriteInt32LittleEndian(framing[sizeof(int)..], 0);
        frame.AdvanceWriter(Message.LENGTH_HEADER_SIZE);
        using (var malformedHeaderSlice = malformedHeader.ConsumeSlice(malformedHeader.Length))
        {
            frame.Write(malformedHeaderSlice.ToArray());
        }

        return frame;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MessageSerializer_RejectsNullCacheInvalidationEntries(bool beyondRetainedLimit)
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        var entries = Enumerable.Range(0, Message.MaxCacheInvalidationHeaderEntries + 2)
            .Select(i => new GrainAddressCacheUpdate(new GrainAddress { GrainId = GrainId.Create("test", i.ToString()) }, validAddress: null))
            .ToList();
        entries[beyondRetainedLimit ? entries.Count - 1 : 0] = null!;
        using var message = new Message { CacheInvalidationHeader = entries, BodyObject = "body" };
        using var frame = new ArcBufferWriter();
        MessageFrames.Write(services.GetRequiredService<MessageSerializer>(), frame, message);

        Assert.Throws<InvalidMessageFrameException>(() => MessageFrames.Read(shared, frame));
    }

    [Fact]
    public void MessageFactory_ResponseTimeToLive_IsSerialized()
    {
        using var serviceProvider = CreateServiceProvider();
        var serializer = new MessageSerializer(serviceProvider.GetRequiredService<SerializerSessionPool>(), new SiloMessagingOptions());
        var shared = CreateMessageHandlerShared(serviceProvider);
        var factory = new MessageFactory(
            serviceProvider.GetRequiredService<DeepCopier>(),
            NullLogger<MessageFactory>.Instance,
            shared.MessagingTrace);
        var request = new Message { TimeToLive = TimeSpan.FromMinutes(1) };
        var response = factory.CreateResponseMessage(request);
        using var buffer = new ArcBufferWriter();
        var (headerLength, _) = serializer.Write(buffer, response);
        var readRequest = new MessageReadRequest(shared);
        readRequest.Headers = buffer.ConsumeSlice(headerLength);
        typeof(MessageReadRequest).GetField("_headerLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, headerLength);

        serializer.ReadHeaders(readRequest, out var deserialized);

        Assert.NotNull(deserialized.TimeToLive);
        readRequest.Reset();
    }

    [Fact]
    public void Message_DeserializeRequestBodyFailure_ReturnsReadRequestOnce()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        using var bodyWriter = new ArcBufferWriter();
        bodyWriter.Write([0xff]);
        var readRequest = new MessageReadRequest(shared);
        readRequest.Body = bodyWriter.ConsumeSlice(1);
        typeof(MessageReadRequest).GetField("_bodyLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, 1);
        var message = new Message { Direction = Message.Directions.Request };
        message.SetMessageReadRequest(readRequest);

        Assert.ThrowsAny<Exception>(() => _ = message.BodyObject);
        Assert.Null(message._bodyObject);
        message.Dispose();

        var first = shared.GetReceiveMessageHandler();
        var second = shared.GetReceiveMessageHandler();
        Assert.Same(readRequest, first);
        Assert.NotSame(first, second);
        first.Reset();
        second.Reset();
    }

    [Fact]
    public void Message_Dispose_ReleasesLazyBodyBuffer()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        using var bodyWriter = new ArcBufferWriter();
        bodyWriter.Write([1, 2, 3]);
        var readRequest = new MessageReadRequest(shared);
        readRequest.Body = bodyWriter.ConsumeSlice(3);
        typeof(MessageReadRequest).GetField("_bodyLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, 3);
        var message = new Message();
        message.SetMessageReadRequest(readRequest);

        message.Dispose();

        Assert.Null(message._bodyObject);
        Assert.Equal(0, readRequest.BodyLength);
        Assert.Equal(0, readRequest.Body.Length);
    }

    [Theory]
    [InlineData((int)Message.Directions.Request, (int)Message.ResponseTypes.None)]
    [InlineData((int)Message.Directions.Response, (int)Message.ResponseTypes.Success)]
    public void Message_Formatting_PreservesLazyBodyAndResponseType(int directionValue, int responseTypeValue)
    {
        var direction = (Message.Directions)directionValue;
        var responseType = (Message.ResponseTypes)responseTypeValue;
        using var serviceProvider = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(serviceProvider);
        using var bodyWriter = new ArcBufferWriter();
        bodyWriter.Write([0xff]);
        var readRequest = new MessageReadRequest(shared);
        readRequest._originalResponseType = responseType;
        readRequest.Body = bodyWriter.ConsumeSlice(1);
        typeof(MessageReadRequest).GetField("_bodyLength", BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(readRequest, 1);
        using var message = new Message { Direction = direction, Result = responseType };
        message.SetMessageReadRequest(readRequest);

        Assert.Contains("<serialized>", message.ToString());
        Assert.Contains("<serialized>", message.ToString());
        Assert.Same(readRequest, message._bodyObject);
        Assert.Equal(responseType, message.Result);
        Assert.Equal([0xff], readRequest.Body.ToArray());

        using var serializer = new MessageSerializer(serviceProvider.GetRequiredService<SerializerSessionPool>(), new SiloMessagingOptions());
        using var output = new ArcBufferWriter();
        var lengths = serializer.Write(output, message);
        Assert.Equal(1, lengths.BodyLength);

        if (direction == Message.Directions.Request)
        {
            Assert.ThrowsAny<Exception>(() => _ = message.BodyObject);
        }
    }

    [Fact]
    public void MessageHandlerShared_DoesNotReuseSerializersAcrossInstances()
    {
        using var firstServiceProvider = CreateServiceProvider();
        using var secondServiceProvider = CreateServiceProvider();
        var first = CreateMessageHandlerShared(firstServiceProvider);
        var second = CreateMessageHandlerShared(secondServiceProvider);

        var serializer = first.GetMessageSerializer();
        first.Return(serializer);
        var other = second.GetMessageSerializer();

        Assert.NotSame(serializer, other);
        second.Return(other);
    }

    [Fact]
    public async Task ConnectionCommon_ConcurrentHandlerAcquisitionResolvesOnce()
    {
        using var services = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(services);
        var common = CreateConnectionCommon(services, shared);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var acquisitions = Enumerable.Range(0, 16).Select(_ => Task.Run(async () =>
        {
            await start.Task;
            return common.MessageHandlerShared;
        }, TestContext.Current.CancellationToken)).ToArray();

        start.SetResult();
        var results = await Task.WhenAll(acquisitions).WaitAsync(TestContext.Current.CancellationToken);

        Assert.All(results, result => Assert.Same(shared, result));
        Assert.Same(shared, common.MessageHandlerShared);
        common.ServiceProvider.Received(1).GetService(typeof(MessageHandlerShared));
    }

    [Fact]
    public void MessageHandlerShared_DoesNotReuseHandlersAcrossInstances()
    {
        using var firstServiceProvider = CreateServiceProvider();
        using var secondServiceProvider = CreateServiceProvider();
        var first = CreateMessageHandlerShared(firstServiceProvider);
        var second = CreateMessageHandlerShared(secondServiceProvider);

        var readHandler = first.GetReceiveMessageHandler();
        first.Return(readHandler);
        var otherReadHandler = second.GetReceiveMessageHandler();

        Assert.NotSame(readHandler, otherReadHandler);
        second.Return(otherReadHandler);

        var writeHandler = first.GetSendMessageHandler();
        first.Return(writeHandler);
        var otherWriteHandler = second.GetSendMessageHandler();

        Assert.NotSame(writeHandler, otherWriteHandler);
        second.Return(otherWriteHandler);
    }

    [Fact]
    public void MessageHandlerShared_RejectsHandlerAcquisitionAfterDispose()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        shared.Dispose();

        Assert.Throws<ObjectDisposedException>(() => shared.GetSendMessageHandler());
        Assert.Throws<ObjectDisposedException>(() => shared.GetReceiveMessageHandler());
    }

    [Fact]
    public async Task MessageHandlerShared_DisposeWaitsForBorrowedSerializer()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        var serializer = shared.GetMessageSerializer();

        var disposeTask = Task.Run(shared.Dispose, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        Assert.False(disposeTask.IsCompleted);

        shared.Return(serializer);

        await disposeTask.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => shared.GetMessageSerializer());
    }

    [Fact]
    public async Task Connection_CloseAsyncWaitsForActiveSendWorker()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        var connectionShared = CreateConnectionCommon(serviceProvider, shared);
        await using var transport = new CapturingTransport();
        using var connection = new BlockingSendConnection(
            transport,
            connectionShared,
            shared.MessageCenter,
            TestContext.Current.CancellationToken);
        connection.Send(new Message());
        await connection.PrepareEntered.WaitAsync(TestContext.Current.CancellationToken);

        var closeTask = connection.CloseAsync(null);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        Assert.False(closeTask.IsCompleted);

        connection.ReleaseSend();
        await closeTask.WaitAsync(TestContext.Current.CancellationToken);

        shared.Dispose();
    }

    [Theory]
    [InlineData(nameof(ConnectionClosedException), LogLevel.Information)]
    [InlineData(nameof(ConnectionAbortedException), LogLevel.Error)]
    [InlineData(nameof(OperationCanceledException), LogLevel.Error)]
    [InlineData(nameof(InvalidOperationException), LogLevel.Error)]
    public async Task MessageWriteRequest_TransportCloseReroutesPendingMessages(string exceptionType, LogLevel expectedLogLevel)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var serviceProvider = CreateServiceProvider();
        var logger = Substitute.For<ILogger>();
        logger.IsEnabled(Arg.Any<LogLevel>()).Returns(true);
        var loggerFactory = Substitute.For<ILoggerFactory>();
        loggerFactory.CreateLogger("Orleans.Connections").Returns(logger);
        using var shared = CreateMessageHandlerShared(serviceProvider, loggerFactory);
        await using var transport = new CancelableTransport();
        var connection = new RetryTrackingConnection(transport, CreateConnectionCommon(serviceProvider, shared), shared.MessageCenter);
        using var first = new Message { Direction = Message.Directions.Request, BodyObject = new byte[] { 1 } };
        using var second = new Message { Direction = Message.Directions.Response, BodyObject = new byte[] { 2 } };
        var request = shared.GetSendMessageHandler(connection);
        request.WriteMessage(first);
        request.WriteMessage(second);
        request.CompleteWriting();
        Assert.True(transport.EnqueueWrite(request));
        Exception error = exceptionType switch
        {
            nameof(ConnectionClosedException) => new ConnectionClosedException(),
            nameof(ConnectionAbortedException) => new ConnectionAbortedException(),
            nameof(OperationCanceledException) => new OperationCanceledException(),
            nameof(InvalidOperationException) => new InvalidOperationException(),
            _ => throw new ArgumentOutOfRangeException(nameof(exceptionType))
        };

        await transport.CloseAsync(error, cancellationToken);

        var retries = new[]
        {
            await connection.Retries.Reader.ReadAsync(cancellationToken),
            await connection.Retries.Reader.ReadAsync(cancellationToken)
        };
        foreach (var message in new[] { first, second })
        {
            var retried = Assert.Single(retries, retry => ReferenceEquals(message, retry.Message));
            Assert.Same(error, retried.Error);
        }

        Assert.False(connection.Retries.Reader.TryRead(out _));
        Assert.Equal(0, connection.SentMessageCount);
        Assert.Equal(new byte[] { 1 }, Assert.IsType<byte[]>(first.BodyObject));
        Assert.Equal(new byte[] { 2 }, Assert.IsType<byte[]>(second.BodyObject));
        var reused = shared.GetSendMessageHandler();
        Assert.Same(request, reused);
        Assert.Equal(0, reused.MessageCount);
        Assert.Equal(0, reused.Buffers.Length);
        reused.Reset();

        var log = Assert.Single(logger.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && ReferenceEquals(call.GetArguments()[3], error));
        Assert.Equal(expectedLogLevel, log.GetArguments()[0]);
        Assert.DoesNotContain(logger.ReceivedCalls(), call =>
            call.GetMethodInfo().Name == nameof(ILogger.Log)
            && (LogLevel)call.GetArguments()[0]! > expectedLogLevel);

        await connection.CloseAsync(null).WaitAsync(cancellationToken);
    }

    [Fact]
    public async Task MessageHandlerShared_DisposeWaitsForQueuedSendWorker()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        var connectionShared = CreateConnectionCommon(serviceProvider, shared);
        await using var transport = new CapturingTransport();
        using var connection = new BlockingSendConnection(
            transport,
            connectionShared,
            shared.MessageCenter,
            TestContext.Current.CancellationToken);
        connection.Send(new Message());
        await connection.PrepareEntered.WaitAsync(TestContext.Current.CancellationToken);

        var disposeTask = Task.Run(shared.Dispose, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        Assert.False(disposeTask.IsCompleted);

        connection.ReleaseSend();
        await disposeTask.WaitAsync(TestContext.Current.CancellationToken);
        await connection.CloseAsync(null).WaitAsync(TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task MessageHandlerShared_DisposeAllowsLeasedSendWorkToFinish()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        Assert.True(shared.TryAcquireSendWork());

        var disposeTask = Task.Run(shared.Dispose, TestContext.Current.CancellationToken);
        await Task.Delay(TimeSpan.FromMilliseconds(50), TestContext.Current.CancellationToken);
        Assert.False(disposeTask.IsCompleted);

        var request = shared.GetSendMessageHandler();
        request.Reset();
        shared.ReleaseSendWork();

        await disposeTask.WaitAsync(TestContext.Current.CancellationToken);
        Assert.Throws<ObjectDisposedException>(() => shared.GetSendMessageHandler());
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(1, -1)]
    public void MessageSerializer_ValidateFrameLengths_RejectsMalformedLengths(int headerLength, int bodyLength)
    {
        using var serviceProvider = CreateServiceProvider();
        var serializer = new MessageSerializer(serviceProvider.GetRequiredService<SerializerSessionPool>(), new SiloMessagingOptions());

        Assert.Throws<InvalidMessageFrameException>(() => serializer.ValidateFrameLengths(headerLength, bodyLength));
    }

    [Fact]
    public void MessageSerializer_ValidateFrameLengths_RejectsOverflow()
    {
        using var serviceProvider = CreateServiceProvider();
        var serializer = new MessageSerializer(
            serviceProvider.GetRequiredService<SerializerSessionPool>(),
            new SiloMessagingOptions { MaxMessageHeaderSize = int.MaxValue, MaxMessageBodySize = int.MaxValue });

        Assert.Throws<InvalidMessageFrameException>(() => serializer.ValidateFrameLengths(int.MaxValue, int.MaxValue));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageWriteRequest_RetriedMessages_PreservePayloadsAfterTransportConsumption(bool refuseEnqueue)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var serviceProvider = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(serviceProvider);
        await using var transport = new CapturingTransport();
        var connection = new RetryTrackingConnection(transport, CreateConnectionCommon(serviceProvider, shared), shared.MessageCenter);
        var payload = Enumerable.Repeat((byte)0x5A, 20_000).ToArray();
        using var requestMessage = new Message { Direction = Message.Directions.Request, BodyObject = CreateBuffer() };
        using var response = new Message { Direction = Message.Directions.Response, BodyObject = Orleans.Serialization.Invocation.Response.FromResult(42) };
        using var bodyless = new Message { Direction = Message.Directions.Response };
        Message[] messages = [requestMessage, response, bodyless];
        foreach (var message in messages)
        {
            message.RequestContextData = new() { ["payload"] = CreateBuffer() };
            message.TimeToLive = TimeSpan.FromHours(1);
        }

        var target = SiloAddress.New(IPAddress.Loopback, 12345, 1);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            await using var failingTransport = new CancelableTransport();
            var write = WriteMessages();
            foreach (var message in messages)
            {
                message.TargetSilo = target;
                message.ForwardCount++;
                message.TimeToLive = TimeSpan.FromMinutes(1);
            }

            if (refuseEnqueue)
            {
                await failingTransport.CloseAsync(null, cancellationToken);
                Assert.False(failingTransport.EnqueueWrite(write));
                write.RerouteMessages(error: null);
            }
            else
            {
                Assert.True(failingTransport.EnqueueWrite(write));
                // Real transports consume and release the buffers before reporting a failed write.
                write.Buffers.ConsumeSlice(write.Buffers.Length).Dispose();
                Assert.Equal(0, write.Buffers.Length);
                await failingTransport.CloseAsync(new ConnectionClosedException(), cancellationToken);
            }

            var retries = new List<Message>();
            foreach (var _ in messages)
            {
                retries.Add((await connection.Retries.Reader.ReadAsync(cancellationToken)).Message);
            }

            Assert.All(messages, message => Assert.Single(retries, retry => ReferenceEquals(message, retry)));
            Assert.All(messages, message => Assert.InRange(message.TimeToLive!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1)));
            Assert.False(connection.Retries.Reader.TryRead(out _));
            Assert.IsType<MessageReadRequest>(requestMessage._bodyObject);
            Assert.IsType<MessageReadRequest>(response._bodyObject);
            Assert.Null(bodyless._bodyObject);
        }

        // Retransmit without decoding any body locally, then read the frames as their destination does.
        Assert.True(transport.EnqueueWrite(WriteMessages()));
        Assert.Equal(messages.Length, connection.SentMessageCount);
        Assert.All(messages, message => Assert.Null(message._bodyObject));
        var offset = 0;
        for (var i = 0; i < messages.Length; i++)
        {
            var bytes = transport.Written!.AsSpan(offset);
            var length = Message.LENGTH_HEADER_SIZE + BinaryPrimitives.ReadInt32LittleEndian(bytes) + BinaryPrimitives.ReadInt32LittleEndian(bytes[sizeof(int)..]);
            using var frame = new ArcBufferWriter();
            frame.Write(bytes[..length]);
            using var received = MessageFrames.Read(shared, frame);
            using var contextPayload = Assert.IsType<PooledBuffer>(Assert.IsType<Dictionary<string, object>>(received.RequestContextData)["payload"]);
            Assert.Equal(payload, contextPayload.ToArray());
            Assert.Equal(target, received.TargetSilo);
            Assert.Equal(2, received.ForwardCount);
            Assert.InRange(received.TimeToLive!.Value, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(1));
            if (i == 0)
            {
                using var receivedPayload = Assert.IsType<PooledBuffer>(received.BodyObject);
                Assert.Equal(payload, receivedPayload.ToArray());
            }
            else if (i == 1)
            {
                Assert.Equal(42, Assert.IsAssignableFrom<Orleans.Serialization.Invocation.Response>(received.BodyObject).Result);
            }
            else
            {
                Assert.Null(received.BodyObject);
            }

            offset += length;
        }

        Assert.Equal(transport.Written!.Length, offset);

        await connection.CloseAsync(null).WaitAsync(cancellationToken);

        PooledBuffer CreateBuffer()
        {
            var buffer = new PooledBuffer();
            buffer.Write(payload);
            return buffer;
        }

        MessageWriteRequest WriteMessages()
        {
            var write = shared.GetSendMessageHandler(connection);
            foreach (var message in messages)
            {
                write.WriteMessage(message);
            }

            write.CompleteWriting();
            return write;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MessageWriteRequest_TimeoutDuringRetrySerialization_PreservesTheSerializedBody(bool loggingEnabled)
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var services = CreateServiceProvider();
        using var loggerFactory = new FormattingLoggerFactory(loggingEnabled);
        using var shared = CreateMessageHandlerShared(services, loggerFactory);
        await using var transport = new CapturingTransport();
        var connection = new RetryTrackingConnection(transport, CreateConnectionCommon(services, shared), shared.MessageCenter);
        var payload = Enumerable.Repeat((byte)0x5A, 20_000).ToArray();
        var body = new PooledBuffer();
        body.Write(payload);
        using var message = new Message { Direction = Message.Directions.Request, BodyObject = body };
        var completion = new DiagnosticResponseCompletion();
        var callback = new CallbackData(
            new SharedCallbackData(_ => { }, loggerFactory.CreateLogger<CallbackData>(), TimeProvider.System, TimeSpan.FromSeconds(1),
                cancelOnTimeout: false, waitForCancellationAcknowledgement: false, cancellationManager: null,
                new ApplicationRequestInstruments(services.GetRequiredService<OrleansInstruments>())),
            completion, message);
        var first = shared.GetSendMessageHandler(connection);
        first.WriteMessage(message);
        first.CompleteWriting();
        first.Buffers.ConsumeSlice(first.Buffers.Length).Dispose();
        first.RerouteMessages(error: null);
        Assert.Same(message, (await connection.Retries.Reader.ReadAsync(cancellationToken)).Message);
        var savedBody = Assert.IsType<MessageReadRequest>(message._bodyObject);
        var expectedBytes = savedBody.Body.ToArray();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var gate = new RetrySerializationGate
        {
            OnWrite = () =>
            {
                entered.TrySetResult();
                release.Wait(cancellationToken);
            }
        };
        message.RequestContextData = new() { ["gate"] = gate };
        var retry = shared.GetSendMessageHandler(connection);
        var writing = Task.Run(() =>
        {
            retry.WriteMessage(message);
            retry.CompleteWriting();
        }, cancellationToken);
        try
        {
            // The serializer captured the body handler before serializing this header.
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            callback.OnTimeout();
            Assert.IsType<TimeoutException>(completion.Response.Exception);
            if (loggingEnabled)
            {
                Assert.Contains(loggerFactory.Messages, text => text.Contains("Response did not arrive on time", StringComparison.Ordinal));
            }

            Assert.Same(savedBody, message._bodyObject);
            Assert.Equal(expectedBytes, savedBody.Body.ToArray());
        }
        finally
        {
            release.Set();
            await writing.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
        }

        Assert.True(transport.EnqueueWrite(retry));
        using var frame = new ArcBufferWriter();
        frame.Write(transport.Written!);
        using var received = MessageFrames.Read(shared, frame);
        using var receivedBody = Assert.IsType<PooledBuffer>(received.BodyObject);
        Assert.Equal(payload, receivedBody.ToArray());
        Assert.Null(message._bodyObject);
        await connection.CloseAsync(null).WaitAsync(cancellationToken);
    }

    private sealed class FormattingLoggerFactory(bool enabled) : ILoggerFactory, ILogger
    {
        public System.Collections.Concurrent.ConcurrentQueue<string> Messages { get; } = new();
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) => throw new NotSupportedException();
        public void Dispose() { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => enabled;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Enqueue(formatter(state, exception));
    }

    private sealed class DiagnosticResponseCompletion : Orleans.Serialization.Invocation.IResponseCompletionSource
    {
        public Orleans.Serialization.Invocation.Response Response { get; private set; } = null!;
        public void Complete(Orleans.Serialization.Invocation.Response response) => Response = response;
        public void Complete() => Response = Orleans.Serialization.Invocation.Response.Completed;
    }

    [Fact]
    public void MigrationMessages_PreserveEachRequestsSerializedLifetime()
    {
        using var sourceServices = CreateServiceProvider();
        using var destinationServices = CreateServiceProvider();
        using var sourceShared = CreateMessageHandlerShared(sourceServices);
        using var destinationShared = CreateMessageHandlerShared(destinationServices);
        using var first = new Message { Direction = Message.Directions.Request, Id = new(1), BodyObject = "first" };
        using var second = new Message { Direction = Message.Directions.Request, Id = new(2), BodyObject = "second" };
        using var infinite = new Message { Direction = Message.Directions.Request, Id = new(3), BodyObject = "infinite" };
        first.TimeToLive = TimeSpan.FromMinutes(-1);
        second.TimeToLive = TimeSpan.FromMinutes(10);
        var serialized = false;
        first.RequestContextData = new()
        {
            ["gate"] = new RetrySerializationGate
            {
                OnWrite = () =>
                {
                    Assert.False(serialized);
                    serialized = true;
                    second.TimeToLive = TimeSpan.FromMinutes(4);
                }
            }
        };
        var package = CreateMigrationPackage(sourceServices, [first, second, infinite]);
        using var outer = new Message
        {
            Direction = Message.Directions.Request,
            BodyObject = package,
        };
        using var frame = new ArcBufferWriter();
        MessageFrames.Write(sourceServices.GetRequiredService<MessageSerializer>(), frame, outer);
        second.TimeToLive = TimeSpan.FromMinutes(-1);
        using var received = MessageFrames.Read(destinationShared, frame);
        var snapshot = Assert.IsType<GrainMigrationPackage>(received.BodyObject);
        Assert.True(serialized);
        Assert.True(second.IsExpired);
        Assert.Null(received.RequestContextData);
        try
        {
            Assert.Collection(snapshot.Requests!,
                request =>
                {
                    Assert.Equal(new CorrelationId(1), request.Id);
                    Assert.True(request.IsExpired);
                },
                request =>
                {
                    Assert.Equal(new CorrelationId(2), request.Id);
                    Assert.False(request.IsExpired);
                    Assert.InRange(request.TimeToLive!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(4));
                },
                request =>
                {
                    Assert.Equal(new CorrelationId(3), request.Id);
                    Assert.Null(request.TimeToLive);
                });
        }
        finally
        {
            package.MigrationContext.Dispose();
            snapshot.MigrationContext.Dispose();
            foreach (var request in snapshot.Requests!) request.Dispose();
        }
    }

    [Fact]
    public async Task MigrationMessages_TransportRetriesPreservePayloadAndSerializedLifetimes()
    {
        var cancellation = TestContext.Current.CancellationToken;
        using var sourceServices = CreateServiceProvider();
        using var destinationServices = CreateServiceProvider();
        using var sourceShared = CreateMessageHandlerShared(sourceServices);
        using var destinationShared = CreateMessageHandlerShared(destinationServices);
        await using var transport = new CapturingTransport();
        var connection = new RetryTrackingConnection(transport, CreateConnectionCommon(sourceServices, sourceShared), sourceShared.MessageCenter);
        using var shortRequest = new Message { Direction = Message.Directions.Request, BodyObject = "short" };
        using var longRequest = new Message { Direction = Message.Directions.Request, BodyObject = "long" };
        shortRequest.TimeToLive = TimeSpan.FromMinutes(-1);
        longRequest.TimeToLive = TimeSpan.FromMinutes(5);
        var package = CreateMigrationPackage(sourceServices, [shortRequest, longRequest]);
        var invocation = MessageFramesTests.CreateMigrationInvocation([package]);
        using var message = new Message
        {
            Direction = Message.Directions.Request,
            BodyObject = invocation,
        };
        byte[]? retained = null;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var write = sourceShared.GetSendMessageHandler(connection);
            write.WriteMessage(message);
            write.CompleteWriting();
            write.Buffers.ConsumeSlice(write.Buffers.Length).Dispose();
            longRequest.TimeToLive = TimeSpan.FromMinutes(-1);
            write.RerouteMessages(new ConnectionClosedException());
            Assert.Same(message, (await connection.Retries.Reader.ReadAsync(cancellation)).Message);
            var bytes = Assert.IsType<MessageReadRequest>(message._bodyObject).Body.ToArray();
            if (retained is null)
            {
                retained = bytes;
            }
            else
            {
                Assert.Equal(retained, bytes);
            }

            Assert.Null(message.RequestContextData);
        }

        var retry = sourceShared.GetSendMessageHandler(connection);
        retry.WriteMessage(message);
        retry.CompleteWriting();
        Assert.True(transport.EnqueueWrite(retry));
        using var frame = new ArcBufferWriter();
        frame.Write(transport.Written!);
        using var received = MessageFrames.Read(destinationShared, frame);
        Assert.Null(received.TimeToLive);
        Assert.Equal(retained, Assert.IsType<MessageReadRequest>(received._bodyObject).Body.ToArray());
        Assert.Null(received.RequestContextData);
        var receivedInvocation = Assert.IsAssignableFrom<IInvokable>(received.BodyObject);
        var snapshot = Assert.Single(Assert.IsType<List<GrainMigrationPackage>>(receivedInvocation.GetArgument(0)));
        try
        {
            Assert.Collection(snapshot.Requests!,
                request =>
                {
                    Assert.True(request.IsExpired);
                },
                request =>
                {
                    Assert.False(request.IsExpired);
                    Assert.InRange(request.TimeToLive!.Value, TimeSpan.Zero, TimeSpan.FromMinutes(5));
                });
            Assert.True(longRequest.IsExpired);
            Assert.Null(message._bodyObject);
        }
        finally
        {
            package.MigrationContext.Dispose();
            snapshot.MigrationContext.Dispose();
            foreach (var request in snapshot.Requests!) request.Dispose();
            await connection.CloseAsync(null);
        }
    }

    private static GrainMigrationPackage CreateMigrationPackage(IServiceProvider services, List<Message> requests)
    {
        var package = new GrainMigrationPackage
        {
            GrainId = GrainId.Create("test", "migration"),
            MigrationContext = new MigrationContext(services.GetRequiredService<SerializerSessionPool>()),
            Requests = requests
        };
        var silo = SiloAddress.New(IPAddress.Loopback, 12345, 1);
        var address = GrainAddress.GetAddress(silo, package.GrainId, ActivationId.NewId());
        var migration = new ActivationMigration(null!, address, silo, package, requests, null, 0, CancellationToken.None);
        Assert.True(migration.TrySend());
        return migration.Package;
    }

    [GenerateSerializer, SerializationCallbacks(typeof(RetrySerializationCallbacks))]
    public sealed class RetrySerializationGate
    {
        [NonSerialized]
        public Action? OnWrite;
    }

    public sealed class RetrySerializationCallbacks
    {
        public void OnSerializing(RetrySerializationGate value) => value.OnWrite?.Invoke();
    }

    [Fact]
    public async Task MessageWriteRequest_UnreadableRetryContext_FailsOnlyTheAffectedMessage()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var serviceProvider = CreateServiceProvider();
        using var shared = CreateMessageHandlerShared(serviceProvider);
        await using var transport = new CancelableTransport();
        var connection = new RetryTrackingConnection(transport, CreateConnectionCommon(serviceProvider, shared), shared.MessageCenter);
        using var invalid = new Message
        {
            Direction = Message.Directions.Request,
            Id = new CorrelationId(1),
            RequestContextData = new() { ["invalid"] = new UnreadableContext() }
        };
        using var valid = new Message { Direction = Message.Directions.Request, BodyObject = 42 };
        Message? failureResponse = null;
        shared.MessageCenter.When(center => center.DispatchLocalMessage(Arg.Any<Message>()))
            .Do(call => failureResponse = call.Arg<Message>());
        var write = shared.GetSendMessageHandler(connection);
        write.WriteMessage(invalid);
        write.WriteMessage(valid);
        write.CompleteWriting();
        Assert.True(transport.EnqueueWrite(write));
        write.Buffers.ConsumeSlice(write.Buffers.Length).Dispose();

        await transport.CloseAsync(new ConnectionClosedException(), cancellationToken);
        var retry = await connection.Retries.Reader.ReadAsync(cancellationToken);
        Assert.Same(valid, retry.Message);
        Assert.Equal(42, valid.BodyObject);
        Assert.False(connection.Retries.Reader.TryRead(out _));
        shared.MessageCenter.Received(1).DispatchLocalMessage(Arg.Any<Message>());
        using var response = Assert.IsType<Message>(failureResponse);
        Assert.Equal(invalid.Id, response.Id);
        Assert.Equal(Message.ResponseTypes.Error, response.Result);
        var error = Assert.IsAssignableFrom<Orleans.Serialization.Invocation.Response>(response.BodyObject).Exception;
        Assert.Equal("Invalid retry context.", Assert.IsType<InvalidOperationException>(error).Message);

        var reused = shared.GetSendMessageHandler();
        Assert.Same(write, reused);
        Assert.Equal(0, reused.MessageCount);
        reused.Reset();
        await connection.CloseAsync(null).WaitAsync(cancellationToken);
    }

    [Fact]
    public void MessageWriteRequest_SerializationFailure_PreservesValidPrefix()
    {
        using var serviceProvider = CreateServiceProvider(new SiloMessagingOptions { MaxMessageBodySize = 1 });
        var shared = CreateMessageHandlerShared(serviceProvider);
        var request = new MessageWriteRequest(shared);
        var valid = new Message();
        var invalid = new Message { BodyObject = new byte[2] };

        request.WriteMessage(valid);
        var validLength = request.Length;

        Assert.Throws<InvalidMessageFrameException>(() => request.WriteMessage(invalid));
        Assert.Equal(validLength, request.Length);
        Assert.Equal(1, request.MessageCount);
        Assert.Same(valid, request.GetMessage(0));
        request.Reset();
    }

    [Fact]
    public void MessageWriteRequest_LargeMessageState_TracksFramesAndAdaptsPageSize()
    {
        using var serviceProvider = CreateServiceProvider();
        var shared = CreateMessageHandlerShared(serviceProvider);
        var request = shared.GetSendMessageHandler();

        request.WriteMessage(new Message());
        Assert.False(request.HasLargeMessages);
        request.Reset();

        request = shared.GetSendMessageHandler();
        request.WriteMessage(new Message { BodyObject = new byte[8 * 1024] });
        Assert.True(request.HasLargeMessages);

        request.Reset();
        var reused = shared.GetSendMessageHandler();
        Assert.Same(request, reused);
        Assert.False(reused.HasLargeMessages);

        reused.WriteMessage(new Message { BodyObject = new byte[16 * 1024] });
        var segmentCount = 0;
        using var slice = reused.Buffers.ConsumeSlice(reused.Buffers.Length);
        var segments = slice.ArraySegments;
        while (segments.MoveNext())
        {
            segmentCount++;
        }

        Assert.Equal(1, segmentCount);
        reused.Reset();
    }

    [Fact]
    public async Task MessageTransportStream_ReadCancellation_ClosesInnerTransport()
    {
        await using var transport = new CancelableTransport();
        await using var stream = new MessageTransportStream(transport, MemoryPool<byte>.Shared);
        using var cancellation = new CancellationTokenSource();

        var read = stream.ReadAsync(new byte[1], cancellation.Token).AsTask();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => read);
        Assert.True(transport.CloseCalled);
    }

    [Fact]
    public async Task MessageTransportStream_WriteCancellation_ClosesInnerTransport()
    {
        await using var transport = new CancelableTransport();
        await using var stream = new MessageTransportStream(transport, MemoryPool<byte>.Shared);
        using var cancellation = new CancellationTokenSource();

        var write = stream.WriteAsync(new byte[1], cancellation.Token).AsTask();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => write);
        Assert.True(transport.CloseCalled);
    }

    [Fact]
    public void MessageTransportStream_SynchronousWrite_UsesRequestedLength()
    {
        var transport = new CapturingTransport();
        using var stream = new MessageTransportStream(transport, MemoryPool<byte>.Shared);
        byte[] bytes = [1, 2, 3];

        stream.Write(bytes);

        Assert.Equal(bytes, transport.Written);
    }

    [Fact]
    public void MessageTransportStream_SynchronousRead_ReturnsTransportBytes()
    {
        byte[] bytes = [1, 2, 3];
        var transport = new ImmediateReadTransport(bytes);
        using var stream = new MessageTransportStream(transport, MemoryPool<byte>.Shared);
        Span<byte> destination = stackalloc byte[bytes.Length];

        var bytesRead = stream.Read(destination);

        Assert.Equal(bytes.Length, bytesRead);
        Assert.Equal(bytes, destination.ToArray());
    }

    [Fact]
    public async Task SocketMessageTransport_ZeroLengthWrite_Completes()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var clientSocket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        var connect = clientSocket.ConnectAsync(listener.LocalEndpoint, TestContext.Current.CancellationToken);
        using var serverSocket = await listener.AcceptSocketAsync(TestContext.Current.CancellationToken);
        await connect;
        await using var transport = new SocketMessageTransport(clientSocket, NullLogger.Instance);
        transport.Start();
        using var request = new EmptyWriteRequest();

        Assert.True(transport.EnqueueWrite(request));
        await request.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        await transport.CloseAsync(null, TestContext.Current.CancellationToken);
        listener.Stop();
    }

    [Fact]
    public async Task SocketMessageTransport_ReadFin_InterruptsBlockedWrite()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.CancelAfter(TimeSpan.FromSeconds(10));
        using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        listener.Listen(1);
        var accept = listener.AcceptAsync(cancellation.Token).AsTask();
        using var client = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { SendBufferSize = 1024 };
        await client.ConnectAsync(listener.LocalEndPoint!, cancellation.Token);
        using var peer = await accept;
        peer.ReceiveBufferSize = 1024;
        await using var transport = new SocketMessageTransport(client, NullLogger.Instance);
        using var request = new BufferedWriteRequest(new byte[2 * 1024 * 1024]);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = transport.Closed.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), closed);
        transport.Start();

        Assert.True(transport.EnqueueWrite(request));
        Assert.Equal(1, await peer.ReceiveAsync(new byte[1], SocketFlags.None, cancellation.Token));
        Assert.False(request.Completion.IsCompleted);
        Assert.True(transport.EnqueueRead(new PendingReadRequest()));
        peer.Shutdown(SocketShutdown.Send);

        await closed.Task.WaitAsync(cancellation.Token);
        Assert.NotNull(await Record.ExceptionAsync(() => request.Completion));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TcpMessageTransportConnector_AppliesDualModeToIpv6Socket(bool dualMode)
    {
        if (!Socket.OSSupportsIPv6)
        {
            throw Xunit.Sdk.SkipException.ForSkip("IPv6 is not supported.");
        }

        var options = Substitute.For<IOptionsMonitor<TcpMessageTransportOptions>>();
        options.CurrentValue.Returns(new TcpMessageTransportOptions
        {
            DualMode = dualMode,
            FastPath = false
        });
        var connector = new TcpMessageTransportConnector(options, NullLoggerFactory.Instance);
        var listener = new TcpListener(IPAddress.IPv6Loopback, 0);
        listener.Server.DualMode = false;
        listener.Start();
        try
        {
            var connectTask = connector.CreateAsync(
                listener.LocalEndpoint,
                TestContext.Current.CancellationToken).AsTask();
            using var acceptedSocket = await listener.AcceptSocketAsync(TestContext.Current.CancellationToken);
            await using var transport = await connectTask;
            var socket = (Socket)typeof(SocketMessageTransport)
                .GetField("_socket", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(transport)!;

            Assert.Equal(dualMode, socket.DualMode);

            await transport.CloseAsync(null, TestContext.Current.CancellationToken);
        }
        finally
        {
            listener.Stop();
        }
    }

    [Fact]
    public async Task StreamMessageTransport_WriteFailure_WakesIdleReadLoop()
    {
        await using var transport = new TestStreamMessageTransport(new FailingWriteStream());
        transport.Start(TestContext.Current.CancellationToken);
        using var request = new BufferedWriteRequest([1]);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = transport.Closed.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), closed);

        Assert.True(transport.EnqueueWrite(request));
        await Assert.ThrowsAsync<IOException>(() => request.Completion);
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TlsConnector_ConstructionFailure_DisposesInnerTransport()
    {
        var inner = new TrackingTransport();
        var options = Substitute.For<IOptionsMonitor<TlsOptions>>();
        options.CurrentValue.Returns(new TlsOptions { ClientCertificateMode = RemoteCertificateMode.RequireCertificate });
        await using var connector = new TlsMessageTransportConnector(new TestConnector(inner), options, NullLoggerFactory.Instance);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => connector.CreateAsync(
                new IPEndPoint(IPAddress.Loopback, 1),
                TestContext.Current.CancellationToken).AsTask());

        Assert.True(inner.Disposed);
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    public async Task TlsEstablishmentCancellation_InterruptsAuthenticationAndFailsQueuedRequests(bool server, bool completeWrites, bool closeInnerTransport)
    {
        await using var inner = new CancelableTransport(completeWrites);
        var tlsOptions = new TlsOptions
        {
            HandshakeTimeout = Timeout.InfiniteTimeSpan,
            ClientCertificateMode = RemoteCertificateMode.NoCertificate,
            RemoteCertificateMode = RemoteCertificateMode.NoCertificate,
            LocalServerCertificateSelector = static (_, _) => null,
            OnAuthenticateAsClient = static (_, options) => options.TargetHost = "localhost"
        };
        var options = Substitute.For<IOptionsMonitor<TlsOptions>>();
        options.CurrentValue.Returns(tlsOptions);
        options.Get(Arg.Any<string>()).Returns(tlsOptions);
        using var cancellation = new CancellationTokenSource();
        await using var connector = new TlsMessageTransportConnector(new TestConnector(inner), options, NullLoggerFactory.Instance);
        await using var listener = new TlsMessageTransportListener(new TestListener(inner), options, NullLoggerFactory.Instance);
        await using var transport = server
            ? Assert.IsAssignableFrom<MessageTransport>(await listener.AcceptAsync(cancellation.Token))
            : await connector.CreateAsync(new IPEndPoint(IPAddress.Loopback, 1), cancellation.Token);
        using var request = new BufferedWriteRequest([1]);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = transport.Closed.Register(static state => ((TaskCompletionSource)state!).TrySetResult(), closed);

        Assert.True(transport.EnqueueWrite(request));
        var pendingIo = server || completeWrites ? inner.ReadStarted.Task : inner.WriteStarted.Task;
        await pendingIo.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.False(request.Completion.IsCompleted);

        if (closeInnerTransport)
        {
            await inner.CloseAsync(new ConnectionClosedException(), TestContext.Current.CancellationToken);
        }
        else
        {
            cancellation.Cancel();
        }

        if (closeInnerTransport && !server && !completeWrites)
        {
            await Assert.ThrowsAsync<ConnectionClosedException>(
                () => request.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
        }
        else
        {
            var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => request.Completion.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.True(error.CancellationToken.IsCancellationRequested);
        }

        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.True(inner.CloseCalled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task TlsConnector_ClientAuthenticationCallbackSeesDefaultsAndCanOverrideOptions(bool checkRevocation, bool overrideRevocation)
    {
        var inner = new TrackingTransport();
        var callbackOptions = new TaskCompletionSource<(TlsClientAuthenticationOptions Options, X509RevocationMode DefaultMode)>(TaskCreationOptions.RunContinuationsAsynchronously);
        SslStream? callbackStream = null;
        var options = Substitute.For<IOptionsMonitor<TlsOptions>>();
        options.CurrentValue.Returns(new TlsOptions
        {
            ClientCertificateMode = RemoteCertificateMode.NoCertificate,
            CheckCertificateRevocation = checkRevocation,
            OnAuthenticateAsClient = (connection, sslOptions) =>
            {
                callbackStream = connection.Features.Get<SslStream>();
                sslOptions.TargetHost = "localhost";
                var defaultMode = sslOptions.CertificateRevocationCheckMode;
                if (overrideRevocation)
                {
                    sslOptions.CertificateRevocationCheckMode = checkRevocation ? X509RevocationMode.NoCheck : X509RevocationMode.Online;
                }

                callbackOptions.TrySetResult((sslOptions, defaultMode));
            }
        });
        await using var connector = new TlsMessageTransportConnector(new TestConnector(inner), options, NullLoggerFactory.Instance);
        await using var transport = await connector.CreateAsync(
            new IPEndPoint(IPAddress.Loopback, 1),
            TestContext.Current.CancellationToken);

        var (configuredOptions, defaultMode) = await callbackOptions.Task.WaitAsync(TestContext.Current.CancellationToken);
        var sslOptions = Assert.IsType<SslClientAuthenticationOptions>(configuredOptions.SslClientAuthenticationOptions);

        Assert.NotNull(callbackStream);
        Assert.Same(transport.Features.Get<SslStream>(), callbackStream);
        Assert.Equal("localhost", sslOptions.TargetHost);
        Assert.Equal([new SslApplicationProtocol("Orleans1")], sslOptions.ApplicationProtocols);
        Assert.Equal(checkRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck, defaultMode);
        var expectedMode = checkRevocation != overrideRevocation ? X509RevocationMode.Online : X509RevocationMode.NoCheck;
        Assert.Equal(expectedMode, sslOptions.CertificateRevocationCheckMode);
    }

    [Theory]
    [InlineData(RemoteCertificateMode.NoCertificate)]
    [InlineData(RemoteCertificateMode.AllowCertificate)]
    [InlineData(RemoteCertificateMode.RequireCertificate)]
    public async Task TlsConnector_ClientCertificateSelectorHonorsCertificateMode(RemoteCertificateMode mode)
    {
        var callbackOptions = new TaskCompletionSource<TlsClientAuthenticationOptions>(TaskCreationOptions.RunContinuationsAsynchronously);
        var options = Substitute.For<IOptionsMonitor<TlsOptions>>();
        options.CurrentValue.Returns(new TlsOptions
        {
            ClientCertificateMode = mode,
            LocalClientCertificateSelector = (_, _, _, _, _) => null,
            OnAuthenticateAsClient = (_, sslOptions) =>
            {
                sslOptions.TargetHost = "localhost";
                callbackOptions.TrySetResult(sslOptions);
            }
        });
        await using var connector = new TlsMessageTransportConnector(new TestConnector(new TrackingTransport()), options, NullLoggerFactory.Instance);
        await using var transport = await connector.CreateAsync(
            new IPEndPoint(IPAddress.Loopback, 1),
            TestContext.Current.CancellationToken);
        var configuredOptions = await callbackOptions.Task.WaitAsync(TestContext.Current.CancellationToken);
        var selector = configuredOptions.LocalCertificateSelectionCallback;
        Assert.NotNull(selector);

        if (mode is RemoteCertificateMode.RequireCertificate)
        {
            var error = Assert.Throws<InvalidOperationException>(() =>
                selector(new object(), "localhost", new X509CertificateCollection(), null, []));
            Assert.Equal("No certificate provided for client authentication.", error.Message);
        }
        else
        {
            Assert.Null(selector(new object(), "localhost", new X509CertificateCollection(), null, []));
        }
    }

    [Fact]
    public async Task TlsListener_ConstructionFailure_DisposesConnectionAndContinuesAccepting()
    {
        var inner = new TrackingTransport();
        var options = Substitute.For<IOptionsMonitor<TlsOptions>>();
        options.Get(Arg.Any<string>()).Returns(new TlsOptions());
        await using var listener = new TlsMessageTransportListener(new TestListener(inner), options, NullLoggerFactory.Instance);

        Assert.Null(await listener.AcceptAsync(TestContext.Current.CancellationToken));
        Assert.True(inner.Disposed);
    }

    private static ServiceProvider CreateServiceProvider(SiloMessagingOptions? options = null) => new ServiceCollection()
        .AddMetrics()
        .AddSerializer()
        .AddSingleton<UnreadableContextCallbacks>()
        .AddSingleton<RetrySerializationCallbacks>()
        .AddSingleton<OrleansInstruments>()
        .AddSingleton<MessagingInstruments>()
        .AddSingleton<NetworkingInstruments>()
        .AddSingleton<MessagingProcessingInstruments>()
        .AddSingleton(sp => CreateMessageHandlerShared(sp))
        .AddTransient(sp => new MessageSerializer(sp.GetRequiredService<SerializerSessionPool>(), options ?? new SiloMessagingOptions()))
        .BuildServiceProvider();

    [GenerateSerializer, SerializationCallbacks(typeof(UnreadableContextCallbacks))]
    public sealed class UnreadableContext;

    public sealed class UnreadableContextCallbacks
    {
        public void OnDeserialized(UnreadableContext value) => throw new InvalidOperationException("Invalid retry context.");
    }

    private static MessageHandlerShared CreateMessageHandlerShared(IServiceProvider serviceProvider, ILoggerFactory? loggerFactory = null)
    {
        var messagingInstruments = serviceProvider.GetRequiredService<MessagingInstruments>();
        var messagingTrace = new MessagingTrace(
            NullLoggerFactory.Instance,
            messagingInstruments,
            serviceProvider.GetRequiredService<MessagingProcessingInstruments>());
        return new(
            messagingTrace,
            new ConnectionTrace(loggerFactory ?? NullLoggerFactory.Instance),
            () => serviceProvider.GetRequiredService<MessageSerializer>(),
            new MessageFactory(serviceProvider.GetRequiredService<DeepCopier>(), NullLogger<MessageFactory>.Instance, messagingTrace),
            Substitute.For<IMessageCenter>(),
            messagingInstruments);
    }

    private static ConnectionCommon CreateConnectionCommon(IServiceProvider serviceProvider, MessageHandlerShared shared)
    {
        var connectionServices = Substitute.For<IServiceProvider>();
        connectionServices.GetService(typeof(MessageHandlerShared)).Returns(shared);
        return new(
            connectionServices,
            shared.MessageFactory,
            shared.MessagingTrace,
            shared.ConnectionTrace,
            shared.MessagingInstruments,
            serviceProvider.GetRequiredService<NetworkingInstruments>(),
            new NoOpMessageStatisticsSink());
    }

    private sealed class BlockingSendConnection(
        MessageTransport transport,
        ConnectionCommon shared,
        IMessageCenter messageCenter,
        CancellationToken cancellationToken) : Connection(transport, shared), IDisposable
    {
        private readonly TaskCompletionSource _prepareEntered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _releaseSend = new();

        public Task PrepareEntered => _prepareEntered.Task;
        protected override ConnectionDirection ConnectionDirection => ConnectionDirection.SiloToSilo;
        protected override TimeSpan CloseConnectionTimeout => TimeSpan.FromSeconds(1);
        protected override IMessageCenter MessageCenter => messageCenter;

        public void ReleaseSend() => _releaseSend.Set();

        protected override bool PrepareMessageForSend(Message msg)
        {
            _prepareEntered.TrySetResult();
            _releaseSend.Wait(cancellationToken);
            return true;
        }

        protected override void RetryMessage(Message msg, Exception? ex = null) => msg.Dispose();
        protected internal override void OnReceivedMessage(Message message) { }
        protected internal override void RecordMessageReceive(Message message, int totalBytes, int headerBytes) { }
        protected internal override void RecordMessageSend(Message message, int totalBytes, int headerBytes) { }
        public void Dispose() => _releaseSend.Dispose();
    }

    private sealed class CancelableTransport(bool completeWrites = false) : MessageTransport
    {
        private readonly CancellationTokenSource _closed = new();
        private ReadRequest? _read;
        private WriteRequest? _write;
        private int _disposed;

        public bool CloseCalled => _closed.IsCancellationRequested;
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource WriteStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override CancellationToken Closed => _closed.Token;
        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override bool EnqueueRead(ReadRequest request)
        {
            if (CloseCalled)
            {
                return false;
            }

            _read = request;
            ReadStarted.TrySetResult();
            return true;
        }

        public override bool EnqueueWrite(WriteRequest request)
        {
            if (CloseCalled)
            {
                return false;
            }

            if (completeWrites)
            {
                using var bytes = request.Buffers.ConsumeSlice(request.Buffers.Length);
                request.SetResult();
            }
            else
            {
                _write = request;
            }

            WriteStarted.TrySetResult();
            return true;
        }

        public override ValueTask CloseAsync(Exception? closeException, CancellationToken cancellationToken = default)
        {
            if (CloseCalled)
            {
                return default;
            }

            _closed.Cancel();
            var error = closeException ?? new ConnectionClosedException();
            var read = Interlocked.Exchange(ref _read, null);
            read?.OnCanceled();
            var write = Interlocked.Exchange(ref _write, null);
            write?.SetException(error);
            return default;
        }

        public override async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                await CloseAsync(null);
                _closed.Dispose();
            }
        }
    }

    private sealed class RetryTrackingConnection(MessageTransport transport, ConnectionCommon shared, IMessageCenter messageCenter)
        : Connection(transport, shared)
    {
        public Channel<(Message Message, Exception? Error)> Retries { get; } =
            Channel.CreateUnbounded<(Message, Exception?)>();
        public int SentMessageCount { get; private set; }
        protected override ConnectionDirection ConnectionDirection => ConnectionDirection.SiloToSilo;
        protected override TimeSpan CloseConnectionTimeout => TimeSpan.FromSeconds(1);
        protected override IMessageCenter MessageCenter => messageCenter;
        protected override bool PrepareMessageForSend(Message msg) => true;
        protected override void RetryMessage(Message msg, Exception? ex = null) => Retries.Writer.TryWrite((msg, ex));
        protected internal override void OnReceivedMessage(Message message) { }
        protected internal override void RecordMessageReceive(Message message, int totalBytes, int headerBytes) { }
        protected internal override void RecordMessageSend(Message message, int totalBytes, int headerBytes) => SentMessageCount++;
    }

    private sealed class CapturingTransport : MessageTransport
    {
        public byte[]? Written { get; private set; }
        public override CancellationToken Closed => default;
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override bool EnqueueRead(ReadRequest request) => false;

        public override bool EnqueueWrite(WriteRequest request)
        {
            Written = new byte[request.Buffers.Length];
            request.Buffers.Consume(Written);
            request.SetResult();
            return true;
        }

        public override ValueTask CloseAsync(Exception? closeException, CancellationToken cancellationToken = default) => default;
    }

    private sealed class ImmediateReadTransport : MessageTransport
    {
        private readonly ArcBufferWriter _buffer = new();

        public ImmediateReadTransport(ReadOnlySpan<byte> bytes) => _buffer.Write(bytes);

        public override CancellationToken Closed => default;
        public override IFeatureCollection Features { get; } = new FeatureCollection();

        public override bool EnqueueRead(ReadRequest request)
        {
            request.OnRead(new ArcBufferReader(_buffer));
            return true;
        }

        public override bool EnqueueWrite(WriteRequest request) => false;

        public override ValueTask CloseAsync(Exception? closeException, CancellationToken cancellationToken = default) => default;

        public override ValueTask DisposeAsync()
        {
            _buffer.Dispose();
            return default;
        }
    }

    private sealed class EmptyWriteRequest : WriteRequest, IDisposable
    {
        private readonly ArcBufferWriter _buffer = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public EmptyWriteRequest() => Buffers = new(_buffer);
        public Task Completion => _completion.Task;
        public override void SetResult() => _completion.TrySetResult();
        public override void SetException(Exception error) => _completion.TrySetException(error);
        public void Dispose() => _buffer.Dispose();
    }

    private sealed class PendingReadRequest : ReadRequest
    {
        public override bool OnRead(ArcBufferReader buffer) => false;
        public override void OnError(Exception error) { }
        public override void OnCanceled() { }
    }

    private sealed class BufferedWriteRequest : WriteRequest, IDisposable
    {
        private readonly ArcBufferWriter _buffer = new();
        private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public BufferedWriteRequest(ReadOnlySpan<byte> bytes)
        {
            _buffer.Write(bytes);
            Buffers = new(_buffer);
        }

        public Task Completion => _completion.Task;
        public override void SetResult() => _completion.TrySetResult();
        public override void SetException(Exception error) => _completion.TrySetException(error);
        public void Dispose() => _buffer.Dispose();
    }

    private sealed class TestStreamMessageTransport(Stream stream) : StreamMessageTransport(NullLogger.Instance)
    {
        protected override Stream Stream { get; } = stream;
    }

    private sealed class FailingWriteStream : MemoryStream
    {
        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException(new IOException("Write failed"));
    }

    private sealed class TrackingTransport : MessageTransport
    {
        public bool Disposed { get; private set; }
        public override CancellationToken Closed => default;
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override bool EnqueueRead(ReadRequest request) => false;
        public override bool EnqueueWrite(WriteRequest request) => false;
        public override ValueTask CloseAsync(Exception? closeException, CancellationToken cancellationToken = default) => default;

        public override ValueTask DisposeAsync()
        {
            Disposed = true;
            return default;
        }
    }

    private sealed class TestConnector(MessageTransport transport) : MessageTransportConnector
    {
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override bool IsValid => true;
        public override ValueTask<MessageTransport> CreateAsync(EndPoint endPoint, CancellationToken cancellationToken = default) => new(transport);
    }

    private sealed class TestListener(MessageTransport transport) : MessageTransportListener
    {
        private MessageTransport? _transport = transport;
        public override IFeatureCollection Features { get; } = new FeatureCollection();
        public override bool IsValid => true;
        public override string ListenerName => "test";
        public override ValueTask BindAsync(CancellationToken cancellationToken = default) => default;
        public override ValueTask UnbindAsync(CancellationToken cancellationToken = default) => default;

        public override ValueTask<MessageTransport?> AcceptAsync(CancellationToken cancellationToken = default)
        {
            var result = _transport;
            _transport = null;
            return new(result);
        }
    }
}
