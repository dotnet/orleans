using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Orleans.CodeGenerator;
using Orleans.Serialization.ContextSmoke;
using Xunit;

namespace Orleans.CodeGenerator.Tests;

[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("CodeGen")]
public sealed class SerializerContextTests(ITestOutputHelper output)
{
    [Fact] public void NestedCollectionsRoundTripAndCopy() => ContextContracts.NestedCollectionsRoundTripAndCopy();
    [Fact] public void NonSealedModelBaseServicesAliasCanonicalInstances() => ContextContracts.NonSealedModelBaseServicesAliasCanonicalInstances();
    [Fact] public void GeneratedFactoriesComposeWithMetadataAndReflection() => ContextContracts.GeneratedFactoriesComposeWithMetadataAndReflection();
    [Fact] public void GeneratedModelsTraverseDependencies() => ContextContracts.GeneratedModelsTraverseDependencies();
    [Fact] public void CanonicalValueSerializerUsesGeneratedCodec() => ContextContracts.CanonicalValueSerializerUsesGeneratedCodec();
    [Fact] public void GenericArraysRoundTripAndCopy() => ContextContracts.GenericArraysRoundTripAndCopy();
    [Fact] public void GenericArrayCyclesPreserveIdentity() => ContextContracts.GenericArrayCyclesPreserveIdentity();
    [Fact] public void CollectionDependenciesHonorSelectedCustomRegistrations() => ContextContracts.CollectionDependenciesHonorSelectedCustomRegistrations();
    [Fact] public void NullableRootCyclesPreserveCopyIdentity() => ContextContracts.NullableRootCyclesPreserveCopyIdentity();
    [Fact] public void NullableRootFailureRollsBackAndRetriesCanonically() => ContextContracts.NullableRootFailureRollsBackAndRetriesCanonically();
    [Fact] public void ReferencedGeneratedModelsTraverseDependencies() => ContextContracts.ReferencedGeneratedModelsTraverseDependencies();
    [Fact] public void NullableArrayAndEnumRoundTrip() => ContextContracts.NullableArrayAndEnumRoundTrip();
    [Fact] public void RecursiveModelsPreserveIdentity() => ContextContracts.RecursiveModelsPreserveIdentity();
    [Fact] public void MutualRecursionPreservesIdentity() => ContextContracts.MutualRecursionPreservesIdentity();
    [Fact] public void CollectionRecursionPreservesIdentity() => ContextContracts.CollectionRecursionPreservesIdentity();
    [Fact] public void DuplicateContextsAndConcurrentResolution() => ContextContracts.DuplicateContextsAndConcurrentResolution();
    [Fact] public void MissingTypesAndCustomComparersFailClearly() => ContextContracts.MissingTypesAndCustomComparersFailClearly();
    [Fact] public void ModelAliasesAndTypeIdsRoundTrip() => ContextContracts.ModelAliasesAndTypeIdsRoundTrip();
    [Fact] public void ExplicitContextsPreserveWireFormat() => ContextContracts.ExplicitContextsPreserveWireFormat();
    [Fact] public void ContextAndAutomaticMetadataRegistrationAreIdempotent() => ContextContracts.ContextAndAutomaticMetadataRegistrationAreIdempotent();

    [Fact]
    public void AliasTreeDistinguishesPreservingTraversalAndExplicitReset()
    {
        var tree = Orleans.Serialization.TypeSystem.CompoundTypeAliasTree.Create();
        var prefix = tree.Add("shared", typeof(int));
        Assert.Same(prefix, tree.GetOrAdd("shared"));
        Assert.Equal(typeof(int), prefix.Value);
        tree.GetOrAdd("shared").Add("child", typeof(string));
        Assert.Equal(typeof(int), prefix.Value);
        tree.Add("shared");
        Assert.Null(prefix.Value);
        tree.Add("shared", typeof(long));
        Assert.Equal(typeof(long), tree.GetOrAdd("shared").Value);
    }

    [Theory]
    [InlineData("System.IO.Stream", "GenerateSerializerAttribute")]
    [InlineData("System.Collections.Generic.HashSet<int>", "GenerateSerializerAttribute")]
    [InlineData("int[,]", "single-dimensional")]
    public void UnsupportedRootsProduceGeneratorErrors(string root, string reason)
    {
        var (_, result) = Generate($$"""
            [Orleans.GeneratedContextType<{{root}}>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("System.Collections.Generic.IEnumerable<int>")]
    [InlineData("System.Collections.Generic.IReadOnlyCollection<int>")]
    [InlineData("System.Collections.Generic.IReadOnlyList<int>")]
    [InlineData("System.Collections.Generic.ICollection<int>")]
    [InlineData("System.Collections.Generic.IList<int>")]
    [InlineData("System.Collections.Generic.ISet<int>")]
    [InlineData("System.Collections.Generic.IReadOnlySet<int>")]
    [InlineData("System.Collections.Generic.IDictionary<string, int>")]
    [InlineData("System.Collections.Generic.IReadOnlyDictionary<string, int>")]
    public void InterfaceCollectionRootsAndMembersReportSupportedBoundary(string interfaceType)
    {
        foreach (var root in new[] { interfaceType, "Payload" })
        {
            var (_, result) = Generate($$"""
                [Orleans.GenerateSerializer]
                public sealed class Payload { [Orleans.Id(0)] public {{interfaceType}} Values { get; set; } }
                [Orleans.GeneratedContextType<{{root}}>]
                {{(root == "Payload" ? $"[Orleans.GeneratedContextType<{interfaceType}>]" : "")}}
                public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
                """);
            var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Id == "ORLEANS0115");
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Contains(interfaceType, diagnostic.GetMessage(), StringComparison.Ordinal);
            Assert.Contains("List<T>, Dictionary<TKey, TValue>, Nullable<T>, or T[]", diagnostic.GetMessage(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("System.Collections.Generic.List<>", "DemoContext", "CS7003")]
    [InlineData("T", "DemoContext<T>", "CS8968")]
    [InlineData("System.Collections.Generic.List<T>", "DemoContext<T>", "CS8968")]
    [InlineData("MissingType", "DemoContext", "CS0246")]
    public void InvalidAttributeArgumentsProduceCompilerErrorsBeforeGeneration(string root, string declaration, string diagnosticId)
    {
        var compilation = CreateCompilation($$"""
            [Orleans.GeneratedContextType<{{root}}>]
            public partial class {{declaration}} : Orleans.Serialization.GeneratedContext { }
            """);
        var errors = compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        output.WriteLine(string.Join(Environment.NewLine, errors.Select(static diagnostic => diagnostic.ToString())));
        Assert.Contains(errors, diagnostic => diagnostic.Id == diagnosticId);

        var (generated, result) = Generate(compilation);
        Assert.Null(Assert.Single(result.Results).Exception);
        Assert.DoesNotContain(result.Diagnostics, static diagnostic => diagnostic.Id == "CS8785");
        Assert.DoesNotContain(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal));
        Assert.Contains(generated.GetDiagnostics(TestContext.Current.CancellationToken),
            diagnostic => diagnostic.Id == diagnosticId && diagnostic.Severity == DiagnosticSeverity.Error);
    }

    [Fact]
    public void GenericAttributeExposesOnlyParameterlessConstruction()
    {
        var attribute = typeof(GeneratedContextTypeAttribute<int>);
        Assert.Empty(Assert.Single(attribute.GetConstructors()).GetParameters());
        Assert.Null(attribute.GetProperty("Type"));
        Assert.Null(attribute.Assembly.GetType("Orleans.GeneratedContextTypeAttribute"));
    }

    [Fact]
    public void GenericAttributesAcceptClosedRootKindsWithCSharp11()
    {
        var (compilation, result) = Generate(CreateCompilation("""
            [Orleans.GenerateSerializer] public struct Value { [Orleans.Id(0)] public int Number; }
            [Orleans.GenerateSerializer] public enum Flavor { First, Second }
            [Orleans.GeneratedContextType<int>]
            [Orleans.GeneratedContextType<int?>]
            [Orleans.GeneratedContextType<int[]>]
            [Orleans.GeneratedContextType<Value>]
            [Orleans.GeneratedContextType<Flavor>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """, LanguageVersion.CSharp11));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var source = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        foreach (var root in new[] { "int", "int?", "int[]", "global::Value", "global::Flavor" })
            Assert.Contains($"AddSerializer<{root}>", source, StringComparison.Ordinal);
    }

    [Fact]
    public void SameContextNamesInDifferentNamespacesKeepDistinctGraphs()
    {
        var (compilation, result) = Generate("""
            namespace First
            {
                [Orleans.GeneratedContextType<int>]
                public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            }
            namespace Second
            {
                [Orleans.GeneratedContextType<string>]
                public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var sources = result.Results.SelectMany(static result => result.GeneratedSources)
            .Where(static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, sources.Length);
        var first = Assert.Single(sources, static source => source.HintName.Contains("First.DemoContext", StringComparison.Ordinal));
        var second = Assert.Single(sources, static source => source.HintName.Contains("Second.DemoContext", StringComparison.Ordinal));
        Assert.Contains("AddSerializer<int>", first.SourceText.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("AddSerializer<string>", first.SourceText.ToString(), StringComparison.Ordinal);
        Assert.Contains("AddSerializer<string>", second.SourceText.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("AddSerializer<int>", second.SourceText.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public class DemoContext : Orleans.Serialization.GeneratedContext { }")]
    [InlineData("public partial class DemoContext<T> : Orleans.Serialization.GeneratedContext { }")]
    [InlineData("public partial class DemoContext { }")]
    [InlineData("file partial class DemoContext : Orleans.Serialization.GeneratedContext { }")]
    public void InvalidContextsProduceGeneratorErrors(string declaration)
    {
        var (_, result) = Generate($"[Orleans.GeneratedContextType<int>] {declaration}");
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Id == "ORLEANS0114");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    [Fact]
    public void DuplicatePartialDeclarationsGenerateOneClosedGraph()
    {
        var (compilation, result) = Generate("""
            using System.Collections.Generic;
            [Orleans.GeneratedContextType<List<Dictionary<string, int>>>]
            [Orleans.GeneratedContextType<Dictionary<string, int>>]
            [Orleans.GeneratedContextType<int?>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            [Orleans.GeneratedContextType<List<Dictionary<string, int>>>]
            [Orleans.GeneratedContextType<byte[]>]
            public partial class DemoContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var source = Assert.Single(result.Results.SelectMany(result => result.GeneratedSources),
            source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("new global::Orleans.Serialization.Codecs.ListCodec<global::System.Collections.Generic.Dictionary<string, int>>", source, StringComparison.Ordinal);
        Assert.Contains("GetService<global::Orleans.Serialization.Codecs.DictionaryCodec<string, int>>", source, StringComparison.Ordinal);
        Assert.DoesNotContain("MakeGenericType", source, StringComparison.Ordinal);
        Assert.DoesNotContain("GetService<global::Orleans.Serialization.Codecs.IFieldCodec", source, StringComparison.Ordinal);
        Assert.Equal(1, source.Split("options.AddSerializer<global::System.Collections.Generic.List<global::System.Collections.Generic.Dictionary<string, int>>>", StringSplitOptions.None).Length - 1);
        Assert.Contains("AddSerializer<int?>", source, StringComparison.Ordinal);
        Assert.Contains("AddSerializer<byte[]>", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(8, false)]
    [InlineData(2, true)]
    [InlineData(8, true)]
    public void PartialContextsConstructOneGraphWithAllRoots(int attributedDeclarations, bool separateFiles)
    {
        const string declaration = "public partial class DemoContext : Orleans.Serialization.GeneratedContext { }";
        string[] roots = ["int?", "byte[]", "System.Collections.Generic.List<int>"];
        var attributes = Enumerable.Range(0, attributedDeclarations)
            .Select(index => $"[Orleans.GeneratedContextType<{roots[index % roots.Length]}>]").ToArray();
        var partials = attributes.Select(attribute => $"{attribute} public partial class DemoContext {{ }}");
        var sources = new[] { declaration }.Concat(partials).ToArray();
        var compilation = CreateCompilation(separateFiles ? sources : [string.Join(Environment.NewLine, sources)]);
        var (generated, result) = Generate(compilation);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(generated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Single(GetContextResults(result));

        var (_, consolidated) = Generate($"{string.Join(Environment.NewLine, attributes)} {declaration}");
        Assert.Equal(GetContextSources(consolidated), GetContextSources(result));
    }

    [Theory]
    [InlineData(true, "int", "ORLEANS0114")]
    [InlineData(false, "System.IO.Stream", "ORLEANS0115")]
    public void PartialContextDiagnosticsKeepTheFirstDeclarationLocation(bool invalidContext, string root, string diagnosticId)
    {
        var compilation = CreateCompilation([
            $"public {(invalidContext ? "" : "partial")} class DemoContext : Orleans.Serialization.GeneratedContext {{ }}",
            $"[Orleans.GeneratedContextType<{root}>] public partial class DemoContext {{ }}",
            "[Orleans.GeneratedContextType<byte[]>] public partial class DemoContext { }"
        ]);
        var (_, result) = Generate(compilation);
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal(diagnosticId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        var firstDeclaration = compilation.SyntaxTrees.First().GetRoot(TestContext.Current.CancellationToken)
            .DescendantNodes().OfType<ClassDeclarationSyntax>().Single();
        Assert.Same(firstDeclaration.SyntaxTree, diagnostic.Location.SourceTree);
        Assert.Equal(firstDeclaration.Identifier.Span, diagnostic.Location.SourceSpan);
        Assert.Single(GetContextResults(result));

        var (_, consolidated) = Generate(compilation.RemoveSyntaxTrees(compilation.SyntaxTrees.Skip(1))
            .AddSyntaxTrees(CSharpSyntaxTree.ParseText(
                $"[Orleans.GeneratedContextType<{root}>][Orleans.GeneratedContextType<byte[]>] public partial class DemoContext {{ }}",
                (CSharpParseOptions)firstDeclaration.SyntaxTree.Options,
                cancellationToken: TestContext.Current.CancellationToken)));
        var expected = Assert.Single(consolidated.Diagnostics);
        Assert.Equal(expected.GetMessage(), diagnostic.GetMessage());
        Assert.Equal(GetContextSources(consolidated), GetContextSources(result));
    }

    [Fact]
    public void PartialContextEditsKeepAllRootsWhenOwnershipMoves()
    {
        var compilation = CreateCompilation([
            "public partial class DemoContext : Orleans.Serialization.GeneratedContext { }",
            "[Orleans.GeneratedContextType<int>] public partial class DemoContext { }",
            """
            using Root = Orleans.GeneratedContextTypeAttribute<string>;
            [Root] public partial class DemoContext { }
            """
        ]);
        var original = compilation;
        var driver = CreateDriver(compilation);
        AssertMatchesConsolidated("int", "string");
        var owner = compilation.SyntaxTrees.ElementAt(1);
        var other = compilation.SyntaxTrees.Last();
        var changed = CSharpSyntaxTree.ParseText(
            "[Orleans.GeneratedContextType<bool>] public partial class DemoContext { }",
            (CSharpParseOptions)other.Options,
            cancellationToken: TestContext.Current.CancellationToken);
        compilation = compilation.ReplaceSyntaxTree(other, changed);
        AssertMatchesConsolidated("int", "bool");
        var added = CSharpSyntaxTree.ParseText(
            "[Orleans.GeneratedContextType<byte[]>] public partial class DemoContext { }",
            (CSharpParseOptions)other.Options,
            cancellationToken: TestContext.Current.CancellationToken);
        compilation = compilation.AddSyntaxTrees(added);
        AssertMatchesConsolidated("int", "bool", "byte[]");
        compilation = compilation.RemoveSyntaxTrees(owner);
        AssertMatchesConsolidated("bool", "byte[]");
        compilation = original;
        AssertMatchesConsolidated("int", "string");

        void AssertMatchesConsolidated(params string[] roots)
        {
            driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _, TestContext.Current.CancellationToken);
            var result = driver.GetRunResult();
            Assert.Empty(result.Diagnostics);
            Assert.Empty(generated.GetDiagnostics(TestContext.Current.CancellationToken)
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
            Assert.Single(GetContextResults(result));
            var attributes = string.Join(Environment.NewLine, roots.Select(root => $"[Orleans.GeneratedContextType<{root}>]"));
            var (_, expected) = Generate($"{attributes} public partial class DemoContext : Orleans.Serialization.GeneratedContext {{ }}");
            Assert.Equal(GetContextSources(expected), GetContextSources(result));
        }
    }

    [Fact]
    public void PartialContextCancellationLeavesTheDriverReusable()
    {
        var compilation = CreateCompilation([
            "[Orleans.GeneratedContextType<int[]>] public partial class DemoContext : Orleans.Serialization.GeneratedContext { }",
            "[Orleans.GeneratedContextType<string>] public partial class DemoContext { }"
        ]);
        var driver = CreateDriver(compilation);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cancellation.Cancel();
        Assert.ThrowsAny<OperationCanceledException>(() => driver.RunGenerators(compilation, cancellation.Token));
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var generated, out _, TestContext.Current.CancellationToken);
        var result = driver.GetRunResult();
        Assert.Empty(result.Diagnostics);
        Assert.Empty(generated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Single(GetContextResults(result));
        var (_, expected) = Generate("""
            [Orleans.GeneratedContextType<int[]>]
            [Orleans.GeneratedContextType<string>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Equal(GetContextSources(expected), GetContextSources(result));
    }

    [Fact]
    public void PartialContextCyclesKeepTheConsolidatedRegistrationGraph()
    {
        const string models = """
            [Orleans.GenerateSerializer]
            public sealed class Node
            {
                [Orleans.Id(0)] public Node Next { get; set; }
                [Orleans.Id(1)] public Branch[] Children { get; set; }
            }
            [Orleans.GenerateSerializer]
            public sealed class Branch
            {
                [Orleans.Id(0)] public Node Parent { get; set; }
            }
            """;
        const string first = """
            [Orleans.GeneratedContextType<Node>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """;
        const string second = """
            [Orleans.GeneratedContextType<Branch[]>]
            public partial class DemoContext { }
            """;
        var (generated, result) = Generate(CreateCompilation([models, first, second]));
        Assert.Empty(result.Diagnostics);
        Assert.Empty(generated.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.Single(GetContextResults(result));
        var (_, expected) = Generate($"""
            {models}
            [Orleans.GeneratedContextType<Branch[]>]
            {first}
            """);
        Assert.Equal(GetContextSources(expected), GetContextSources(result));
        var implementation = Assert.Single(GetContextSources(result),
            static source => source.Key.Contains(".context.", StringComparison.Ordinal)).Value;
        Assert.Contains("CreateCodecHolder<global::Branch>(provider)", implementation, StringComparison.Ordinal);
        Assert.Contains("CreateCopierHolder<global::Branch>(provider)", implementation, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PartialContextsPreserveTheClosedTypeGraphLimit(bool exceedsLimit)
    {
        var models = string.Join(Environment.NewLine, Enumerable.Range(0, 9)
            .Select(static index => $"[Orleans.GenerateSerializer] public sealed class Payload{index} {{ }}"));
        // Eight disjoint chains of 127 arrays plus their element types contribute exactly 1024 registrations and metadata types.
        var arrays = string.Concat(Enumerable.Repeat("[]", 127));
        var roots = Enumerable.Range(0, 8).Select(index => $"Payload{index}{arrays}").ToList();
        if (exceedsLimit) roots.Add("Payload8");
        var attributes = roots.Select(static root => $"[Orleans.GeneratedContextType<{root}>]").ToArray();
        var (_, result) = Generate(CreateCompilation([
            models,
            $"{string.Join(Environment.NewLine, attributes.Take(4))} public partial class DemoContext : Orleans.Serialization.GeneratedContext {{ }}",
            $"{string.Join(Environment.NewLine, attributes.Skip(4))} public partial class DemoContext {{ }}"
        ]));
        Assert.Single(GetContextResults(result));
        if (exceedsLimit)
        {
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("ORLEANS0115", diagnostic.Id);
            Assert.Contains("dependency graph exceeds 1024 closed types", diagnostic.GetMessage(), StringComparison.Ordinal);
            Assert.DoesNotContain(GetContextSources(result),
                static source => source.Key.Contains(".context.", StringComparison.Ordinal));
        }
        else
        {
            Assert.Empty(result.Diagnostics);
            var implementation = Assert.Single(GetContextSources(result),
                static source => source.Key.Contains(".context.", StringComparison.Ordinal)).Value;
            var registrations = SyntaxFactory.ParseCompilationUnit(implementation)
                .DescendantNodes().OfType<InvocationExpressionSyntax>()
                .Where(static invocation => invocation.Expression is MemberAccessExpressionSyntax
                { Name: GenericNameSyntax { Identifier.ValueText: "AddSerializer" } });
            Assert.Equal(1024, registrations.Count());
        }
    }

    [Fact]
    public void GeneratedModelFieldsAndFactoriesUseConcreteDependencies()
    {
        var (compilation, result) = Generate("""
            using Orleans;
            using Orleans.Serialization;
            using System.Collections.Generic;
            [GenerateSerializer]
            public sealed class Payload
            {
                [Id(0)] public List<Dictionary<string, int>> Items { get; set; } = new();
            }
            [GeneratedContextType<Payload>]
            [GeneratedContextType<List<Dictionary<string, int>>>]
            [GeneratedContextType<Dictionary<string, int>>]
            public partial class DemoContext : GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var sources = result.Results.SelectMany(result => result.GeneratedSources).ToArray();
        var context = Assert.Single(sources, source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        var model = Assert.Single(sources, source => source.HintName.Contains(".ser.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("ListCodec<global::System.Collections.Generic.Dictionary<string, int>>", model, StringComparison.Ordinal);
        Assert.Contains("ListCopier<global::System.Collections.Generic.Dictionary<string, int>>", model, StringComparison.Ordinal);
        Assert.Contains("GetService<global::Orleans.Serialization.Codecs.DictionaryCodec<string, int>>", context, StringComparison.Ordinal);
        Assert.Contains("GetService<global::Orleans.Serialization.Codecs.DictionaryCopier<string, int>>", context, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateCodecHolder", context, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateCopierHolder", context, StringComparison.Ordinal);
        Assert.DoesNotContain("#pragma warning disable", context, StringComparison.Ordinal);
    }

    [Fact]
    public void GenericValueAndArrayFactoriesCloseCanonicalServices()
    {
        var (compilation, result) = Generate("""
            using Orleans;
            using Orleans.Serialization;
            [GenerateSerializer]
            public struct ValuePayload<T> { [Id(0)] public T Value { get; set; } }
            [GenerateSerializer]
            public sealed class Box<T> { [Id(0)] public T[] Values { get; set; } }
            [GeneratedContextType<ValuePayload<int>>]
            [GeneratedContextType<Box<byte>>]
            [GeneratedContextType<Box<int>>]
            [GeneratedContextType<byte[]>]
            [GeneratedContextType<int[]>]
            public partial class DemoContext : GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken).Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(result => result.GeneratedSources),
            source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Serializers.IValueSerializer<global::ValuePayload<int>>>(static provider =>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCodec<byte>>(static provider => new global::Orleans.Serialization.Codecs.ArrayCodec<byte>(", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCopier<byte>>(static provider => new global::Orleans.Serialization.Codecs.ArrayCopier<byte>(", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCodec<int>>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ByteArrayCodec>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ByteArrayCopier>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializer<byte[]>", context, StringComparison.Ordinal);
        Assert.DoesNotContain("CreateCodecHolder", context, StringComparison.Ordinal);
        Assert.DoesNotContain("MakeGenericType", context, StringComparison.Ordinal);
        Assert.DoesNotContain("#pragma warning disable", context, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("class", "", true, true)]
    [InlineData("class", "[Orleans.Immutable]", true, true)]
    [InlineData("sealed class", "", false, false)]
    [InlineData("sealed class", "[Orleans.Immutable]", false, false)]
    public void BaseAliasesFollowGeneratedModelContracts(string declaration, string attributes, bool baseCodec, bool baseCopier)
    {
        var (compilation, result) = Generate($$"""
            [Orleans.GenerateSerializer]
            {{attributes}}
            public {{declaration}} Payload
            {
                [Orleans.Id(0)] public System.Collections.Generic.List<int> Values { get; set; } = new();
            }
            [Orleans.GeneratedContextType<Payload>]
            [Orleans.GeneratedContextType<System.Collections.Generic.List<int>>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var source = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Equal(baseCodec, source.Contains("AddSerializerService<global::Orleans.Serialization.Serializers.IBaseCodec<global::Payload>>", StringComparison.Ordinal));
        Assert.Equal(baseCopier, source.Contains("AddSerializerService<global::Orleans.Serialization.Cloning.IBaseCopier<global::Payload>>", StringComparison.Ordinal));
        var registrations = SyntaxFactory.ParseCompilationUnit(source)
            .DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Where(static invocation => invocation.Expression is MemberAccessExpressionSyntax
            { Name: GenericNameSyntax { Identifier.ValueText: "AddSerializer" } }).ToArray();
        var canonical = Assert.Single(registrations, static registration => registration.Expression.ToString().Contains("<global::Payload>", StringComparison.Ordinal));
        var codecFactory = canonical.ArgumentList.Arguments[0].Expression.ToString();
        var copierFactory = canonical.ArgumentList.Arguments[1].Expression.ToString();
        if (baseCodec) Assert.Contains($"IBaseCodec<global::Payload>>({codecFactory})", source, StringComparison.Ordinal);
        if (baseCopier) Assert.Contains($"IBaseCopier<global::Payload>>({copierFactory})", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Orleans")]
    [InlineData("Serialization")]
    [InlineData("Codecs")]
    [InlineData("Cloning")]
    [InlineData("System")]
    [InlineData("global")]
    public void GenericArrayParameterNamesPreserveQualifiedNamespaces(string parameter)
    {
        var (compilation, result) = Generate($$"""
            [global::Orleans.GenerateSerializer]
            public sealed class Box<{{parameter}}>
            {
                [global::Orleans.Id(0)] public {{parameter}}[] Values { get; set; }
                [global::Orleans.Id(1)] public {{parameter}}[][] Nested { get; set; }
            }
            [global::Orleans.GeneratedContextType<Box<byte>>]
            [global::Orleans.GeneratedContextType<byte[]>]
            [global::Orleans.GeneratedContextType<byte[][]>]
            public partial class DemoContext : global::Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCodec<byte>>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCopier<byte>>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCodec<byte[]>>", context, StringComparison.Ordinal);
        Assert.Contains("AddSerializerService<global::Orleans.Serialization.Codecs.ByteArrayCodec>", context, StringComparison.Ordinal);
    }

    [Fact]
    public void GenericArrayPlansCloseComposedElementTypes()
    {
        var (compilation, result) = Generate("""
            [Orleans.GenerateSerializer]
            public sealed class Box<T> where T : struct
            {
                [Orleans.Id(0)] public System.Collections.Generic.List<T>[] Lists { get; set; }
                [Orleans.Id(1)] public T?[] Nullable { get; set; }
                [Orleans.Id(2)] public Nested.Item<T>[] Items { get; set; }
            }
            public static class Nested
            {
                [Orleans.GenerateSerializer]
                public sealed class Item<T> { [Orleans.Id(0)] public T Value { get; set; } }
            }
            [Orleans.GeneratedContextType<Box<byte>>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        var registeredTypes = SyntaxFactory.ParseCompilationUnit(context).DescendantNodes().OfType<GenericNameSyntax>()
            .Where(static name => name.Identifier.ValueText == "AddSerializer")
            .Select(static name => string.Concat(name.TypeArgumentList.Arguments.Single().DescendantTokens().Select(static token => token.Text)))
            .ToArray();
        foreach (var element in new[] { "global::System.Collections.Generic.List<byte>", "byte?", "global::Nested.Item<byte>" })
        {
            Assert.Contains($"AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCodec<{element}>>", context, StringComparison.Ordinal);
            Assert.Contains($"AddSerializerService<global::Orleans.Serialization.Codecs.ArrayCopier<{element}>>", context, StringComparison.Ordinal);
            Assert.Contains($"{element}[]", registeredTypes);
        }
    }

    [Fact]
    public void IncidentalPrivateInterfaceArgumentsPreserveAccessibleAliasMetadata()
    {
        var (compilation, result) = Generate("""
            [Orleans.CompoundTypeAlias("private-argument-tag")]
            public interface ITag<T> { }
            [Orleans.GenerateSerializer]
            public sealed class Payload : ITag<Payload.Hidden>
            {
                private sealed class Hidden { }
                [Orleans.Id(0)] public int Value { get; set; }
            }
            [Orleans.GeneratedContextType<Payload>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("typeof(global::ITag<>)", context, StringComparison.Ordinal);
        Assert.DoesNotContain("typeof(global::Payload.Hidden)", context, StringComparison.Ordinal);
        Assert.DoesNotContain("AddSerializer<global::ITag", context, StringComparison.Ordinal);
    }

    [Fact]
    public void RequiredPrivateArgumentAliasesProduceClearGeneratorErrors()
    {
        var (compilation, result) = Generate("""
            public interface ITag<T> { }
            [Orleans.GenerateSerializer]
            public sealed class Payload : ITag<Payload.Hidden>
            {
                [Orleans.CompoundTypeAlias("required-private-alias")]
                private sealed class Hidden { }
                [Orleans.Id(0)] public int Value { get; set; }
            }
            [Orleans.GeneratedContextType<Payload>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.DoesNotContain(compilation.GetDiagnostics(TestContext.Current.CancellationToken),
            static diagnostic => diagnostic.Id == "CS0122");
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Contains("inaccessible", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("Hidden", diagnostic.GetMessage(), StringComparison.Ordinal);
        var aliasDiagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0116");
        Assert.Equal(DiagnosticSeverity.Error, aliasDiagnostic.Severity);
        Assert.Contains("Hidden", aliasDiagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("public sealed class Outer { [Orleans.CompoundTypeAlias(\"hidden-alias\")] private sealed class Hidden { } }", "Outer.Hidden")]
    [InlineData("public class Outer { [Orleans.CompoundTypeAlias(\"hidden-alias\")] protected sealed class Hidden { } }", "Outer.Hidden")]
    [InlineData("public class Outer { [Orleans.CompoundTypeAlias(\"hidden-alias\")] private protected sealed class Hidden { } }", "Outer.Hidden")]
    [InlineData("public sealed class Outer { private sealed class Wrapper { [Orleans.CompoundTypeAlias(\"hidden-alias\")] public sealed class Hidden { } } }", "Outer.Wrapper.Hidden")]
    [InlineData("public sealed class Outer { private sealed class Key { } [Orleans.CompoundTypeAlias(\"hidden-alias\", typeof(Key))] public sealed class Target { } }", "Outer.Key")]
    [InlineData("public sealed class Outer { private sealed class Key<T> { } [Orleans.CompoundTypeAlias(\"hidden-alias\", typeof(Key<>))] public sealed class Target { } }", "Outer.Key")]
    [InlineData("[Orleans.CompoundTypeAlias(\"hidden-alias\")] file sealed class Hidden { }", "Hidden")]
    [InlineData("file sealed class Outer { [Orleans.CompoundTypeAlias(\"hidden-alias\")] public sealed class Hidden { } }", "Outer.Hidden")]
    [InlineData("file sealed class Key { } [Orleans.CompoundTypeAlias(\"hidden-alias\", typeof(Key))] public sealed class Target { }", "Key")]
    [InlineData("file sealed class Key { } [Orleans.CompoundTypeAlias(\"hidden-alias\", typeof(Key[]))] public sealed class Target { }", "Key[]")]
    [InlineData("file sealed class Key { } [Orleans.CompoundTypeAlias(\"hidden-alias\", typeof(System.Collections.Generic.List<Key>))] public sealed class Target { }", "Key")]
    public void InaccessibleCompoundAliasesAreDiagnosedAndOmittedFromMetadata(string source, string inaccessibleType)
    {
        var (compilation, result) = Generate(source);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        Assert.DoesNotContain(
            result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.SourceText.ToString().Contains("hidden-alias", StringComparison.Ordinal));
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0116");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(inaccessibleType, diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.NotNull(diagnostic.Location.SourceTree);
        Assert.StartsWith("Orleans.CompoundTypeAlias(", diagnostic.Location.SourceTree.GetText(TestContext.Current.CancellationToken)
            .ToString(diagnostic.Location.SourceSpan), StringComparison.Ordinal);
    }

    [Fact]
    public void ReferencedInaccessibleCompoundAliasesProduceConsumerDiagnostics()
    {
        var library = CreateCompilation("""
            namespace Producer;
            public sealed class Marker
            {
                [Orleans.CompoundTypeAlias("hidden-alias")]
                private sealed class Hidden { }
            }
            """).WithAssemblyName("Producer");
        var consumer = CreateCompilation("""
            [assembly: Orleans.GenerateCodeForDeclaringAssembly(typeof(Producer.Marker))]
            """).AddReferences(library.ToMetadataReference());
        var (compilation, result) = Generate(consumer);

        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var diagnostic = Assert.Single(result.Diagnostics);
        Assert.Equal("ORLEANS0116", diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("Producer.Marker.Hidden", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Equal(LocationKind.ExternalFile, diagnostic.Location.Kind);
        Assert.DoesNotContain(
            result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.SourceText.ToString().Contains("hidden-alias", StringComparison.Ordinal));
    }

    [Fact]
    public void AccessibleCompoundAliasTargetsRemainRegisteredInMetadata()
    {
        var (compilation, result) = Generate("""
            [Orleans.CompoundTypeAlias("public-alias")]
            public sealed class PublicTarget { }
            [Orleans.CompoundTypeAlias("internal-alias")]
            internal sealed class InternalTarget { }
            [Orleans.CompoundTypeAlias("generic-alias", typeof(InternalTarget[]), typeof(System.Collections.Generic.List<InternalTarget>))]
            public sealed class GenericTarget<T> { }
            [Orleans.CompoundTypeAlias("open-generic-alias", typeof(System.Collections.Generic.List<>), typeof(GenericOuter<>.Nested<>))]
            public sealed class OpenGenericTarget { }
            public sealed class GenericOuter<T>
            {
                public sealed class Nested<U> { }
            }
            public class Outer
            {
                [Orleans.CompoundTypeAlias("nested-internal-alias")]
                internal sealed class Nested { }
                [Orleans.CompoundTypeAlias("protected-internal-alias")]
                protected internal sealed class ProtectedInternal { }
            }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var generated = string.Concat(result.Results.SelectMany(static result => result.GeneratedSources)
            .Select(static source => source.SourceText.ToString()));
        foreach (var alias in new[] { "public-alias", "internal-alias", "generic-alias", "open-generic-alias", "nested-internal-alias", "protected-internal-alias" })
        {
            Assert.Contains($"\"{alias}\"", generated, StringComparison.Ordinal);
        }

        Assert.Contains("typeof(global::System.Collections.Generic.List<>)", generated, StringComparison.Ordinal);
        Assert.Contains("typeof(global::GenericOuter<>.Nested<>)", generated, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReferencedInternalCompoundAliasesHonorInternalsVisibleTo(bool internalsVisible)
    {
        var library = CreateCompilation($$"""
            {{(internalsVisible ? "[assembly: System.Runtime.CompilerServices.InternalsVisibleTo(\"ContextGeneratorTests\")]" : "")}}
            namespace Producer;
            public sealed class Marker { }
            internal sealed class Key { }
            [Orleans.CompoundTypeAlias("internal-alias", typeof(Key))]
            internal sealed class Target { }
            """).WithAssemblyName("Producer");
        var consumer = CreateCompilation("""
            [assembly: Orleans.GenerateCodeForDeclaringAssembly(typeof(Producer.Marker))]
            """).AddReferences(library.ToMetadataReference());
        var (compilation, result) = Generate(consumer);

        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var generated = string.Concat(result.Results.SelectMany(static result => result.GeneratedSources)
            .Select(static source => source.SourceText.ToString()));
        if (internalsVisible)
        {
            Assert.Empty(result.Diagnostics);
            Assert.Contains("\"internal-alias\"", generated, StringComparison.Ordinal);
            Assert.Contains("typeof(global::Producer.Key)", generated, StringComparison.Ordinal);
            Assert.Contains("typeof(global::Producer.Target)", generated, StringComparison.Ordinal);
        }
        else
        {
            var diagnostic = Assert.Single(result.Diagnostics);
            Assert.Equal("ORLEANS0116", diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Equal(
                "The compound type alias on global::Producer.Target cannot be registered because the type global::Producer.Target is inaccessible from generated code",
                diagnostic.GetMessage());
            Assert.DoesNotContain("\"internal-alias\"", generated, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void CompoundAliasDiagnosticsAndMetadataTrackAccessibilityChanges()
    {
        const string source = """
            public sealed class Outer
            {
                [Orleans.CompoundTypeAlias("tracked-alias")]
                private sealed class Target { }
            }
            """;
        var compilation = CreateCompilation(source);
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new OrleansSerializationSourceGenerator().AsSourceGenerator()],
            parseOptions: parseOptions,
            driverOptions: new GeneratorDriverOptions(IncrementalGeneratorOutputKind.None, trackIncrementalGeneratorSteps: true));
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        var first = Assert.Single(driver.GetRunResult().Results);
        Assert.Equal("ORLEANS0116", Assert.Single(first.Diagnostics).Id);

        var unrelatedChange = compilation.AddSyntaxTrees(CSharpSyntaxTree.ParseText(
            "public sealed class Unrelated { }", parseOptions, cancellationToken: TestContext.Current.CancellationToken));
        driver = driver.RunGenerators(unrelatedChange, TestContext.Current.CancellationToken);
        var second = Assert.Single(driver.GetRunResult().Results);
        Assert.Equal(first.Diagnostics.Select(static diagnostic => diagnostic.ToString()),
            second.Diagnostics.Select(static diagnostic => diagnostic.ToString()));
        Assert.Equal(first.GeneratedSources.Select(static source => (source.HintName, source.SourceText.ToString())),
            second.GeneratedSources.Select(static source => (source.HintName, source.SourceText.ToString())));
        Assert.All(second.TrackedSteps[OrleansSerializationSourceGenerator.ReferenceAssemblyDataTrackingName]
            .SelectMany(static step => step.Outputs),
            static entry => Assert.Equal(IncrementalStepRunReason.Unchanged, entry.Reason));

        var accessible = CreateCompilation(source.Replace("private sealed", "internal sealed", StringComparison.Ordinal));
        driver = driver.RunGeneratorsAndUpdateCompilation(accessible, out var output, out _, TestContext.Current.CancellationToken);
        var third = Assert.Single(driver.GetRunResult().Results);
        Assert.Empty(third.Diagnostics);
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var metadata = Assert.Single(third.GeneratedSources,
            static source => source.HintName.EndsWith(".orleans.metadata.g.cs", StringComparison.Ordinal));
        Assert.Contains("\"tracked-alias\"", metadata.SourceText.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void CompoundAliasDiagnosticsFollowEditsInTheDeclaringFile()
    {
        const string source = """
            public sealed class Outer
            {
                [Orleans.CompoundTypeAlias("tracked-alias")]
                private sealed class Target { }
            }
            """;
        var compilation = CreateCompilation(source);
        var parseOptions = (CSharpParseOptions)compilation.SyntaxTrees.First().Options;
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            [new OrleansSerializationSourceGenerator().AsSourceGenerator()], parseOptions: parseOptions);
        driver = driver.RunGenerators(compilation, TestContext.Current.CancellationToken);
        Assert.Equal("ORLEANS0116", Assert.Single(driver.GetRunResult().Diagnostics).Id);

        var updated = CreateCompilation(source.Replace("tracked-alias", "renamed-and-expanded-alias", StringComparison.Ordinal));
        driver = driver.RunGeneratorsAndUpdateCompilation(updated, out var output, out _, TestContext.Current.CancellationToken);
        var diagnostic = Assert.Single(driver.GetRunResult().Diagnostics);
        Assert.Equal("ORLEANS0116", diagnostic.Id);
        var updatedTree = updated.SyntaxTrees.Single();
        Assert.Same(updatedTree, diagnostic.Location.SourceTree);
        Assert.Equal("Orleans.CompoundTypeAlias(\"renamed-and-expanded-alias\")",
            updatedTree.GetText(TestContext.Current.CancellationToken).ToString(diagnostic.Location.SourceSpan));
        Assert.Empty(output.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
    }

    [Theory]
    [InlineData("System.Collections.Generic.List<T>", "")]
    [InlineData("System.Collections.Generic.List<T>", "[Orleans.CompoundTypeAlias(\"expanding-interface\")]")]
    [InlineData("T[]", "")]
    [InlineData("T[]", "[Orleans.CompoundTypeAlias(\"expanding-interface\")]")]
    public void ExpandingGenericInterfaceMetadataProducesBoundedDiagnostics(string argument, string alias)
    {
        var (_, result) = Generate($$"""
            {{alias}}
            public interface ITag<T> { }
            [Orleans.GenerateSerializer]
            public sealed class Payload<T> : ITag<Payload<{{argument}}>>
            {
                [Orleans.Id(0)] public int Value { get; set; }
            }
            [Orleans.GeneratedContextType<Payload<int>>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Contains("metadata dependency graph", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("finite type metadata", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal));
    }

    [Fact]
    public void FiniteGenericInterfaceMetadataCyclesPreserveAliasRegistration()
    {
        var (compilation, result) = Generate("""
            [Orleans.CompoundTypeAlias("finite-interface")]
            public interface ITag<T> { }
            [Orleans.GenerateSerializer]
            public sealed class Payload<T> : ITag<Payload<T>>
            {
                [Orleans.Id(0)] public int Value { get; set; }
            }
            [Orleans.GeneratedContextType<Payload<int>>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("\"finite-interface\"", context, StringComparison.Ordinal);
        Assert.Contains("typeof(global::ITag<>)", context, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("[Orleans.GenerateSerializerContext<Node<System.Collections.Generic.List<int>>>]")]
    public void UndeclaredGenericDependenciesProduceGeneratorErrors(string declaration)
    {
        var (_, result) = Generate($$"""
            [Orleans.GenerateSerializer]
            public sealed class Node<T>
            {
                [Orleans.Id(0)] public Node<System.Collections.Generic.List<T>> Next { get; set; }
            }
            [Orleans.GenerateSerializerContext<Node<int>>]
            {{declaration}}
            {{(declaration.Length > 0 ? "[Orleans.GenerateSerializerContext<System.Collections.Generic.List<int>>]" : "")}}
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);
        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Contains("declare it as a serializer context root", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GenericDependenciesRequireExplicitClosedRoots(bool declared)
    {
        var (compilation, result) = Generate($$"""
            [Orleans.GenerateSerializer]
            public sealed class Wrapper<T>
            {
                [Orleans.Id(0)] public T Value { get; set; }
                [Orleans.Id(1)] public Wrapper<System.Collections.Generic.List<int>> Other { get; set; }
            }
            [Orleans.GenerateSerializerContext<Wrapper<int>>]
            {{(declared ? "[Orleans.GenerateSerializerContext<Wrapper<System.Collections.Generic.List<int>>>][Orleans.GenerateSerializerContext<System.Collections.Generic.List<int>>]" : "")}}
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);
        var contexts = result.Results.SelectMany(static result => result.GeneratedSources)
            .Where(static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).ToArray();
        if (!declared)
        {
            var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
            Assert.Contains("'global::Wrapper<global::System.Collections.Generic.List<int>>'", diagnostic.GetMessage(), StringComparison.Ordinal);
            Assert.Contains("declare it as a serializer context root", diagnostic.GetMessage(), StringComparison.Ordinal);
            Assert.Empty(contexts);
            return;
        }

        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(contexts).SourceText.ToString();
        Assert.Contains("options.AddSerializer<global::Wrapper<int>>(", context, StringComparison.Ordinal);
        Assert.Contains("options.AddSerializer<global::Wrapper<global::System.Collections.Generic.List<int>>>(", context, StringComparison.Ordinal);
    }

    [Fact]
    public void UndeclaredFiniteGenericDependencyProducesGeneratorError()
    {
        var (_, result) = Generate("""
            [Orleans.GenerateSerializer]
            public sealed class Either<T1, T2>
            {
                [Orleans.Id(0)] public Either<T2, T1> Swapped { get; set; }
            }
            [Orleans.GenerateSerializerContext<Either<int, string>>]
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);

        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("global::Either<string, int>", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.Contains("declare it as a serializer context root", diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal));
    }

    [Fact]
    public void ExplicitlyDeclaredFiniteGenericDependencyIsRegistered()
    {
        var (compilation, result) = Generate("""
            [Orleans.GenerateSerializer]
            public sealed class Either<T1, T2>
            {
                [Orleans.Id(0)] public Either<T2, T1> Swapped { get; set; }
            }
            [Orleans.GenerateSerializerContext<Either<int, string>>]
            [Orleans.GenerateSerializerContext<Either<string, int>>]
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);

        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("options.AddSerializer<global::Either<int, string>>(", context, StringComparison.Ordinal);
        Assert.Contains("options.AddSerializer<global::Either<string, int>>(", context, StringComparison.Ordinal);
    }

    [Fact]
    public void DeclaredGenericDependencyDoesNotInferFurtherClosedInstantiation()
    {
        var (_, result) = Generate("""
            [Orleans.GenerateSerializer]
            public sealed class Node<T>
            {
                [Orleans.Id(0)] public Node<System.Collections.Generic.List<T>> Next { get; set; }
            }
            [Orleans.GenerateSerializerContext<Node<int>>]
            [Orleans.GenerateSerializerContext<Node<System.Collections.Generic.List<int>>>]
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);

        var diagnostic = Assert.Single(result.Diagnostics, static diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains("global::Node<global::System.Collections.Generic.List<global::System.Collections.Generic.List<int>>>",
            diagnostic.GetMessage(), StringComparison.Ordinal);
        Assert.DoesNotContain(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("swapped-types")]
    [InlineData("self-cycle")]
    [InlineData("nested-generic")]
    public void FiniteGenericDependenciesAreSupportedWhenDeclared(string caseId)
    {
        var (declaration, root, dependency, expectedDependency) = caseId switch
        {
            "swapped-types" => (
                "public sealed class Either<T1, T2> { [Orleans.Id(0)] public Either<T2, T1> Swapped { get; set; } }",
                "Either<int, string>",
                "[Orleans.GenerateSerializerContext<Either<string, int>>]",
                "global::Either<string, int>"),
            "self-cycle" => (
                "public sealed class Tree<T> { [Orleans.Id(0)] public System.Collections.Generic.List<Tree<T>> Children { get; set; } }",
                "Tree<int>",
                "[Orleans.GenerateSerializerContext<System.Collections.Generic.List<Tree<int>>>]",
                "global::Tree<int>"),
            "nested-generic" => (
                "public sealed class Box<T> { [Orleans.Id(0)] public T Value { get; set; } }",
                "Box<Box<System.Collections.Generic.List<int>>>",
                "[Orleans.GenerateSerializerContext<Box<System.Collections.Generic.List<int>>>]\n[Orleans.GenerateSerializerContext<System.Collections.Generic.List<int>>]",
                "global::Box<global::System.Collections.Generic.List<int>>"),
            _ => throw new ArgumentOutOfRangeException(nameof(caseId), caseId, "Unknown finite generic dependency case")
        };

        var (compilation, result) = Generate($$"""
            [Orleans.GenerateSerializer]
            {{declaration}}
            [Orleans.GenerateSerializerContext<{{root}}>]
            {{dependency}}
            public partial class DemoContext : Orleans.Serialization.SerializerContext { }
            """);
        Assert.Empty(result.Diagnostics);
        Assert.Empty(compilation.GetDiagnostics(TestContext.Current.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error));
        var context = Assert.Single(result.Results.SelectMany(static result => result.GeneratedSources),
            static source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains(expectedDependency, context, StringComparison.Ordinal);
    }

    [Fact]
    public void RecursiveCollectionFactoriesUseTypedCycleEdges()
    {
        var (_, result) = Generate("""
            using Orleans;
            using Orleans.Serialization;
            using System.Collections.Generic;
            [GenerateSerializer]
            public sealed class Node
            {
                [Id(0)] public List<Node> Children { get; set; } = new();
            }
            [GeneratedContextType<List<Node>>]
            [GeneratedContextType<Node>]
            public partial class DemoContext : GeneratedContext { }
            """);
        Assert.Empty(result.Diagnostics);
        var sources = result.Results.SelectMany(result => result.GeneratedSources).ToArray();
        var context = Assert.Single(sources, source => source.HintName.Contains(".context.", StringComparison.Ordinal)).SourceText.ToString();
        var model = Assert.Single(sources, source => source.HintName.Contains(".ser.", StringComparison.Ordinal)).SourceText.ToString();
        Assert.Contains("CreateCodecHolder<global::Node>(provider)", context, StringComparison.Ordinal);
        Assert.Contains("CreateCopierHolder<global::Node>(provider)", context, StringComparison.Ordinal);
        Assert.Contains("OrleansGeneratedCodeHelper.GetService<global::Orleans.Serialization.Codecs.ListCodec<global::Node>>(this, codecProvider)", model, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Id(0)] public System.IO.Stream Value { get; set; }", "GenerateSerializerAttribute")]
    public void UnsupportedModelMembersProduceGeneratorErrors(string member, string reason)
    {
        var (_, result) = Generate($$"""
            using Orleans;
            [GenerateSerializer]
            public sealed class Payload { {{member}} }
            [GeneratedContextType<Payload>]
            [GeneratedContextType<System.IO.Stream>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        var diagnostic = Assert.Single(result.Diagnostics, diagnostic => diagnostic.Id == "ORLEANS0115");
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Contains(reason, diagnostic.GetMessage(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("[Id(0)] private int _value;")]
    [InlineData("[Id(0)] public int Value { get; }")]
    public void ModelMembersRequireStaticallyGeneratedAccessors(string member)
    {
        var (_, result) = Generate($$"""
            using Orleans;
            [GenerateSerializer]
            public sealed class Payload { {{member}} }
            [GeneratedContextType<Payload>]
            public partial class DemoContext : Orleans.Serialization.GeneratedContext { }
            """);
        var diagnostics = result.Diagnostics.Where(diagnostic => diagnostic.Id == "ORLEANS0115").ToArray();
        if (diagnostics.Length > 0)
        {
            Assert.Contains("statically generated field accessor", Assert.Single(diagnostics).GetMessage(), StringComparison.Ordinal);
        }
        else
        {
            Assert.Empty(result.Diagnostics);
            var model = Assert.Single(result.Results.SelectMany(result => result.GeneratedSources),
                source => source.HintName.Contains(".ser.", StringComparison.Ordinal)).SourceText.ToString();
            Assert.Contains("UnsafeAccessor", model, StringComparison.Ordinal);
            Assert.DoesNotContain("Utilities.FieldAccessor", model, StringComparison.Ordinal);
        }
    }

    private static (Compilation Compilation, GeneratorDriverRunResult Result) Generate(string source)
        => Generate(CreateCompilation(source));

    private static CSharpCompilation CreateCompilation(string source, LanguageVersion languageVersion = LanguageVersion.Preview)
        => CreateCompilation([source], languageVersion);

    private static CSharpCompilation CreateCompilation(string[] sources, LanguageVersion languageVersion = LanguageVersion.Preview)
    {
        var references = TestCompilationHelper.CreateCompilation(sources[0], "ContextGeneratorTests").GetAwaiter().GetResult().References;
        var parseOptions = new CSharpParseOptions(languageVersion);
        return CSharpCompilation.Create("ContextGeneratorTests",
            sources.Select((source, index) => CSharpSyntaxTree.ParseText(source, parseOptions, $"Context{index}.cs")), references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
    }

    private static object[] GetContextResults(GeneratorDriverRunResult result)
        => Assert.Single(result.Results).TrackedSteps[OrleansSerializationSourceGenerator.SerializerContextResultsTrackingName]
            .SelectMany(static step => step.Outputs).Select(static output => output.Value).ToArray();

    private static KeyValuePair<string, string>[] GetContextSources(GeneratorDriverRunResult result)
        => result.Results.SelectMany(static result => result.GeneratedSources)
            .Where(static source => source.HintName.Contains(".context", StringComparison.Ordinal))
            .OrderBy(static source => source.HintName, StringComparer.Ordinal)
            .Select(static source => KeyValuePair.Create(source.HintName, source.SourceText.ToString())).ToArray();

    private static GeneratorDriver CreateDriver(CSharpCompilation compilation)
        => CSharpGeneratorDriver.Create(
            [new OrleansSerializationSourceGenerator().AsSourceGenerator()],
            parseOptions: (CSharpParseOptions)compilation.SyntaxTrees.First().Options,
            driverOptions: new GeneratorDriverOptions(default, trackIncrementalGeneratorSteps: true));

    private static (Compilation Compilation, GeneratorDriverRunResult Result) Generate(CSharpCompilation compilation)
    {
        var driver = CreateDriver(compilation);
        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var output, out _, TestContext.Current.CancellationToken);
        return (output, driver.GetRunResult());
    }
}
