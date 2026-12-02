using System;
using System.Buffers;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using Orleans.Configuration;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.GeneratedCodeHelpers;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.Session;
using static Orleans.Runtime.Message;

namespace Orleans.Runtime.Messaging
{
    internal sealed class MessageSerializer : IDisposable
    {
        private const int FramingLength = Message.LENGTH_HEADER_SIZE;
        private const int MessageSizeHint = 4096;
        private const int MaxRequestContextInitialCapacity = 1024;
        private readonly Dictionary<Type, ResponseCodec> _rawResponseCodecs = [];
        private readonly CodecProvider _codecProvider;
        private readonly IFieldCodec<GrainAddressCacheUpdate> _activationAddressCodec;
        private readonly CachingSiloAddressCodec _readerSiloAddressCodec = new();
        private readonly CachingSiloAddressCodec _writerSiloAddressCodec = new();
        private readonly CachingIdSpanCodec _idSpanCodec = new();
        private readonly SerializerSession _serializationSession;
        private readonly SerializerSession _deserializationSession;
        private readonly int _maxHeaderLength;
        private readonly int _maxBodyLength;
        private bool _disposed;

        public MessageSerializer(
            SerializerSessionPool sessionPool,
            MessagingOptions options)
        {
            _serializationSession = sessionPool.GetSession();
            _deserializationSession = sessionPool.GetSession();
            _maxHeaderLength = options.MaxMessageHeaderSize;
            _maxBodyLength = options.MaxMessageBodySize;
            _codecProvider = sessionPool.CodecProvider;
            _activationAddressCodec = OrleansGeneratedCodeHelper.GetService<IFieldCodec<GrainAddressCacheUpdate>>(this, sessionPool.CodecProvider);
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _serializationSession.Dispose();
            _deserializationSession.Dispose();
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void ReadHeaders(MessageReadRequest readRequest, out Message message)
        {
            try
            {
                // Build message
                message = new();
                var headersReader = Reader.Create(readRequest._headers, _deserializationSession);
                DeserializeHeaders(ref headersReader, message);
                readRequest._originalResponseType = message.Result;
            }
            finally
            {
                readRequest.ReleaseHeaders();
                _deserializationSession.Reset();
            }
        }

        internal void ReadBodyObject(Message message, MessageReadRequest readRequest)
        {
            try
            {
                var reader = Reader.Create(readRequest.Body, _deserializationSession);
                var field = reader.ReadFieldHeader();

                if (message.Result == ResponseTypes.Success)
                {
                    message.Result = ResponseTypes.None; // reset raw response indicator
                    if (!_rawResponseCodecs.TryGetValue(field.FieldType!, out var rawCodec))
                        rawCodec = GetRawCodec(field.FieldType!);
                    message._bodyObject = rawCodec.ReadRaw(ref reader, ref field);
                }
                else
                {
                    var bodyCodec = _codecProvider.GetCodec(field.FieldType!);
                    message._bodyObject = bodyCodec.ReadValue(ref reader, field);
                }
            }
            finally
            {
                _deserializationSession.Reset();
            }
        }

        private ResponseCodec GetRawCodec(Type fieldType)
        {
            var rawCodec = (ResponseCodec)_codecProvider.GetCodec(typeof(Response<>).MakeGenericType(fieldType));
            _rawResponseCodecs.Add(fieldType, rawCodec);
            return rawCodec;
        }

        public (int HeaderLength, int BodyLength) Write(ArcBufferWriter buffer, Message message)
        {
            var headers = message.Headers;
            IFieldCodec? bodyCodec = null;
            ResponseCodec? rawCodec = null;
            var bodyObject = message._bodyObject;
            var readRequest = bodyObject as MessageReadRequest;
            if (readRequest is not null)
            {
                headers.ResponseType = readRequest._originalResponseType;
            }
            else if (bodyObject is not null)
            {
                bodyCodec = _codecProvider.GetCodec(bodyObject.GetType());
                if (headers.ResponseType is ResponseTypes.None && bodyCodec is ResponseCodec responseCodec)
                {
                    rawCodec = responseCodec;
                    headers.ResponseType = ResponseTypes.Success; // indicates a raw simple response (not wrapped in Response<T>)
                    // The raw encoding changes the type encoded in the field header from Response<T> to T
                    // and does not encode a null reference value, but otherwise it's identical to normal encoding.
                }
            }

            try
            {
                var writer = Writer.Create(buffer, _serializationSession);
                SerializeHeaders(ref writer, message, headers);
                writer.Commit();
                var headerLength = writer.Position;
                _serializationSession.Reset();

                var bodyLength = 0;
                if (readRequest is not null)
                {
                    bodyLength = readRequest.BodyLength;
                    readRequest.Body.CopyTo(buffer);
                }
                else if (bodyCodec is not null)
                {
                    Debug.Assert(bodyObject is not null);
                    writer = Writer.Create(buffer, _serializationSession);
                    if (rawCodec != null) rawCodec.WriteRaw(ref writer, bodyObject);
                    else bodyCodec.WriteField(ref writer, 0, null, bodyObject);
                    writer.Commit();
                    bodyLength = writer.Position;
                }

                // Before completing, check lengths
                ValidateFrameLengths(headerLength, bodyLength);

                return (headerLength, bodyLength);
            }
            finally
            {
                _serializationSession.Reset();
            }
        }

        /// <summary>
        /// Gives a local request an owned serialized body, as a received request already has.
        /// Subsequent migration or forwarding sends these bytes instead of serializing its values again.
        /// </summary>
        [System.Diagnostics.CodeAnalysis.SuppressMessage(
            "Reliability", "CA2000:Dispose objects before losing scope",
            Justification = "The message takes ownership of the pooled read request and its serialized body.")]
        internal int PrepareRequestBody(MessageHandlerShared shared, ArcBufferWriter buffer, Message message)
        {
            Debug.Assert(message.Direction is Directions.Request or Directions.OneWay);
            Debug.Assert(buffer.Length == 0);
            if (message._bodyObject is MessageReadRequest received)
            {
                return received.BodyLength;
            }

            if (message._bodyObject is not { } body)
            {
                return 0;
            }

            try
            {
                var writer = Writer.Create(buffer, _serializationSession);
                _codecProvider.GetCodec(body.GetType()).WriteField(ref writer, 0, null, body);
                writer.Commit();
                var bodyLength = buffer.Length;
                if (bodyLength > _maxBodyLength) ThrowInvalidBodyLength(bodyLength);
                var readRequest = shared.GetReceiveMessageHandler();
                readRequest.Initialize(default, buffer.ConsumeSlice(bodyLength));
                message.SetMessageReadRequest(readRequest);
                return bodyLength;
            }
            finally
            {
                _serializationSession.Reset();
            }
        }

        /// <summary>
        /// Bounds valid current headers without consuming arbitrary request-context values.
        /// </summary>
        /// <remarks>
        /// The migration owns the headers while requests are queued. A pending local callback can still retarget a silo,
        /// so the bound allows address growth. Opaque request context uses the configured header limit.
        /// </remarks>
        internal long GetHeaderSizeBound(ArcBufferWriter buffer, Message message)
        {
            Debug.Assert(buffer.Length == 0);
            if (message.RequestContextData is { Count: > 0 })
            {
                return _maxHeaderLength;
            }

            try
            {
                var writer = Writer.Create(buffer, _serializationSession);
                SerializeHeaders(ref writer, message, message.Headers);
                writer.Commit();
                var headerLength = writer.Position;
                if (headerLength > _maxHeaderLength) ThrowInvalidHeaderLength(headerLength);
                return Math.Min(_maxHeaderLength, (long)headerLength + 2 * CachingSiloAddressCodec.MaxEncodedSize);
            }
            finally
            {
                _serializationSession.Reset();
                buffer.AdvanceReader(buffer.Length);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal void ValidateFrameLengths(int headerLength, int bodyLength)
        {
            if (headerLength <= 0 || headerLength > _maxHeaderLength) ThrowInvalidHeaderLength(headerLength);
            if ((uint)bodyLength > (uint)_maxBodyLength) ThrowInvalidBodyLength(bodyLength);
            if ((long)FramingLength + headerLength + bodyLength > int.MaxValue)
            {
                throw new InvalidMessageFrameException($"Invalid message size: header ({headerLength}) and body ({bodyLength}) exceed the supported frame size.");
            }
        }

        private void ThrowInvalidHeaderLength(int headerLength) => throw new InvalidMessageFrameException($"Invalid header size: {headerLength} (max configured value is {_maxHeaderLength}, see {nameof(MessagingOptions.MaxMessageHeaderSize)})");
        private void ThrowInvalidBodyLength(int bodyLength) => throw new InvalidMessageFrameException($"Invalid body size: {bodyLength} (max configured value is {_maxBodyLength}, see {nameof(MessagingOptions.MaxMessageBodySize)})");

        private void SerializeHeaders<TBufferWriter>(ref Writer<TBufferWriter> writer, Message value, PackedHeaders headers) where TBufferWriter : IBufferWriter<byte>
        {
            writer.WriteUInt32((uint)headers);

            writer.WriteInt64(value.Id.ToInt64());
            WriteGrainId(ref writer, value.SendingGrain);
            WriteGrainId(ref writer, value.TargetGrain);
            _writerSiloAddressCodec.WriteRaw(ref writer, value.SendingSilo);
            _writerSiloAddressCodec.WriteRaw(ref writer, value.TargetSilo);

            if (headers.HasFlag(MessageFlags.HasTimeToLive))
            {
                writer.WriteInt32((int)value.GetTimeToLiveMilliseconds());
            }

            if (headers.HasFlag(MessageFlags.HasInterfaceType))
            {
                _idSpanCodec.WriteRaw(ref writer, value.InterfaceType.Value);
            }

            if (headers.HasFlag(MessageFlags.HasInterfaceVersion))
            {
                writer.WriteVarUInt32(value.InterfaceVersion);
            }

            if (headers.HasFlag(MessageFlags.HasCacheInvalidationHeader))
            {
                WriteCacheInvalidationHeaders(ref writer, value.CacheInvalidationHeader!);
            }

            // Always write RequestContext last
            if (headers.HasFlag(MessageFlags.HasRequestContextData))
            {
                WriteRequestContext(ref writer, value.RequestContextData!);
            }
        }

        private void DeserializeHeaders<TInput>(ref Reader<TInput> reader, Message result)
        {
            var headers = (PackedHeaders)reader.ReadUInt32();

            result.Headers = headers;
            result.Id = new CorrelationId(reader.ReadInt64());
            result.SendingGrain = ReadGrainId(ref reader);
            result.TargetGrain = ReadGrainId(ref reader);
            result.SendingSilo = _readerSiloAddressCodec.ReadRaw(ref reader);
            result.TargetSilo = _readerSiloAddressCodec.ReadRaw(ref reader);

            if (headers.HasFlag(MessageFlags.HasTimeToLive))
            {
                result.SetTimeToLiveMilliseconds(reader.ReadInt32());
            }
            else
            {
                result.SetInfiniteTimeToLive();
            }

            if (headers.HasFlag(MessageFlags.HasInterfaceType))
            {
                var interfaceTypeSpan = _idSpanCodec.ReadRaw(ref reader);
                result.InterfaceType = new GrainInterfaceType(interfaceTypeSpan);
            }

            if (headers.HasFlag(MessageFlags.HasInterfaceVersion))
            {
                result.InterfaceVersion = (ushort)reader.ReadVarUInt32();
            }

            if (headers.HasFlag(MessageFlags.HasCacheInvalidationHeader))
            {
                result.CacheInvalidationHeader = ReadCacheInvalidationHeaders(ref reader);
            }

            if (headers.HasFlag(MessageFlags.HasRequestContextData))
            {
                result.RequestContextData = ReadRequestContext(ref reader);
            }
        }

        internal List<GrainAddressCacheUpdate> ReadCacheInvalidationHeaders<TInput>(ref Reader<TInput> reader)
        {
            var count = reader.ReadVarUInt32();
            if (count > 0)
            {
                var retainedCount = (int)Math.Min(count, Message.MaxCacheInvalidationHeaderEntries);
                var list = new List<GrainAddressCacheUpdate>(retainedCount);
                for (uint i = 0; i < count; i++)
                {
                    var entry = _activationAddressCodec.ReadValue(ref reader, reader.ReadFieldHeader())
                        ?? throw new InvalidMessageFrameException("A cache invalidation header entry cannot be null.");
                    if (list.Count < Message.MaxCacheInvalidationHeaderEntries)
                    {
                        list.Add(entry);
                    }
                }

                return list;
            }

            return new List<GrainAddressCacheUpdate>();
        }

        internal void WriteCacheInvalidationHeaders<TBufferWriter>(ref Writer<TBufferWriter> writer, List<GrainAddressCacheUpdate> value) where TBufferWriter : IBufferWriter<byte>
        {
            writer.WriteVarUInt32((uint)value.Count);
            foreach (var entry in value)
            {
                _activationAddressCodec.WriteField(ref writer, 0, typeof(GrainAddressCacheUpdate), entry);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static string? ReadString<TInput>(ref Reader<TInput> reader)
        {
            var length = (int)reader.ReadVarUInt32() - 1;
            if (length <= 0)
            {
                if (length < 0)
                {
                    return null;
                }

                return string.Empty;
            }

            return StringCodec.ReadRaw(ref reader, (uint)length);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void WriteString<TBufferWriter>(ref Writer<TBufferWriter> writer, string value) where TBufferWriter : IBufferWriter<byte>
        {
            if (value is null)
            {
                writer.WriteByte(1); // Equivalent to `writer.WriteVarUInt32(0);`
                return;
            }

            var numBytes = Encoding.UTF8.GetByteCount(value);
            writer.WriteVarUInt32((uint)numBytes + 1);
            StringCodec.WriteRaw(ref writer, value, numBytes);
        }

        private static void WriteRequestContext<TBufferWriter>(ref Writer<TBufferWriter> writer, Dictionary<string, object> value) where TBufferWriter : IBufferWriter<byte>
        {
            writer.WriteVarUInt32((uint)value.Count);
            foreach (var entry in value)
            {
                WriteString(ref writer, entry.Key);
                ObjectCodec.WriteField(ref writer, 0, entry.Value);
            }
        }

        private static Dictionary<string, object> ReadRequestContext<TInput>(ref Reader<TInput> reader)
        {
            var size = (int)reader.ReadVarUInt32();
            var result = new Dictionary<string, object>(GetRequestContextInitialCapacity(size));
            for (var i = 0; i < size; i++)
            {
                var key = ReadRequestContextKey(ref reader);
                var value = ObjectCodec.ReadValue(ref reader, reader.ReadFieldHeader())!;

                Debug.Assert(key is not null);
                result.Add(key, value);
            }

            return result;
        }

        // Request context keys are read on every message. Return the existing instances of keys which are present on most
        // messages instead of decoding a new string each time.
        private static string? ReadRequestContextKey<TInput>(ref Reader<TInput> reader)
        {
            var length = (int)reader.ReadVarUInt32() - 1;
            if (length <= 0)
            {
                return length < 0 ? null : string.Empty;
            }

            if (reader.TryReadBytes(length, out var bytes))
            {
                return GetWellKnownRequestContextKey(bytes) ?? Encoding.UTF8.GetString(bytes);
            }

            return StringCodec.ReadRaw(ref reader, (uint)length);
        }

        internal static string? GetWellKnownRequestContextKey(ReadOnlySpan<byte> key) => key.Length switch
        {
            // W3C Trace Context and Baggage, as injected by DistributedContextPropagator.
            11 when key.SequenceEqual("traceparent"u8) => "traceparent",
            10 when key.SequenceEqual("tracestate"u8) => "tracestate",
            7 when key.SequenceEqual("baggage"u8) => "baggage",
            4 when key.SequenceEqual("#CCR"u8) => RequestContext.CALL_CHAIN_REENTRANCY_HEADER,
            4 when key.SequenceEqual("Ping"u8) => RequestContext.PING_APPLICATION_HEADER,
            _ => null,
        };

        internal static int GetRequestContextInitialCapacity(int size) => size > MaxRequestContextInitialCapacity ? MaxRequestContextInitialCapacity : size;

        private GrainId ReadGrainId<TInput>(ref Reader<TInput> reader)
        {
            var grainType = _idSpanCodec.ReadRaw(ref reader);
            var grainKey = IdSpanCodec.ReadRaw(ref reader);
            return new GrainId(new GrainType(grainType), grainKey);
        }

        private void WriteGrainId<TBufferWriter>(ref Writer<TBufferWriter> writer, GrainId value) where TBufferWriter : IBufferWriter<byte>
        {
            _idSpanCodec.WriteRaw(ref writer, value.Type.Value);
            IdSpanCodec.WriteRaw(ref writer, value.Key);
        }
    }
}
