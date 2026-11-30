#nullable enable
using System;
using System.Buffers;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Cloning;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.GeneratedCodeHelpers;
using Orleans.Serialization.Invocation;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.Session;

namespace Orleans.NativeAotSmoke;

public static class RpcResponseContracts
{
    public static void ResponseCodecPublication()
    {
        Orleans.Serialization.Invocation.ResponseCodec? unpublished = null;
        var failure = new InvalidOperationException("response construction failed");
        using var services = CreateServices(options => options.AddSerializerService<PublicationRoot>(provider =>
        {
            Ensure(((CodecProvider)provider).TryGetResponseCodec(typeof(int), out unpublished),
                "A registered response codec resolves inside the construction graph.");
            throw failure;
        }));
        var provider = services.GetRequiredService<CodecProvider>();
        try
        {
            OrleansGeneratedCodeHelper.GetService<PublicationRoot>(null!, provider);
            throw new InvalidOperationException("The construction failure must propagate.");
        }
        catch (InvalidOperationException exception) when (ReferenceEquals(exception, failure))
        {
        }
        Ensure(unpublished is not null, "The failed graph constructed its response codec.");
        Ensure(provider.TryGetResponseCodec(typeof(int), out var published), "A response codec resolves after rollback.");
        Ensure(!ReferenceEquals(unpublished, published), "A failed graph must not publish its response codec.");
        Ensure(provider.TryGetResponseCodec(typeof(int), out var repeated)
            && ReferenceEquals(published, repeated), "Successful construction publishes a canonical provider-owned response codec.");
        Ensure(ReferenceEquals(published, provider.GetCodec(typeof(Response<int>))),
            "The raw response codec is the codec selected for the closed response type.");
        using var other = CreateServices();
        Ensure(other.GetRequiredService<CodecProvider>().TryGetResponseCodec(typeof(int), out var isolated)
            && !ReferenceEquals(published, isolated), "Response codecs retain their provider isolation.");
    }

    private sealed class PublicationRoot;

    public static async System.Threading.Tasks.Task GeneratedInvokablesProduceCopiedResponses()
    {
#if NATIVE_AOT_SMOKE
        using var services = CreateServices();
        var provider = services.GetRequiredService<CodecProvider>();
        var contexts = services.GetRequiredService<CopyContextPool>();
        var target = new InvokableTarget();
        IRpcInvokables proxy = new global::OrleansCodeGen.Orleans.NativeAotSmoke.Proxy_IRpcInvokables(provider, contexts);
        _ = proxy.Boolean();
        await Check(((RpcTupleProxyBase)proxy).Captured!, true);
        _ = proxy.Integer();
        await Check(((RpcTupleProxyBase)proxy).Captured!, 42);
        _ = proxy.Payload();
        var payload = await Invoke<RpcResponsePayload>(((RpcTupleProxyBase)proxy).Captured!);
        Ensure(payload is not null && !ReferenceEquals(payload, target.Result) && ReferenceEquals(payload, payload.Left),
            "The response copier isolates the mutable cyclic payload returned by the generated invokable.");

        var booleanCompletion = new System.Threading.Tasks.TaskCompletionSource<bool>();
        target.BooleanResult = booleanCompletion.Task;
        _ = proxy.Boolean();
        var pendingBoolean = Invoke<bool>(((RpcTupleProxyBase)proxy).Captured!);
        Ensure(!pendingBoolean.IsCompleted, "A pending task completes its response asynchronously.");
        booleanCompletion.SetResult(true);
        Ensure(await pendingBoolean, "Asynchronous task completion produces the result.");

        var integerCompletion = new System.Threading.Tasks.TaskCompletionSource<int>();
        target.IntegerResult = new(integerCompletion.Task);
        _ = proxy.Integer();
        var pendingInteger = Invoke<int>(((RpcTupleProxyBase)proxy).Captured!);
        Ensure(!pendingInteger.IsCompleted, "A pending value task completes its response asynchronously.");
        integerCompletion.SetResult(42);
        Ensure(await pendingInteger == 42, "Asynchronous value-task completion produces the result.");

        target.BooleanResult = System.Threading.Tasks.Task.FromException<bool>(new InvalidOperationException("invocation failure"));
        _ = proxy.Boolean();
        using (var request = ((RpcTupleProxyBase)proxy).Captured!)
        {
            request.SetTarget(target);
            using var response = await request.Invoke();
            using var result = RoundTrip(services, Copy(services, response));
            Ensure(result.Exception is InvalidOperationException { Message: "invocation failure" },
                "A generated invokable's exception survives copying and transport.");
        }

        // Mirrors the runtime: invoke, copy the response, write it raw, and read it with the codec registered for its result type.
        async System.Threading.Tasks.Task<T?> Invoke<T>(IInvokable invocation)
        {
            using var request = invocation;
            request.SetTarget(target);
            var response = await request.Invoke();
            var copy = Copy(services, response);
            Ensure(copy is Response<T>, "The generated invokable produces a typed response.");
            var codec = (Orleans.Serialization.Invocation.ResponseCodec)provider.GetCodec(copy.GetType());
            var output = new ArrayBufferWriter<byte>();
            using (var session = services.GetRequiredService<SerializerSessionPool>().GetSession())
            {
                var writer = Writer.Create(output, session);
                codec.WriteRaw(ref writer, copy);
                writer.Commit();
            }

            using var readerSession = services.GetRequiredService<SerializerSessionPool>().GetSession();
            var reader = Reader.Create(output.WrittenMemory, readerSession);
            var field = reader.ReadFieldHeader();
            Ensure(provider.TryGetResponseCodec(field.FieldType!, out var registered), "The result type has a registered response codec.");
            return ((Response)registered.ReadRaw(ref reader, ref field)).GetResult<T>();
        }

        async System.Threading.Tasks.Task Check<T>(IInvokable invocation, T expected)
            => Ensure(Equals(expected, await Invoke<T>(invocation)), "Generated primitive responses round-trip through the native message encoding.");
#else
        await System.Threading.Tasks.Task.CompletedTask;
#endif
    }
#if NATIVE_AOT_SMOKE
    private sealed class InvokableTarget : IRpcInvokables, ITargetHolder
    {
        public RpcResponsePayload Result { get; } = new() { Value = 47 };
        public System.Threading.Tasks.Task<bool> BooleanResult { get; set; } = System.Threading.Tasks.Task.FromResult(true);
        public System.Threading.Tasks.ValueTask<int> IntegerResult { get; set; } = new(42);
        public InvokableTarget() => Result.Left = Result;
        public object GetTarget() => this;
        public object? GetComponent(Type type) => type.IsInstanceOfType(this) ? this : null;
        public System.Threading.Tasks.Task<bool> Boolean() => BooleanResult;
        public System.Threading.Tasks.ValueTask<int> Integer() => IntegerResult;
        public System.Threading.Tasks.Task<RpcResponsePayload> Payload() => System.Threading.Tasks.Task.FromResult(Result);
    }
#endif

    public static void ConstructTupleArgumentProxyBeforeInvocation()
    {
        using var services = CreateServices();
        var provider = services.GetRequiredService<CodecProvider>();
        var pool = services.GetRequiredService<CopyContextPool>();
#if NATIVE_AOT_SMOKE
        IRpcTupleArguments proxy = new global::OrleansCodeGen.Orleans.NativeAotSmoke.Proxy_IRpcTupleArguments(provider, pool);
        Ensure(proxy is not null, "The actual generated tuple-argument proxy constructs before invocation.");
#endif
        var reference = new RpcTupleReference { Value = 47 };
        var tuple = Tuple.Create(reference, new DateTime(638000000000000000L, DateTimeKind.Utc));
        var input = new System.Collections.Generic.List<Tuple<RpcTupleReference, DateTime>> { tuple, tuple };
        var copier = provider.GetDeepCopier<System.Collections.Generic.List<Tuple<RpcTupleReference, DateTime>>>();
        var copy = new DeepCopier<System.Collections.Generic.List<Tuple<RpcTupleReference, DateTime>>>(copier, pool).Copy(input);
        Ensure(!ReferenceEquals(input, copy) && ReferenceEquals(tuple, copy[0]) && ReferenceEquals(copy[0], copy[1]),
            "Canonical tuple and list construction preserves immutable tuple identity.");
        Ensure(copy[0].Item1.Value == 47 && copy[0].Item2 == tuple.Item2,
            "Mixed reference/value argument tuples preserve their values.");
    }

    public static void CanonicalValueAndArrayServices()
    {
        using var services = CreateServices();
        var provider = services.GetRequiredService<CodecProvider>();
        var sessions = services.GetRequiredService<SerializerSessionPool>();
        var valueSerializer = new ValueSerializer<RpcGeneratedValue<int>>(provider, sessions);
        var original = new RpcGeneratedValue<int> { Value = 47 };
        var output = new ArrayBufferWriter<byte>();
        valueSerializer.Serialize(ref original, output);
        var value = new RpcGeneratedValue<int>();
        valueSerializer.Deserialize(output.WrittenMemory, ref value);
        Ensure(value.Value == 47, "The public value serializer uses the generated struct codec.");
#if NATIVE_AOT_SMOKE
        Ensure(ReferenceEquals(provider.GetValueSerializer<RpcGeneratedValue<int>>(), provider.GetCodec<RpcGeneratedValue<int>>()),
            "Value and field serializer services share the same generated codec instance.");
#endif

        var box = new RpcResponseBox<byte> { Value = [7, 9] };
        using var response = Response.FromResult(box);
        using var copied = Copy(services, response);
        using var roundTrip = RoundTrip(services, response);
        var copy = copied.GetResult<RpcResponseBox<byte>>();
        var result = roundTrip.GetResult<RpcResponseBox<byte>>();
        Ensure(copy is not null && result is not null && result.Value.Length == 2 && result.Value[0] == 7 && result.Value[1] == 9,
            "Closed generic array codecs preserve the response payload.");
        Ensure(!ReferenceEquals(box, copy) && !ReferenceEquals(box.Value, copy.Value), "Canonical generic array copying isolates the result.");
        copy.Value[0] = 3;
        Ensure(box.Value[0] == 7, "Mutating the copied generic byte array leaves the original unchanged.");
        Ensure(provider.GetCodec<byte[]>() is ByteArrayCodec && provider.GetDeepCopier<byte[]>() is ByteArrayCopier,
            "Auxiliary generic array services preserve optimized direct byte-array dispatch.");
    }

    public static void LegacyOpenConverterArraySurrogate()
    {
        using var services = new ServiceCollection().AddGeneratedContext(new RpcLegacyArraySurrogateContext())
            .Configure<TypeManifestOptions>(static options =>
            {
                options.AddConverter(typeof(RpcLegacyArrayConverter<>));
                options.AddSerializerService<RpcLegacyArrayConverter<int>>(static _ => new());
                // Root only the implementation; a field-codec factory for the box would bypass legacy converter discovery.
                options.AddSerializerService<SurrogateCodec<RpcLegacyArrayBox<int>, RpcGeneratedValue<int[]>, RpcLegacyArrayConverter<int>>>(
                    static provider => new(
                        provider.GetValueSerializer<RpcGeneratedValue<int[]>>(),
                        provider.GetDeepCopier<RpcGeneratedValue<int[]>>(),
                        OrleansGeneratedCodeHelper.GetService<RpcLegacyArrayConverter<int>>(null!, provider)));
            }).BuildServiceProvider();
        var provider = services.GetRequiredService<CodecProvider>();
        Ensure(provider.GetCodec<RpcLegacyArrayBox<int>>()
            is SurrogateCodec<RpcLegacyArrayBox<int>, RpcGeneratedValue<int[]>, RpcLegacyArrayConverter<int>>,
            "Legacy open converter discovery selects the rooted closed array-surrogate codec.");
        var copier = provider.GetDeepCopier<RpcLegacyArrayBox<int>>();
        var source = new RpcLegacyArrayBox<int> { Value = [47, 0, -17] };
        var copy = new DeepCopier<RpcLegacyArrayBox<int>>(copier, services.GetRequiredService<CopyContextPool>()).Copy(source);
        var serializer = services.GetRequiredService<Serializer>();
        var result = serializer.Deserialize<RpcLegacyArrayBox<int>>(serializer.SerializeToArray(source));
        var expected = new[] { 47, 0, -17 };

        Ensure(result is not null && !ReferenceEquals(source, result), "Array-surrogate transport creates an independent box.");
        Ensure(!ReferenceEquals(source, copy), "Array-surrogate copying creates an independent box.");
        Ensure(result.Value.AsSpan().SequenceEqual(expected), "Array-surrogate transport preserves every value.");
        Ensure(copy.Value.AsSpan().SequenceEqual(expected), "Array-surrogate copying preserves every value.");
        Ensure(!ReferenceEquals(source.Value, copy.Value), "Array-surrogate copying isolates the mutable array.");
        Ensure(!ReferenceEquals(source.Value, result.Value), "Array-surrogate transport isolates the mutable array.");
        copy.Value[0] = 59;
        Ensure(source.Value[0] == 47 && result.Value[0] == 47, "Mutating the copy leaves the source and transported arrays unchanged.");
        source.Value[1] = 71;
        Ensure(copy.Value[1] == 0 && result.Value[1] == 0, "Mutating the source leaves both independent arrays unchanged.");
    }

    public static void PrimitiveResponses()
    {
        using var services = CreateServices();
        Check(false);
        Check(true);
        Check(0);
        Check(42);
        Check(-17);

        void Check<T>(T value)
        {
            using var response = Response.FromResult(value);
            using var copy = Copy(services, response);
            Ensure(!ReferenceEquals(response, copy), "Response copies have distinct envelopes.");
            Ensure(Equals(value, copy.GetResult<T>()), "The response copier preserves primitive results.");
            using var roundTrip = RoundTrip(services, response);
            Ensure(Equals(value, roundTrip.GetResult<T>()), "The response codec preserves primitive results.");
            Ensure(services.GetRequiredService<CodecProvider>().GetCodec(response.GetType()) is ResponseCodec,
                "Response dispatch retains the concrete raw response codec.");
        }
    }

    public static void ReferenceResponsePreservesCycles()
    {
        using var services = CreateServices();
        var payload = new RpcResponsePayload { Value = 42 };
        var shared = new RpcResponsePayload { Value = 17, Left = payload };
        payload.Left = shared;
        payload.Right = shared;
        using var response = Response.FromResult(payload);
        using var copy = Copy(services, response);
        Verify(copy.GetResult<RpcResponsePayload>());
        using var roundTrip = RoundTrip(services, response);
        Verify(roundTrip.GetResult<RpcResponsePayload>());

        void Verify(RpcResponsePayload? result)
        {
            Ensure(result is not null, "Reference response payloads retain their root.");
            Ensure(!ReferenceEquals(payload, result), "Mutable response payloads are isolated.");
            Ensure(result.Value == 42 && result.Left.Value == 17, "Payload fields retain their values.");
            Ensure(ReferenceEquals(result.Left, result.Right), "Repeated payload references retain identity.");
            Ensure(ReferenceEquals(result, result.Left.Left), "Payload cycles point to the copied root.");
        }
    }

    public static void NullResponsePayload()
    {
        using var services = CreateServices();
        using var response = Response.FromResult<RpcResponsePayload>(null!);
        using var copy = Copy(services, response);
        using var roundTrip = RoundTrip(services, response);
        Ensure(copy.GetResult<RpcResponsePayload>() is null && roundTrip.GetResult<RpcResponsePayload>() is null,
            "Empty reference response payloads retain null.");
    }

    public static void CompletedAndExceptionResponses()
    {
        using var services = CreateServices();
        var cause = new InvalidOperationException("response failure");
        var mutableData = new RpcResponsePayload { Value = 17 };
        cause.Data["payload"] = mutableData;
        using var exception = Response.FromException(cause);
        using var copied = Copy(services, exception);
        Ensure(ReferenceEquals(exception, copied), "Immutable exception responses retain their identity.");
        Ensure(copied.Exception is { } copiedCause && ReferenceEquals(cause, copiedCause) && ReferenceEquals(mutableData, copiedCause.Data["payload"]),
            "Immutable exception envelope copying retains the existing exception and Data references.");
        Ensure(ReferenceEquals(Response.Completed, Copy(services, Response.Completed)), "Completed responses retain their singleton identity.");
    }

    public static void CompletedResponseRoundTrip()
    {
        using var services = CreateServices();
        using var result = RoundTrip(services, Response.Completed);
        Ensure(ReferenceEquals(Response.Completed, result), "Completed response transport restores the canonical singleton.");
    }

    public static void RawResponses()
    {
        using var services = CreateServices();
        Check(true);
        Check(42);
        Check<RpcResponsePayload>(null!);

        void Check<T>(T value)
        {
            using var response = Response.FromResult(value);
            var codec = (ResponseCodec)services.GetRequiredService<CodecProvider>().GetCodec(response.GetType());
            var buffer = new ArrayBufferWriter<byte>();
            var sessions = services.GetRequiredService<SerializerSessionPool>();
            using (var session = sessions.GetSession())
            {
                var writer = Writer.Create(buffer, session);
                codec.WriteRaw(ref writer, response);
                writer.Commit();
            }

            using var readerSession = sessions.GetSession();
            var reader = Reader.Create(buffer.WrittenMemory, readerSession);
            var field = reader.ReadFieldHeader();
            Ensure(field.FieldType == typeof(T), "Raw message responses encode the result type.");
            using var result = (Response)codec.ReadRaw(ref reader, ref field);
            Ensure(Equals(value, result.GetResult<T>()), "Raw message responses retain result values.");
        }
    }

    public static void ExceptionResponsesRoundTrip()
    {
        using var services = new ServiceCollection().AddGeneratedContext(new ResponseOnlyContext()).BuildServiceProvider();
        using var response = Response.FromException(new InvalidOperationException("response failure", new Exception("inner failure")));
        using var result = RoundTrip(services, response);
        Ensure(result.Exception is InvalidOperationException { Message: "response failure", InnerException.Message: "inner failure" },
            "Exception responses preserve their exception type, message, and inner exception without assembly discovery.");
        Ensure(!ReferenceEquals(response.Exception, result.Exception), "Exception transport creates an independent exception.");
        try
        {
            result.GetResult<int>();
        }
        catch (InvalidOperationException error) when (ReferenceEquals(error, result.Exception))
        {
            return;
        }

        throw new InvalidOperationException("Reading a failed response must rethrow its transported exception.");
    }

    public static void ExceptionResponseDataRoundTrip()
    {
        using var services = CreateServices();
        var payload = new RpcResponsePayload { Value = 17 };
        payload.Left = payload;
        var cause = new InvalidOperationException("response data");
        cause.Data[1] = payload;
        cause.Data[2] = payload;
        using var response = Response.FromException(cause);
        using var result = RoundTrip(services, response);
        Ensure(result.Exception is InvalidOperationException { Message: "response data" } exception
            && exception.Data[1] is RpcResponsePayload { Value: 17 } copy
            && !ReferenceEquals(payload, copy)
            && ReferenceEquals(copy, exception.Data[2])
            && ReferenceEquals(copy, copy.Left),
            "Exception data preserves registered payloads, shared references, and payload cycles.");
    }

    public static void UnregisteredExceptionResponseRoundTrip()
    {
        using var services = new ServiceCollection().AddGeneratedContext(new ResponseOnlyContext()).BuildServiceProvider();
        using var response = Response.FromException(new ArgumentException("unregistered failure", new Exception("inner failure")));
        using var result = RoundTrip(services, response);
#if NATIVE_AOT_SMOKE
        Ensure(result.Exception is UnavailableExceptionFallbackException { ExceptionType: "System.ArgumentException" },
            "An exception without a closed native activator retains its remote type name.");
#else
        Ensure(result.Exception is ArgumentException, "Managed exception transport preserves runtime constructor resolution.");
#endif
        Ensure(result.Exception is { Message: "unregistered failure", InnerException.Message: "inner failure" },
            "An unregistered exception retains the remote failure details.");
        using var forwarded = RoundTrip(services, result);
        Ensure(forwarded.Exception is { Message: "unregistered failure", InnerException.Message: "inner failure" },
            "Forwarding an exception response preserves the remote failure details.");
#if NATIVE_AOT_SMOKE
        Ensure(forwarded.Exception is UnavailableExceptionFallbackException { ExceptionType: "System.ArgumentException" },
            "Forwarding an unavailable exception retains its original remote type name.");
#endif
    }

    private sealed class ResponseOnlyContext : GeneratedContext
    {
        protected override void ConfigureInner(TypeManifestOptions options)
        {
            options.AddResponseSerializers();
            options.AddExceptionActivator(static () => new InvalidOperationException());
        }
    }

#if NATIVE_AOT_SMOKE
    public static void MissingNativeResponseRegistration()
    {
        using var services = CreateServices();
        var provider = services.GetRequiredService<CodecProvider>();
        Check(() => provider.GetCodec(typeof(Response<long>)));
        Check(() => provider.GetDeepCopier(typeof(Response<long>)));

        static void Check(Action lookup)
        {
            try
            {
                lookup();
            }
            catch (CodecNotFoundException exception)
            {
                Ensure(exception.Message.Contains(typeof(Response<long>).ToString(), StringComparison.Ordinal),
                    "Missing response registrations identify the closed response and serialization service.");
                return;
            }

            throw new InvalidOperationException("A missing native response registration must fail at lookup.");
        }
    }
#endif

    private static ServiceProvider CreateServices(Action<TypeManifestOptions>? configure = null)
    {
#if NATIVE_AOT_SMOKE
        var collection = new ServiceCollection().AddGeneratedContext(new global::OrleansCodeGen.OrleansNativeAotSmoke.RpcResponseFactories());
        collection.AddGeneratedContext(new ResponseOnlyContext());
#else
        var collection = new ServiceCollection().AddSerializer(builder => builder.AddAssembly(typeof(IRpcResponses).Assembly));
#endif
        if (configure is not null) collection.Configure(configure);
        return collection.BuildServiceProvider();
    }

    private static Response Copy(ServiceProvider services, Response response)
    {
        var provider = services.GetRequiredService<CodecProvider>();
        var pool = services.GetRequiredService<CopyContextPool>();
        return new DeepCopier<Response>(provider.GetDeepCopier<Response>(), pool).Copy(response);
    }

    private static Response RoundTrip(ServiceProvider services, Response response)
    {
        var codec = services.GetRequiredService<CodecProvider>().GetCodec<Response>();
        var sessions = services.GetRequiredService<SerializerSessionPool>();
        var buffer = new ArrayBufferWriter<byte>();
        using (var session = sessions.GetSession())
        {
            var writer = Writer.Create(buffer, session);
            codec.WriteField(ref writer, 0, typeof(Response), response);
            writer.Commit();
        }

        using var readerSession = sessions.GetSession();
        var reader = Reader.Create(buffer.WrittenMemory, readerSession);
        return (Response)codec.ReadValue(ref reader, reader.ReadFieldHeader())!;
    }

    private static void Ensure([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
