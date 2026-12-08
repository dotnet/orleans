using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Orleans.Analyzers;
using Orleans.Serialization;
using Orleans.Storage;
using Xunit;

namespace Analyzers.Tests;

[TestCategory("BVT"), TestCategory("Analyzer")]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Analyzer")]
public class GrainContractSerializationAnalyzerTests : DiagnosticAnalyzerTestBase<GrainContractSerializationAnalyzer>
{
    protected override ReportDiagnostic GetDiagnosticReport(DiagnosticDescriptor descriptor) => ReportDiagnostic.Warn;

    [Theory]
    [MemberData(nameof(GrainInterfaces))]
    public async Task UnannotatedRequest_ReportsWarningForEveryGrainKey(string grainInterface)
    {
        var (diagnostics, source) = await GetDiagnosticsAsync($$"""
            public class Request { }
            public interface IContract : {{grainInterface}} { Task Send(Request request); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GrainContractSerializationAnalyzer.ContractRuleId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("'Request'", diagnostic.GetMessage());
        Assert.Equal("Request", source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Theory]
    [InlineData("Task<Response>")]
    [InlineData("ValueTask<Response>")]
    [InlineData("System.Collections.Generic.IAsyncEnumerable<Response>")]
    public async Task UnannotatedResponse_ReportsAtReturnType(string returnType)
    {
        var (diagnostics, source) = await GetDiagnosticsAsync($$"""
            public class Response { }
            public interface IContract : IGrainWithIntegerKey { {{returnType}} Read(); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'Response'", diagnostic.GetMessage());
        Assert.Equal(returnType, source.Substring(diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length));
    }

    [Theory]
    [InlineData("class")]
    [InlineData("struct")]
    [InlineData("record")]
    [InlineData("record struct")]
    public async Task UnannotatedDataKinds_AreChecked(string kind)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync($$"""
            public {{kind}} Request { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public Task AnnotatedGraph_WithCycle_IsAccepted() => AssertNoDiagnostics("""
        [GenerateSerializer] public class Node
        {
            [Id(0)] public Node Next { get; set; }
            [Id(1)] public System.Collections.Generic.List<Node> Children { get; set; }
        }
        public interface IContract : IGrain { Task<Node> Echo(Node request); }
        """);

    [Fact]
    public Task RegisteredArrayCodec_DoesNotRequireAnElementCodec() => AssertNoDiagnostics(CodecSource + """
        public class Missing { }
        [RegisterSerializer] public class ArrayCodec : Codec<Missing[]> { }
        public interface IContract : IGrain { Task<Missing[]> Read(); }
        """);

    [Fact]
    public Task ArrayConverter_TakesPrecedenceOverIntrinsicArrayCodec() => AssertNoDiagnostics("""
        public class Missing { }
        [GenerateSerializer] public struct Surrogate { }
        [RegisterConverter] public class Converter : IConverter<Missing[], Surrogate>
        {
            public Missing[] ConvertFromSurrogate(in Surrogate value) => [];
            public Surrogate ConvertToSurrogate(in Missing[] value) => default;
        }
        public interface IContract : IGrain { Task<Missing[]> Read(); }
        """);

    [Fact]
    public async Task ArrayConverter_RequiresItsSurrogateSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct MissingSurrogate { }
            [RegisterConverter] public class Converter : IConverter<int[], MissingSurrogate>
            {
                public int[] ConvertFromSurrogate(in MissingSurrogate value) => [];
                public MissingSurrogate ConvertToSurrogate(in int[] value) => new();
            }
            public interface IContract : IGrain { Task<int[]> Read(); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GeneratedModelArrayMember_RequiresElementCodecDespiteRegisteredArrayCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing { }
            [RegisterSerializer] public class CustomArrayCodec : Codec<Missing[]> { }
            [GenerateSerializer] public class Request { [Id(0)] public Missing[] Values { get; set; } }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GeneratedModelWellKnownCollectionMember_RequiresElementCodecDespiteRegisteredCollectionCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing { }
            [RegisterSerializer] public class CustomListCodec : Codec<System.Collections.Generic.List<Missing>> { }
            [GenerateSerializer] public class Request { [Id(0)] public System.Collections.Generic.List<Missing> Values { get; set; } }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task DirectRpcArrayParameter_RequiresElementCodecDespiteRegisteredArrayCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing { }
            [RegisterSerializer] public class CustomArrayCodec : Codec<Missing[]> { }
            public interface IContract : IGrain { Task Send(Missing[] request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task GenericModelField_UsesRegisteredArrayCodec() => AssertNoDiagnostics(CodecSource + """
        public class Missing { }
        [RegisterSerializer] public class CustomArrayCodec : Codec<Missing[]> { }
        [GenerateSerializer] public class Box<T> { [Id(0)] public T Value { get; set; } }
        public interface IContract : IGrain { Task Send(Box<Missing[]> request); }
        """);

    [Fact]
    public async Task HashSetCodec_ChecksConstructedComparerDependency()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct MissingSurrogate { }
            [RegisterConverter] public class ComparerConverter : IConverter<System.Collections.Generic.IEqualityComparer<int>, MissingSurrogate>
            {
                public System.Collections.Generic.IEqualityComparer<int> ConvertFromSurrogate(in MissingSurrogate value) => null;
                public MissingSurrogate ConvertToSurrogate(in System.Collections.Generic.IEqualityComparer<int> value) => default;
            }
            public interface IContract : IGrain { Task Send(System.Collections.Generic.HashSet<int> request); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task DictionaryCodec_ChecksConstructedComparerDependency()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct MissingSurrogate { }
            [RegisterConverter] public class ComparerConverter : IConverter<System.Collections.Generic.IEqualityComparer<int>, MissingSurrogate>
            {
                public System.Collections.Generic.IEqualityComparer<int> ConvertFromSurrogate(in MissingSurrogate value) => null;
                public MissingSurrogate ConvertToSurrogate(in System.Collections.Generic.IEqualityComparer<int> value) => default;
            }
            public interface IContract : IGrain { Task Send(System.Collections.Generic.Dictionary<int, string> request); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task CancellationTokenResponse_ReportsMissingSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public interface IContract : IGrain { Task<System.Threading.CancellationToken> Read(); }
            """);
        Assert.Contains("'CancellationToken'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task CancellationTokenModelMember_ReportsMissingSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            [GenerateSerializer] public class Request { [Id(0)] public System.Threading.CancellationToken Token { get; set; } }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'CancellationToken'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task CancellationTokenState_ReportsMissingSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Implementation : Grain<System.Threading.CancellationToken> { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GrainContractSerializationAnalyzer.StateRuleId, diagnostic.Id);
        Assert.Contains("'CancellationToken'", diagnostic.GetMessage());
    }

    [Fact]
    public async Task GenericContractCancellationTokenParameter_ReportsMissingSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public interface IContract<T> : IGrain { Task Send(T request); }
            public class Implementation : Grain, IContract<System.Threading.CancellationToken>
            {
                public Task Send(System.Threading.CancellationToken request) => Task.CompletedTask;
            }
            """);
        Assert.Contains("'CancellationToken'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task GrainCancellationToken_IsAcceptedInResponseAndMember() => AssertNoDiagnostics("""
        [GenerateSerializer] public class Request { [Id(0)] public GrainCancellationToken Token { get; set; } }
        public interface IContract : IGrain
        {
            Task<GrainCancellationToken> Read(Request request);
        }
        """);

    [Fact]
    public Task DerivedTypeCodec_SupportsDerivedContractTypes() => AssertNoDiagnostics(CodecSource + """
        public class Base { }
        public class Derived : Base { }
        [RegisterSerializer] public class BaseCodec : Codec<Base>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
        public interface IContract : IGrain { Task Send(Derived request); }
        """);

    [Fact]
    public async Task NearestNonDerivedCodec_BlocksFartherDerivedTypeCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Base { }
            public class Middle : Base { }
            public class Derived : Middle { }
            [RegisterSerializer] public class BaseCodec : Codec<Base>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
            [RegisterSerializer] public class MiddleCodec : Codec<Middle> { }
            public interface IContract : IGrain { Task Send(Derived request); }
            """);
        Assert.Contains("'Derived'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ExactClosedBaseCodec_BlocksOpenDerivedTypeCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Base<T> { }
            public class Derived : Base<int> { }
            [RegisterSerializer] public class ExactCodec : Codec<Base<int>> { }
            [RegisterSerializer] public class OpenCodec<T> : Codec<Base<T>>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
            public interface IContract : IGrain { Task Send(Derived request); }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'Derived'", diagnostic.GetMessage());
        Assert.Contains("no statically declared serializer", diagnostic.GetMessage());
    }

    [Fact]
    public Task GenericFieldCodec_WithParameterTarget_IsRecognized() => AssertNoDiagnostics(CodecSource + """
        public class Request { }
        [RegisterSerializer] public class GenericCodec<T> : Codec<T> { }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task GenericConverter_WithParameterTarget_IsRecognized() => AssertNoDiagnostics("""
        public class Request { }
        [GenerateSerializer] public struct Surrogate { }
        [RegisterConverter] public class GenericConverter<T> : IConverter<T, Surrogate>
        {
            public T ConvertFromSurrogate(in Surrogate value) => default;
            public Surrogate ConvertToSurrogate(in T value) => default;
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task NamedGenericConverter_TakesPrecedenceOverParameterTargetConverter() => AssertNoDiagnostics("""
        public class Request<T> { }
        public struct MissingSurrogate { }
        [GenerateSerializer] public struct ValidSurrogate<T> { [Id(0)] public int Value; }
        [RegisterConverter] public class ParameterConverter<T> : IConverter<T, MissingSurrogate>
        {
            public T ConvertFromSurrogate(in MissingSurrogate value) => default;
            public MissingSurrogate ConvertToSurrogate(in T value) => default;
        }
        [RegisterConverter] public class RequestConverter<T> : IConverter<Request<T>, ValidSurrogate<T>>
        {
            public Request<T> ConvertFromSurrogate(in ValidSurrogate<T> value) => new();
            public ValidSurrogate<T> ConvertToSurrogate(in Request<T> value) => default;
        }
        public interface IContract : IGrain { Task Send(Request<int> request); }
        """);

    [Fact]
    public async Task SerializedMembers_ExposeNestedMissingType()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer] public class Request { [Id(0)] public Missing Value { get; set; } }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("Missing[]")]
    [InlineData("Missing[,]")]
    [InlineData("System.Collections.Generic.List<Missing>")]
    [InlineData("System.Collections.Generic.Dictionary<string, Missing>")]
    [InlineData("System.Collections.Generic.IReadOnlyList<Missing>")]
    [InlineData("System.Collections.Generic.IEnumerable<Missing>")]
    [InlineData("System.Collections.Immutable.ImmutableArray<Missing>")]
    [InlineData("System.Tuple<Missing>")]
    [InlineData("System.ValueTuple<int, Missing>")]
    public async Task CollectionElements_AreChecked(string parameterType)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync($$"""
            public class Missing { }
            public interface IContract : IGrain { Task Send({{parameterType}} request); }
            """);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NullableStruct_IsChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct Missing { }
            public interface IContract : IGrain { Task Send(Missing? request); }
            """);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TransitiveNonGrainBase_WithClosedGenericContract_IsChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public interface IBase<T> { Task<T> Echo(T request); }
            public interface IMiddle<T> : IBase<T> { }
            public interface IContract : IMiddle<Missing>, IGrainWithGuidKey { }
            """);
        Assert.Equal(2, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Contains("'Missing'", diagnostic.GetMessage()));
    }

    [Fact]
    public async Task InheritedGrainMethods_AreChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public interface IBase : IGrain { Task Send(Missing request); }
            public interface IContract : IBase { }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public Task PrimitiveAndRuntimeProvidedTypes_AreAccepted() => AssertNoDiagnostics("""
        public enum Choice { First }
        public interface IContract : IGrainWithStringKey
        {
            Task Send(int number, string text, Guid id, DateTime date, DateTimeOffset offset,
                TimeSpan duration, Uri uri, System.Net.IPAddress address, Choice choice, int? optional,
                IContract reference, System.Threading.CancellationToken cancellationToken);
            Task Ping();
            ValueTask Pong();
            Task<object> Read();
        }
        """);

    [Fact]
    public Task UnrelatedServices_StaticMethods_AndPrivateHelpers_AreIgnored() => AssertNoDiagnostics("""
        public class Local { }
        public interface IService { Task<Local> Read(Local request); }
        public interface IContract : IGrain
        {
            static Local Helper(Local request) => request;
            private Local LocalHelper(Local request) => request;
            Task Ping();
        }
        public class Implementation : Grain, IContract
        {
            private Local _local;
            public Local Helper(Local request) => request;
            public Task Ping() => Task.CompletedTask;
        }
        """);

    [Fact]
    public Task NonSerializedAndUnselectedMembers_AreIgnored() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer] public class Request
        {
            [Id(0)] public int Value { get; set; }
            [NonSerialized] public Local Ignored;
            public Local Unselected { get; set; }
            public static Local Static;
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Theory]
    [InlineData("[Id(0)] public Missing Value;")]
    [InlineData("[Id(0)] public Missing Value { get; set; }")]
    public async Task FieldsAndProperties_AreChecked(string member)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync($$"""
            public class Missing { }
            [GenerateSerializer] public class Request { {{member}} }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReferencedPrivateSerializationMember_ReportsIncompleteSchema()
    {
        var reference = await CompileReference("""
            using Orleans;
            public class Missing { }
            [GenerateSerializer] public class Request { [Id(0)] private Missing _value; }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }
            """, reference);
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.GetMessage().Contains("non-public members are unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReferencedPrivateSerializationMember_IsCheckedWhenMetadataMembersAreImported()
    {
        var reference = await CompileReference("""
            using Orleans;
            public class Missing { }
            [GenerateSerializer] public class Request { [Id(0)] private Missing _value; }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }
            """, reference, MetadataImportOptions.All);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
        Assert.DoesNotContain(diagnostics, diagnostic =>
            diagnostic.GetMessage().Contains("non-public members are unavailable", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplicitPublicProperties_AreChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Request { public Missing Value { get; set; } }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task PositionalRecordMembers_AreChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer] public record Request(Missing Value);
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task AnnotatedDerivedModel_RequiresSerializableBase()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class MissingBase { }
            [GenerateSerializer] public class Request : MissingBase { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'MissingBase'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task AbstractContractType_UsesRuntimeSubtypeCodec() => AssertNoDiagnostics("""
        public abstract class Request { }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task AbstractInterfaceArguments_AreOpaque() => AssertNoDiagnostics("""
        public class Local { }
        public interface IMarker<T> { }
        public interface IContract : IGrain { Task Send(IMarker<Local> request); }
        """);

    [Fact]
    public async Task AnnotatedAbstractModel_MembersAreChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer] public abstract class Request { [Id(0)] public Missing Value; }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task SerializerTransparentBase_IsSkippedInTheSerializedHierarchy() => AssertNoDiagnostics("""
        [GenerateSerializer] public class SerializedBase { [Id(0)] public int Value; }
        [SerializerTransparent] public abstract class TransparentBase : SerializedBase { }
        [GenerateSerializer] public class Request : TransparentBase { }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public async Task FieldCodec_DoesNotSatisfyBaseCodecDependency()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class MissingBase { }
            [GenerateSerializer] public class Request : MissingBase { }
            [RegisterSerializer] public class FieldCodec : Codec<MissingBase> { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'MissingBase'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ExpandingGenericCycle_ReportsAnalysisLimit()
    {
        var diagnostics = await AnalyzeBoundedGraph("""
            using Orleans;
            [GenerateSerializer] public class Node<T>
            {
                [Id(0)] public Node<System.Collections.Generic.List<T>> Next { get; set; }
            }
            public interface IContract : IGrain { System.Threading.Tasks.Task Send(Node<int> request); }
            """);
        Assert.Contains("static traversal limit", Assert.Single(diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("Box<int>")]
    [InlineData("Box<System.Collections.Generic.List<int>>")]
    public async Task ExpandingConverters_ReportAnalysisLimit(string request)
    {
        var diagnostics = await AnalyzeBoundedGraph($$"""
            using Orleans;
            public struct Box<T> { }
            [RegisterConverter] public class Converter<T> : IConverter<Box<T>, Box<T[]>>
            {
                public Box<T> ConvertFromSurrogate(in Box<T[]> value) => default;
                public Box<T[]> ConvertToSurrogate(in Box<T> value) => default;
            }
            public interface IContract : IGrain { System.Threading.Tasks.Task Send({{request}} request); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        Assert.Contains("static traversal limit", diagnostic.GetMessage());
        Assert.DoesNotContain("no statically declared serializer", diagnostic.GetMessage());
    }

    [Fact]
    public async Task ConverterCycle_ReportsUnverifiableSerializationSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct Box { }
            [RegisterConverter] public class Converter : IConverter<Box, Box>
            {
                public Box ConvertFromSurrogate(in Box value) => value;
                public Box ConvertToSurrogate(in Box value) => value;
            }
            public interface IContract : IGrain { Task Send(Box request); }
            """);
        Assert.Contains("converter dependencies form a cycle", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task BroadGraphs_ReportAnalysisLimit()
    {
        var members = string.Join(Environment.NewLine, Enumerable.Range(0, 1500).Select(index =>
            $"[Id({index})] public Model{index} Value{index};"));
        var models = string.Join(Environment.NewLine, Enumerable.Range(0, 1500).Select(index =>
            $"[GenerateSerializer] public class Model{index} {{ }}"));
        var diagnostics = await AnalyzeBoundedGraph($$"""
            using Orleans;
            {{models}}
            [GenerateSerializer] public class Request { {{members}} }
            public interface IContract : IGrain { System.Threading.Tasks.Task Send(Request request); }
            """);
        Assert.Contains("static traversal limit", Assert.Single(diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("Envelope<Local>")]
    [InlineData("System.Collections.Generic.List<Envelope<Local>>")]
    [InlineData("Outer<Local>.Inner")]
    public Task UnusedGenericArguments_DoNotRequireSerializers(string request) => AssertNoDiagnostics($$"""
        public class Local { }
        [GenerateSerializer] public class Envelope<T>
        {
            [Id(0)] public int Number { get; set; }
            [NonSerialized] public T Ignored;
        }
        public class Outer<T> { [GenerateSerializer] public class Inner { [Id(0)] public int Number; } }
        public interface IContract : IGrain { Task Send({{request}} request); }
        """);

    [Fact]
    public async Task BuiltInCodecForConstructedGenericBase_ChecksOnlyTheBaseArgument()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public class Unrelated { }
            public class DerivedCollection<T> : System.Collections.ObjectModel.ReadOnlyCollection<Missing>
            {
                public DerivedCollection() : base(System.Array.Empty<Missing>()) { }
            }
            public interface IContract : IGrain { Task Send(DerivedCollection<Unrelated> request); }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'Missing'", diagnostic.GetMessage());
        Assert.DoesNotContain("'Unrelated'", diagnostic.GetMessage());
    }

    [Fact]
    public Task ComparerCodec_DoesNotRequireItsGenericArgumentSerializer() => AssertNoDiagnostics("""
        public class Unannotated { }
        public interface IContract : IGrain
        {
            Task Send(System.Collections.Generic.Comparer<Unannotated> request);
        }
        """);

    [Fact]
    public async Task UnionAndClosedHierarchyCases_ReportMissingCaseSerializers()
    {
        var unionCaseTypesAvailable = typeof(ITypeSymbol).GetProperty("UnionCaseTypes") is not null;
        var diagnostics = await AnalyzePreviewSourceAsync(TaggedTypeFeaturePolyfills + """
            public class MissingUnionCase { }
            [GenerateSerializer] public union RequestUnion(MissingUnionCase, int);

            [GenerateSerializer] public closed record RequestHierarchy;
            [Case(0)] public sealed record MissingHierarchyCase : RequestHierarchy;

            public interface IContract : IGrain
            {
                Task Send(RequestUnion unionRequest, RequestHierarchy hierarchyRequest);
            }
            """);

        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'MissingHierarchyCase'", StringComparison.Ordinal));
        if (unionCaseTypesAvailable)
        {
            Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'MissingUnionCase'", StringComparison.Ordinal));
        }
        else
        {
            var unionDiagnostic = Assert.Single(diagnostics,
                diagnostic => diagnostic.GetMessage().Contains("'RequestUnion'", StringComparison.Ordinal));
            Assert.Contains("cannot be verified", unionDiagnostic.GetMessage());
        }
    }

    [Fact]
    public async Task ClosedHierarchy_ChecksOwnMembersAndBaseWhenCasesUseCustomCodecs()
    {
        var diagnostics = await AnalyzePreviewSourceAsync(TaggedTypeFeaturePolyfills + CodecSource + """
            public record MissingBase;
            public class MissingMember { }
            [GenerateSerializer] public closed record RequestHierarchy : MissingBase
            {
                [Id(0)] public MissingMember Shared { get; set; }
            }
            [Case(0)] public sealed record CustomCase : RequestHierarchy;
            [RegisterSerializer] public class CustomCaseCodec : Codec<CustomCase> { }

            public interface IContract : IGrain
            {
                Task Send(RequestHierarchy request);
            }
            """);

        Assert.Equal(2, diagnostics.Length);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'MissingBase'", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'MissingMember'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnionSurrogate_ChecksUnionCases()
    {
        var unionCaseTypesAvailable = typeof(ITypeSymbol).GetProperty("UnionCaseTypes") is not null;
        var diagnostics = await AnalyzePreviewSourceAsync(TaggedTypeFeaturePolyfills + """
            public class Request { }
            public class MissingUnionCase { }
            [GenerateSerializer] public union SurrogateUnion(MissingUnionCase, int);
            [RegisterConverter] public class RequestConverter : IConverter<Request, SurrogateUnion>
            {
                public Request ConvertFromSurrogate(in SurrogateUnion value) => new Request();
                public SurrogateUnion ConvertToSurrogate(in Request value) => default;
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);

        var diagnostic = Assert.Single(diagnostics);
        if (unionCaseTypesAvailable)
        {
            Assert.Contains("'MissingUnionCase'", diagnostic.GetMessage());
        }
        else
        {
            Assert.Contains("'SurrogateUnion'", diagnostic.GetMessage());
            Assert.Contains("cannot be verified", diagnostic.GetMessage());
        }
    }

    [Fact]
    public async Task BranchingExpandingGenericModel_ReportsAnalysisLimit()
    {
        var diagnostics = await AnalyzeBoundedGraph("""
            using Orleans;
            [GenerateSerializer] public class Node<T>
            {
                [Id(0)] public Node<(T, T)> Next { get; set; }
            }
            public interface IContract : IGrain { System.Threading.Tasks.Task Send(Node<int> request); }
            """);
        Assert.Contains("static traversal limit", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task BranchingExpandingConverter_ReportsAnalysisLimit()
    {
        var diagnostics = await AnalyzeBoundedGraph("""
            using Orleans;
            public struct Box<T> { }
            [RegisterConverter] public class Expander<T> : IConverter<Box<T>, Box<(T, T)>>
            {
                public Box<T> ConvertFromSurrogate(in Box<(T, T)> value) => default;
                public Box<(T, T)> ConvertToSurrogate(in Box<T> value) => default;
            }
            public interface IContract : IGrain { System.Threading.Tasks.Task Send(Box<int> request); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("static traversal limit", diagnostic.GetMessage());
        Assert.DoesNotContain("no statically declared serializer", diagnostic.GetMessage());
    }

    [Fact]
    public async Task GeneratedSerializerIntermediateBase_BlocksFartherDerivedTypeCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Base { }
            [GenerateSerializer] public class Middle : Base { [Id(0)] public int Value; }
            public class Derived : Middle { }
            [RegisterSerializer] public class BaseCodec : Codec<Base>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
            public interface IContract : IGrain { Task Send(Derived request); }
            """);
        Assert.Contains("'Derived'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ConstrainedParameterTargetCodecOnBase_BlocksFartherDerivedTypeCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Base { }
            public class Middle : Base { public Middle() { } }
            public class Derived : Middle { public Derived(int value) { } }
            [RegisterSerializer] public class BaseCodec : Codec<Base>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
            [RegisterSerializer] public class AnyCodec<T> : Codec<T> where T : class, new() { }
            public interface IContract : IGrain { Task Send(Derived request); }
            """);
        Assert.Contains("'Derived'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ConstrainedParameterTargetDerivedCodecOnBase_SupportsDerivedType() => AssertNoDiagnostics(CodecSource + """
        public class Base { }
        public class Middle : Base { public Middle() { } }
        public class Derived : Middle { public Derived(int value) { } }
        [RegisterSerializer] public class AnyDerivedCodec<T> : Codec<T>, Orleans.Serialization.Codecs.IDerivedTypeCodec
            where T : class, new() { }
        public interface IContract : IGrain { Task Send(Derived request); }
        """);

    [Fact]
    public async Task ObjectDerivedTypeCodec_DoesNotSupportUnannotatedTypes()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request { }
            [RegisterSerializer] public class ObjectDerivedCodec : Codec<object>, Orleans.Serialization.Codecs.IDerivedTypeCodec { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Request'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ParameterTargetDerivedCodec_DoesNotFallBackThroughSystemObject()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request { public Request(int value) { } }
            [RegisterSerializer] public class AnyDerivedCodec<T> : Codec<T>, Orleans.Serialization.Codecs.IDerivedTypeCodec
                where T : class, new() { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Request'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ObjectReturn_UsesIntrinsicObjectCodecBeforeParameterTargetConverter() => AssertNoDiagnostics("""
        public struct MissingSurrogate { }
        [RegisterConverter] public class AnyConverter<T> : IConverter<T, MissingSurrogate>
        {
            public T ConvertFromSurrogate(in MissingSurrogate value) => default;
            public MissingSurrogate ConvertToSurrogate(in T value) => default;
        }
        public interface IContract : IGrain { Task<object> Read(); }
        """);

    [Fact]
    public async Task GeneratedSerializerIntermediateBase_OutranksParameterTargetDerivedCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Base { }
            [GenerateSerializer] public class Middle : Base { public Middle() { } [Id(0)] public int Value; }
            public class Derived : Middle { public Derived(int value) { } }
            [RegisterSerializer] public class AnyDerivedCodec<T> : Codec<T>, Orleans.Serialization.Codecs.IDerivedTypeCodec
                where T : class, new() { }
            public interface IContract : IGrain { Task Send(Derived request); }
            """);
        Assert.Contains("'Derived'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task AnnotatedEnumSurrogate_RequiresExplicitValueSerializer()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Request { }
            [GenerateSerializer] public enum CustomEnum { Value }
            [RegisterConverter] public class Converter : IConverter<Request, CustomEnum>
            {
                public Request ConvertFromSurrogate(in CustomEnum value) => new Request();
                public CustomEnum ConvertToSurrogate(in Request value) => default;
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'CustomEnum'", diagnostic.GetMessage());
        Assert.DoesNotContain("'Enum'", diagnostic.GetMessage());
    }

    [Fact]
    public Task AnnotatedEnumSurrogate_WithExplicitValueSerializer_IsAccepted() => AssertNoDiagnostics("""
        public class Request { }
        [GenerateSerializer] public enum CustomEnum { Value }
        [RegisterSerializer] public class CustomEnumSerializer :
            Orleans.Serialization.Serializers.IValueSerializer<CustomEnum>
        {
            public void Serialize<TBufferWriter>(ref Orleans.Serialization.Buffers.Writer<TBufferWriter> writer,
                scoped ref CustomEnum value) where TBufferWriter : System.Buffers.IBufferWriter<byte> { }
            public void Deserialize<TInput>(ref Orleans.Serialization.Buffers.Reader<TInput> reader,
                scoped ref CustomEnum value) { }
        }
        [RegisterConverter] public class Converter : IConverter<Request, CustomEnum>
        {
            public Request ConvertFromSurrogate(in CustomEnum value) => new Request();
            public CustomEnum ConvertToSurrogate(in Request value) => default;
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Theory]
    [InlineData("nint")]
    [InlineData("nuint")]
    [InlineData("System.AsyncCallback")]
    [InlineData("System.RuntimeTypeHandle")]
    public async Task UnsupportedSpecialTypes_ReportMissingSerializer(string parameterType)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync($$"""
            public interface IContract : IGrain { Task Send({{parameterType}} request); }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public async Task PublicCodecNestedInPrivateType_DoesNotDeclareSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request { }
            public class Outer
            {
                private class PrivateContainer
                {
                    [RegisterSerializer] public class HiddenCodec : Codec<Request> { }
                }
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Request'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task TypeParameterWithConstructorConstraint_SatisfiesConstrainedCodec() => AssertNoDiagnostics(CodecSource + """
        public class Box<T> { }
        [RegisterSerializer] public class BoxCodec<T> : Codec<Box<T>> where T : class, new() { }
        public interface IContract<T> : IGrain where T : class, new() { Task Send(Box<T> request); }
        """);

    [Fact]
    public async Task MetadataUnionWithoutCaseInformation_ReportsUnverifiableSupport()
    {
        var unionCaseTypesAvailable = typeof(ITypeSymbol).GetProperty("UnionCaseTypes") is not null;
        var reference = await CompilePreviewReference(TaggedTypeFeaturePolyfills + """
            [Orleans.GenerateSerializer] public union ExternalUnion(int, string);
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain
            {
                System.Threading.Tasks.Task Send(ExternalUnion request);
            }
            """, reference);

        if (unionCaseTypesAvailable)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            var diagnostic = Assert.Single(diagnostics);
            Assert.Contains("'ExternalUnion'", diagnostic.GetMessage());
            Assert.Contains("cannot be verified", diagnostic.GetMessage());
        }
    }

    [Fact]
    public async Task RepeatedGenericConstructions_CheckTheirActualMemberCodecs()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Payload<T> { }
            [RegisterSerializer] public class IntPayloadCodec : Codec<Payload<int>> { }
            [GenerateSerializer] public class Box<T> { [Id(0)] public Payload<T> Value; }
            [GenerateSerializer] public class Request
            {
                [Id(0)] public Box<string> Bad;
                [Id(1)] public Box<int> Good;
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Payload<string>'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GenericArguments_AreCheckedAcrossRepeatedDefinitions()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer] public class Box<T> { [Id(0)] public T Value { get; set; } }
            [GenerateSerializer] public class Request
            {
                [Id(0)] public Box<int> Good { get; set; }
                [Id(1)] public Box<Missing> Bad { get; set; }
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task SerializableAndLookalikeAttributes_DoNotDeclareOrleansSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            namespace Custom { public class GenerateSerializerAttribute : Attribute { } }
            [Serializable, Custom.GenerateSerializer] public class Missing { }
            public interface IContract : IGrain { Task Send(Missing request); }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public Task RegisteredCodec_IsAcceptedWithoutInspectingItsImplementationDetails() => AssertNoDiagnostics(CodecSource + """
        public class Request { public Local Value { get; set; } }
        public class Local { }
        [RegisterSerializer] public class RequestCodec : Codec<Request> { }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task OpenRegisteredCodec_IsAccepted() => AssertNoDiagnostics(CodecSource + """
        public class Request<T> { }
        [RegisterSerializer] public class RequestCodec<T> : Codec<Request<T>> { }
        public interface IContract : IGrain { Task Send(Request<int> request); }
        """);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RegisteredBaseCodecAndValueSerializer_AreAcceptedInSourceAndMetadata(bool valueType, bool referenced)
    {
        var model = GetSerializerSource(valueType, registered: true);
        const string contract = """
            public interface IContract : Orleans.IGrain
            {
                System.Threading.Tasks.Task<Request<int>> Echo(Request<int> request);
            }
            public class Implementation : Orleans.Grain<Request<int>> { }
            """;
        var diagnostics = referenced
            ? await AnalyzeWithReference(contract, await CompileReference(model))
            : (await GetDiagnosticsFullSourceAsync(model + contract)).ToImmutableArray();
        Assert.Empty(diagnostics);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnregisteredBaseCodecAndValueSerializer_DoNotDeclareSupport(bool valueType)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(GetSerializerSource(valueType, registered: false) + """
            public interface IContract : IGrain { Task Send(Request<int> request); }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GrainContractSerializationAnalyzer.ContractRuleId, diagnostic.Id);
        Assert.Contains("'Request<int>'", diagnostic.GetMessage());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClosedBaseCodecAndValueSerializer_DoNotExemptOtherConstructions(bool valueType)
    {
        var model = GetSerializerSource(valueType, registered: true)
            .Replace("class RequestSerializer<T>", "class RequestSerializer")
            .Replace("<Request<T>>", "<Request<int>>")
            .Replace("Request<T> value", "Request<int> value");
        var (diagnostics, _) = await GetDiagnosticsAsync(model + """
            public interface IContract : IGrain { Task Send(Request<string> request); }
            """);
        Assert.Contains("'Request<string>'", Assert.Single(diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("public", true)]
    [InlineData("internal", true)]
    [InlineData("private", false)]
    [InlineData("protected", false)]
    [InlineData("protected internal", false)]
    [InlineData("private protected", false)]
    public async Task NestedRegistrations_UseManifestAccessibility(string accessibility, bool supported)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + $$"""
            public class Request { }
            public class Container
            {
                [RegisterSerializer] {{accessibility}} class RequestCodec : Codec<Request> { }
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        if (supported)
        {
            Assert.Empty(diagnostics);
        }
        else
        {
            Assert.Contains("'Request'", Assert.Single(diagnostics).GetMessage());
        }
    }

    [Fact]
    public async Task PrivateConverter_DoesNotDeclareSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Request { }
            [GenerateSerializer] public struct Surrogate { }
            public class Container
            {
                [RegisterConverter] private class Converter : IConverter<Request, Surrogate>
                {
                    public Request ConvertFromSurrogate(in Surrogate value) => new Request();
                    public Surrogate ConvertToSurrogate(in Request value) => default;
                }
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Request'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ClosedCodec_DoesNotExemptOtherConstructions()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request<T> { }
            [RegisterSerializer] public class RequestCodec : Codec<Request<int>> { }
            public interface IContract : IGrain { Task Send(Request<string> request); }
            """);
        Assert.Contains("'Request<string>'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ConstrainedCodec_DoesNotExemptIneligibleConstructions()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request<T> { }
            [RegisterSerializer] public class RequestCodec<T> : Codec<Request<T>> where T : struct { }
            public interface IContract : IGrain { Task Send(Request<string> request); }
            """);
        Assert.Contains("'Request<string>'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ClassConstrainedTypeParameterCodec_SupportsArrayWithoutCheckingElement() => AssertNoDiagnostics(CodecSource + """
        public class MissingElement { }
        [RegisterSerializer] public class ClassCodec<T> : Codec<T> where T : class { }
        public interface IContract : IGrain { Task<MissingElement[]> Read(); }
        """);

    [Fact]
    public async Task ClassConstrainedTypeParameterConverterForArray_ReportsMissingSurrogate()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class MissingElement { }
            public struct MissingSurrogate { }
            [RegisterConverter] public class ArrayConverter<T> : IConverter<T, MissingSurrogate> where T : class
            {
                public T ConvertFromSurrogate(in MissingSurrogate value) => default;
                public MissingSurrogate ConvertToSurrogate(in T value) => default;
            }
            public interface IContract : IGrain { Task<MissingElement[]> Read(); }
            """);

        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'MissingSurrogate'", diagnostic.GetMessage());
        Assert.DoesNotContain("'MissingElement'", diagnostic.GetMessage());
    }

    [Fact]
    public Task RegisteredSurrogateConverter_IsAccepted() => AssertNoDiagnostics("""
        public class Request { }
        [GenerateSerializer] public struct Surrogate { [Id(0)] public int Value; }
        [RegisterConverter] public class Converter : IConverter<Request, Surrogate>
        {
            public Request ConvertFromSurrogate(in Surrogate value) => new Request();
            public Surrogate ConvertToSurrogate(in Request value) => new Surrogate();
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public async Task ConverterSurrogate_AlsoRequiresSerializationSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Request { }
            public struct MissingSurrogate { }
            [RegisterConverter] public class Converter : IConverter<Request, MissingSurrogate>
            {
                public Request ConvertFromSurrogate(in MissingSurrogate value) => new Request();
                public MissingSurrogate ConvertToSurrogate(in Request value) => new MissingSurrogate();
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task FieldCodec_DoesNotSatisfyConverterSurrogateValueSerializerDependency()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request { }
            public struct MissingSurrogate { }
            [RegisterSerializer] public class FieldCodec : Codec<MissingSurrogate> { }
            [RegisterConverter] public class Converter : IConverter<Request, MissingSurrogate>
            {
                public Request ConvertFromSurrogate(in MissingSurrogate value) => new Request();
                public MissingSurrogate ConvertToSurrogate(in Request value) => default;
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task FieldCodec_DoesNotSatisfyPrimitiveConverterSurrogateValueSerializerDependency()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Request { }
            [RegisterSerializer] public class IntFieldCodec : Codec<int> { }
            [RegisterConverter] public class Converter : IConverter<Request, int>
            {
                public Request ConvertFromSurrogate(in int value) => new Request();
                public int ConvertToSurrogate(in Request value) => 0;
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("no statically declared serializer", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task FieldCodec_TakesPrecedenceOverUnusedConverter() => AssertNoDiagnostics(CodecSource + """
        public class Request { }
        public struct MissingSurrogate { }
        [RegisterSerializer] public class RequestCodec : Codec<Request> { }
        [RegisterConverter] public class Converter : IConverter<Request, MissingSurrogate>
        {
            public Request ConvertFromSurrogate(in MissingSurrogate value) => new Request();
            public MissingSurrogate ConvertToSurrogate(in Request value) => default;
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task EnumField_UsesRuntimeScalarBeforeConverterAndAcceptsExplicitRegistrations() => AssertNoDiagnostics(CodecSource + """
        public enum ConvertedEnum { Value }
        public enum CodecEnum { Value }
        public enum ValueSerializerEnum { Value }
        public struct MissingSurrogate { }

        [GenerateSerializer] public class EnumFields
        {
            [Id(0)] public ConvertedEnum Converted { get; set; }
            [Id(1)] public CodecEnum ExplicitCodec { get; set; }
            [Id(2)] public ValueSerializerEnum ExplicitValueSerializer { get; set; }
        }

        [RegisterConverter] public class EnumConverter : IConverter<ConvertedEnum, MissingSurrogate>
        {
            public ConvertedEnum ConvertFromSurrogate(in MissingSurrogate value) => default;
            public MissingSurrogate ConvertToSurrogate(in ConvertedEnum value) => default;
        }

        [RegisterSerializer] public class CodecEnumCodec : Codec<CodecEnum> { }

        [RegisterSerializer] public class ValueSerializerEnumSerializer :
            Orleans.Serialization.Serializers.IValueSerializer<ValueSerializerEnum>
        {
            public void Serialize<TBufferWriter>(ref Orleans.Serialization.Buffers.Writer<TBufferWriter> writer,
                scoped ref ValueSerializerEnum value) where TBufferWriter : System.Buffers.IBufferWriter<byte> { }
            public void Deserialize<TInput>(ref Orleans.Serialization.Buffers.Reader<TInput> reader,
                scoped ref ValueSerializerEnum value) { }
        }

        public interface IContract : IGrain
        {
            Task Send(EnumFields fields);
        }
        """);

    [Fact]
    public async Task ClosedConverter_TakesPrecedenceOverOpenConverter()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Request<T> { }
            [GenerateSerializer] public struct ValidSurrogate<T> { [Id(0)] public int Value; }
            public struct MissingSurrogate { }
            [RegisterConverter] public class OpenConverter<T> : IConverter<Request<T>, ValidSurrogate<T>>
            {
                public Request<T> ConvertFromSurrogate(in ValidSurrogate<T> value) => new Request<T>();
                public ValidSurrogate<T> ConvertToSurrogate(in Request<T> value) => default;
            }
            [RegisterConverter] public class ClosedConverter : IConverter<Request<int>, MissingSurrogate>
            {
                public Request<int> ConvertFromSurrogate(in MissingSurrogate value) => new Request<int>();
                public MissingSurrogate ConvertToSurrogate(in Request<int> value) => default;
            }
            public interface IContract : IGrain { Task Send(Request<int> request); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GrainOfState_IsCheckedWithoutAnnotatingTheGrain()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class MissingState { }
            public class Implementation : Grain<MissingState> { }
            """);
        Assert.Equal(GrainContractSerializationAnalyzer.StateRuleId, Assert.Single(diagnostics).Id);
    }

    [Fact]
    public async Task InjectedPersistentState_IsCheckedOnce()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class MissingState { }
            public class Implementation : Grain
            {
                private readonly Orleans.Runtime.IPersistentState<MissingState> _state;
                public Implementation(Orleans.Runtime.IPersistentState<MissingState> state) { _state = state; }
            }
            """);
        Assert.Equal(GrainContractSerializationAnalyzer.StateRuleId, Assert.Single(diagnostics).Id);
    }

    [Fact]
    public Task GeneratedState_IsAccepted() => AssertNoDiagnostics("""
        [GenerateSerializer] public class State { [Id(0)] public int Count { get; set; } }
        public class Implementation : Grain<State> { }
        """);

    [Fact]
    public async Task Rules_AreDisabledByDefault_AndCanBeEnabledIndependently()
    {
        var project = CreateAnalyzerTestProject("""
            using Orleans;
            using System.Threading.Tasks;
            public class Missing { }
            public interface IContract : IGrain { Task Send(Missing request); }
            public class Implementation : Grain<Missing> { }
            """);
        var compilation = (await project.GetCompilationAsync(TestContext.Current.CancellationToken))!;
        Assert.NotNull(compilation.GetTypeByMetadataName("Orleans.IGrain"));
        Assert.NotNull(compilation.GetTypeByMetadataName("Orleans.GenerateSerializerAttribute"));
        var analyzer = new GrainContractSerializationAnalyzer();
        Assert.All(analyzer.SupportedDiagnostics, descriptor => Assert.False(descriptor.IsEnabledByDefault));
        Assert.All(analyzer.SupportedDiagnostics, descriptor => Assert.Equal(DiagnosticSeverity.Warning, descriptor.DefaultSeverity));
        Assert.Empty(await RunAnalyzerAsync(compilation, analyzer, TestContext.Current.CancellationToken));
        foreach (var rule in analyzer.SupportedDiagnostics)
        {
            var enabled = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(
                new Dictionary<string, ReportDiagnostic> { [rule.Id] = ReportDiagnostic.Warn }));
            var diagnostic = Assert.Single(await RunAnalyzerAsync(enabled, analyzer, TestContext.Current.CancellationToken));
            Assert.Equal(rule.Id, diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Warning, diagnostic.Severity);
        }
    }

    [Fact]
    public async Task ReferencedContract_IsCheckedAtGrainImplementation()
    {
        var reference = await CompileReference("""
            using Orleans;
            using System.Threading.Tasks;
            public class ExternalMissing { }
            public interface IExternal : IGrain { Task<ExternalMissing> Read(); }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public class Implementation : Orleans.Grain, IExternal
            {
                public System.Threading.Tasks.Task<ExternalMissing> Read() => null;
            }
            """, reference);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Contains("'ExternalMissing'", diagnostic.GetMessage());
        Assert.True(diagnostic.Location.IsInSource);
    }

    [Fact]
    public async Task CompilationReference_NonGenericAndGenericContracts_ReportOnConsumerCompilation()
    {
        var referencedCompilation = (await CreateAnalyzerTestProject("""
            using Orleans;
            using System.Threading.Tasks;
            public class ExternalMissing { }
            public interface IExternal : IGrain { Task<ExternalMissing> Read(ExternalMissing request); }
            public interface IExternalGeneric<T> : IGrain { Task<T> Echo(T request); }
            public abstract class ExternalStatefulBase : Grain
            {
                protected Orleans.Runtime.IPersistentState<ExternalMissing> _state;
            }
            """).GetCompilationAsync(TestContext.Current.CancellationToken))!.WithAssemblyName("ExternalContracts");
        Assert.Empty(referencedCompilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var consumerCompilation = (await CreateAnalyzerTestProject("""
            using Orleans;
            using System.Threading.Tasks;
            public class ConsumerMissing { }
            public interface ILocalDerived : IExternal { }
            public class NonGenericImplementation : Grain, IExternal
            {
                public Task<ExternalMissing> Read(ExternalMissing request) => null;
            }
            public class GenericImplementation : Grain, IExternalGeneric<ConsumerMissing>
            {
                public Task<ConsumerMissing> Echo(ConsumerMissing request) => null;
            }
            public class DerivedStatefulImplementation : ExternalStatefulBase { }
            """).AddMetadataReference(referencedCompilation.ToMetadataReference()).GetCompilationAsync(TestContext.Current.CancellationToken))!;
        Assert.Empty(consumerCompilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));

        var options = consumerCompilation.Options.WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            [GrainContractSerializationAnalyzer.ContractRuleId] = ReportDiagnostic.Warn,
            [GrainContractSerializationAnalyzer.StateRuleId] = ReportDiagnostic.Warn,
        });
        var diagnostics = await RunAnalyzerAsync(consumerCompilation.WithOptions(options),
            new GrainContractSerializationAnalyzer(), TestContext.Current.CancellationToken);

        Assert.All(diagnostics, diagnostic =>
        {
            Assert.True(diagnostic.Location.IsInSource);
            Assert.True(consumerCompilation.ContainsSyntaxTree(diagnostic.Location.SourceTree));
        });
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Id == GrainContractSerializationAnalyzer.ContractRuleId
            && diagnostic.GetMessage().Contains("'ExternalMissing'", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Id == GrainContractSerializationAnalyzer.ContractRuleId
            && diagnostic.GetMessage().Contains("'ConsumerMissing'", StringComparison.Ordinal));
        Assert.Contains(diagnostics, diagnostic =>
            diagnostic.Id == GrainContractSerializationAnalyzer.StateRuleId
            && diagnostic.GetMessage().Contains("'ExternalMissing'", StringComparison.Ordinal));
        // 2 on ILocalDerived + 2 on NonGenericImplementation + 2 on GenericImplementation + 1 state on DerivedStatefulImplementation
        Assert.Equal(7, diagnostics.Length);
    }

    [Fact]
    public async Task ReferencedModelsAndCodecs_AreRecognized()
    {
        var reference = await CompileReference("""
            using Orleans;
            [GenerateSerializer] public class ExternalGenerated { [Id(0)] public int Value { get; set; } }
            """ + CodecSource + """
            public class ExternalCustom { }
            [RegisterSerializer] public class ExternalCodec : Codec<ExternalCustom> { }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain
            {
                System.Threading.Tasks.Task Send(ExternalGenerated generated, ExternalCustom custom);
            }
            """, reference);
        Assert.Contains("non-public members are unavailable", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task SourceGenericContract_IsCheckedAtClosedGrainImplementation()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public interface IContract<T> : IGrain { Task Send(T request); }
            public class Implementation : Grain, IContract<Missing>
            {
                public Task Send(Missing request) => Task.CompletedTask;
            }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GeneratedCodec_DoesNotHideMissingNestedModel()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing { }
            [GenerateSerializer] public class Request { [Id(0)] public Missing Value { get; set; } }
            [RegisterSerializer] public class GeneratedRequestCodec : Codec<Request> { }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ReferencedPositionalRecord_ExposesMissingNestedModel()
    {
        var reference = await CompileReference("""
            using Orleans;
            public class Missing { }
            [GenerateSerializer] public record Request(Missing Value);
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }
            """, reference);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConstructorSelectedClassMembers_AreCheckedInSourceAndMetadata(bool referenced)
    {
        const string model = """
            using Orleans;
            public class Missing { }
            [GenerateSerializer(IncludePrimaryConstructorParameters = true)] public class Request
            {
                [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
                public Request(Missing value) { Value = value; }
                public Missing Value { get; set; }
            }
            """;
        const string contract = "public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }";
        var diagnostics = referenced
            ? await AnalyzeWithReference(contract, await CompileReference(model))
            : (await GetDiagnosticsFullSourceAsync(model + contract)).ToImmutableArray();
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Fact]
    public Task DisabledConstructorSelection_DoesNotSerializeMatchingProperties() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(IncludePrimaryConstructorParameters = false)] public class Request
        {
            [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
            public Request(Local value) { Value = value; }
            public Local Value { get; set; }
            [Id(0)] public int Number { get; set; }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task SecondaryRecordConstructor_DoesNotSelectAdditionalProperties() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer] public record Request(int Number)
        {
            public Request(Local Local) : this(0) { this.Local = Local; }
            public Local Local { get; set; }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task ConstructorParameterId_DisablesImplicitPropertySelection() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(IncludePrimaryConstructorParameters = true, GenerateFieldIds = GenerateFieldIds.PublicProperties)]
        public class Request
        {
            [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
            public Request([Id(0)] int number) { Number = number; }
            public int Number { get; set; }
            public Local Unselected { get; set; }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public Task ExplicitIds_DisableImplicitPropertySelection() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)] public class Request
        {
            [Id(0)] public int Value { get; set; }
            public Local Unselected { get; set; }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public async Task ExcludedMemberId_DoesNotDisableImplicitPropertySelection()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)] public class Request
            {
                [NonSerialized, Id(0)] public int Ignored;
                public Missing Value { get; set; }
            }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Theory]
    [InlineData("private Missing Value { get; set; }")]
    [InlineData("private Missing Value { get; }")]
    public async Task ImplicitMemberSelection_FollowsTheGeneratorForPrivateProperties(string member)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync($$"""
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Request { {{member}} }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ImplicitMemberSelection_SkipsReadOnlyComputedProperties() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
        public class Request
        {
            public int Value { get; set; }
            public Local Computed => null;
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public async Task ReferencedImplicitReadOnlyProperty_IsChecked()
    {
        var reference = await CompileReference("""
            using Orleans;
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Request { public Missing Value { get; } }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }
            """, reference);
        Assert.Contains(diagnostics, diagnostic => diagnostic.GetMessage().Contains("'Missing'", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ImplicitMemberSelection_FollowsConventionalBackingFields()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Request { private Missing _value; public Missing Value => _value; }
            public interface IContract : IGrain { Task Send(Request request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task MultiDimensionalArray_ChecksDimensionsIntArrayCodec()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public struct MissingSurrogate { }
            [RegisterConverter] public class IntArrayConverter : IConverter<int[], MissingSurrogate>
            {
                public int[] ConvertFromSurrogate(in MissingSurrogate value) => [];
                public MissingSurrogate ConvertToSurrogate(in int[] value) => default;
            }
            public interface IContract : IGrain { Task<int[,]> Read(); }
            """);
        Assert.Contains("'MissingSurrogate'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ImplicitFieldIds_WithPrimaryConstructor_SkipComputedProperties() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties, IncludePrimaryConstructorParameters = true)]
        public class Request
        {
            [Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructor]
            public Request(Local computed, int value) { Value = value; }
            public Local Computed => null;
            public int Value { get; set; }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    [Fact]
    public async Task ImplicitFieldIds_ClosedGeneric_MatchesBackingFieldOnOriginalDefinition()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Box<T>
            {
                private Missing _value;
                public T Value { get; }
            }
            public interface IContract : IGrain { Task Send(Box<Missing> request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task ReferencedImplicitReadOnlyProperty_WithNonSerializedBackingField_IsSkippedUnderAllMetadata()
    {
        var reference = await CompileReference("""
            using System;
            using Orleans;
            public class Local { }
            [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
            public class Request
            {
                [field: NonSerialized]
                public Local Excluded { get; }
                public int Value { get; set; }
            }
            """);
        var diagnostics = await AnalyzeWithReference("""
            public interface IContract : Orleans.IGrain { System.Threading.Tasks.Task Send(Request request); }
            """, reference, MetadataImportOptions.All);
        Assert.Empty(diagnostics);
    }

    [Fact]
    public Task ImplicitMemberSelection_SkipsInitOnlyComputedPropertiesWithoutBackingFields() => AssertNoDiagnostics("""
        public class Local { }
        [GenerateSerializer(GenerateFieldIds = GenerateFieldIds.PublicProperties)]
        public class Request
        {
            public int Value { get; set; }
            public Local Computed { get => null; init { } }
        }
        public interface IContract : IGrain { Task Send(Request request); }
        """);

    private static async Task<PortableExecutableReference> CompileReference(string source)
    {
        var compilation = (await CreateAnalyzerTestProject(source).GetCompilationAsync(TestContext.Current.CancellationToken))!.WithAssemblyName("ExternalModels");
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static async Task<PortableExecutableReference> CompilePreviewReference(string source)
    {
        var project = CreateAnalyzerTestProject(source).WithParseOptions(new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = (await project.GetCompilationAsync(TestContext.Current.CancellationToken))!.WithAssemblyName("ExternalModels");
        using var stream = new MemoryStream();
        var result = compilation.Emit(stream, cancellationToken: TestContext.Current.CancellationToken);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzePreviewSourceAsync(string source)
    {
        var fullSource = "using System;\nusing System.Threading.Tasks;\nusing Orleans;\n" + source;
        var project = CreateAnalyzerTestProject(fullSource).WithParseOptions(new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = (await project.GetCompilationAsync(TestContext.Current.CancellationToken))!;
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(
            new Dictionary<string, ReportDiagnostic>
            {
                [GrainContractSerializationAnalyzer.ContractRuleId] = ReportDiagnostic.Warn,
                [GrainContractSerializationAnalyzer.StateRuleId] = ReportDiagnostic.Warn,
            }));
        return await RunAnalyzerAsync(compilation, new GrainContractSerializationAnalyzer(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task PartialContract_IsAnalyzedOnce()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public partial interface IContract : IGrain { Task Send(Missing request); }
            public partial interface IContract { Task Ping(); }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public async Task ObserverContract_IsChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public interface IObserver : IGrainObserver { void Notify(Missing value); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task CodecWithoutRegistration_DoesNotDeclareSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing { }
            public class UnregisteredCodec : Codec<Missing> { }
            public interface IContract : IGrain { Task Send(Missing request); }
            """);
        Assert.Single(diagnostics);
    }

    [Fact]
    public async Task UnboundCodecParameter_DoesNotDeclareSupport()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(CodecSource + """
            public class Missing<T> { }
            [RegisterSerializer] public class IncompleteCodec<T, TOther> : Codec<Missing<T>> { }
            public interface IContract : IGrain { Task Send(Missing<int> request); }
            """);
        Assert.Contains("'Missing<int>'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public Task ArrayPatternCodec_MatchesItsClosedType() => AssertNoDiagnostics(CodecSource + """
        public class Request<T> { }
        [RegisterSerializer] public class ArrayCodec<T> : Codec<Request<T[]>> { }
        public interface IContract : IGrain { Task Send(Request<int[]> request); }
        """);

    [Fact]
    public async Task GenericSurrogate_SubstitutesArrayArguments()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public class Request<T> { }
            [GenerateSerializer] public struct Surrogate<T> { [Id(0)] public T Value; }
            [RegisterConverter] public class Converter<T> : IConverter<Request<T>, Surrogate<T[]>>
            {
                public Request<T> ConvertFromSurrogate(in Surrogate<T[]> value) => new Request<T>();
                public Surrogate<T[]> ConvertToSurrogate(in Request<T> value) => new Surrogate<T[]>();
            }
            public interface IContract : IGrain { Task Send(Request<Missing> request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task GenericGrainBase_SubstitutesState()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class MissingState { }
            public abstract class Base<T> : Grain<T> where T : new() { }
            public class Implementation : Base<MissingState> { }
            """);
        Assert.Contains("'MissingState'", Assert.Single(diagnostics).GetMessage());
    }

    [Fact]
    public async Task NestedStateGraph_IsChecked()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            [GenerateSerializer] public class State { [Id(0)] public Missing Value { get; set; } }
            public class Implementation : Grain<State> { }
            """);
        var diagnostic = Assert.Single(diagnostics);
        Assert.Equal(GrainContractSerializationAnalyzer.StateRuleId, diagnostic.Id);
        Assert.Contains("'Missing'", diagnostic.GetMessage());
    }

    [Fact]
    public async Task CompilationWithoutOrleans_IsIgnored()
    {
        var compilation = CSharpCompilation.Create("NoOrleans", [CSharpSyntaxTree.ParseText("public class Local { }", cancellationToken: TestContext.Current.CancellationToken)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)], new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.Empty(await RunAnalyzerAsync(compilation, new GrainContractSerializationAnalyzer(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task NestedGenericSurrogate_SubstitutesDeclaringTypeArguments()
    {
        var (diagnostics, _) = await GetDiagnosticsAsync("""
            public class Missing { }
            public class Request<T> { }
            public class Outer<T>
            {
                [GenerateSerializer] public struct Surrogate { [Id(0)] public T Value; }
            }
            [RegisterConverter] public class Converter<T> : IConverter<Request<T>, Outer<T>.Surrogate>
            {
                public Request<T> ConvertFromSurrogate(in Outer<T>.Surrogate value) => new Request<T>();
                public Outer<T>.Surrogate ConvertToSurrogate(in Request<T> value) => new Outer<T>.Surrogate();
            }
            public interface IContract : IGrain { Task Send(Request<Missing> request); }
            """);
        Assert.Contains("'Missing'", Assert.Single(diagnostics).GetMessage());
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeWithReference(string source, MetadataReference reference,
        MetadataImportOptions metadataImportOptions = MetadataImportOptions.Public)
    {
        var compilation = (await CreateAnalyzerTestProject(source).AddMetadataReference(reference).GetCompilationAsync(TestContext.Current.CancellationToken))!;
        compilation = compilation.WithOptions(((CSharpCompilationOptions)compilation.Options)
            .WithMetadataImportOptions(metadataImportOptions));
        Assert.Empty(compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var options = compilation.Options.WithSpecificDiagnosticOptions(new Dictionary<string, ReportDiagnostic>
        {
            [GrainContractSerializationAnalyzer.ContractRuleId] = ReportDiagnostic.Warn,
            [GrainContractSerializationAnalyzer.StateRuleId] = ReportDiagnostic.Warn,
        });
        return await RunAnalyzerAsync(compilation.WithOptions(options), new GrainContractSerializationAnalyzer(), TestContext.Current.CancellationToken);
    }

    private static async Task<ImmutableArray<Diagnostic>> AnalyzeBoundedGraph(string source)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        var compilation = (await CreateAnalyzerTestProject(source).GetCompilationAsync(timeout.Token))!;
        Assert.Empty(compilation.GetDiagnostics(timeout.Token).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        compilation = compilation.WithOptions(compilation.Options.WithSpecificDiagnosticOptions(
            new Dictionary<string, ReportDiagnostic> { [GrainContractSerializationAnalyzer.ContractRuleId] = ReportDiagnostic.Warn }));
        return await RunAnalyzerAsync(compilation, new GrainContractSerializationAnalyzer(), timeout.Token);
    }

    [Fact]
    public void UnusedGenericArgument_OrleansRoundTripSucceeds()
    {
        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        var payload = serializer.SerializeToArray(new Envelope<LocalOnly> { Number = 17 });
        var result = serializer.Deserialize<Envelope<LocalOnly>>(payload);
        Assert.NotNull(result);
        Assert.Equal(17, result.Number);
    }

    [Fact]
    public void JsonStorageDoesNotProvideTheCodecUsedForStateMigration()
    {
        var json = new SystemTextJsonGrainStorageSerializer(Options.Create(new SystemTextJsonGrainStorageSerializerOptions()));
        var state = new JsonOnlyState { Number = 19 };
        Assert.Equal(19, json.Deserialize<JsonOnlyState>(json.Serialize(state))!.Number);

        using var services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();
        // StateStorageBridge dehydrates this wrapper through MigrationContext, independently of the storage serializer.
        Assert.Throws<CodecNotFoundException>(() => serializer.SerializeToArray(new Orleans.GrainState<JsonOnlyState>(state)));
        var payload = serializer.SerializeToArray(new Orleans.GrainState<MigratableState>(new() { Number = 23 }));
        var migrated = serializer.Deserialize<Orleans.GrainState<MigratableState>>(payload);
        Assert.NotNull(migrated);
        Assert.NotNull(migrated.State);
        Assert.Equal(23, migrated.State.Number);
    }

    [Fact]
    public void GeneratedArrayMember_RuntimeSerializationStillRequiresElementCodec()
    {
        using var services = new ServiceCollection()
            .AddSerializer(builder => builder.Services.Configure<Orleans.Serialization.Configuration.TypeManifestOptions>(
                options => options.FieldCodecs.Add(typeof(LocalOnlyArrayCodec))))
            .BuildServiceProvider();
        var serializer = services.GetRequiredService<Serializer>();

        // Top-level IFieldCodec<LocalOnly[]> uses the registered custom array codec...
        var directPayload = serializer.SerializeToArray(Array.Empty<LocalOnly>());
        Assert.Empty(serializer.Deserialize<LocalOnly[]>(directPayload)!);

        // ...while a generated model with a concrete LocalOnly[] member resolves ArrayCodec<LocalOnly>, which requires IFieldCodec<LocalOnly>.
        Assert.Throws<CodecNotFoundException>(() => serializer.SerializeToArray(new ArrayMemberHolder { Values = [] }));
    }

    public class LocalOnly { }
    public class JsonOnlyState { public int Number { get; set; } }
    [GenerateSerializer] public class Envelope<T> { [Id(0)] public int Number { get; set; } }
    [GenerateSerializer] public class MigratableState { [Id(0)] public int Number { get; set; } }
    [GenerateSerializer] public class ArrayMemberHolder { [Id(0)] public LocalOnly[]? Values { get; set; } }

    public sealed class LocalOnlyArrayCodec : Orleans.Serialization.Codecs.IFieldCodec<LocalOnly[]>
    {
        public LocalOnly[] ReadValue<TInput>(ref Orleans.Serialization.Buffers.Reader<TInput> reader,
            Orleans.Serialization.WireProtocol.Field field)
        {
            Orleans.Serialization.Codecs.ReferenceCodec.MarkValueField(reader.Session);
            reader.ReadVarUInt32();
            return [];
        }

        public void WriteField<TBufferWriter>(ref Orleans.Serialization.Buffers.Writer<TBufferWriter> writer,
            uint fieldIdDelta, Type? expectedType, LocalOnly[]? value) where TBufferWriter : System.Buffers.IBufferWriter<byte>
        {
            Orleans.Serialization.Codecs.ReferenceCodec.MarkValueField(writer.Session);
            writer.WriteFieldHeader(fieldIdDelta, expectedType, typeof(LocalOnly[]), Orleans.Serialization.WireProtocol.WireType.VarInt);
            writer.WriteVarUInt32((uint)(value?.Length ?? 0));
        }
    }

    private static async Task<ImmutableArray<Diagnostic>> RunAnalyzerAsync(Compilation compilation, DiagnosticAnalyzer analyzer,
        CancellationToken cancellationToken)
    {
        compilation = compilation.WithOptions(new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            .WithMetadataImportOptions(((CSharpCompilationOptions)compilation.Options).MetadataImportOptions)
            .WithSpecificDiagnosticOptions(compilation.Options.SpecificDiagnosticOptions));
        var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
        var options = new CompilationWithAnalyzersOptions(new AnalyzerOptions([]), (exception, _, _) => failures.Enqueue(exception), true, false);
        var diagnostics = await compilation.WithAnalyzers([analyzer], options).GetAnalyzerDiagnosticsAsync(cancellationToken);
        Assert.Empty(failures);
        return diagnostics;
    }

    private const string CodecSource = """
        public abstract class Codec<T> : Orleans.Serialization.Codecs.IFieldCodec<T>
        {
            public T ReadValue<TInput>(ref Orleans.Serialization.Buffers.Reader<TInput> reader,
                Orleans.Serialization.WireProtocol.Field field) => throw new System.NotImplementedException();
            public void WriteField<TBufferWriter>(ref Orleans.Serialization.Buffers.Writer<TBufferWriter> writer,
                uint fieldIdDelta, System.Type expectedType, T value) where TBufferWriter : System.Buffers.IBufferWriter<byte>
                => throw new System.NotImplementedException();
        }

        """;

    private const string TaggedTypeFeaturePolyfills = """
        namespace System.Runtime.CompilerServices
        {
            [System.AttributeUsage(System.AttributeTargets.Class, Inherited = false)]
            internal sealed class IsClosedTypeAttribute : System.Attribute
            {
                public System.Type[]? DerivedTypes { get; set; }
            }

            [System.AttributeUsage(System.AttributeTargets.Class | System.AttributeTargets.Struct, Inherited = false)]
            internal sealed class UnionAttribute : System.Attribute { }

            internal interface IUnion { object? Value { get; } }
        }

        """;

    private static string GetSerializerSource(bool valueType, bool registered) => $$"""
        public {{(valueType ? "struct" : "class")}} Request<T> { }
        {{(registered ? "[Orleans.RegisterSerializer]" : "")}}
        public class RequestSerializer<T> : Orleans.Serialization.Serializers.{{(valueType ? "IValueSerializer" : "IBaseCodec")}}<Request<T>>
        {
            public void Serialize<TBufferWriter>(ref Orleans.Serialization.Buffers.Writer<TBufferWriter> writer,
                {{(valueType ? "scoped ref " : "")}}Request<T> value) where TBufferWriter : System.Buffers.IBufferWriter<byte>
                => throw new System.NotImplementedException();
            public void Deserialize<TInput>(ref Orleans.Serialization.Buffers.Reader<TInput> reader,
                {{(valueType ? "scoped ref " : "")}}Request<T> value) => throw new System.NotImplementedException();
        }

        """;
}
