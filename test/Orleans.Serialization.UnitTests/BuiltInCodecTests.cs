using CsCheck;
#if NET8_0_OR_GREATER
using Orleans;
using Orleans.CodeGeneration;
#endif
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Cloning;
using Orleans.Serialization.Codecs;
using Orleans.Serialization.Serializers;
using Orleans.Serialization.TestKit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FSharp.Core;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Linq;
using System.Net;
using System.Numerics;
#if NET8_0_OR_GREATER
using System.Collections.Frozen;
using System.Xml.Linq;
using Orleans.Runtime;
using Orleans.Runtime.Serialization;
#endif
using Xunit;
using Microsoft.FSharp.Collections;
using Microsoft.Extensions.Options;
using Orleans.Serialization.Configuration;
using System.Reflection;
using System.CodeDom.Compiler;
using System.Collections;
using Orleans.Serialization.Invocation;
using System.Globalization;
using System.Threading;
using System.Threading.Tasks;

namespace Orleans.Serialization.UnitTests
{
    [AttributeUsage(AttributeTargets.Class)]
    internal sealed class OwnershipCodecTestsAttribute(Type valueType) : Attribute
    {
        public Type ValueType { get; } = valueType;
    }

    internal static class CsCheckAdaptor
    {
        public static Action<Action<TValue>> ToValueProvider<TValue>(this Gen<TValue> gen) => value => gen.Sample(value);
    }

    [GenerateSerializer]
    public enum MyEnum : short
    {
        None,
        One,
        Two
    }

    /// <summary>
    /// Tests for Orleans' built-in codecs for primitive and common .NET types.
    /// Orleans provides optimized serialization codecs for commonly used types including:
    /// - Primitive types (int, bool, etc.)
    /// - Common .NET types (DateTime, Guid, Version, etc.)
    /// - Collection types (List, Dictionary, arrays, etc.)
    /// - Nullable types
    /// - Enums
    ///
    /// These codecs are designed for:
    /// - High performance with minimal allocations
    /// - Compact binary representation
    /// - Version tolerance (forward/backward compatibility)
    /// - Cross-language support where applicable
    /// </summary>
    [Trait("Category", "BVT")]
    [Trait("Suite", "BVT")]
    [Trait("Provider", "None")]
    [Trait("Area", "Serialization")]
    public class CodecTestTests
    {
        [Fact]
        public void EveryCodecHasTests()
        {
            var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
            var serializerOptions = services.GetRequiredService<IOptions<TypeManifestOptions>>();
            var typesWithCodecs = new HashSet<Type>();
            var typesWithCopiers = new HashSet<Type>();
            foreach (var codec in serializerOptions.Value.Serializers)
            {
                if (codec.IsAbstract || codec.GetCustomAttribute<GeneratedCodeAttribute>() is not null)
                {
                    continue;
                }

                foreach (var iface in codec.GetInterfaces())
                {
                    if (!iface.IsGenericType)
                    {
                        continue;
                    }

                    var gtd = iface.GetGenericTypeDefinition();
                    if (gtd == typeof(IFieldCodec<>) && iface.GenericTypeArguments[0] is { IsArray: false })
                    {
                        var typeArg = iface.GenericTypeArguments[0] switch
                        {
                            { IsGenericType: true } gt => gt.GetGenericTypeDefinition(),
                            { } t => t,
                        };
                        typesWithCodecs.Add(typeArg);
                    }

                    if (gtd == typeof(IDeepCopier<>) && iface.GenericTypeArguments[0] is { IsArray: false })
                    {
                        var typeArg = iface.GenericTypeArguments[0] switch
                        {
                            { IsGenericType: true } gt => gt.GetGenericTypeDefinition(),
                            { } t => t,
                        };
                        typesWithCopiers.Add(typeArg);
                    }
                }
            }

            var typesWithCodecTests = new HashSet<Type>();
            var typesWithCopierTests = new HashSet<Type>();
            foreach (var type in typeof(CodecTestTests).Assembly.GetTypes())
            {
                if (type.GetCustomAttribute<OwnershipCodecTestsAttribute>() is { } ownershipTests)
                {
                    typesWithCodecTests.Add(ownershipTests.ValueType);
                    typesWithCopierTests.Add(ownershipTests.ValueType);
                }

                if (type.BaseType is not { IsGenericType: true } baseType)
                {
                    continue;
                }

                var genericTypeDefinition = baseType.GetGenericTypeDefinition();
                if (genericTypeDefinition == typeof(FieldCodecTester<,>))
                {
                    var typeArg = baseType.GenericTypeArguments[0] switch
                    {
                        { IsGenericType: true } gt => gt.GetGenericTypeDefinition(),
                        { } t => t,
                    };

                    typesWithCodecTests.Add(typeArg);
                }
                else if (genericTypeDefinition == typeof(CopierTester<,>))
                {
                    var typeArg = baseType.GenericTypeArguments[0] switch
                    {
                        { IsGenericType: true } gt => gt.GetGenericTypeDefinition(),
                        { } t => t,
                    };

                    typesWithCopierTests.Add(typeArg);
                }
            }

            var excludedTypes = new HashSet<Type>();
            TryAddExcludedType(excludedTypes, "UnitTests.GrainInterfaces.UnserializableType, TestGrainInterfaces");
            TryAddExcludedType(excludedTypes, "UnitTests.GrainInterfaces.UndeserializableType, TestGrainInterfaces");

            var typesWithoutCodecTests = typesWithCodecs.Except(typesWithCodecTests).Except(excludedTypes).ToArray();
            if (typesWithoutCodecTests.Length > 0)
            {
                Assert.Fail($"Missing codec tests for \n * {string.Join("\n * ", typesWithoutCodecTests.Select(t => t.ToString()))}");
            }

            var typesWithoutCopierTests = typesWithCopiers.Except(typesWithCopierTests).Except(excludedTypes).ToArray();
            if (typesWithoutCopierTests.Length > 0)
            {
                Assert.Fail($"Missing copier tests for \n * {string.Join("\n * ", typesWithoutCopierTests.Select(t => t.ToString()))}");
            }

            static void TryAddExcludedType(HashSet<Type> excluded, string typeName)
            {
                if (Type.GetType(typeName) is { } type)
                {
                    excluded.Add(type);
                }
            }
        }
    }

    /// <summary>
    /// Tests enum serialization and deserialization.
    /// Enums in Orleans are serialized efficiently as their underlying type values,
    /// ensuring compact representation and support for undefined enum values.
    /// </summary>
    public class EnumTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<MyEnum, IFieldCodec<MyEnum>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IFieldCodec<MyEnum> CreateCodec() => ServiceProvider.GetRequiredService<ICodecProvider>().GetCodec<MyEnum>();
        protected override MyEnum CreateValue() => (MyEnum)Random.Next((int)MyEnum.None, (int)MyEnum.Two);
        protected override MyEnum[] TestValues => [MyEnum.None, MyEnum.One, MyEnum.Two, (MyEnum)(-1), (MyEnum)10_000];
        protected override void Configure(ISerializerBuilder builder)
        {
            builder.Services.RemoveAll(typeof(IFieldCodec<MyEnum>));
        }

        protected override Action<Action<MyEnum>> ValueProvider => Gen.Int.Select(v => (MyEnum)v).ToValueProvider();
    }

    public class EnumCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<MyEnum, IDeepCopier<MyEnum>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IDeepCopier<MyEnum> CreateCopier() => ServiceProvider.GetRequiredService<ICodecProvider>().GetDeepCopier<MyEnum>();
        protected override MyEnum CreateValue() => (MyEnum)Random.Next((int)MyEnum.None, (int)MyEnum.Two);
        protected override MyEnum[] TestValues => [MyEnum.None, MyEnum.One, MyEnum.Two, (MyEnum)(-1), (MyEnum)10_000];
        protected override void Configure(ISerializerBuilder builder)
        {
            builder.Services.RemoveAll(typeof(IFieldCodec<MyEnum>));
        }

        protected override Action<Action<MyEnum>> ValueProvider => Gen.Int.Select(v => (MyEnum)v).ToValueProvider();
    }

    public class DateTimeKindTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<DateTimeKind, IFieldCodec<DateTimeKind>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IFieldCodec<DateTimeKind> CreateCodec() => ServiceProvider.GetRequiredService<ICodecProvider>().GetCodec<DateTimeKind>();
        protected override DateTimeKind CreateValue() => (DateTimeKind)Random.Next((int)DateTimeKind.Unspecified, (int)DateTimeKind.Local + 1);
        protected override DateTimeKind[] TestValues => [DateTimeKind.Utc, DateTimeKind.Unspecified, (DateTimeKind)(-1), (DateTimeKind)10_000];

        protected override Action<Action<DateTimeKind>> ValueProvider => Gen.Int.Select(v => (DateTimeKind)v).ToValueProvider();
    }

    public class DateTimeKindCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<DateTimeKind, IDeepCopier<DateTimeKind>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IDeepCopier<DateTimeKind> CreateCopier() => ServiceProvider.GetRequiredService<ICodecProvider>().GetDeepCopier<DateTimeKind>();
        protected override DateTimeKind CreateValue() => (DateTimeKind)Random.Next((int)DateTimeKind.Unspecified, (int)DateTimeKind.Local + 1);
        protected override DateTimeKind[] TestValues => [DateTimeKind.Utc, DateTimeKind.Local, (DateTimeKind)(-1), (DateTimeKind)10_000];

        protected override Action<Action<DateTimeKind>> ValueProvider => Gen.Int.Select(v => (DateTimeKind)v).ToValueProvider();
    }

    public class DayOfWeekTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<DayOfWeek, IFieldCodec<DayOfWeek>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IFieldCodec<DayOfWeek> CreateCodec() => ServiceProvider.GetRequiredService<ICodecProvider>().GetCodec<DayOfWeek>();
        protected override DayOfWeek CreateValue() => (DayOfWeek)Random.Next((int)DayOfWeek.Sunday, (int)DayOfWeek.Saturday + 1);
        protected override DayOfWeek[] TestValues => [DayOfWeek.Monday, DayOfWeek.Sunday, (DayOfWeek)(-1), (DayOfWeek)10_000];

        protected override Action<Action<DayOfWeek>> ValueProvider => Gen.Int.Select(v => (DayOfWeek)v).ToValueProvider();
    }

    public class DayOfWeekCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<DayOfWeek, IDeepCopier<DayOfWeek>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IDeepCopier<DayOfWeek> CreateCopier() => ServiceProvider.GetRequiredService<ICodecProvider>().GetDeepCopier<DayOfWeek>();
        protected override DayOfWeek CreateValue() => (DayOfWeek)Random.Next((int)DayOfWeek.Sunday, (int)DayOfWeek.Saturday);
        protected override DayOfWeek[] TestValues => [DayOfWeek.Monday, DayOfWeek.Sunday, (DayOfWeek)(-1), (DayOfWeek)10_000];

        protected override Action<Action<DayOfWeek>> ValueProvider => Gen.Int.Select(v => (DayOfWeek)v).ToValueProvider();
    }

    public class NullableIntTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<int?, IFieldCodec<int?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IFieldCodec<int?> CreateCodec() => ServiceProvider.GetRequiredService<ICodecProvider>().GetCodec<int?>();
        protected override int? CreateValue() => TestValues[Random.Next(TestValues.Length)];
        protected override int?[] TestValues => [null, 1, 2, -3];
    }

    public class NullableIntCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<int?, IDeepCopier<int?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IDeepCopier<int?> CreateCopier() => ServiceProvider.GetRequiredService<ICodecProvider>().GetDeepCopier<int?>();
        protected override int? CreateValue() => TestValues[Random.Next(TestValues.Length)];
        protected override int?[] TestValues => [null, 1, 2, -3];
    }

    public class DateTimeTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<DateTime, DateTimeCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateTime CreateValue() => DateTime.UtcNow;
        protected override DateTime[] TestValues => [DateTime.MinValue, DateTime.MaxValue, new DateTime(1970, 1, 1, 0, 0, 0)];
        protected override Action<Action<DateTime>> ValueProvider => Gen.DateTime.ToValueProvider();
    }

    public class DateTimeCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<DateTime, IDeepCopier<DateTime>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateTime CreateValue() => DateTime.UtcNow;
        protected override DateTime[] TestValues => [DateTime.MinValue, DateTime.MaxValue, new DateTime(1970, 1, 1, 0, 0, 0)];
        protected override Action<Action<DateTime>> ValueProvider => Gen.DateTime.ToValueProvider();
    }

#if NET6_0_OR_GREATER
    public class DateOnlyTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<DateOnly, DateOnlyCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateOnly CreateValue() => DateOnly.FromDateTime(DateTime.UtcNow);
        protected override DateOnly[] TestValues => [DateOnly.MinValue, DateOnly.MaxValue, new DateOnly(1970, 1, 1), CreateValue()];
        protected override Action<Action<DateOnly>> ValueProvider => assert => Gen.Date.Sample(dt => assert(DateOnly.FromDateTime(dt)));
    }

    public class TimeOnlyTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TimeOnly, TimeOnlyCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TimeOnly CreateValue() => TimeOnly.FromDateTime(DateTime.UtcNow);
        protected override TimeOnly[] TestValues => [TimeOnly.MinValue, TimeOnly.MaxValue, TimeOnly.FromTimeSpan(TimeSpan.Zero), CreateValue()];
        protected override Action<Action<TimeOnly>> ValueProvider => assert => Gen.Date.Sample(dt => assert(TimeOnly.FromDateTime(dt)));
    }

    public class DateOnlyCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<DateOnly, IDeepCopier<DateOnly>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateOnly CreateValue() => DateOnly.FromDateTime(DateTime.UtcNow);
        protected override DateOnly[] TestValues => [DateOnly.MinValue, DateOnly.MaxValue, new DateOnly(1970, 1, 1), CreateValue()];
        protected override Action<Action<DateOnly>> ValueProvider => assert => Gen.Date.Sample(dt => assert(DateOnly.FromDateTime(dt)));
    }

    public class TimeOnlyCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TimeOnly, IDeepCopier<TimeOnly>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TimeOnly CreateValue() => TimeOnly.FromDateTime(DateTime.UtcNow);
        protected override TimeOnly[] TestValues => [TimeOnly.MinValue, TimeOnly.MaxValue, TimeOnly.FromTimeSpan(TimeSpan.Zero), CreateValue()];
        protected override Action<Action<TimeOnly>> ValueProvider => assert => Gen.Date.Sample(dt => assert(TimeOnly.FromDateTime(dt)));
    }
#endif

    public class TimeSpanTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TimeSpan, TimeSpanCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TimeSpan CreateValue() => TimeSpan.FromMilliseconds(Guid.NewGuid().GetHashCode());
        protected override TimeSpan[] TestValues => [TimeSpan.MinValue, TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromSeconds(12345)];
        protected override Action<Action<TimeSpan>> ValueProvider => Gen.TimeSpan.ToValueProvider();
    }

    public class TimeSpanCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TimeSpan, IDeepCopier<TimeSpan>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TimeSpan CreateValue() => TimeSpan.FromMilliseconds(Guid.NewGuid().GetHashCode());
        protected override TimeSpan[] TestValues => [TimeSpan.MinValue, TimeSpan.MaxValue, TimeSpan.Zero, TimeSpan.FromSeconds(12345)];
        protected override Action<Action<TimeSpan>> ValueProvider => Gen.TimeSpan.ToValueProvider();
    }

    public class DateTimeOffsetTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<DateTimeOffset, DateTimeOffsetCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateTimeOffset CreateValue() => DateTime.UtcNow;
        protected override DateTimeOffset[] TestValues =>
        [
            DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue,
            new DateTimeOffset(new DateTime(1970, 1, 1, 0, 0, 0), TimeSpan.FromHours(11.5)),
            new DateTimeOffset(new DateTime(1970, 1, 1, 0, 0, 0), TimeSpan.FromHours(-11.5)),
        ];

        protected override Action<Action<DateTimeOffset>> ValueProvider => Gen.DateTimeOffset.ToValueProvider();
    }

    public class DateTimeOffsetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<DateTimeOffset, IDeepCopier<DateTimeOffset>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override DateTimeOffset CreateValue() => DateTime.UtcNow;
        protected override DateTimeOffset[] TestValues =>
        [
            DateTimeOffset.MinValue,
            DateTimeOffset.MaxValue,
            new DateTimeOffset(new DateTime(1970, 1, 1, 0, 0, 0), TimeSpan.FromHours(11.5)),
            new DateTimeOffset(new DateTime(1970, 1, 1, 0, 0, 0), TimeSpan.FromHours(-11.5)),
        ];

        protected override Action<Action<DateTimeOffset>> ValueProvider => Gen.DateTimeOffset.ToValueProvider();
    }

    public class VersionTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Version, VersionCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Version CreateValue() => new();
        protected override Version[] TestValues =>
        [
            new Version(),
            new Version(1, 2),
            new Version(1, 2, 3),
            new Version(1, 2, 3, 4),
            new Version("1.2"),
            new Version("1.2.3"),
            new Version("1.2.3.4")
        ];

        protected override bool Equals(Version? left, Version? right) => left == right && (left is null || left.GetHashCode() == right!.GetHashCode());
    }

    public class VersionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Version, IDeepCopier<Version>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Version CreateValue() => new();
        protected override Version[] TestValues =>
        [
            new Version(),
            new Version(1, 2),
            new Version(1, 2, 3),
            new Version(1, 2, 3, 4),
            new Version("1.2"),
            new Version("1.2.3"),
            new Version("1.2.3.4")
        ];

        protected override bool Equals(Version? left, Version? right) => left == right && (left is null || left.GetHashCode() == right!.GetHashCode());

        protected override bool IsImmutable => true;
    }

    public class BitVector32Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<BitVector32, BitVector32Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override BitVector32 CreateValue() => new(Random.Next());

        protected override BitVector32[] TestValues =>
        [
            new BitVector32(0),
            new BitVector32(100),
            new BitVector32(-100),
            CreateValue(),
            CreateValue(),
            CreateValue()
        ];

        protected override bool Equals(BitVector32 left, BitVector32 right) => left.Equals(right) && left.GetHashCode() == right.GetHashCode();
    }

    public class BitVector32CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<BitVector32, IDeepCopier<BitVector32>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override BitVector32 CreateValue() => new(Random.Next());

        protected override BitVector32[] TestValues =>
        [
            new BitVector32(0),
            new BitVector32(100),
            new BitVector32(-100),
            CreateValue(),
            CreateValue(),
            CreateValue()
        ];

        protected override bool Equals(BitVector32 left, BitVector32 right) => left.Equals(right) && left.GetHashCode() == right.GetHashCode();
    }

    public class KeyValuePairTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<KeyValuePair<string?, string?>, KeyValuePairCodec<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override KeyValuePair<string?, string?> CreateValue() => KeyValuePair.Create<string?, string?>(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override KeyValuePair<string?, string?>[] TestValues =>
        [
            default,
            KeyValuePair.Create<string?, string?>(null, null),
            KeyValuePair.Create<string?, string?>(string.Empty, "foo"),
            KeyValuePair.Create<string?, string?>("foo", "bar"),
            KeyValuePair.Create<string?, string?>("foo", "foo"),
        ];
    }

    public class KeyValuePairCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<KeyValuePair<string?, string?>, KeyValuePairCopier<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override KeyValuePair<string?, string?> CreateValue() => KeyValuePair.Create<string?, string?>(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override KeyValuePair<string?, string?>[] TestValues =>
        [
            default,
            KeyValuePair.Create<string?, string?>(null, null),
            KeyValuePair.Create<string?, string?>(string.Empty, "foo"),
            KeyValuePair.Create<string?, string?>("foo", "bar"),
            KeyValuePair.Create<string?, string?>("foo", "foo"),
        ];
    }

    public class Tuple1Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?>, TupleCodec<string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?> CreateValue() => Tuple.Create<string?>(Guid.NewGuid().ToString());

        protected override Tuple<string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?>(null),
            Tuple.Create<string?>(string.Empty),
            Tuple.Create<string?>("foobar")
        ];
    }

    public class Tuple1CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?>, TupleCopier<string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?> CreateValue() => Tuple.Create<string?>(Guid.NewGuid().ToString());

        protected override Tuple<string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?>(null),
            Tuple.Create<string?>(string.Empty),
            Tuple.Create<string?>("foobar")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple2Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?>, TupleCodec<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?> CreateValue() => Tuple.Create<string?, string?>(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override Tuple<string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?>(null, null),
            Tuple.Create<string?, string?>(string.Empty, "foo"),
            Tuple.Create<string?, string?>("foo", "bar"),
            Tuple.Create<string?, string?>("foo", "foo"),
        ];
    }

    public class Tuple2CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?>, TupleCopier<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?> CreateValue() => Tuple.Create<string?, string?>(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override Tuple<string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?>(null, null),
            Tuple.Create<string?, string?>(string.Empty, "foo"),
            Tuple.Create<string?, string?>("foo", "bar"),
            Tuple.Create<string?, string?>("foo", "foo"),
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple3Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?>, TupleCodec<string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?>(default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?>(string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?>("foo", "bar", "baz"),
            Tuple.Create<string?, string?, string?>("foo", "foo", "foo")
        ];
    }

    public class Tuple3CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?>, TupleCopier<string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?>(default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?>(string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?>("foo", "bar", "baz"),
            Tuple.Create<string?, string?, string?>("foo", "foo", "foo")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple4Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?, string?>, TupleCodec<string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?>("foo", "bar", "baz", "4"),
            Tuple.Create<string?, string?, string?, string?>("foo", "foo", "foo", "foo")
        ];
    }

    public class Tuple4CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?, string?>, TupleCopier<string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?>("foo", "bar", "baz", "4"),
            Tuple.Create<string?, string?, string?, string?>("foo", "foo", "foo", "foo")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple5Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?, string?, string?>, TupleCodec<string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty,string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5"),
            Tuple.Create<string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class Tuple5CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?, string?, string?>, TupleCopier<string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty,string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5"),
            Tuple.Create<string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple6Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?, string?, string?, string?>, TupleCodec<string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6"),
            Tuple.Create<string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class Tuple6CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?, string?, string?, string?>, TupleCopier<string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6"),
            Tuple.Create<string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple7Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?, string?, string?, string?, string?>, TupleCodec<string?, string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6", "7"),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class Tuple7CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?, string?, string?, string?, string?>, TupleCopier<string?, string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?, string?> CreateValue() => Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override Tuple<string?, string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            null!,
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6", "7"),
            Tuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo", "foo")
        ];

        protected override bool IsImmutable => true;
    }

    public class Tuple8Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>, TupleCodec<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>> CreateValue() => new(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            new Tuple<string?>(Guid.NewGuid().ToString()));

        protected override Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>[] TestValues =>
        [
            null!,
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>(default, default, default, default, default, default, default, new Tuple<string?>(default)),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo", Tuple.Create<string?>("foo")),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>("foo", "bar", "baz", "4", "5", "6", "7", Tuple.Create<string?>("8")),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>("foo", "foo", "foo", "foo", "foo", "foo", "foo", Tuple.Create<string?>("foo"))
        ];
    }

    public class Tuple8CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>, TupleCopier<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>> CreateValue() => new(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            new Tuple<string?>(Guid.NewGuid().ToString()));

        protected override Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>[] TestValues =>
        [
            null!,
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>(default, default, default, default, default, default, default, new Tuple<string?>(default)),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo", Tuple.Create<string?>("foo")),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>("foo", "bar", "baz", "4", "5", "6", "7", Tuple.Create<string?>("8")),
            new Tuple<string?, string?, string?, string?, string?, string?, string?, Tuple<string?>>("foo", "foo", "foo", "foo", "foo", "foo", "foo", Tuple.Create<string?>("foo"))
        ];

        protected override bool IsImmutable => true;
    }

    public class ValueTupleTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple, ValueTupleCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple CreateValue() => default;

        protected override ValueTuple[] TestValues => [default];
    }

    public class ValueTupleCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple, ValueTupleCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple CreateValue() => default;

        protected override ValueTuple[] TestValues => [default];
    }

    public class ValueTuple1Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?>, ValueTupleCodec<string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?> CreateValue() => ValueTuple.Create(Guid.NewGuid().ToString());

        protected override ValueTuple<string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?>(null),
            ValueTuple.Create<string?>(string.Empty),
            ValueTuple.Create<string?>("foobar")
        ];
    }

    public class ValueTuple1CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?>, ValueTupleCopier<string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?> CreateValue() => ValueTuple.Create(Guid.NewGuid().ToString());

        protected override ValueTuple<string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?>(null),
            ValueTuple.Create<string?>(string.Empty),
            ValueTuple.Create<string?>("foobar")
        ];
    }

    public class ValueTuple2Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?>, ValueTupleCodec<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?> CreateValue() => ValueTuple.Create(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?>(null, null),
            ValueTuple.Create<string?, string?>(string.Empty, "foo"),
            ValueTuple.Create<string?, string?>("foo", "bar"),
            ValueTuple.Create<string?, string?>("foo", "foo"),
        ];
    }

    public class ValueTuple2CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?>, ValueTupleCopier<string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?> CreateValue() => ValueTuple.Create(Guid.NewGuid().ToString(), Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?>(null, null),
            ValueTuple.Create<string?, string?>(string.Empty, "foo"),
            ValueTuple.Create<string?, string?>("foo", "bar"),
            ValueTuple.Create<string?, string?>("foo", "foo"),
        ];
    }

    public class ValueTuple3Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?>, ValueTupleCodec<string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?>(default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?>(string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?>("foo", "bar", "baz"),
            ValueTuple.Create<string?, string?, string?>("foo", "foo", "foo")
        ];
    }

    public class ValueTuple3CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?>, ValueTupleCopier<string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?>(default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?>(string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?>("foo", "bar", "baz"),
            ValueTuple.Create<string?, string?, string?>("foo", "foo", "foo")
        ];
    }

    public class ValueTuple4Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?, string?>, ValueTupleCodec<string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?>("foo", "bar", "baz", "4"),
            ValueTuple.Create<string?, string?, string?, string?>("foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple4CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?, string?>, ValueTupleCopier<string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?>("foo", "bar", "baz", "4"),
            ValueTuple.Create<string?, string?, string?, string?>("foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple5Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?, string?, string?>, ValueTupleCodec<string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty,string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5"),
            ValueTuple.Create<string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple5CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?, string?, string?>, ValueTupleCopier<string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty,string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5"),
            ValueTuple.Create<string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple6Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?, string?, string?, string?>, ValueTupleCodec<string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple6CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?, string?, string?, string?>, ValueTupleCopier<string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple7Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?, string?, string?, string?, string?>, ValueTupleCodec<string?, string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6", "7"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple7opierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?, string?, string?, string?, string?>, ValueTupleCopier<string?, string?, string?, string?, string?, string?, string?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?> CreateValue() => ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString());

        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?>[] TestValues =>
        [
            default,
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(default(string?), default(string?), default(string?), default(string?), default(string?), default(string?), default(string?)),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "bar", "baz", "4", "5", "6", "7"),
            ValueTuple.Create<string?, string?, string?, string?, string?, string?, string?>("foo", "foo", "foo", "foo", "foo", "foo", "foo")
        ];
    }

    public class ValueTuple8Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>, ValueTupleCodec<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>> CreateValue() => new(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            ValueTuple.Create(Guid.NewGuid().ToString()));

        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>[] TestValues =>
        [
            default,
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>(default, default, default, default, default, default, default, ValueTuple.Create(default(string?))),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo", ValueTuple.Create("foo")),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>("foo", "bar", "baz", "4", "5", "6", "7", ValueTuple.Create("8")),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>("foo", "foo", "foo", "foo", "foo", "foo", "foo", ValueTuple.Create("foo"))
        ];
    }

    public class ValueTuple8CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>, ValueTupleCopier<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>> CreateValue() => new(
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            Guid.NewGuid().ToString(),
            ValueTuple.Create(Guid.NewGuid().ToString()));

        protected override ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>[] TestValues =>
        [
            default,
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>(default, default, default, default, default, default, default, ValueTuple.Create(default(string?))),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, "foo", ValueTuple.Create("foo")),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>("foo", "bar", "baz", "4", "5", "6", "7", ValueTuple.Create("8")),
            new ValueTuple<string?, string?, string?, string?, string?, string?, string?, ValueTuple<string?>>("foo", "foo", "foo", "foo", "foo", "foo", "foo", ValueTuple.Create("foo"))
        ];
    }

    public class BoolCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<bool, BoolCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool CreateValue() => true;
        protected override bool Equals(bool left, bool right) => left == right;
        protected override bool[] TestValues => [false, true];
    }

    public class BoolCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<bool, IDeepCopier<bool>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool CreateValue() => true;
        protected override bool Equals(bool left, bool right) => left == right;
        protected override bool[] TestValues => [false, true];
    }

    public class StringCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<string, StringCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override string CreateValue() => Guid.NewGuid().ToString();
        protected override bool Equals(string? left, string? right) => StringComparer.Ordinal.Equals(left, right);
        protected override string[] TestValues => [null!, string.Empty, new string('*', 6), new string('x', 4097), "Hello, World!"];

        [Fact]
        public void WriteField_EmitsUtf8BytesWithLengthPrefix()
        {
            string[] values =
            {
                string.Empty, "orleans", new string('x', 41), new string('x', 42), new string('x', 43),
                new string('\u0800', 42), new string('\u0800', 42) + "a",
                new string('\u0800', 42) + "aa", new string('\u0800', 43), "á日本😀",
                "a\uD800b\uDC00c", new string('x', 500) + "😀" + new string('\u0800', 10)
            };

            foreach (var value in values)
            {
                var payload = System.Text.Encoding.UTF8.GetBytes(value);
                var expected = new ArrayBufferWriter<byte>();
                var expectedWriter = Writer.Create(expected, session: null!);
                expectedWriter.WriteFieldHeaderExpected(0, Orleans.Serialization.WireProtocol.WireType.LengthPrefixed);
                expectedWriter.WriteVarUInt32((uint)payload.Length);
                expectedWriter.Write(payload);
                expectedWriter.Commit();

                var contiguous = new ArrayBufferWriter<byte>();
                using var contiguousSession = SessionPool.GetSession();
                var contiguousWriter = Writer.Create(contiguous, contiguousSession);
                StringCodec.WriteField(ref contiguousWriter, 0, value);
                contiguousWriter.Commit();
                Assert.Equal(expected.WrittenSpan.ToArray(), contiguous.WrittenSpan.ToArray());

                var small = new ArrayBufferWriter<byte>(1);
                using var smallSession = SessionPool.GetSession();
                var smallWriter = Writer.Create(small, smallSession);
                StringCodec.WriteField(ref smallWriter, 0, value);
                smallWriter.Commit();
                Assert.Equal(expected.WrittenSpan.ToArray(), small.WrittenSpan.ToArray());

                var fieldOutput = new ArrayBufferWriter<byte>();
                using var fieldSession = SessionPool.GetSession();
                var fieldWriter = Writer.Create(fieldOutput, fieldSession);
                IFieldCodec<string> codec = new StringCodec();
                codec.WriteField(ref fieldWriter, 0, typeof(string), value);
                fieldWriter.Commit();
                Assert.Equal(expected.WrittenSpan.ToArray(), fieldOutput.WrittenSpan.ToArray());
            }
        }

        [Fact]
        public void WriteField_PreservesReferencesAndSessionReset()
        {
            var value = new string("référence😀".AsSpan());
            using var writerSession = SessionPool.GetSession();
            using var readerSession = SessionPool.GetSession();

            for (var iteration = 0; iteration < 2; iteration++)
            {
                var output = new ArrayBufferWriter<byte>();
                var writer = Writer.Create(output, writerSession);
                StringCodec.WriteField(ref writer, 0, value);
                StringCodec.WriteField(ref writer, 0, value);
                writer.Commit();

                var reader = Reader.Create(output.WrittenMemory, readerSession);
                var first = StringCodec.ReadValue(ref reader, reader.ReadFieldHeader());
                var second = StringCodec.ReadValue(ref reader, reader.ReadFieldHeader());
                Assert.Equal(value, first);
                Assert.Same(first, second);

                writerSession.Reset();
                readerSession.Reset();
            }
        }

        [Fact]
        public void WriteField_RoundTripsUnicodeAcrossSegments()
        {
            var value = new string('x', 510) + "😀日本" + new string('y', 20);
            var output = new TestMultiSegmentBufferWriter(maxAllocationSize: 8);
            using var writerSession = SessionPool.GetSession();
            var writer = Writer.Create(output, writerSession);
            StringCodec.WriteField(ref writer, 0, value);
            writer.Commit();

            using var readerSession = SessionPool.GetSession();
            var reader = Reader.Create(output.GetReadOnlySequence(maxSegmentSize: 1), readerSession);
            Assert.Equal(value, StringCodec.ReadValue(ref reader, reader.ReadFieldHeader()));
        }
    }

    public class StringCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<string, IDeepCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override string CreateValue() => Guid.NewGuid().ToString();
        protected override bool Equals(string? left, string? right) => StringComparer.Ordinal.Equals(left, right);
        protected override string[] TestValues => [null!, string.Empty, new string('*', 6), new string('x', 4097), "Hello, World!"];

        protected override bool IsImmutable => true;
    }

    public class ObjectCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<object, ObjectCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override object CreateValue() => new();
        protected override bool Equals(object? left, object? right) => ReferenceEquals(left, right) || typeof(object) == left?.GetType() && typeof(object) == right?.GetType();
        protected override object[] TestValues => [null!, new object()];
    }

    public class ObjectCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<object, ObjectCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override object CreateValue() => new();
        protected override bool Equals(object? left, object? right) => ReferenceEquals(left, right) || typeof(object) == left?.GetType() && typeof(object) == right?.GetType();
        protected override object[] TestValues => [null!, new object()];
        protected override bool IsImmutable => true;
    }

    public class BitArrayCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<BitArray, BitArrayCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override BitArray CreateValue() => new BitArray(Guid.NewGuid().ToByteArray());

        protected override bool Equals(BitArray? left, BitArray? right) => ReferenceEquals(left, right) || left!.Length == right!.Length && Enumerable.Range(0, left.Length).All(i => left[i] == right[i]);

        protected override BitArray[] TestValues =>
        [
            null!,
            new BitArray(0, false),
            new BitArray(Enumerable.Range(0, Random.Next(4097)).Select(b => unchecked((byte)b)).ToArray()),
            CreateValue(),
        ];
    }

    public class BitArrayCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<BitArray, BitArrayCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override BitArray CreateValue() => new BitArray(Guid.NewGuid().ToByteArray());

        protected override bool Equals(BitArray? left, BitArray? right) => ReferenceEquals(left, right) || left!.Length == right!.Length && Enumerable.Range(0, left.Length).All(i => left[i] == right[i]);

        protected override BitArray[] TestValues =>
        [
            null!,
            new BitArray(0, false),
            new BitArray(Enumerable.Range(0, Random.Next(4097)).Select(b => unchecked((byte)b)).ToArray()),
            CreateValue(),
        ];
    }

    public class ByteArrayCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<byte[], ByteArrayCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override byte[] CreateValue() => Guid.NewGuid().ToByteArray();

        protected override bool Equals(byte[]? left, byte[]? right) => ReferenceEquals(left, right) || left.SequenceEqual(right);

        protected override byte[][] TestValues =>
        [
            null!,
            Array.Empty<byte>(),
            Enumerable.Range(0, 4097).Select(b => unchecked((byte)b)).ToArray(), CreateValue(),
        ];
    }

    public class ByteArrayCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<byte[], ByteArrayCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override byte[] CreateValue() => Guid.NewGuid().ToByteArray();

        protected override bool Equals(byte[]? left, byte[]? right) => ReferenceEquals(left, right) || left.SequenceEqual(right);

        protected override byte[][] TestValues =>
        [
            null!,
            Array.Empty<byte>(),
            Enumerable.Range(0, 4097).Select(b => unchecked((byte)b)).ToArray(), CreateValue(),
        ];
    }

    public class MemoryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Memory<int>, MemoryCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Memory<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new Memory<int>(array, start, len);
        }

        protected override bool Equals(Memory<int> left, Memory<int> right) => left.Span.SequenceEqual(right.Span);
        protected override Memory<int>[] TestValues => [default, new Memory<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class MemoryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Memory<int>, MemoryCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Memory<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new Memory<int>(array, start, len);
        }

        protected override bool Equals(Memory<int> left, Memory<int> right) => left.Span.SequenceEqual(right.Span);
        protected override Memory<int>[] TestValues => [default, new Memory<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ReadOnlyMemoryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ReadOnlyMemory<int>, ReadOnlyMemoryCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyMemory<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new ReadOnlyMemory<int>(array, start, len);
        }

        protected override bool Equals(ReadOnlyMemory<int> left, ReadOnlyMemory<int> right) => left.Span.SequenceEqual(right.Span);
        protected override ReadOnlyMemory<int>[] TestValues => [default, new ReadOnlyMemory<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ReadOnlyMemoryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ReadOnlyMemory<int>, ReadOnlyMemoryCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyMemory<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new ReadOnlyMemory<int>(array, start, len);
        }

        protected override bool Equals(ReadOnlyMemory<int> left, ReadOnlyMemory<int> right) => left.Span.SequenceEqual(right.Span);
        protected override ReadOnlyMemory<int>[] TestValues => [default, new ReadOnlyMemory<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ArraySegmentCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ArraySegment<int>, ArraySegmentCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ArraySegment<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new ArraySegment<int>(array, start, len);
        }

        protected override bool Equals(ArraySegment<int> left, ArraySegment<int> right) => left.SequenceEqual(right);
        protected override ArraySegment<int>[] TestValues => [default, new ArraySegment<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ArraySegmentCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ArraySegment<int>, ArraySegmentCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ArraySegment<int> CreateValue()
        {
            var array = Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
            var start = Random.Next(array.Length);
            var len = Random.Next(array.Length - start);
            return new ArraySegment<int>(array, start, len);
        }

        protected override bool Equals(ArraySegment<int> left, ArraySegment<int> right) => left.SequenceEqual(right);
        protected override ArraySegment<int>[] TestValues => [default, new ArraySegment<int>([], 0, 0), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ArrayCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<int[], ArrayCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] CreateValue() => Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
        protected override bool Equals(int[]? left, int[]? right) => ReferenceEquals(left, right) || left.SequenceEqual(right);
        protected override int[][] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ArrayCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<int[], ArrayCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] CreateValue() => Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToArray();
        protected override bool Equals(int[]? left, int[]? right) => ReferenceEquals(left, right) || left.SequenceEqual(right);
        protected override int[][] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableArrayCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableArray<int>, ImmutableArrayCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableArray<int> CreateValue() => Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToImmutableArray();
        protected override bool Equals(ImmutableArray<int> left, ImmutableArray<int> right) => (left.IsDefault && right.IsDefault) || left.SequenceEqual(right);
        protected override ImmutableArray<int>[] TestValues => [default, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableArrayCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableArray<int>, ImmutableArrayCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableArray<int> CreateValue() => Enumerable.Range(0, Random.Next(120) + 50).Select(_ => Guid.NewGuid().GetHashCode()).ToImmutableArray();
        protected override bool Equals(ImmutableArray<int> left, ImmutableArray<int> right) => (left.IsDefault && right.IsDefault) || left.SequenceEqual(right);
        protected override ImmutableArray<int>[] TestValues => [default, [], CreateValue(), CreateValue(), CreateValue()];
    }

    // The ownership test observes returned segments before another test can rent them.
    [CollectionDefinition("Pooled buffer ownership", DisableParallelization = true)]
    public sealed class PooledBufferOwnershipCollection;

    [Collection("Pooled buffer ownership")]
    public class PooledBufferCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<PooledBuffer, PooledBufferCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        [Fact]
        public void WriterFailure_ReleasesAllConsumedBufferSegments()
        {
            var value = new PooledBuffer();
            value.Write(new byte[20_000]);
            _ = value.AsReadOnlySequence();
            var segments = new List<PooledBuffer.SequenceSegment>();
            for (var segment = value.First; segment is not null; segment = segment.Next as PooledBuffer.SequenceSegment)
            {
                segments.Add(segment);
            }

            Assert.NotEmpty(segments);
            Assert.All(segments, segment => Assert.False(segment.CommittedMemory.IsEmpty));
            using var session = SessionPool.GetSession();
            var writer = Writer.Create(new FailingBufferWriter(), session);
            Exception? failure = null;
            try
            {
                CreateCodec().WriteField(ref writer, 0, typeof(PooledBuffer), value);
            }
            catch (InvalidOperationException exception)
            {
                failure = exception;
            }

            Assert.Equal("Writer failed.", Assert.IsType<InvalidOperationException>(failure).Message);
            Assert.All(segments, segment => Assert.True(segment.CommittedMemory.IsEmpty));
        }

        private sealed class FailingBufferWriter : System.Buffers.IBufferWriter<byte>
        {
            private readonly byte[] _buffer = new byte[8];
            private bool _started;
            public void Advance(int count) { }
            public Memory<byte> GetMemory(int sizeHint = 0) => GetBuffer();
            public Span<byte> GetSpan(int sizeHint = 0) => GetBuffer();
            private byte[] GetBuffer()
            {
                if (_started) throw new InvalidOperationException("Writer failed.");
                _started = true;
                return _buffer;
            }
        }

        protected override PooledBuffer CreateValue()
        {
            var result = new PooledBuffer();
            var len = 1 + Random.Next(5765);
            var remaining = len;
            while (remaining > 0)
            {
                var chunk = result.GetSpan(0);
                var buf = chunk[..Math.Min(chunk.Length, remaining)];
                Random.NextBytes(buf);
                remaining -= buf.Length;
                result.Advance(buf.Length);
            }

            return result;
        }

        protected override bool Equals(PooledBuffer left, PooledBuffer right) => left.ToArray().SequenceEqual(right.ToArray());
        protected override PooledBuffer[] TestValues => [default, CreateValue(), CreateValue(), CreateValue()];
        protected override PooledBuffer GetWriteCopy(PooledBuffer input)
        {
            var result = new PooledBuffer();
            result.Write(input.ToArray());
            return result;
        }
    }

    public class PooledBufferCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<PooledBuffer, PooledBufferCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;

        protected override bool IsPooled => true;

        protected override PooledBuffer CreateValue()
        {
            var result = new PooledBuffer();
            var len = Random.Next(8765);
            var remaining = len;
            while (remaining > 0)
            {
                var chunk = result.GetSpan(0);
                var chunkLen = Math.Min(chunk.Length, remaining);
                var buf = chunk[..chunkLen];
                Random.NextBytes(buf);
                remaining -= buf.Length;
                result.Advance(buf.Length);
            }

            return result;
        }

        protected override bool Equals(PooledBuffer left, PooledBuffer right) => left.ToArray().SequenceEqual(right.ToArray());
        protected override PooledBuffer[] TestValues => [default, CreateValue(), CreateValue(), CreateValue()];
    }

#if NET7_0_OR_GREATER
    public class UInt128CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<UInt128, UInt128Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override UInt128 CreateValue() => new(unchecked((ulong)Random.NextInt64()), unchecked((ulong)Random.NextInt64()));

        protected override UInt128[] TestValues =>
        [
            0,
            1,
            (UInt128)byte.MaxValue - 1,
            byte.MaxValue,
            (UInt128)byte.MaxValue + 1,
            (UInt128)ushort.MaxValue - 1,
            ushort.MaxValue,
            (UInt128)ushort.MaxValue + 1,
            (UInt128)uint.MaxValue - 1,
            uint.MaxValue,
            (UInt128)uint.MaxValue + 1,
            UInt128.MaxValue,
        ];

        protected override Action<Action<UInt128>> ValueProvider => assert => Gen.ULong.Select(Gen.ULong).Sample(value => assert(new(value.Item1, value.Item2)));
    }

    public class UInt128CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<UInt128, IDeepCopier<UInt128>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override UInt128 CreateValue() => new(unchecked((ulong)Random.NextInt64()), unchecked((ulong)Random.NextInt64()));

        protected override UInt128[] TestValues =>
        [
            0,
            1,
            (UInt128)byte.MaxValue - 1,
            byte.MaxValue,
            (UInt128)byte.MaxValue + 1,
            (UInt128)ushort.MaxValue - 1,
            ushort.MaxValue,
            (UInt128)ushort.MaxValue + 1,
            (UInt128)uint.MaxValue - 1,
            uint.MaxValue,
            (UInt128)uint.MaxValue + 1,
            UInt128.MaxValue,
        ];

        protected override Action<Action<UInt128>> ValueProvider => assert => Gen.ULong.Select(Gen.ULong).Sample(value => assert(new(value.Item1, value.Item2)));
    }
#endif

    public class BigIntegerCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<BigInteger, BigIntegerCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        // New behavior in .NET 9: https://learn.microsoft.com/en-us/dotnet/core/compatibility/core-libraries/9.0/biginteger-limit#new-behavior
        protected override int[] MaxSegmentSizes => [(2 ^ 31) - 1];

        protected override BigInteger CreateValue()
        {
            var bytes = new byte[Random.Next(1, 100)];
            Random.NextBytes(bytes);
            return new BigInteger(bytes);
        }

        protected override BigInteger[] TestValues =>
        [
            BigInteger.Zero,
            BigInteger.One,
            BigInteger.MinusOne,
            new BigInteger(byte.MaxValue),
            new BigInteger(byte.MaxValue) + 1,
            new BigInteger(ushort.MaxValue),
            new BigInteger(ushort.MaxValue) + 1,
            new BigInteger(uint.MaxValue),
            new BigInteger(uint.MaxValue) + 1,
            new BigInteger(ulong.MaxValue),
            new BigInteger(ulong.MaxValue) + 1,
#if NET7_0_OR_GREATER
            (BigInteger)Int128.MaxValue,
            (BigInteger)Int128.MaxValue + 1,
            (BigInteger)UInt128.MaxValue,
            (BigInteger)UInt128.MaxValue + 1,
            -(BigInteger)Int128.MaxValue,
            -(BigInteger)UInt128.MaxValue,
#endif
            -new BigInteger(byte.MaxValue),
            -new BigInteger(ushort.MaxValue),
            -new BigInteger(uint.MaxValue),
            -new BigInteger(ulong.MaxValue),
            BigInteger.Parse("123456789012345678901234567890123456789012345678901234567890"),
            BigInteger.Parse("-123456789012345678901234567890123456789012345678901234567890"),
        ];

        protected override Action<Action<BigInteger>> ValueProvider => assert =>
        {
            Gen.Byte.Array.Sample(bytes =>
            {
                if (bytes.Length > 0)
                {
                    assert(new BigInteger(bytes));
                }
            });
        };
    }

    public class BigIntegerCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<BigInteger, ShallowCopier<BigInteger>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;

        protected override BigInteger CreateValue()
        {
            var bytes = new byte[Random.Next(1, 100)];
            Random.NextBytes(bytes);
            return new BigInteger(bytes);
        }

        protected override BigInteger[] TestValues =>
        [
            BigInteger.Zero,
            BigInteger.One,
            BigInteger.MinusOne,
            new BigInteger(byte.MaxValue),
            new BigInteger(byte.MaxValue) + 1,
            new BigInteger(ushort.MaxValue),
            new BigInteger(ushort.MaxValue) + 1,
            new BigInteger(uint.MaxValue),
            new BigInteger(uint.MaxValue) + 1,
            new BigInteger(ulong.MaxValue),
            new BigInteger(ulong.MaxValue) + 1,
#if NET7_0_OR_GREATER
            (BigInteger)Int128.MaxValue,
            (BigInteger)Int128.MaxValue + 1,
            (BigInteger)UInt128.MaxValue,
            (BigInteger)UInt128.MaxValue + 1,
#endif
            -new BigInteger(byte.MaxValue),
            -new BigInteger(ushort.MaxValue),
            -new BigInteger(uint.MaxValue),
            -new BigInteger(ulong.MaxValue),
#if NET7_0_OR_GREATER
            -(BigInteger)Int128.MaxValue,
            -(BigInteger)UInt128.MaxValue,
#endif
            BigInteger.Parse("123456789012345678901234567890123456789012345678901234567890"),
            BigInteger.Parse("-123456789012345678901234567890123456789012345678901234567890"),
        ];

        protected override Action<Action<BigInteger>> ValueProvider => assert =>
        {
            Gen.Byte.Array.Sample(bytes =>
            {
                if (bytes.Length > 0)
                {
                    assert(new BigInteger(bytes));
                }
            });
        };
    }

    public class UInt64CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ulong, UInt64Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ulong CreateValue()
        {
            var msb = (ulong)Guid.NewGuid().GetHashCode() << 32;
            var lsb = (ulong)Guid.NewGuid().GetHashCode();
            return msb | lsb;
        }

        protected override ulong[] TestValues => new ulong[]
        {
            0,
            1,
            (ulong)byte.MaxValue - 1,
            byte.MaxValue,
            (ulong)byte.MaxValue + 1,
            (ulong)ushort.MaxValue - 1,
            ushort.MaxValue,
            (ulong)ushort.MaxValue + 1,
            (ulong)uint.MaxValue - 1,
            uint.MaxValue,
            (ulong)uint.MaxValue + 1,
            ulong.MaxValue,
        }
        .Concat(Enumerable.Range(1, 63).Select(i => 1ul << i))
        .ToArray();


        protected override Action<Action<ulong>> ValueProvider => Gen.ULong.ToValueProvider();
    }

    public class UInt64CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ulong, IDeepCopier<ulong>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ulong CreateValue()
        {
            var msb = (ulong)Guid.NewGuid().GetHashCode() << 32;
            var lsb = (ulong)Guid.NewGuid().GetHashCode();
            return msb | lsb;
        }

        protected override ulong[] TestValues =>
        [
            0,
            1,
            (ulong)byte.MaxValue - 1,
            byte.MaxValue,
            (ulong)byte.MaxValue + 1,
            (ulong)ushort.MaxValue - 1,
            ushort.MaxValue,
            (ulong)ushort.MaxValue + 1,
            (ulong)uint.MaxValue - 1,
            uint.MaxValue,
            (ulong)uint.MaxValue + 1,
            ulong.MaxValue,
        ];

        protected override Action<Action<ulong>> ValueProvider => Gen.ULong.ToValueProvider();
    }

    public class UInt32CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<uint, UInt32Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override uint CreateValue() => (uint)Guid.NewGuid().GetHashCode();

        protected override uint[] TestValues => new uint[]
        {
            0,
            1,
            (uint)byte.MaxValue - 1,
            byte.MaxValue,
            (uint)byte.MaxValue + 1,
            (uint)ushort.MaxValue - 1,
            ushort.MaxValue,
            (uint)ushort.MaxValue + 1,
            uint.MaxValue,
        }
        .Concat(Enumerable.Range(1, 31).Select(i => 1u << i))
        .ToArray();

        protected override Action<Action<uint>> ValueProvider => Gen.UInt.ToValueProvider();
    }

    public class UInt32CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<uint, IDeepCopier<uint>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override uint CreateValue() => (uint)Guid.NewGuid().GetHashCode();

        protected override uint[] TestValues =>
        [
            0,
            1,
            (uint)byte.MaxValue - 1,
            byte.MaxValue,
            (uint)byte.MaxValue + 1,
            (uint)ushort.MaxValue - 1,
            ushort.MaxValue,
            (uint)ushort.MaxValue + 1,
            uint.MaxValue,
        ];

        protected override Action<Action<uint>> ValueProvider => Gen.UInt.ToValueProvider();
    }

    public class UInt16CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ushort, UInt16Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ushort CreateValue() => (ushort)Guid.NewGuid().GetHashCode();
        protected override ushort[] TestValues =>
        [
            0,
            1,
            byte.MaxValue - 1,
            byte.MaxValue,
            byte.MaxValue + 1,
            ushort.MaxValue - 1,
            ushort.MaxValue,
        ];

        protected override Action<Action<ushort>> ValueProvider => Gen.UShort.ToValueProvider();
    }

    public class UInt16CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ushort, IDeepCopier<ushort>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ushort CreateValue() => (ushort)Guid.NewGuid().GetHashCode();
        protected override ushort[] TestValues =>
        [
            0,
            1,
            byte.MaxValue - 1,
            byte.MaxValue,
            byte.MaxValue + 1,
            ushort.MaxValue - 1,
            ushort.MaxValue,
        ];

        protected override Action<Action<ushort>> ValueProvider => Gen.UShort.ToValueProvider();
    }

    public class ByteCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<byte, ByteCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override byte CreateValue() => (byte)Guid.NewGuid().GetHashCode();
        protected override byte[] TestValues => [0, 1, byte.MaxValue - 1, byte.MaxValue];

        protected override Action<Action<byte>> ValueProvider => Gen.Byte.ToValueProvider();
    }

    public class ByteCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<byte, IDeepCopier<byte>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override byte CreateValue() => (byte)Guid.NewGuid().GetHashCode();
        protected override byte[] TestValues => [0, 1, byte.MaxValue - 1, byte.MaxValue];

        protected override Action<Action<byte>> ValueProvider => Gen.Byte.ToValueProvider();
    }

#if NET7_0_OR_GREATER
    public class Int128CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Int128, Int128Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Int128 CreateValue() => new(unchecked((ulong)Random.NextInt64()), unchecked((ulong)Random.NextInt64()));

        protected override Int128[] TestValues =>
        [
            0,
            1,
            (Int128)byte.MaxValue - 1,
            byte.MaxValue,
            (Int128)byte.MaxValue + 1,
            (Int128)ushort.MaxValue - 1,
            ushort.MaxValue,
            (Int128)ushort.MaxValue + 1,
            (Int128)uint.MaxValue - 1,
            uint.MaxValue,
            (Int128)uint.MaxValue + 1,
            Int128.MaxValue,
        ];

        protected override Action<Action<Int128>> ValueProvider => assert => Gen.ULong.Select(Gen.ULong).Sample(value => assert(new(value.Item1, value.Item2)));
    }

    public class Int128CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Int128, IDeepCopier<Int128>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Int128 CreateValue() => new Int128(unchecked((ulong)Random.NextInt64()), unchecked((ulong)Random.NextInt64()));

        protected override Int128[] TestValues =>
        [
            0,
            1,
            (Int128)byte.MaxValue - 1,
            byte.MaxValue,
            (Int128)byte.MaxValue + 1,
            (Int128)ushort.MaxValue - 1,
            ushort.MaxValue,
            (Int128)ushort.MaxValue + 1,
            (Int128)uint.MaxValue - 1,
            uint.MaxValue,
            (Int128)uint.MaxValue + 1,
            Int128.MaxValue,
        ];

        protected override Action<Action<Int128>> ValueProvider => assert => Gen.ULong.Select(Gen.ULong).Sample(value => assert(new(value.Item1, value.Item2)));
    }
#endif

    public class Int64CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<long, Int64Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override long CreateValue()
        {
            var msb = (ulong)Guid.NewGuid().GetHashCode() << 32;
            var lsb = (ulong)Guid.NewGuid().GetHashCode();
            return (long)(msb | lsb);
        }

        protected override long[] TestValues =>
        [
            long.MinValue,
            -1,
            0,
            1,
            (long)sbyte.MaxValue - 1,
            sbyte.MaxValue,
            (long)sbyte.MaxValue + 1,
            (long)short.MaxValue - 1,
            short.MaxValue,
            (long)short.MaxValue + 1,
            (long)int.MaxValue - 1,
            int.MaxValue,
            (long)int.MaxValue + 1,
            long.MaxValue,
        ];

        protected override Action<Action<long>> ValueProvider => Gen.Long.ToValueProvider();
    }

    public class Int64CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<long, IDeepCopier<long>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override long CreateValue()
        {
            var msb = (ulong)Guid.NewGuid().GetHashCode() << 32;
            var lsb = (ulong)Guid.NewGuid().GetHashCode();
            return (long)(msb | lsb);
        }

        protected override long[] TestValues =>
        [
            long.MinValue,
            -1,
            0,
            1,
            (long)sbyte.MaxValue - 1,
            sbyte.MaxValue,
            (long)sbyte.MaxValue + 1,
            (long)short.MaxValue - 1,
            short.MaxValue,
            (long)short.MaxValue + 1,
            (long)int.MaxValue - 1,
            int.MaxValue,
            (long)int.MaxValue + 1,
            long.MaxValue,
        ];

        protected override Action<Action<long>> ValueProvider => Gen.Long.ToValueProvider();
    }

    public class Int32CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<int, Int32Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int CreateValue() => Guid.NewGuid().GetHashCode();

        protected override int[] TestValues =>
        [
            int.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue,
            sbyte.MaxValue + 1,
            short.MaxValue - 1,
            short.MaxValue,
            short.MaxValue + 1,
            int.MaxValue - 1,
            int.MaxValue,
        ];

        protected override Action<Action<int>> ValueProvider => Gen.Int.ToValueProvider();

        [Fact]
        public void CanRoundTripViaSerializer_WriteReadByteByByte()
        {
            var serializer = ServiceProvider.GetRequiredService<Serializer<int>>();

            foreach (var original in TestValues)
            {
                var buffer = new TestMultiSegmentBufferWriter(maxAllocationSize: 8);

                using var writerSession = SessionPool.GetSession();
                var writer = Writer.Create(buffer, writerSession);
                for (var i = 0; i < 5; i++)
                {
                    serializer.Serialize(original, ref writer);
                }

                writer.Commit();
                using var readerSession = SessionPool.GetSession();
                var reader = Reader.Create(buffer.GetReadOnlySequence(maxSegmentSize: 1), readerSession);
                for (var i = 0; i < 5; i++)
                {
                    var deserialized = serializer.Deserialize(ref reader);

                    Assert.True(Equals(original, deserialized), $"Deserialized value \"{deserialized}\" must equal original value \"{original}\"");
                }
            }
        }
    }

    public class Int32CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<int, IDeepCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int CreateValue() => Guid.NewGuid().GetHashCode();

        protected override int[] TestValues =>
        [
            int.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue,
            sbyte.MaxValue + 1,
            short.MaxValue - 1,
            short.MaxValue,
            short.MaxValue + 1,
            int.MaxValue - 1,
            int.MaxValue,
        ];

        protected override Action<Action<int>> ValueProvider => Gen.Int.ToValueProvider();
    }

    public class Int16CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<short, Int16Codec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override short CreateValue() => (short)Guid.NewGuid().GetHashCode();

        protected override short[] TestValues =>
        [
            short.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue,
            sbyte.MaxValue + 1,
            short.MaxValue - 1,
            short.MaxValue
        ];

        protected override Action<Action<short>> ValueProvider => Gen.Short.ToValueProvider();
    }

    public class Int16CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<short, IDeepCopier<short>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override short CreateValue() => (short)Guid.NewGuid().GetHashCode();

        protected override short[] TestValues =>
        [
            short.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue,
            sbyte.MaxValue + 1,
            short.MaxValue - 1,
            short.MaxValue
        ];

        protected override Action<Action<short>> ValueProvider => Gen.Short.ToValueProvider();
    }

    public class SByteCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<sbyte, SByteCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override sbyte CreateValue() => (sbyte)Guid.NewGuid().GetHashCode();

        protected override sbyte[] TestValues =>
        [
            sbyte.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue
        ];

        protected override Action<Action<sbyte>> ValueProvider => Gen.SByte.ToValueProvider();
    }

    public class SByteCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<sbyte, IDeepCopier<sbyte>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override sbyte CreateValue() => (sbyte)Guid.NewGuid().GetHashCode();

        protected override sbyte[] TestValues =>
        [
            sbyte.MinValue,
            -1,
            0,
            1,
            sbyte.MaxValue - 1,
            sbyte.MaxValue
        ];

        protected override Action<Action<sbyte>> ValueProvider => Gen.SByte.ToValueProvider();
    }

    public class CharCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<char, CharCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private int _createValueCount;

        protected override char CreateValue() => (char)('!' + _createValueCount++ % ('~' - '!'));
        protected override char[] TestValues =>
        [
            (char)0,
            (char)1,
            (char)(byte.MaxValue - 1),
            (char)byte.MaxValue,
            (char)(byte.MaxValue + 1),
            (char)(ushort.MaxValue - 1),
            (char)ushort.MaxValue,
        ];

        protected override Action<Action<char>> ValueProvider => Gen.Char.ToValueProvider();
    }

    public class CharCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<char, IDeepCopier<char>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private int _createValueCount;

        protected override char CreateValue() => (char)('!' + _createValueCount++ % ('~' - '!'));
        protected override char[] TestValues =>
        [
            (char)0,
            (char)1,
            (char)(byte.MaxValue - 1),
            (char)byte.MaxValue,
            (char)(byte.MaxValue + 1),
            (char)(ushort.MaxValue - 1),
            (char)ushort.MaxValue,
        ];

        protected override Action<Action<char>> ValueProvider => Gen.Char.ToValueProvider();
    }

    public class GuidCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Guid, GuidCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Guid CreateValue() => Guid.NewGuid();
        protected override Guid[] TestValues =>
        [
            Guid.Empty,
            Guid.Parse("4DEBD074-5DBB-45F6-ACB7-ED97D2AEE02F"),
            Guid.Parse("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF")
        ];

        protected override Action<Action<Guid>> ValueProvider => Gen.Guid.ToValueProvider();
    }

    public class GuidCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Guid, IDeepCopier<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Guid CreateValue() => Guid.NewGuid();
        protected override Guid[] TestValues =>
        [
            Guid.Empty,
            Guid.Parse("4DEBD074-5DBB-45F6-ACB7-ED97D2AEE02F"),
            Guid.Parse("FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF")
        ];

        protected override Action<Action<Guid>> ValueProvider => Gen.Guid.ToValueProvider();
    }

    public class TypeCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Type, TypeSerializerCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private readonly Type[] _values =
        [
            null!,
            typeof(Dictionary<Guid, List<string>>),
            typeof(Type).MakeByRefType(),
            typeof(Guid),
            typeof(int).MakePointerType(),
            typeof(string[]),
            typeof(string[,]),
            typeof(string[,]).MakePointerType(),
            typeof(string[,]).MakeByRefType(),
            typeof(Dictionary<,>),
            typeof(List<>),
            typeof(string)
        ];

        private int _valueIndex;

        protected override Type CreateValue() => _values[_valueIndex++ % _values.Length];
        protected override Type[] TestValues => _values;
    }

    public class TypeCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Type, IDeepCopier<Type>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private readonly Type[] _values =
        [
            null!,
            typeof(Dictionary<Guid, List<string>>),
            typeof(Type).MakeByRefType(),
            typeof(Guid),
            typeof(int).MakePointerType(),
            typeof(string[]),
            typeof(string[,]),
            typeof(string[,]).MakePointerType(),
            typeof(string[,]).MakeByRefType(),
            typeof(Dictionary<,>),
            typeof(List<>),
            typeof(string)
        ];

        private int _valueIndex;

        protected override Type CreateValue() => _values[_valueIndex++ % _values.Length];
        protected override Type[] TestValues => _values;

        protected override bool IsImmutable => true;
    }

    public class FloatCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<float, FloatCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override float CreateValue() => float.MaxValue * (float)Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override float[] TestValues => [float.MinValue, 0, 1.0f, float.MaxValue];

        protected override Action<Action<float>> ValueProvider => Gen.Float.ToValueProvider();
    }

    public class FloatCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<float, IDeepCopier<float>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override float CreateValue() => float.MaxValue * (float)Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override float[] TestValues => [float.MinValue, 0, 1.0f, float.MaxValue];

        protected override Action<Action<float>> ValueProvider => Gen.Float.ToValueProvider();
    }

#if NET5_0_OR_GREATER
    public class HalfCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Half, HalfCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Half CreateValue() => (Half)BitConverter.UInt16BitsToHalf((ushort)Random.Next(ushort.MinValue, ushort.MaxValue));
        protected override Half[] TestValues => [Half.MinValue, (Half)0, (Half)1.0f, Half.Tau, Half.E, Half.Epsilon, Half.MaxValue];

        protected override Action<Action<Half>> ValueProvider => assert => Gen.UShort.Sample(value => assert(BitConverter.UInt16BitsToHalf(value)));
    }

    public class HalfCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Half, IDeepCopier<Half>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Half CreateValue() => (Half)BitConverter.UInt16BitsToHalf((ushort)Random.Next(ushort.MinValue, ushort.MaxValue));
        protected override Half[] TestValues => [Half.MinValue, (Half)0, (Half)1.0f, Half.Tau, Half.E, Half.Epsilon, Half.MaxValue];

        protected override Action<Action<Half>> ValueProvider => assert => Gen.UShort.Sample(value => assert(BitConverter.UInt16BitsToHalf(value)));
    }
#endif

    public class DoubleCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<double, DoubleCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override double CreateValue() => double.MaxValue * Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override double[] TestValues => [double.MinValue, 0, 1.0, double.MaxValue];

        protected override Action<Action<double>> ValueProvider => Gen.Double.ToValueProvider();
    }

    public class DoubleCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<double, IDeepCopier<double>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override double CreateValue() => double.MaxValue * Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override double[] TestValues => [double.MinValue, 0, 1.0, double.MaxValue];

        protected override Action<Action<double>> ValueProvider => Gen.Double.ToValueProvider();
    }

    public class DecimalCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<decimal, DecimalCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override decimal CreateValue() => decimal.MaxValue * (decimal)Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override decimal[] TestValues => [decimal.MinValue, 0, 1.0M, decimal.MaxValue];
        protected override Action<Action<decimal>> ValueProvider => Gen.Decimal.ToValueProvider();
    }

    public class DecimalCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<decimal, IDeepCopier<decimal>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override decimal CreateValue() => decimal.MaxValue * (decimal)Random.NextDouble() * Math.Sign(Guid.NewGuid().GetHashCode());
        protected override decimal[] TestValues => [decimal.MinValue, 0, 1.0M, decimal.MaxValue];
        protected override Action<Action<decimal>> ValueProvider => Gen.Decimal.ToValueProvider();
    }

    public class ListCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<List<int>, ListCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override List<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(List<int>? left, List<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override List<int>[] TestValues => [null!, new List<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    [GenerateSerializer]
    public class TypeWithListBase : List<int>
    {
        public TypeWithListBase() : this(true) { }
        public TypeWithListBase(bool addDefaultValue)
        {
            if (addDefaultValue)
            {
                this.Add(42);
            }
        }

        [Id(0)]
        public int OtherProperty { get; set; }

        public override string ToString() => $"[OtherProperty: {OtherProperty}, Values: [{string.Join(", ", this)}]]";
    }

    public class ListBaseCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TypeWithListBase, IFieldCodec<TypeWithListBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithListBase AddValues(TypeWithListBase value)
        {
            value.Add(1);
            value.Add(2);
            value.Add(3);
            return value;
        }

        protected override TypeWithListBase[] TestValues => [null!, new(), new(addDefaultValue: false), new() { 15 }, AddValues(new() { OtherProperty = 123 })];

        protected override TypeWithListBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });
        protected override bool Equals(TypeWithListBase? left, TypeWithListBase? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.OtherProperty == right!.OtherProperty;
    }

    public class ListBaseCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TypeWithListBase, IDeepCopier<TypeWithListBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithListBase AddValues(TypeWithListBase value)
        {
            value.Add(1);
            value.Add(2);
            value.Add(3);
            return value;
        }

        protected override TypeWithListBase[] TestValues => [null!, new(), new(addDefaultValue: false), new() { 15 }, AddValues(new() { OtherProperty = 123 })];

        protected override TypeWithListBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });
        protected override bool Equals(TypeWithListBase? left, TypeWithListBase? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.OtherProperty == right!.OtherProperty;
    }

    public class ListCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<List<int>, ListCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override List<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(List<int>? left, List<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override List<int>[] TestValues => [null!, new List<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableListCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableList<int>, ImmutableListCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableList<int> CreateValue()
        {
            var result = ImmutableList.CreateBuilder<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result.ToImmutable();
        }

        protected override bool Equals(ImmutableList<int>? left, ImmutableList<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableList<int>[] TestValues => [null!, ImmutableList<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableListCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableList<int>, ImmutableListCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override ImmutableList<int> CreateValue()
        {
            var result = ImmutableList.CreateBuilder<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result.ToImmutable();
        }

        protected override bool Equals(ImmutableList<int>? left, ImmutableList<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableList<int>[] TestValues => [null!, ImmutableList<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class SortedListCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<SortedList<int, string>, SortedListCodec<int, string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedList<int, string> CreateValue()
        {
            var result = new SortedList<int, string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val, val.ToString());
            }

            return result;
        }

        protected override bool Equals(SortedList<int, string>? left, SortedList<int, string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override SortedList<int, string>[] TestValues => [null!, new SortedList<int, string>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class SortedListCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<SortedList<int, string>, SortedListCopier<int, string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedList<int, string> CreateValue()
        {
            var result = new SortedList<int, string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val, val.ToString());
            }

            return result;
        }

        protected override bool Equals(SortedList<int, string>? left, SortedList<int, string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override SortedList<int, string>[] TestValues => [null!, new SortedList<int, string>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class SortedSetCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<SortedSet<int>, SortedSetCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedSet<int> CreateValue()
        {
            var result = new SortedSet<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val);
            }

            return result;
        }

        protected override bool Equals(SortedSet<int>? left, SortedSet<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override SortedSet<int>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class SortedSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<SortedSet<int>, SortedSetCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedSet<int> CreateValue()
        {
            var result = new SortedSet<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val);
            }

            return result;
        }

        protected override bool Equals(SortedSet<int>? left, SortedSet<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override SortedSet<int>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableSortedSetCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableSortedSet<int>, ImmutableSortedSetCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableSortedSet<int> CreateValue()
        {
            var result = ImmutableSortedSet.CreateBuilder<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val);
            }

            return result.ToImmutable();
        }

        protected override bool Equals(ImmutableSortedSet<int>? left, ImmutableSortedSet<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableSortedSet<int>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableSortedSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableSortedSet<int>, ImmutableSortedSetCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override ImmutableSortedSet<int> CreateValue()
        {
            var result = ImmutableSortedSet.CreateBuilder<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var val = Random.Next();
                result.Add(val);
            }

            return result.ToImmutable();
        }

        protected override bool Equals(ImmutableSortedSet<int>? left, ImmutableSortedSet<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableSortedSet<int>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];
    }

    public class ArrayListCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ArrayList, ArrayListCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ArrayList CreateValue()
        {
            var result = new ArrayList();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(ArrayList? left, ArrayList? right) => ReferenceEquals(left, right) || left!.ToArray().SequenceEqual(right!.ToArray());
        protected override ArrayList[] TestValues => [null!, new ArrayList(), CreateValue(), CreateValue(), CreateValue()];

        [Fact]
        public void ConvertFromDefaultSurrogateReturnsEmptyCollection()
        {
            var surrogate = default(ArrayListSurrogate);
            var codec = new ArrayListCodec(null!);

            var result = codec.ConvertFromSurrogate(ref surrogate);

            Assert.Empty(result);
        }
    }

    public class ArrayListCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ArrayList, ArrayListCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ArrayList CreateValue()
        {
            var result = new ArrayList();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(ArrayList? left, ArrayList? right) => ReferenceEquals(left, right) || left!.ToArray().SequenceEqual(right!.ToArray());
        protected override ArrayList[] TestValues => [null!, new ArrayList(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class CollectionCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Collection<int>, CollectionCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Collection<int> CreateValue()
        {
            var result = new Collection<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Collection<int>? left, Collection<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Collection<int>[] TestValues => [null!, new Collection<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class CollectionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Collection<int>, CollectionCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Collection<int> CreateValue()
        {
            var result = new Collection<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Collection<int>? left, Collection<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Collection<int>[] TestValues => [null!, new Collection<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    [GenerateSerializer]
    public class TypeWithCollectionBase : Collection<int>
    {
        public TypeWithCollectionBase() : this(true) { }
        public TypeWithCollectionBase(bool addDefaultValue)
        {
            if (addDefaultValue)
            {
                this.Add(42);
            }
        }

        [Id(0)]
        public int OtherProperty { get; set; }

        public override string ToString() => $"[OtherProperty: {OtherProperty}, Values: [{string.Join(", ", this)}]]";
    }

    public class CollectionBaseCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TypeWithCollectionBase, IFieldCodec<TypeWithCollectionBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithCollectionBase AddValues(TypeWithCollectionBase value)
        {
            value.Add(1);
            value.Add(2);
            value.Add(3);
            return value;
        }

        protected override TypeWithCollectionBase[] TestValues => [null!, new(), new(addDefaultValue: false), new() { 15 }, AddValues(new() { OtherProperty = 123 })];

        protected override TypeWithCollectionBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });
        protected override bool Equals(TypeWithCollectionBase? left, TypeWithCollectionBase? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.OtherProperty == right!.OtherProperty;
    }

    public class CollectionBaseCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TypeWithCollectionBase, IDeepCopier<TypeWithCollectionBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithCollectionBase AddValues(TypeWithCollectionBase value)
        {
            value.Add(1);
            value.Add(2);
            value.Add(3);
            return value;
        }

        protected override TypeWithCollectionBase[] TestValues => [null!, new(), new(addDefaultValue: false), new() { 15 }, AddValues(new() { OtherProperty = 123 })];

        protected override TypeWithCollectionBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });
        protected override bool Equals(TypeWithCollectionBase? left, TypeWithCollectionBase? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.OtherProperty == right!.OtherProperty;
    }

    public class ReadOnlyCollectionCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ReadOnlyCollection<int>, ReadOnlyCollectionCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyCollection<int> CreateValue()
        {
            var result = new Collection<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return new ReadOnlyCollection<int>(result);
        }

        protected override bool Equals(ReadOnlyCollection<int>? left, ReadOnlyCollection<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ReadOnlyCollection<int>[] TestValues => [null!, new ReadOnlyCollection<int>([]), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ReadOnlyCollectionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ReadOnlyCollection<int>, ReadOnlyCollectionCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyCollection<int> CreateValue()
        {
            var result = new Collection<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return new ReadOnlyCollection<int>(result);
        }

        protected override bool Equals(ReadOnlyCollection<int>? left, ReadOnlyCollection<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ReadOnlyCollection<int>[] TestValues => [null!, new ReadOnlyCollection<int>([]), CreateValue(), CreateValue(), CreateValue()];
    }

    public class StackCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Stack<int>, StackCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Stack<int> CreateValue()
        {
            var result = new Stack<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Push(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Stack<int>? left, Stack<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Stack<int>[] TestValues => [null!, new Stack<int>(), CreateValue(), CreateValue(), CreateValue()];

        [Fact]
        public void PreservesSharedStackReferences()
        {
            var serializer = ServiceProvider.GetRequiredService<Serializer<List<Stack<int>>>>();
            var stack = new Stack<int>([1, 2, 3]);

            var result = serializer.Deserialize(serializer.SerializeToArray([stack, stack]))!;

            Assert.Equal(2, result.Count);
            Assert.Same(result[0], result[1]);
            Assert.Equal(stack, result[1]);
        }
    }

    public class StackCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Stack<int>, StackCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Stack<int> CreateValue()
        {
            var result = new Stack<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Push(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Stack<int>? left, Stack<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Stack<int>[] TestValues => [null!, new Stack<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableStackCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableStack<int>, ImmutableStackCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableStack<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return ImmutableStack.CreateRange(result);
        }

        protected override bool Equals(ImmutableStack<int>? left, ImmutableStack<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableStack<int>[] TestValues => [null!, ImmutableStack<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableStackCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableStack<int>, ImmutableStackCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override ImmutableStack<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return ImmutableStack.CreateRange(result);
        }

        protected override bool Equals(ImmutableStack<int>? left, ImmutableStack<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableStack<int>[] TestValues => [null!, ImmutableStack<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class QueueCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Queue<int>, QueueCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Queue<int> CreateValue()
        {
            var result = new Queue<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Enqueue(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Queue<int>? left, Queue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Queue<int>[] TestValues => [null!, new Queue<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class QueueCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Queue<int>, QueueCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Queue<int> CreateValue()
        {
            var result = new Queue<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Enqueue(Random.Next());
            }

            return result;
        }

        protected override bool Equals(Queue<int>? left, Queue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override Queue<int>[] TestValues => [null!, new Queue<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ConcurrentQueueCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ConcurrentQueue<int>, ConcurrentQueueCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ConcurrentQueue<int> CreateValue()
        {
            var result = new ConcurrentQueue<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Enqueue(Random.Next());
            }

            return result;
        }

        protected override bool Equals(ConcurrentQueue<int>? left, ConcurrentQueue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ConcurrentQueue<int>[] TestValues => [null!, new ConcurrentQueue<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ConcurrentQueueCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ConcurrentQueue<int>, ConcurrentQueueCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ConcurrentQueue<int> CreateValue()
        {
            var result = new ConcurrentQueue<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Enqueue(Random.Next());
            }

            return result;
        }

        protected override bool Equals(ConcurrentQueue<int>? left, ConcurrentQueue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ConcurrentQueue<int>[] TestValues => [null!, new ConcurrentQueue<int>(), CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableQueueCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableQueue<int>, ImmutableQueueCodec<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableQueue<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return ImmutableQueue.CreateRange<int>(result);
        }

        protected override bool Equals(ImmutableQueue<int>? left, ImmutableQueue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableQueue<int>[] TestValues => [null!, ImmutableQueue<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class ImmutableQueueCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableQueue<int>, ImmutableQueueCopier<int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override ImmutableQueue<int> CreateValue()
        {
            var result = new List<int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result.Add(Random.Next());
            }

            return ImmutableQueue.CreateRange<int>(result);
        }

        protected override bool Equals(ImmutableQueue<int>? left, ImmutableQueue<int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
        protected override ImmutableQueue<int>[] TestValues => [null!, ImmutableQueue<int>.Empty, CreateValue(), CreateValue(), CreateValue()];
    }

    public class DictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Dictionary<string, int>, DictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Dictionary<string, int> CreateValue()
        {
            var result = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override Dictionary<string, int>[] TestValues => [null!, new Dictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(Dictionary<string, int>? left, Dictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class DictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Dictionary<string, int>, DictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Dictionary<string, int> CreateValue()
        {
            var result = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override Dictionary<string, int>[] TestValues => [null!, new Dictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(Dictionary<string, int>? left, Dictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    [GenerateSerializer]
    public class TypeWithDictionaryBase : Dictionary<string, int>
    {
        public TypeWithDictionaryBase() : this(true) { }
        public TypeWithDictionaryBase(bool addDefaultValue, IEqualityComparer<string>? comparer = null) : base(comparer)
        {
            if (addDefaultValue)
            {
                this["kEY"] = 1;
                this["key"] = 2;
                this["Key"] = 3;
            }
        }

        [Id(0)]
        public int OtherProperty { get; set; }

        public override string ToString() => $"[OtherProperty: {OtherProperty}, Values: [{string.Join(", ", this.Select(kvp => $"[{kvp.Key}] = '{kvp.Value}'"))}]]";
    }

    public class DictionaryBaseCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TypeWithDictionaryBase, IFieldCodec<TypeWithDictionaryBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TypeWithDictionaryBase[] TestValues =>
        [
            null!,
            new(),
            new(addDefaultValue: true, StringComparer.OrdinalIgnoreCase),
            new(addDefaultValue: false),
            new(addDefaultValue: true, comparer: StringComparer.Ordinal),
            new() { ["foo"] = 15 },
            new() { ["foo"] = 15, OtherProperty = 123 }
        ];

        protected override TypeWithDictionaryBase CreateValue() => new() { OtherProperty = Random.Next() };
        protected override bool Equals(TypeWithDictionaryBase? left, TypeWithDictionaryBase? right) =>
            ReferenceEquals(left, right)
            || left!.SequenceEqual(right!)
            && left!.OtherProperty == right!.OtherProperty
            && left.Comparer?.GetType() == right.Comparer?.GetType();
    }

    public class DictionaryBaseCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TypeWithDictionaryBase, IDeepCopier<TypeWithDictionaryBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override TypeWithDictionaryBase[] TestValues => [null!, new(), new(addDefaultValue: false), new() { ["foo"] = 15 }, new() { ["foo"] = 15, OtherProperty = 123 }];

        protected override TypeWithDictionaryBase CreateValue() => new() { OtherProperty = Random.Next() };
        protected override bool Equals(TypeWithDictionaryBase? left, TypeWithDictionaryBase? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.OtherProperty == right!.OtherProperty;
    }

    public class DictionaryWithComparerCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Dictionary<string, int>, DictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [1024];
        private int _nextComparer;
        private readonly IEqualityComparer<string>[] _comparers =
        [
            new CaseInsensitiveEqualityComparer(),
            StringComparer.Ordinal,
            StringComparer.OrdinalIgnoreCase,
            EqualityComparer<string>.Default,
#if NET6_0_OR_GREATER
            StringComparer.InvariantCulture,
            StringComparer.InvariantCultureIgnoreCase,
            StringComparer.CurrentCulture,
            StringComparer.CurrentCultureIgnoreCase,
#endif
        ];

        protected override Dictionary<string, int> CreateValue()
        {
            var eqComparer = _comparers[_nextComparer++ % _comparers.Length];
            var result = new Dictionary<string, int>(eqComparer);
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                var key = Guid.NewGuid().ToString();
                result[key.ToLowerInvariant()] = Random.Next();
                result[key.ToUpperInvariant()] = Random.Next();
            }

            return result;
        }

        protected override Dictionary<string, int>[] TestValues => [
            null!,
            new Dictionary<string, int>(),
            CreateValue(),
            CreateValue(),
            CreateValue(),
            CreateValue(),
            CreateValue(),
            CreateValue(),
            CreateValue(),
            CreateValue()
        ];

        protected override bool Equals(Dictionary<string, int>? left, Dictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);

        [Theory]
        [InlineData("en-US")]
        [InlineData("en-DE")]
        [InlineData("de-DE_phoneb")]
        public void PreservesCultureComparer(string cultureName)
        {
            // Cultures such as "en-DE" have no LCID of their own.
            var comparer = StringComparer.Create(CultureInfo.GetCultureInfo(cultureName), ignoreCase: true);
            var original = new Dictionary<string, int>(comparer) { [cultureName] = 1 };

            var result = RoundTripThroughCodec(original);

            Assert.NotNull(result);
            Assert.Equal(comparer, result.Comparer);
            Assert.Equal(1, result[cultureName.ToUpperInvariant()]);
        }

        [GenerateSerializer]
        public class CaseInsensitiveEqualityComparer : IEqualityComparer<string>
        {
            public bool Equals(string? left, string? right)
            {
                return StringComparer.OrdinalIgnoreCase.Equals(left, right);
            }

            public int GetHashCode(string s) => StringComparer.OrdinalIgnoreCase.GetHashCode(s);
        }
    }

    public class DictionaryWithComparerCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Dictionary<string, int>, DictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Dictionary<string, int> CreateValue()
        {
            var eqComparer = new DictionaryWithComparerCodecTests.CaseInsensitiveEqualityComparer();
            var result = new Dictionary<string, int>(eqComparer);
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override Dictionary<string, int>[] TestValues => [null!, new Dictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(Dictionary<string, int>? left, Dictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!) && left!.Comparer?.GetType() == right!.Comparer?.GetType();
    }

    public class ConcurrentDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ConcurrentDictionary<string, int>, ConcurrentDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ConcurrentDictionary<string, int> CreateValue()
        {
            var result = new ConcurrentDictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override ConcurrentDictionary<string, int>[] TestValues => [null!, new ConcurrentDictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(ConcurrentDictionary<string, int>? left, ConcurrentDictionary<string, int>? right)
        {
            // Order of the key-value pairs in the return value may not match the order of the key-value pairs in the surrogate
            if (ReferenceEquals(left, right))
            {
                return true;
            }
            else if (left!.Keys.Count != right!.Keys.Count)
            {
                return false;
            }

            foreach (string k in left.Keys)
            {
                if (!(right.ContainsKey(k) && left[k] == right[k]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public class ConcurrentDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ConcurrentDictionary<string, int>, ConcurrentDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ConcurrentDictionary<string, int> CreateValue()
        {
            var result = new ConcurrentDictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override ConcurrentDictionary<string, int>[] TestValues => [null!, new ConcurrentDictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(ConcurrentDictionary<string, int>? left, ConcurrentDictionary<string, int>? right)
        {
            // Order of the key-value pairs in the return value may not match the order of the key-value pairs in the surrogate
            if (ReferenceEquals(left, right))
            {
                return true;
            }
            else if (left!.Keys.Count != right!.Keys.Count)
            {
                return false;
            }

            foreach (string k in left.Keys)
            {
                if (!(right.ContainsKey(k) && left[k] == right[k]))
                {
                    return false;
                }
            }

            return true;
        }
    }

    public class ReadOnlyDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ReadOnlyDictionary<string, int>, ReadOnlyDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyDictionary<string, int> CreateValue()
        {
            var dict = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                dict[Random.Next().ToString()] = Random.Next();
            }

            return new ReadOnlyDictionary<string, int>(dict);
        }

        protected override ReadOnlyDictionary<string, int>[] TestValues => [null!, new ReadOnlyDictionary<string, int>(new Dictionary<string, int>()), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ReadOnlyDictionary<string, int>? left, ReadOnlyDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class ReadOnlyDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ReadOnlyDictionary<string, int>, ReadOnlyDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ReadOnlyDictionary<string, int> CreateValue()
        {
            var dict = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                dict[Random.Next().ToString()] = Random.Next();
            }

            return new ReadOnlyDictionary<string, int>(dict);
        }

        protected override ReadOnlyDictionary<string, int>[] TestValues => [null!, new ReadOnlyDictionary<string, int>(new Dictionary<string, int>()), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ReadOnlyDictionary<string, int>? left, ReadOnlyDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class ImmutableDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableDictionary<string, int>, ImmutableDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableDictionary<string, int> CreateValue()
        {
            var result = ImmutableDictionary.CreateBuilder<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToImmutable();
        }

        protected override ImmutableDictionary<string, int>[] TestValues => [null!, ImmutableDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ImmutableDictionary<string, int>? left, ImmutableDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);

        [Fact]
        public void PreservesValueComparer()
        {
            var builder = ImmutableDictionary.CreateBuilder<string, int>(
                StringComparer.OrdinalIgnoreCase,
                ModuloValueComparer.Instance);
            builder["one"] = 1;
            var original = builder.ToImmutable();

            var result = RoundTripThroughCodec(original);

            Assert.Equal(original, result);
            Assert.NotNull(result);
            Assert.Same(StringComparer.OrdinalIgnoreCase, result.KeyComparer);
            Assert.IsType<ModuloValueComparer>(result.ValueComparer);
            Assert.True(result.ValueComparer.Equals(1, 11));
        }

        [Fact]
        public void ConvertFromSurrogate_DefaultsMissingValueComparer()
        {
            var surrogate = new ImmutableDictionarySurrogate<string, int>
            {
                Values = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                {
                    ["one"] = 1
                }
            };
            var codec = new ImmutableDictionaryCodec<string, int>(null!);

            var result = codec.ConvertFromSurrogate(ref surrogate);

            Assert.Same(StringComparer.OrdinalIgnoreCase, result.KeyComparer);
            Assert.Same(EqualityComparer<int>.Default, result.ValueComparer);
            Assert.Equal(1, result["ONE"]);
        }

        [GenerateSerializer]
        public sealed class ModuloValueComparer : IEqualityComparer<int>
        {
            public static readonly ModuloValueComparer Instance = new();

            public bool Equals(int x, int y) => x % 10 == y % 10;

            public int GetHashCode(int obj) => obj % 10;
        }
    }

    public class ImmutableDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableDictionary<string, int>, ImmutableDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override ImmutableDictionary<string, int> CreateValue()
        {
            var result = ImmutableDictionary.CreateBuilder<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToImmutable();
        }

        protected override ImmutableDictionary<string, int>[] TestValues => [null!, ImmutableDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ImmutableDictionary<string, int>? left, ImmutableDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class SortedDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<SortedDictionary<string, int>, SortedDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedDictionary<string, int> CreateValue()
        {
            var result = new SortedDictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override SortedDictionary<string, int>[] TestValues => [null!, new SortedDictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(SortedDictionary<string, int>? left, SortedDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class SortedDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<SortedDictionary<string, int>, SortedDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override SortedDictionary<string, int> CreateValue()
        {
            var result = new SortedDictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result;
        }

        protected override SortedDictionary<string, int>[] TestValues => [null!, new SortedDictionary<string, int>(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(SortedDictionary<string, int>? left, SortedDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class ImmutableSortedDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableSortedDictionary<string, int>, ImmutableSortedDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableSortedDictionary<string, int> CreateValue()
        {
            var result = ImmutableSortedDictionary.CreateBuilder<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToImmutable();
        }

        protected override ImmutableSortedDictionary<string, int>[] TestValues => [null!, ImmutableSortedDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ImmutableSortedDictionary<string, int>? left, ImmutableSortedDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class ImmutableSortedDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableSortedDictionary<string, int>, ImmutableSortedDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;

        protected override ImmutableSortedDictionary<string, int> CreateValue()
        {
            var result = ImmutableSortedDictionary.CreateBuilder<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToImmutable();
        }

        protected override ImmutableSortedDictionary<string, int>[] TestValues => [null!, ImmutableSortedDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(ImmutableSortedDictionary<string, int>? left, ImmutableSortedDictionary<string, int>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class NameValueCollectionCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<NameValueCollection, NameValueCollectionCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override NameValueCollection CreateValue()
        {
            var result = new NameValueCollection();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next().ToString();
            }

            return result;
        }

        protected override NameValueCollection[] TestValues => [null!, new NameValueCollection(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(NameValueCollection? left, NameValueCollection? right) => ReferenceEquals(left, right)
            || (left!.AllKeys.OrderBy(key => key).SequenceEqual(right!.AllKeys.OrderBy(key => key)) && left.AllKeys.All(key => string.Equals(left[key], right[key], StringComparison.Ordinal)));

        [Fact]
        public void RoundTripsNullKeyAndNullValue()
        {
            var original = new NameValueCollection
            {
                { null, "null-key-value" },
                { "null-value", null },
                { "normal", "value" }
            };

            var result = RoundTripThroughCodec(original);

            Assert.NotNull(result);
            Assert.Equal(original.Count, result.Count);
            Assert.Equal("null-key-value", result[null]);
            Assert.Null(result["null-value"]);
            Assert.Equal("value", result["normal"]);
        }

        [Fact]
        public void ConvertFromDefaultSurrogateReturnsEmptyCollection()
        {
            var surrogate = default(NameValueCollectionSurrogate);
            var codec = new NameValueCollectionCodec(null!);

            var result = codec.ConvertFromSurrogate(ref surrogate);

            Assert.Empty(result);
        }

        [Fact]
        public void ConvertFromLegacySurrogateReadsValues()
        {
            var surrogate = new NameValueCollectionSurrogate
            {
                Values = new Dictionary<string, string?>
                {
                    ["key"] = "value",
                    ["null-value"] = null
                }
            };
            var codec = new NameValueCollectionCodec(null!);

            var result = codec.ConvertFromSurrogate(ref surrogate);

            Assert.Equal(2, result.Count);
            Assert.Equal("value", result["key"]);
            Assert.Null(result["null-value"]);
        }
    }

    public class NameValueCollectionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<NameValueCollection, NameValueCollectionCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override NameValueCollection CreateValue()
        {
            var result = new NameValueCollection();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next().ToString();
            }

            return result;
        }

        protected override NameValueCollection[] TestValues => [null!, new NameValueCollection(), CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(NameValueCollection? left, NameValueCollection? right) => ReferenceEquals(left, right)
            || (left!.AllKeys.OrderBy(key => key).SequenceEqual(right!.AllKeys.OrderBy(key => key)) && left.AllKeys.All(key => string.Equals(left[key], right[key], StringComparison.Ordinal)));
    }

    public class IPAddressTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<IPAddress, IPAddressCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [32];

        protected override IPAddress[] TestValues => [null!, IPAddress.Any, IPAddress.IPv6Any, IPAddress.IPv6Loopback, IPAddress.IPv6None, IPAddress.Loopback, IPAddress.Parse("123.123.10.3"), CreateValue()];

        protected override IPAddress CreateValue()
        {
            byte[] bytes;
            if (Random.Next(1) == 0)
            {
                bytes = new byte[4];
            }
            else
            {
                bytes = new byte[16];
            }
            Random.NextBytes(bytes);
            return new IPAddress(bytes);
        }
    }

    public class IPAddressCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<IPAddress, IDeepCopier<IPAddress>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IPAddress[] TestValues => [null!, IPAddress.Any, IPAddress.IPv6Any, IPAddress.IPv6Loopback, IPAddress.IPv6None, IPAddress.Loopback, IPAddress.Parse("123.123.10.3"), CreateValue()];

        protected override IPAddress CreateValue()
        {
            byte[] bytes;
            if (Random.Next(1) == 0)
            {
                bytes = new byte[4];
            }
            else
            {
                bytes = new byte[16];
            }
            Random.NextBytes(bytes);
            return new IPAddress(bytes);
        }

        protected override bool IsImmutable => true;
    }

    public class IPEndPointTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<IPEndPoint, IPEndPointCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [32];

        protected override IPEndPoint[] TestValues =>
           [null!,
            new(IPAddress.Any, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6Any, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6Loopback, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6None, Random.Next(ushort.MaxValue)),
            new(IPAddress.Loopback, Random.Next(ushort.MaxValue)),
            new(IPAddress.Parse("123.123.10.3"), Random.Next(ushort.MaxValue)),
            CreateValue()];

        protected override IPEndPoint CreateValue()
        {
            byte[] bytes;
            if (Random.Next(1) == 0)
            {
                bytes = new byte[4];
            }
            else
            {
                bytes = new byte[16];
            }
            Random.NextBytes(bytes);
            return new IPEndPoint(new IPAddress(bytes), Random.Next((int)ushort.MaxValue));
        }
    }

    public class IPEndPointCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<IPEndPoint, IDeepCopier<IPEndPoint>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IPEndPoint[] TestValues =>
           [null!,
            new(IPAddress.Any, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6Any, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6Loopback, Random.Next(ushort.MaxValue)),
            new(IPAddress.IPv6None, Random.Next(ushort.MaxValue)),
            new(IPAddress.Loopback, Random.Next(ushort.MaxValue)),
            new(IPAddress.Parse("123.123.10.3"), Random.Next(ushort.MaxValue)),
            CreateValue()];

        protected override IPEndPoint CreateValue()
        {
            byte[] bytes;
            if (Random.Next(1) == 0)
            {
                bytes = new byte[4];
            }
            else
            {
                bytes = new byte[16];
            }
            Random.NextBytes(bytes);
            return new IPEndPoint(new IPAddress(bytes), Random.Next((int)ushort.MaxValue));
        }

        protected override bool IsImmutable => true;
    }

    public class HashSetTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<HashSet<string>, HashSetCodec<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override HashSet<string> CreateValue()
        {
            var result = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = result.Add(Random.Next().ToString());
            }

            return result;
        }

        protected override HashSet<string>[] TestValues => [null!, new HashSet<string>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(HashSet<string>? left, HashSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);
    }

    public class HashSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<HashSet<string>, HashSetCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override HashSet<string> CreateValue()
        {
            var result = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = result.Add(Random.Next().ToString());
            }

            return result;
        }

        protected override HashSet<string>[] TestValues => [null!, new HashSet<string>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(HashSet<string>? left, HashSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);
    }

    [GenerateSerializer]
    public class TypeWithHashSetBase : HashSet<string>
    {
        public TypeWithHashSetBase() : this(true) { }
        public TypeWithHashSetBase(bool addDefaultValue, IEqualityComparer<string>? comparer = null) : base(comparer)
        {
            if (addDefaultValue)
            {
                this.Add("key");
                this.Add("kEY");
                this.Add("Key");
                this.Add("KEY");
            }
        }

        [Id(0)]
        public int OtherProperty { get; set; }

        public override string ToString() => $"[OtherProperty: {OtherProperty}, Values: [{string.Join(", ", this)}]]";
    }

    public class HashSetBaseCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<TypeWithHashSetBase, IFieldCodec<TypeWithHashSetBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithHashSetBase AddValues(TypeWithHashSetBase value)
        {
            value.Add("one");
            value.Add("ONE");
            value.Add("two");
            value.Add("three");
            return value;
        }

        protected override TypeWithHashSetBase[] TestValues =>
        [
            null!,
            new(),
            new(addDefaultValue: true, StringComparer.OrdinalIgnoreCase),
            new(addDefaultValue: false),
            new(addDefaultValue: true, comparer: StringComparer.Ordinal),
            new() { "foo" },
            AddValues(new() { OtherProperty = 123 })
        ];

        protected override TypeWithHashSetBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });
        protected override bool Equals(TypeWithHashSetBase? left, TypeWithHashSetBase? right) =>
            ReferenceEquals(left, right)
            || left!.SequenceEqual(right!)
            && left!.OtherProperty == right!.OtherProperty
            && left?.Comparer == right?.Comparer;
    }

    public class HashSetBaseCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<TypeWithHashSetBase, IDeepCopier<TypeWithHashSetBase>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static TypeWithHashSetBase AddValues(TypeWithHashSetBase value)
        {
            value.Add("one");
            value.Add("ONE");
            value.Add("two");
            value.Add("three");
            return value;
        }

        protected override TypeWithHashSetBase[] TestValues =>
        [
            null!,
            new(),
            new(addDefaultValue: true, StringComparer.OrdinalIgnoreCase),
            new(addDefaultValue: false),
            new(addDefaultValue: true, comparer: StringComparer.Ordinal),
            new() { "foo" },
            AddValues(new() { OtherProperty = 123 })
        ];

        protected override TypeWithHashSetBase CreateValue() => AddValues(new() { OtherProperty = Random.Next() });

        protected override bool Equals(TypeWithHashSetBase? left, TypeWithHashSetBase? right) =>
            ReferenceEquals(left, right)
            || left!.SequenceEqual(right!)
            && left!.OtherProperty == right!.OtherProperty
            && left?.Comparer == right?.Comparer;
    }

    public class ImmutableHashSetTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<ImmutableHashSet<string>, ImmutableHashSetCodec<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableHashSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return hashSet.ToImmutableHashSet();
        }

        protected override ImmutableHashSet<string>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(ImmutableHashSet<string>? left, ImmutableHashSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);
    }

    public class ImmutableHashSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableHashSet<string>, ImmutableHashSetCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableHashSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return hashSet.ToImmutableHashSet();
        }

        protected override ImmutableHashSet<string>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(ImmutableHashSet<string>? left, ImmutableHashSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);

        protected override bool IsImmutable => true;
    }

    public sealed class ImmutableHashSetMutableCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<ImmutableHashSet<object>, ImmutableHashSetCopier<object>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override ImmutableHashSet<object> CreateValue()
        {
            var hashSet = new HashSet<object>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next());
            }

            return hashSet.ToImmutableHashSet();
        }

        protected override ImmutableHashSet<object>[] TestValues => [null!, [], CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(ImmutableHashSet<object>? left, ImmutableHashSet<object>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);

        protected override bool IsImmutable => false;
    }

#if NET8_0_OR_GREATER
    public class FrozenDictionaryCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FrozenDictionary<string, int>, FrozenDictionaryCodec<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FrozenDictionary<string, int> CreateValue()
        {
            var result = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToFrozenDictionary();
        }

        protected override FrozenDictionary<string, int>[] TestValues => [null!, FrozenDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(FrozenDictionary<string, int>? left, FrozenDictionary<string, int>? right) => ReferenceEquals(left, right) || left is not null && right is not null && left.Count == right.Count && left.All(kv => right.TryGetValue(kv.Key, out var value) && value == kv.Value);

        [Fact]
        public void PreservesKeyComparer()
        {
            var original = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["one"] = 1
            }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

            var result = RoundTripThroughCodec(original);

            Assert.NotNull(result);
            Assert.Same(StringComparer.OrdinalIgnoreCase, result.Comparer);
            Assert.Equal(1, result["ONE"]);
        }
    }

    public class FrozenDictionaryCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FrozenDictionary<string, int>, FrozenDictionaryCopier<string, int>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override FrozenDictionary<string, int> CreateValue()
        {
            var result = new Dictionary<string, int>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                result[Random.Next().ToString()] = Random.Next();
            }

            return result.ToFrozenDictionary();
        }

        protected override FrozenDictionary<string, int>[] TestValues => [null!, FrozenDictionary<string, int>.Empty, CreateValue(), CreateValue(), CreateValue()];
        protected override bool Equals(FrozenDictionary<string, int>? left, FrozenDictionary<string, int>? right) => ReferenceEquals(left, right) || left is not null && right is not null && left.Count == right.Count && left.All(kv => right.TryGetValue(kv.Key, out var value) && value == kv.Value);
    }

    public class FrozenSetCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FrozenSet<string>, FrozenSetCodec<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FrozenSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return hashSet.ToFrozenSet();
        }

        protected override FrozenSet<string>[] TestValues => [null!, FrozenSet<string>.Empty, CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FrozenSet<string>? left, FrozenSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);

        [Fact]
        public void PreservesKeyComparer()
        {
            var original = new[] { "one" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

            var result = RoundTripThroughCodec(original);

            Assert.NotNull(result);
            Assert.Same(StringComparer.OrdinalIgnoreCase, result.Comparer);
            Assert.Contains("ONE", (IReadOnlySet<string>)result);
        }
    }

    public class FrozenSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FrozenSet<string>, FrozenSetCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FrozenSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return hashSet.ToFrozenSet();
        }

        protected override FrozenSet<string>[] TestValues => [null!, FrozenSet<string>.Empty, CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FrozenSet<string>? left, FrozenSet<string>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);

        protected override bool IsImmutable => true;
    }

    public sealed class FrozenSetMutableCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FrozenSet<object>, FrozenSetCopier<object>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FrozenSet<object> CreateValue()
        {
            var hashSet = new HashSet<object>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next());
            }

            return hashSet.ToFrozenSet();
        }

        protected override FrozenSet<object>[] TestValues => [null!, FrozenSet<object>.Empty, CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FrozenSet<object>? left, FrozenSet<object>? right) => ReferenceEquals(left, right) || left!.SetEquals(right!);

        protected override bool IsImmutable => false;
    }
#endif

    public class UriTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Uri, UriCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [128];
        protected override Uri CreateValue() => new Uri($"http://www.{Guid.NewGuid()}.com/");

        protected override Uri[] TestValues => [null!, CreateValue(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(Uri? left, Uri? right) => ReferenceEquals(left, right) || left == right;
    }

    public class UriCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Uri, IDeepCopier<Uri>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Uri CreateValue() => new Uri($"http://www.{Guid.NewGuid()}.com/");

        protected override Uri[] TestValues => [null!, CreateValue(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(Uri? left, Uri? right) => ReferenceEquals(left, right) || left == right;

        protected override bool IsImmutable => true;
    }

    public class FSharpUnitTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Unit, FSharpUnitCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Unit CreateValue() => null!;
        protected override Unit[] TestValues => [null!];
    }

    public class FSharpUnitCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Unit, FSharpUnitCopier>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override Unit CreateValue() => null!;
        protected override Unit[] TestValues => [null!];
    }

    public class FSharpOptionTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpOption<Guid>, FSharpOptionCodec<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpOption<Guid>[] TestValues => [null!, FSharpOption<Guid>.None, FSharpOption<Guid>.Some(Guid.Empty), FSharpOption<Guid>.Some(Guid.NewGuid())];

        protected override FSharpOption<Guid> CreateValue() => FSharpOption<Guid>.Some(Guid.NewGuid());
    }

    public class FSharpOptionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpOption<Guid>, FSharpOptionCopier<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpOption<Guid>[] TestValues => [null!, FSharpOption<Guid>.None, FSharpOption<Guid>.Some(Guid.Empty), FSharpOption<Guid>.Some(Guid.NewGuid())];

        protected override FSharpOption<Guid> CreateValue() => FSharpOption<Guid>.Some(Guid.NewGuid());

        protected override bool Equals(FSharpOption<Guid>? left, FSharpOption<Guid>? right) => ReferenceEquals(left, right) || left!.GetType() == right!.GetType() && left.Value.Equals(right.Value);
    }

    public class FSharpOptionTests2(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpOption<object?>, FSharpOptionCodec<object?>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpOption<object?>[] TestValues => [null!, FSharpOption<object?>.Some(null), FSharpOption<object?>.None, FSharpOption<object?>.Some(Guid.Empty), FSharpOption<object?>.Some(Guid.NewGuid())];

        protected override FSharpOption<object?> CreateValue() => FSharpOption<object?>.Some(Guid.NewGuid());
    }

    public class FSharpRefTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpRef<Guid>, FSharpRefCodec<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpRef<Guid>[] TestValues => [null!, new FSharpRef<Guid>(default), new FSharpRef<Guid>(Guid.Empty), new FSharpRef<Guid>(Guid.NewGuid())];

        protected override FSharpRef<Guid> CreateValue() => new(Guid.NewGuid());

        protected override bool Equals(FSharpRef<Guid>? left, FSharpRef<Guid>? right) => ReferenceEquals(left, right) || EqualityComparer<Guid>.Default.Equals(left!.Value, right!.Value);
    }

    public class FSharpRefCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpRef<Guid>, FSharpRefCopier<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpRef<Guid>[] TestValues => [null!, new FSharpRef<Guid>(default), new FSharpRef<Guid>(Guid.Empty), new FSharpRef<Guid>(Guid.NewGuid())];

        protected override FSharpRef<Guid> CreateValue() => new(Guid.NewGuid());

        protected override bool Equals(FSharpRef<Guid>? left, FSharpRef<Guid>? right) => ReferenceEquals(left, right) || left!.GetType() == right!.GetType() && left.Value.Equals(right.Value);
    }

    public class FSharpValueOptionTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpValueOption<Guid>, FSharpValueOptionCodec<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpValueOption<Guid>[] TestValues => [default, FSharpValueOption<Guid>.None, FSharpValueOption<Guid>.Some(Guid.Empty), FSharpValueOption<Guid>.Some(Guid.NewGuid())];

        protected override FSharpValueOption<Guid> CreateValue() => FSharpValueOption<Guid>.Some(Guid.NewGuid());
    }

    public class FSharpValueOptionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpValueOption<Guid>, FSharpValueOptionCopier<Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpValueOption<Guid>[] TestValues => [default, FSharpValueOption<Guid>.None, FSharpValueOption<Guid>.Some(Guid.Empty), FSharpValueOption<Guid>.Some(Guid.NewGuid())];

        protected override FSharpValueOption<Guid> CreateValue() => FSharpValueOption<Guid>.Some(Guid.NewGuid());

        protected override bool Equals(FSharpValueOption<Guid> left, FSharpValueOption<Guid> right) => left.IsNone && right.IsNone || left.IsSome && right.IsSome && left.Value.Equals(right.Value);
    }

    public class FSharpResultTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpResult<int, Guid>, FSharpResultCodec<int, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpResult<int, Guid>[] TestValues => [FSharpResult<int, Guid>.NewOk(-1), FSharpResult<int, Guid>.NewError(Guid.NewGuid())];

        protected override FSharpResult<int, Guid> CreateValue() => FSharpResult<int, Guid>.NewOk(0);
    }

    public class FSharpChoice2Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpChoice<int, Guid>, FSharpChoiceCodec<int, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid>[] TestValues => [FSharpChoice<int, Guid>.NewChoice1Of2(-1), FSharpChoice<int, Guid>.NewChoice2Of2(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid> CreateValue() => FSharpChoice<int, Guid>.NewChoice1Of2(0);
    }

    public class FSharpChoice2CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpChoice<int, Guid>, FSharpChoiceCopier<int, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid>[] TestValues => [FSharpChoice<int, Guid>.NewChoice1Of2(-1), FSharpChoice<int, Guid>.NewChoice2Of2(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid> CreateValue() => FSharpChoice<int, Guid>.NewChoice1Of2(0);
    }

    public class FSharpChoice3Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpChoice<int, Guid, Guid>, FSharpChoiceCodec<int, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid>.NewChoice1Of3(-1), FSharpChoice<int, Guid, Guid>.NewChoice3Of3(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid>.NewChoice1Of3(0);
    }

    public class FSharpChoice3CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpChoice<int, Guid, Guid>, FSharpChoiceCopier<int, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid>.NewChoice1Of3(-1), FSharpChoice<int, Guid, Guid>.NewChoice3Of3(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid>.NewChoice1Of3(0);
    }

    public class FSharpChoice4Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpChoice<int, Guid, Guid, Guid>, FSharpChoiceCodec<int, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid>.NewChoice1Of4(-1), FSharpChoice<int, Guid, Guid, Guid>.NewChoice4Of4(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid>.NewChoice1Of4(0);
    }

    public class FSharpChoice4CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpChoice<int, Guid, Guid, Guid>, FSharpChoiceCopier<int, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid>.NewChoice1Of4(-1), FSharpChoice<int, Guid, Guid, Guid>.NewChoice4Of4(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid>.NewChoice1Of4(0);
    }

    public class FSharpChoice5Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpChoice<int, Guid, Guid, Guid, Guid>, FSharpChoiceCodec<int, Guid, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice1Of5(-1), FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice5Of5(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice1Of5(0);
    }

    public class FSharpChoice5CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpChoice<int, Guid, Guid, Guid, Guid>, FSharpChoiceCopier<int, Guid, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice1Of5(-1), FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice5Of5(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid, Guid>.NewChoice1Of5(0);
    }

    public class FSharpChoice6Tests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>, FSharpChoiceCodec<int, Guid, Guid, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice1Of6(-1), FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice6Of6(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice1Of6(0);
    }

    public class FSharpChoice6CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>, FSharpChoiceCopier<int, Guid, Guid, Guid, Guid, Guid>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>[] TestValues => [FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice1Of6(-1), FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice6Of6(Guid.NewGuid())];

        protected override FSharpChoice<int, Guid, Guid, Guid, Guid, Guid> CreateValue() => FSharpChoice<int, Guid, Guid, Guid, Guid, Guid>.NewChoice1Of6(0);
    }

    public class FSharpSetTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpSet<string>, FSharpSetCodec<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return SetModule.OfSeq(hashSet);
        }

        protected override FSharpSet<string>[] TestValues => [null!, SetModule.Empty<string>(), new FSharpSet<string>(Array.Empty<string>()), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpSet<string>? left, FSharpSet<string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class FSharpSetCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpSet<string>, FSharpSetCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpSet<string> CreateValue()
        {
            var hashSet = new HashSet<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                _ = hashSet.Add(Random.Next().ToString());
            }

            return SetModule.OfSeq(hashSet);
        }

        protected override FSharpSet<string>[] TestValues => [null!, SetModule.Empty<string>(), new FSharpSet<string>(Array.Empty<string>()), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpSet<string>? left, FSharpSet<string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class FSharpMapTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpMap<string, string>, FSharpMapCodec<string, string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [128];

        protected override FSharpMap<string, string> CreateValue()
        {
            var collection = new List<Tuple<string, string>>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                collection.Add(Tuple.Create(Guid.NewGuid().ToString(), Guid.NewGuid().ToString()));
            }

            return MapModule.OfSeq(collection);
        }

        protected override FSharpMap<string, string>[] TestValues => [null!, MapModule.Empty<string, string>(), new FSharpMap<string, string>(Array.Empty<Tuple<string, string>>()), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpMap<string, string>? left, FSharpMap<string, string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class FSharpMapCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpMap<string, string>, FSharpMapCopier<string, string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpMap<string, string> CreateValue()
        {
            var collection = new List<Tuple<string, string>>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                collection.Add(Tuple.Create(Guid.NewGuid().ToString(), Guid.NewGuid().ToString()));
            }

            return MapModule.OfSeq(collection);
        }

        protected override FSharpMap<string, string>[] TestValues => [null!, MapModule.Empty<string, string>(), new FSharpMap<string, string>(Array.Empty<Tuple<string, string>>()), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpMap<string, string>? left, FSharpMap<string, string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class FSharpListTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<FSharpList<string>, FSharpListCodec<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpList<string> CreateValue()
        {
            var list = new List<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                list.Add(Random.Next().ToString());
            }

            return ListModule.OfSeq(list);
        }

        protected override FSharpList<string>[] TestValues => [null!, ListModule.Empty<string>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpList<string>? left, FSharpList<string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class FSharpListCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<FSharpList<string>, FSharpListCopier<string>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override FSharpList<string> CreateValue()
        {
            var list = new List<string>();
            var len = Random.Next(17);
            for (var i = 0; i < len + 5; i++)
            {
                list.Add(Random.Next().ToString());
            }

            return ListModule.OfSeq(list);
        }

        protected override FSharpList<string>[] TestValues => [null!, ListModule.Empty<string>(), CreateValue(), CreateValue(), CreateValue()];

        protected override bool Equals(FSharpList<string>? left, FSharpList<string>? right) => ReferenceEquals(left, right) || left!.SequenceEqual(right!);
    }

    public class CultureInfoTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<CultureInfo, CultureInfoCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override CultureInfo CreateValue() => TestValues[Random.Next(TestValues.Length)];

        protected override CultureInfo[] TestValues => [null!, CultureInfo.CurrentCulture, CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("en-us"), CultureInfo.GetCultureInfo("mn-MN")];

        protected override bool Equals(CultureInfo? left, CultureInfo? right) => ReferenceEquals(left, right) || left!.Equals(right);
    }

    public class CultureInfoCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<CultureInfo, IDeepCopier<CultureInfo>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override CultureInfo CreateValue() => TestValues[Random.Next(TestValues.Length)];

        protected override CultureInfo[] TestValues => [null!, CultureInfo.CurrentCulture, CultureInfo.InvariantCulture, CultureInfo.GetCultureInfo("en-us"), CultureInfo.GetCultureInfo("mn-MN")];

        protected override bool Equals(CultureInfo? left, CultureInfo? right) => ReferenceEquals(left, right) || left!.Equals(right);
    }

    public class CompareInfoTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<CompareInfo, CompareInfoCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override CompareInfo CreateValue() => TestValues[Random.Next(TestValues.Length)];

        protected override CompareInfo[] TestValues => [null!, CultureInfo.CurrentCulture.CompareInfo, CultureInfo.InvariantCulture.CompareInfo, CompareInfo.GetCompareInfo("en-us"), CompareInfo.GetCompareInfo("mn-MN")];

        protected override bool Equals(CompareInfo? left, CompareInfo? right) => ReferenceEquals(left, right) || left!.Equals(right);
    }

    public class CompareInfoCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<CompareInfo, IDeepCopier<CompareInfo>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override CompareInfo CreateValue() => TestValues[Random.Next(TestValues.Length)];

        protected override CompareInfo[] TestValues => [null!, CultureInfo.CurrentCulture.CompareInfo, CultureInfo.InvariantCulture.CompareInfo, CompareInfo.GetCompareInfo("en-us"), CompareInfo.GetCompareInfo("mn-MN")];

        protected override bool Equals(CompareInfo? left, CompareInfo? right) => ReferenceEquals(left, right) || left!.Equals(right);
    }

    public class ResponseCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Response, IFieldCodec<Response>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Response CreateValue() => Response.FromResult(Guid.NewGuid());

        protected override Response[] TestValues =>
        [
            default!,
            Response.FromResult(156),
            Response.FromResult("hello"),
            Response.FromException(new Exception("uhoh")),
        ];

        protected override bool Equals(Response? left, Response? right)
        {
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            if (left.Exception is not null)
            {
                if (right.Exception is null)
                {
                    return false;
                }

                return string.Equals(left.Exception.Message, right.Exception.Message, StringComparison.Ordinal);
            }

            if (left.Result is null && right.Result is null)
            {
                return true;
            }
            else if (left.Result is null || right.Result is null)
            {
                return false;
            }

            return Equals(left.Result, right.Result);
        }
    }
    public class ResponseCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Response, IDeepCopier<Response>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override bool IsPooled => true;

        protected override Response CreateValue() => Response.FromResult(Guid.NewGuid().ToString());

        protected override Response[] TestValues =>
        [
            default!,
            Response.Completed,
            Response.FromResult(156),
            Response.FromResult("hello"),
            Response.FromException(new Exception("uhoh")),
        ];

        protected override bool Equals(Response? left, Response? right)
        {
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            if (left.Exception is not null)
            {
                if (right.Exception is null)
                {
                    return false;
                }

                return string.Equals(left.Exception.Message, right.Exception.Message, StringComparison.Ordinal);
            }

            if (left.Result is null && right.Result is null)
            {
                return true;
            }
            else if (left.Result is null || right.Result is null)
            {
                return false;
            }

            return Equals(left.Result, right.Result);
        }
    }

    public class Response1CodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Response<int>, IFieldCodec<Response<int>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Response<int> CreateValue() => (Response<int>)Response.FromResult(Random.Next());

        protected override Response<int>[] TestValues =>
        [
            default!,
            (Response<int>)Response.FromResult(156),
        ];

        protected override bool Equals(Response<int>? left, Response<int>? right)
        {
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            if (left.Exception is not null)
            {
                if (right.Exception is null)
                {
                    return false;
                }

                return string.Equals(left.Exception.Message, right.Exception.Message, StringComparison.Ordinal);
            }

            if (left.Result is null && right.Result is null)
            {
                return true;
            }
            else if (left.Result is null || right.Result is null)
            {
                return false;
            }

            return Equals(left.Result, right.Result);
        }
    }

    public class Response1CopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Response<int>, IDeepCopier<Response<int>>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override bool IsPooled => true;

        protected override Response<int> CreateValue() => (Response<int>)Response.FromResult(Random.Next());

        protected override Response<int>[] TestValues =>
        [
            default!,
            (Response<int>)Response.FromResult(156),
        ];

        protected override bool Equals(Response<int>? left, Response<int>? right)
        {
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            if (left.Exception is not null)
            {
                if (right.Exception is null)
                {
                    return false;
                }

                return string.Equals(left.Exception.Message, right.Exception.Message, StringComparison.Ordinal);
            }

            if (left.Result is null && right.Result is null)
            {
                return true;
            }
            else if (left.Result is null || right.Result is null)
            {
                return false;
            }

            return Equals(left.Result, right.Result);
        }
    }

    public class ExceptionCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<Exception, ExceptionCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override Exception[] TestValues => [null!, new Exception("hi"), CreateValue()];
        protected override int[] MaxSegmentSizes => [8096];

        protected override Exception CreateValue()
        {
            try
            {
                throw new InvalidOperationException("ExpectedException");
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        protected override bool Equals(Exception? left, Exception? right)
        {
            // Validation for exceptions is light. They are generally transformed in some fashion as they are serialized and deserialized.
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            return string.Equals(left.Message, right.Message, StringComparison.Ordinal);
        }
    }

    public class ExceptionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<Exception, IDeepCopier<Exception>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override Exception[] TestValues => [null!, new Exception("hi"), CreateValue()];

        protected override Exception CreateValue()
        {
            try
            {
                throw new InvalidOperationException("ExpectedException");
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        protected override bool Equals(Exception? left, Exception? right)
        {
            // Validation for exceptions is light. They are generally transformed in some fashion as they are serialized and deserialized.
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            return string.Equals(left.Message, right.Message, StringComparison.Ordinal);
        }
    }

    public class AggregateExceptionCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<AggregateException, IFieldCodec<AggregateException>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override AggregateException[] TestValues => [null!, new AggregateException("hi"), CreateValue()];
        protected override int[] MaxSegmentSizes => [8096];

        protected override AggregateException CreateValue()
        {
            try
            {
                try
                {
                    throw new InvalidOperationException("ExpectedAggregateException");
                }
                catch (Exception ex)
                {
                    throw new AggregateException("Aahh", ex, new InvalidCastException("Boo!"));
                }
            }
            catch (AggregateException ag)
            {
                return ag;
            }
        }

        protected override bool Equals(AggregateException? left, AggregateException? right)
        {
            // Validation for exceptions is light. They are generally transformed in some fashion as they are serialized and deserialized.
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            return string.Equals(left.Message, right.Message, StringComparison.Ordinal);
        }
    }

    public class AggregateExceptionCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<AggregateException, IDeepCopier<AggregateException>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;
        protected override AggregateException[] TestValues => [null!, new AggregateException("hi"), CreateValue()];

        protected override AggregateException CreateValue()
        {
            try
            {
                try
                {
                    throw new InvalidOperationException("ExpectedAggregateException");
                }
                catch (Exception ex)
                {
                    throw new AggregateException("Aahh", ex, new InvalidCastException("Boo!"));
                }
            }
            catch (AggregateException ag)
            {
                return ag;
            }
        }

        protected override bool Equals(AggregateException? left, AggregateException? right)
        {
            // Validation for exceptions is light. They are generally transformed in some fashion as they are serialized and deserialized.
            if (left is null && right is null)
            {
                return true;
            }
            else if (left is null || right is null)
            {
                return false;
            }

            if (left.InnerExceptions.Count != right.InnerExceptions.Count)
            {
                return false;
            }

            foreach (var inner in left.InnerExceptions.Zip(right.InnerExceptions))
            {
                if (!string.Equals(inner.First.Message, inner.Second.Message, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return string.Equals(left.Message, right.Message, StringComparison.Ordinal);
        }
    }

    public class CancellationTokenCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<CancellationToken, IDeepCopier<CancellationToken>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override CancellationToken CreateValue() => default;
        protected override CancellationToken[] TestValues =>
        [
            new CancellationToken(),
            new CancellationToken(true)
        ];
    }

#if NET8_0_OR_GREATER
#pragma warning disable CS0618 // Verify serialization compatibility for the legacy cancellation token.
    public class GrainCancellationTokenCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<GrainCancellationToken, IFieldCodec<GrainCancellationToken>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        private static readonly PropertyInfo TokenIdProperty = typeof(GrainCancellationToken).GetProperty("Id", BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Unable to locate GrainCancellationToken.Id property.");

        protected override void Configure(ISerializerBuilder builder)
        {
            var runtimeInterfaceType = Type.GetType("Orleans.Runtime.IGrainCancellationTokenRuntime, Orleans.Core.Abstractions")
                ?? throw new InvalidOperationException("Unable to locate IGrainCancellationTokenRuntime.");
            var runtimeImplementationType = Type.GetType("Orleans.Runtime.GrainCancellationTokenRuntime, Orleans.Core")
                ?? throw new InvalidOperationException("Unable to locate GrainCancellationTokenRuntime.");
            var runtimeInstance = Activator.CreateInstance(runtimeImplementationType, nonPublic: true)
                ?? throw new InvalidOperationException("Unable to create GrainCancellationTokenRuntime.");

            builder.Services.AddSingleton(runtimeInterfaceType, runtimeInstance);
        }

        protected override GrainCancellationToken CreateValue() => CreateToken(isCanceled: false);

        protected override GrainCancellationToken[] TestValues =>
        [
            null!,
            CreateToken(isCanceled: false),
            CreateToken(isCanceled: true),
        ];

        protected override bool Equals(GrainCancellationToken? left, GrainCancellationToken? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left is null || right is null)
            {
                return false;
            }

            return GetTokenId(left) == GetTokenId(right)
                && left.CancellationToken.IsCancellationRequested == right.CancellationToken.IsCancellationRequested;
        }

        private static GrainCancellationToken CreateToken(bool isCanceled)
        {
            var source = new GrainCancellationTokenSource();
            if (isCanceled)
            {
                source.Cancel().GetAwaiter().GetResult();
            }

            return source.Token;
        }

        private static Guid GetTokenId(GrainCancellationToken token)
            => (Guid)TokenIdProperty.GetValue(token)!;
    }
#pragma warning restore CS0618

    public class IdSpanCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<IdSpan, IdSpanCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override IdSpan CreateValue() => IdSpan.Create(Guid.NewGuid().ToString("N"));

        protected override IdSpan[] TestValues =>
        [
            default,
            IdSpan.Create("alpha"),
            new IdSpan([1, 2, 3, 4]),
            new IdSpan([10, 20, 30]),
        ];
    }

    public class SiloAddressCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<SiloAddress, SiloAddressCodec>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [256];

        protected override SiloAddress CreateValue()
            => SiloAddress.New(IPAddress.Loopback, Random.Next(10240, 30240), Random.Next(1, 1000));

        protected override SiloAddress[] TestValues =>
        [
            null!,
            SiloAddress.Zero,
            SiloAddress.New(IPAddress.Loopback, 11111, 1),
            SiloAddress.New(IPAddress.Parse("127.0.0.2"), 22222, 2),
        ];
    }

    public class IAddressableCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<IAddressable, IFieldCodec<IAddressable>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override void Configure(ISerializerBuilder builder)
        {
            builder.Services.AddSingleton<IGrainReferenceRuntime, TestGrainReferenceRuntime>();
            builder.Services.AddSingleton<IGrainFactory, TestGrainFactory>();

            var codecProviderType = Type.GetType("Orleans.Runtime.GrainReferenceCodecProvider, Orleans.Core.Abstractions")
                ?? throw new InvalidOperationException("Unable to locate GrainReferenceCodecProvider.");
            builder.Services.AddSingleton(typeof(ISpecializableCodec), codecProviderType);
        }

        protected override IAddressable CreateValue()
        {
            var grainId = GrainReferenceTestHelper.CreateGrainId();
            return GrainReferenceTestHelper.CreateGrainReference(ServiceProvider, grainId, GrainReferenceTestHelper.InterfaceType);
        }

        protected override IAddressable[] TestValues =>
        [
            null!,
            CreateValue(),
            CreateValue(),
        ];

        protected override bool Equals(IAddressable? left, IAddressable? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left is null || right is null)
            {
                return false;
            }

            if (left is not GrainReference leftRef || right is not GrainReference rightRef)
            {
                return false;
            }

            return leftRef.GrainId == rightRef.GrainId && leftRef.InterfaceType == rightRef.InterfaceType;
        }
    }

    public class XDocumentCodecTests(ITestOutputHelper output, SerializationTesterFixture fixture) : FieldCodecTester<XDocument, IFieldCodec<XDocument>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override int[] MaxSegmentSizes => [256];

        protected override XDocument CreateValue() => CreateDocument();

        protected override XDocument[] TestValues =>
        [
            null!,
            CreateDocument(),
            CreateDocument(),
        ];

        protected override bool Equals(XDocument? left, XDocument? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left is null || right is null)
            {
                return false;
            }

            return XNode.DeepEquals(left, right);
        }

        private static XDocument CreateDocument()
            => new(new XElement("root", new XAttribute("id", Guid.NewGuid()), new XElement("value", Guid.NewGuid().ToString("N"))));
    }

    public class XDocumentCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<XDocument, IDeepCopier<XDocument>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsPooled => true;

        protected override XDocument CreateValue() => CreateDocument();

        protected override XDocument[] TestValues =>
        [
            CreateDocument(),
            CreateDocument(),
        ];

        protected override bool Equals(XDocument? left, XDocument? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left is null || right is null)
            {
                return false;
            }

            return XNode.DeepEquals(left, right);
        }

        private static XDocument CreateDocument()
            => new(new XElement("root", new XAttribute("id", Guid.NewGuid()), new XElement("value", Guid.NewGuid().ToString("N"))));
    }

    public class GrainReferenceCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture) : CopierTester<GrainReference, IDeepCopier<GrainReference>>(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        protected override bool IsImmutable => true;

        protected override void Configure(ISerializerBuilder builder)
        {
            builder.Services.AddSingleton<IGrainReferenceRuntime, TestGrainReferenceRuntime>();
        }

        protected override GrainReference CreateValue()
        {
            var grainId = GrainReferenceTestHelper.CreateGrainId();
            return GrainReferenceTestHelper.CreateGrainReference(ServiceProvider, grainId, GrainReferenceTestHelper.InterfaceType);
        }

        protected override GrainReference[] TestValues =>
        [
            null!,
            CreateValue(),
            CreateValue(),
        ];

        protected override bool Equals(GrainReference? left, GrainReference? right)
        {
            if (ReferenceEquals(left, right))
            {
                return true;
            }

            if (left is null || right is null)
            {
                return false;
            }

            return left.GrainId == right.GrainId && left.InterfaceType == right.InterfaceType;
        }
    }

    internal static class GrainReferenceTestHelper
    {
        private static readonly MethodInfo GrainReferenceFromGrainId = typeof(GrainReference).GetMethod("FromGrainId", BindingFlags.Static | BindingFlags.NonPublic)
            ?? throw new InvalidOperationException("Unable to locate GrainReference.FromGrainId.");

        internal static readonly GrainInterfaceType InterfaceType = GrainInterfaceType.Create("unit-tests");

        internal static GrainId CreateGrainId()
            => GrainId.Create(GrainType.Create("unit-tests"), IdSpan.Create(Guid.NewGuid().ToString("N")));

        internal static GrainReference CreateGrainReference(IServiceProvider serviceProvider, GrainId grainId, GrainInterfaceType interfaceType)
        {
            var runtime = serviceProvider.GetRequiredService<IGrainReferenceRuntime>();
            var codecProvider = serviceProvider.GetRequiredService<CodecProvider>();
            var copyContextPool = serviceProvider.GetRequiredService<CopyContextPool>();
            var shared = new GrainReferenceShared(
                grainId.Type,
                interfaceType,
                interfaceVersion: 0,
                runtime,
                InvokeMethodOptions.None,
                codecProvider,
                copyContextPool,
                serviceProvider);
            return (GrainReference)GrainReferenceFromGrainId.Invoke(null, new object[] { shared, grainId })!;
        }
    }

    internal sealed class TestGrainReferenceRuntime : IGrainReferenceRuntime
    {
        public object Cast(IAddressable grain, Type interfaceType) => grain;

        public ValueTask<T?> InvokeMethodAsync<T>(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw new NotSupportedException("Grain invocations are not supported in codec tests.");

        public ValueTask InvokeMethodAsync(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw new NotSupportedException("Grain invocations are not supported in codec tests.");

        public void InvokeMethod(GrainReference reference, IInvokable request, InvokeMethodOptions options)
            => throw new NotSupportedException("Grain invocations are not supported in codec tests.");
    }

    internal sealed class TestGrainFactory(IServiceProvider serviceProvider) : IGrainFactory
    {
        private const string UnsupportedMessage = "TestGrainFactory only supports GrainId-based lookups.";
        private readonly IServiceProvider _serviceProvider = serviceProvider;

        public IAddressable GetGrain(GrainId grainId, GrainInterfaceType interfaceType)
            => GrainReferenceTestHelper.CreateGrainReference(_serviceProvider, grainId, interfaceType);

        public IAddressable GetGrain(GrainId grainId)
            => GetGrain(grainId, GrainReferenceTestHelper.InterfaceType);

        public TGrainInterface GetGrain<TGrainInterface>(GrainId grainId) where TGrainInterface : IAddressable
            => (TGrainInterface)GetGrain(grainId, GrainReferenceTestHelper.InterfaceType);

        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidKey
            => ThrowUnsupported<TGrainInterface>();

        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerKey
            => ThrowUnsupported<TGrainInterface>();

        public TGrainInterface GetGrain<TGrainInterface>(string primaryKey, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithStringKey
            => ThrowUnsupported<TGrainInterface>();

        public TGrainInterface GetGrain<TGrainInterface>(Guid primaryKey, string keyExtension, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithGuidCompoundKey
            => ThrowUnsupported<TGrainInterface>();

        public TGrainInterface GetGrain<TGrainInterface>(long primaryKey, string keyExtension, string? grainClassNamePrefix = null) where TGrainInterface : IGrainWithIntegerCompoundKey
            => ThrowUnsupported<TGrainInterface>();

        public TGrainObserverInterface CreateObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver
            => ThrowUnsupported<TGrainObserverInterface>();

        public void DeleteObjectReference<TGrainObserverInterface>(IGrainObserver obj) where TGrainObserverInterface : IGrainObserver
            => ThrowUnsupported();

        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey)
            => ThrowUnsupported<IGrain>();

        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey)
            => ThrowUnsupported<IGrain>();

        public IGrain GetGrain(Type grainInterfaceType, string grainPrimaryKey)
            => ThrowUnsupported<IGrain>();

        public IGrain GetGrain(Type grainInterfaceType, Guid grainPrimaryKey, string keyExtension)
            => ThrowUnsupported<IGrain>();

        public IGrain GetGrain(Type grainInterfaceType, long grainPrimaryKey, string keyExtension)
            => ThrowUnsupported<IGrain>();

        public IAddressable GetGrain(Type interfaceType, IdSpan grainKey, string grainClassNamePrefix)
            => ThrowUnsupported<IAddressable>();

        public IAddressable GetGrain(Type interfaceType, IdSpan grainKey)
            => ThrowUnsupported<IAddressable>();

        private static T ThrowUnsupported<T>() => throw new NotSupportedException(UnsupportedMessage);

        private static void ThrowUnsupported() => throw new NotSupportedException(UnsupportedMessage);
    }
#endif

    [Trait("Category", "BVT")]
    [Trait("Suite", "BVT")]
    [Trait("Provider", "None")]
    [Trait("Area", "Serialization")]
    public sealed class MutableTupleCopierTests(ITestOutputHelper output, SerializationTesterFixture fixture)
        : SerializationTester(output, fixture), IClassFixture<SerializationTesterFixture>
    {
        [Fact]
        public void DeepCopy_Arity4_CopiesAllMutableItems_PreservesAliasAndIsIndependent()
        {
            var shared = new MyValue(41);
            var item2 = new MyValue(42);
            var item3 = new MyValue(43);
            var input = Tuple.Create(shared, item2, item3, shared);
            var itemCopier = GetCopier<MyValue>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue>(
                itemCopier, itemCopier, itemCopier, itemCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue>>(copy);
            Assert.NotSame(input, copy);
            Assert.Same(copy, copier.DeepCopy(input, context));
            AssertCopied(shared, copy.Item1, 41);
            AssertCopied(item2, copy.Item2, 42);
            AssertCopied(item3, copy.Item3, 43);
            AssertCopied(shared, copy.Item4, 41);
            Assert.Same(copy.Item1, copy.Item4);
            Assert.NotSame(copy.Item1, copy.Item2);
            Assert.NotSame(copy.Item1, copy.Item3);
            Assert.NotSame(copy.Item2, copy.Item3);

            shared.Value = 401;
            Assert.Equal(401, input.Item4.Value);
            Assert.Equal(41, copy.Item1.Value);
            Assert.Equal(41, copy.Item4.Value);

            copy.Item1.Value = 402;
            Assert.Equal(402, copy.Item4.Value);
            Assert.Equal(401, input.Item1.Value);
            Assert.Equal(401, input.Item4.Value);
        }

        [Fact]
        public void DeepCopy_Arity5_CopiesAllMutableItems_PreservesAliasAndIsIndependent()
        {
            var shared = new MyValue(51);
            var item2 = new MyValue(52);
            var item3 = new MyValue(53);
            var item4 = new MyValue(54);
            var input = Tuple.Create(shared, item2, item3, item4, shared);
            var itemCopier = GetCopier<MyValue>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue, MyValue>(
                itemCopier, itemCopier, itemCopier, itemCopier, itemCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue>>(copy);
            Assert.NotSame(input, copy);
            Assert.Same(copy, copier.DeepCopy(input, context));
            AssertCopied(shared, copy.Item1, 51);
            AssertCopied(item2, copy.Item2, 52);
            AssertCopied(item3, copy.Item3, 53);
            AssertCopied(item4, copy.Item4, 54);
            AssertCopied(shared, copy.Item5, 51);
            Assert.Same(copy.Item1, copy.Item5);
            Assert.NotSame(copy.Item1, copy.Item2);
            Assert.NotSame(copy.Item1, copy.Item3);
            Assert.NotSame(copy.Item1, copy.Item4);
            Assert.NotSame(copy.Item2, copy.Item3);
            Assert.NotSame(copy.Item3, copy.Item4);

            shared.Value = 501;
            Assert.Equal(501, input.Item5.Value);
            Assert.Equal(51, copy.Item1.Value);
            Assert.Equal(51, copy.Item5.Value);

            copy.Item1.Value = 502;
            Assert.Equal(502, copy.Item5.Value);
            Assert.Equal(501, input.Item1.Value);
            Assert.Equal(501, input.Item5.Value);
        }

        [Fact]
        public void DeepCopy_Arity6_CopiesAllMutableItems_PreservesAliasAndIsIndependent()
        {
            var shared = new MyValue(61);
            var item2 = new MyValue(62);
            var item3 = new MyValue(63);
            var item4 = new MyValue(64);
            var item5 = new MyValue(65);
            var input = Tuple.Create(shared, item2, item3, item4, item5, shared);
            var itemCopier = GetCopier<MyValue>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>(
                itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>>(copy);
            Assert.NotSame(input, copy);
            Assert.Same(copy, copier.DeepCopy(input, context));
            AssertCopied(shared, copy.Item1, 61);
            AssertCopied(item2, copy.Item2, 62);
            AssertCopied(item3, copy.Item3, 63);
            AssertCopied(item4, copy.Item4, 64);
            AssertCopied(item5, copy.Item5, 65);
            AssertCopied(shared, copy.Item6, 61);
            Assert.Same(copy.Item1, copy.Item6);
            Assert.NotSame(copy.Item1, copy.Item2);
            Assert.NotSame(copy.Item1, copy.Item3);
            Assert.NotSame(copy.Item1, copy.Item4);
            Assert.NotSame(copy.Item1, copy.Item5);
            Assert.NotSame(copy.Item2, copy.Item3);
            Assert.NotSame(copy.Item3, copy.Item4);
            Assert.NotSame(copy.Item4, copy.Item5);

            shared.Value = 601;
            Assert.Equal(601, input.Item6.Value);
            Assert.Equal(61, copy.Item1.Value);
            Assert.Equal(61, copy.Item6.Value);

            copy.Item1.Value = 602;
            Assert.Equal(602, copy.Item6.Value);
            Assert.Equal(601, input.Item1.Value);
            Assert.Equal(601, input.Item6.Value);
        }

        [Fact]
        public void DeepCopy_Arity7_CopiesAllMutableItems_PreservesAliasAndIsIndependent()
        {
            var shared = new MyValue(71);
            var item2 = new MyValue(72);
            var item3 = new MyValue(73);
            var item4 = new MyValue(74);
            var item5 = new MyValue(75);
            var item6 = new MyValue(76);
            var input = Tuple.Create(shared, item2, item3, item4, item5, item6, shared);
            var itemCopier = GetCopier<MyValue>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>(
                itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>>(copy);
            Assert.NotSame(input, copy);
            Assert.Same(copy, copier.DeepCopy(input, context));
            AssertCopied(shared, copy.Item1, 71);
            AssertCopied(item2, copy.Item2, 72);
            AssertCopied(item3, copy.Item3, 73);
            AssertCopied(item4, copy.Item4, 74);
            AssertCopied(item5, copy.Item5, 75);
            AssertCopied(item6, copy.Item6, 76);
            AssertCopied(shared, copy.Item7, 71);
            Assert.Same(copy.Item1, copy.Item7);
            Assert.NotSame(copy.Item1, copy.Item2);
            Assert.NotSame(copy.Item1, copy.Item3);
            Assert.NotSame(copy.Item1, copy.Item4);
            Assert.NotSame(copy.Item1, copy.Item5);
            Assert.NotSame(copy.Item1, copy.Item6);
            Assert.NotSame(copy.Item2, copy.Item3);
            Assert.NotSame(copy.Item3, copy.Item4);
            Assert.NotSame(copy.Item4, copy.Item5);
            Assert.NotSame(copy.Item5, copy.Item6);

            shared.Value = 701;
            Assert.Equal(701, input.Item7.Value);
            Assert.Equal(71, copy.Item1.Value);
            Assert.Equal(71, copy.Item7.Value);

            copy.Item1.Value = 702;
            Assert.Equal(702, copy.Item7.Value);
            Assert.Equal(701, input.Item1.Value);
            Assert.Equal(701, input.Item7.Value);
        }

        [Fact]
        public void DeepCopy_Arity8_CopiesAllMutableItems_PreservesAliasRestAndIsIndependent()
        {
            var shared = new MyValue(81);
            var item2 = new MyValue(82);
            var item3 = new MyValue(83);
            var item4 = new MyValue(84);
            var item5 = new MyValue(85);
            var item6 = new MyValue(86);
            var item7 = new MyValue(87);
            var input = new Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>(
                shared, item2, item3, item4, item5, item6, item7, Tuple.Create(shared));
            var itemCopier = GetCopier<MyValue>();
            var restCopier = GetCopier<Tuple<MyValue>>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>(
                itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, restCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>>(copy);
            Assert.IsType<Tuple<MyValue>>(copy.Rest);
            Assert.NotSame(input, copy);
            Assert.Same(copy, copier.DeepCopy(input, context));
            Assert.NotSame(input.Rest, copy.Rest);
            AssertCopied(shared, copy.Item1, 81);
            AssertCopied(item2, copy.Item2, 82);
            AssertCopied(item3, copy.Item3, 83);
            AssertCopied(item4, copy.Item4, 84);
            AssertCopied(item5, copy.Item5, 85);
            AssertCopied(item6, copy.Item6, 86);
            AssertCopied(item7, copy.Item7, 87);
            AssertCopied(shared, copy.Rest.Item1, 81);
            Assert.Same(copy.Item1, copy.Rest.Item1);
            Assert.NotSame(copy.Item1, copy.Item2);
            Assert.NotSame(copy.Item1, copy.Item3);
            Assert.NotSame(copy.Item1, copy.Item4);
            Assert.NotSame(copy.Item1, copy.Item5);
            Assert.NotSame(copy.Item1, copy.Item6);
            Assert.NotSame(copy.Item1, copy.Item7);
            Assert.NotSame(copy.Item2, copy.Item3);
            Assert.NotSame(copy.Item3, copy.Item4);
            Assert.NotSame(copy.Item4, copy.Item5);
            Assert.NotSame(copy.Item5, copy.Item6);
            Assert.NotSame(copy.Item6, copy.Item7);

            shared.Value = 801;
            Assert.Equal(801, input.Rest.Item1.Value);
            Assert.Equal(81, copy.Item1.Value);
            Assert.Equal(81, copy.Rest.Item1.Value);

            copy.Item1.Value = 802;
            Assert.Equal(802, copy.Rest.Item1.Value);
            Assert.Equal(801, input.Item1.Value);
            Assert.Equal(801, input.Rest.Item1.Value);
        }

        [Fact]
        public void DeepCopy_SelectedArities_ReturnsNullTupleUnchanged()
        {
            using (var context = GetCopyContext())
            {
                Assert.Null(GetCopier<Tuple<MyValue, MyValue, MyValue, MyValue>>().DeepCopy(null!, context));
            }

            using (var context = GetCopyContext())
            {
                Assert.Null(GetCopier<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue>>().DeepCopy(null!, context));
            }

            using (var context = GetCopyContext())
            {
                Assert.Null(GetCopier<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>>().DeepCopy(null!, context));
            }

            using (var context = GetCopyContext())
            {
                Assert.Null(GetCopier<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue>>().DeepCopy(null!, context));
            }

            using (var context = GetCopyContext())
            {
                Assert.Null(
                    GetCopier<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>>()
                        .DeepCopy(null!, context));
            }
        }

        [Fact]
        public void DeepCopy_Arity8_PreservesNullElementAndCopiesMutableRestItem()
        {
            var restItem = new MyValue(98);
            var input = new Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>(
                new(91), null!, new(93), new(94), new(95), new(96), new(97), Tuple.Create(restItem));
            var itemCopier = GetCopier<MyValue>();
            var restCopier = GetCopier<Tuple<MyValue>>();
            var copier = new TupleCopier<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>(
                itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, itemCopier, restCopier);

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>>(copy);
            Assert.IsType<Tuple<MyValue>>(copy.Rest);
            Assert.NotSame(input, copy);
            Assert.Null(copy.Item2);
            Assert.NotSame(input.Rest, copy.Rest);
            AssertCopied(restItem, copy.Rest.Item1, 98);

            restItem.Value = 981;
            Assert.Equal(981, input.Rest.Item1.Value);
            Assert.Equal(98, copy.Rest.Item1.Value);

            copy.Rest.Item1.Value = 982;
            Assert.Equal(982, copy.Rest.Item1.Value);
            Assert.Equal(981, input.Rest.Item1.Value);
        }

        [Fact]
        public void SerializerRoundTrip_Arity8_PreservesShapeRestNullAndAlias()
        {
            var shared = new MyValue(101);
            var item3 = new MyValue(103);
            var item4 = new MyValue(104);
            var item5 = new MyValue(105);
            var item6 = new MyValue(106);
            var item7 = new MyValue(107);
            var input = new Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>(
                shared, null!, item3, item4, item5, item6, item7, Tuple.Create(shared));
            var serializer = ServiceProvider.GetRequiredService<
                Serializer<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>>>();

            var payload = serializer.SerializeToArray(input);
            var result = serializer.Deserialize(payload);

            Assert.IsType<Tuple<MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, MyValue, Tuple<MyValue>>>(result);
            Assert.IsType<Tuple<MyValue>>(result.Rest);
            Assert.NotSame(input, result);
            Assert.NotSame(input.Rest, result.Rest);
            AssertCopied(shared, result.Item1, 101);
            Assert.Null(result.Item2);
            AssertCopied(item3, result.Item3, 103);
            AssertCopied(item4, result.Item4, 104);
            AssertCopied(item5, result.Item5, 105);
            AssertCopied(item6, result.Item6, 106);
            AssertCopied(item7, result.Item7, 107);
            AssertCopied(shared, result.Rest.Item1, 101);
            Assert.Same(result.Item1, result.Rest.Item1);

            shared.Value = 1001;
            Assert.Equal(1001, input.Rest.Item1.Value);
            Assert.Equal(101, result.Item1.Value);
            Assert.Equal(101, result.Rest.Item1.Value);

            result.Item1.Value = 1002;
            Assert.Equal(1002, result.Rest.Item1.Value);
            Assert.Equal(1001, input.Item1.Value);
            Assert.Equal(1001, input.Rest.Item1.Value);
        }

        [Fact]
        public void SerializerDeserialize_Arity8_TruncatedPayloadThrowsInsufficientData()
        {
            var input = new Tuple<int, int, int, int, int, int, int, Tuple<int>>(
                1, 2, 3, 4, 5, 6, 7, Tuple.Create(8));
            var serializer = ServiceProvider.GetRequiredService<
                Serializer<Tuple<int, int, int, int, int, int, int, Tuple<int>>>>();
            var payload = serializer.SerializeToArray(input);

            var exception = Assert.Throws<InvalidOperationException>(() => serializer.Deserialize(payload[..^1]));

            Assert.Equal("Insufficient data present in buffer.", exception.Message);
        }

        [Fact]
        public void Tuple_Arity8_RejectsNullRest()
        {
            Assert.Throws<ArgumentException>(
                () => new Tuple<int, int, int, int, int, int, int, Tuple<int>>(1, 2, 3, 4, 5, 6, 7, null!));
        }

        [Fact]
        public void DeepCopy_Arity8_MixedMutableAndImmutableItems_CopiesOnlyMutableGraph()
        {
            var item1 = new string('a', 4);
            var shared = new MyValue(112);
            var item3 = new string('c', 4);
            var item4 = new MyValue(114);
            var item5 = new string('e', 4);
            var item6 = new MyValue(116);
            var item7 = new string('g', 4);
            var input = new Tuple<string, MyValue, string, MyValue, string, MyValue, string, Tuple<MyValue>>(
                item1, shared, item3, item4, item5, item6, item7, Tuple.Create(shared));
            var stringCopier = GetCopier<string>();
            var valueCopier = GetCopier<MyValue>();
            var restCopier = GetCopier<Tuple<MyValue>>();
            var copier = new TupleCopier<string, MyValue, string, MyValue, string, MyValue, string, Tuple<MyValue>>(
                stringCopier, valueCopier, stringCopier, valueCopier, stringCopier, valueCopier, stringCopier, restCopier);

            Assert.False(copier.IsShallowCopyable());

            using var context = GetCopyContext();
            var copy = copier.DeepCopy(input, context);

            Assert.IsType<Tuple<string, MyValue, string, MyValue, string, MyValue, string, Tuple<MyValue>>>(copy);
            Assert.IsType<Tuple<MyValue>>(copy.Rest);
            Assert.NotSame(input, copy);
            Assert.NotSame(input.Rest, copy.Rest);
            Assert.Same(item1, copy.Item1);
            Assert.Same(item3, copy.Item3);
            Assert.Same(item5, copy.Item5);
            Assert.Same(item7, copy.Item7);
            AssertCopied(shared, copy.Item2, 112);
            AssertCopied(item4, copy.Item4, 114);
            AssertCopied(item6, copy.Item6, 116);
            AssertCopied(shared, copy.Rest.Item1, 112);
            Assert.Same(copy.Item2, copy.Rest.Item1);
            Assert.NotSame(copy.Item2, copy.Item4);
            Assert.NotSame(copy.Item2, copy.Item6);
            Assert.NotSame(copy.Item4, copy.Item6);

            shared.Value = 1121;
            Assert.Equal(1121, input.Rest.Item1.Value);
            Assert.Equal(112, copy.Item2.Value);
            Assert.Equal(112, copy.Rest.Item1.Value);

            copy.Item2.Value = 1122;
            Assert.Equal(1122, copy.Rest.Item1.Value);
            Assert.Equal(1121, input.Item2.Value);
            Assert.Equal(1121, input.Rest.Item1.Value);
            Assert.Equal(114, copy.Item4.Value);
            Assert.Equal(116, copy.Item6.Value);
        }

        protected override IServiceProvider CreateServiceProvider()
            => new ServiceCollection().AddSerializer().BuildServiceProvider();

        private IDeepCopier<T> GetCopier<T>()
            => ServiceProvider.GetRequiredService<ICodecProvider>().GetDeepCopier<T>();

        private CopyContext GetCopyContext()
            => ServiceProvider.GetRequiredService<CopyContextPool>().GetContext();

        private static void AssertCopied(MyValue source, MyValue copy, int expectedValue)
        {
            Assert.NotSame(source, copy);
            Assert.Equal(expectedValue, copy.Value);
        }
    }
}
