using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Orleans.CodeGenerator.Tests;

/// <summary>
/// Regression tests for https://github.com/dotnet/orleans/issues/9290: the code generator must escape
/// assembly names which are C# reserved identifiers when using them to construct the generated metadata namespace.
/// </summary>
public class ReservedIdentifierNamespaceTests
{
    [Theory]
    [InlineData("default")]
    [InlineData("class")]
    [InlineData("namespace")]
    public async Task AssemblyNamedAfterReservedKeywordProducesValidGeneratedNamespace(string assemblyName)
    {
        const string code = """
            using Orleans;

            namespace TestProject;

            [GenerateSerializer]
            public sealed class Data
            {
                [Id(0)]
                public int Value { get; set; }
            }
            """;

        var cancellationToken = TestContext.Current.CancellationToken;
        var compilation = await TestCompilationHelper.CreateCompilation(code, assemblyName);
        AssertNoErrors(compilation.GetDiagnostics(cancellationToken));

        var generator = new OrleansSerializationSourceGenerator().AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator],
            driverOptions: new GeneratorDriverOptions(default));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics, cancellationToken);
        AssertNoErrors(generatorDiagnostics);

        // The generated metadata source must compile without syntax errors, i.e. the namespace segment
        // derived from the reserved-keyword assembly name must be escaped (e.g. "OrleansCodeGen.@default").
        AssertNoErrors(outputCompilation.GetDiagnostics(cancellationToken));

        var metadataSource = driver.GetRunResult().Results
            .Single()
            .GeneratedSources
            .Single(source => source.HintName.Contains(".orleans.metadata.g.cs", StringComparison.Ordinal));

        var namespaceDeclaration = CSharpSyntaxTree.ParseText(metadataSource.SourceText.ToString().TrimStart('﻿'), cancellationToken: cancellationToken)
            .GetCompilationUnitRoot(cancellationToken)
            .DescendantNodes()
            .OfType<BaseNamespaceDeclarationSyntax>()
            .Single();

        Assert.Equal($"OrleansCodeGen.@{assemblyName}", namespaceDeclaration.Name.ToString());
    }

    [Theory]
    [InlineData("@event")]
    [InlineData("Outer.@class.Inner")]
    public async Task NamespaceWithReservedKeywordProducesValidGeneratedCode(string namespaceName)
    {
        var code = $$"""
            using System.Threading.Tasks;
            using Orleans;

            namespace {{namespaceName}};

            [GenerateSerializer]
            public enum Payload : int { Zero, One }

            [GenerateSerializer]
            public class Data
            {
                [Id(0)]
                public Payload Value { get; set; }
            }

            [GenerateSerializer]
            public sealed class Derived : Data
            {
                [Id(0)]
                public int Other { get; set; }
            }

            [GenerateSerializer]
            public sealed class Generic<T>
            {
                [Id(0)]
                public T Value { get; set; } = default!;
            }

            public interface IMyGrain : IGrainWithIntegerKey
            {
                Task<Data> Get(Payload payload);
            }
            """;

        var cancellationToken = TestContext.Current.CancellationToken;
        var compilation = await TestCompilationHelper.CreateCompilation(code);
        AssertNoErrors(compilation.GetDiagnostics(cancellationToken));

        var generator = new OrleansSerializationSourceGenerator().AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator],
            driverOptions: new GeneratorDriverOptions(default));

        driver = driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics, cancellationToken);
        AssertNoErrors(generatorDiagnostics);
        AssertNoErrors(outputCompilation.GetDiagnostics(cancellationToken));

        // Invokables are matched by metadata name when the manifest is written, so a mismatch drops them without a compile error.
        var metadataSource = driver.GetRunResult().Results
            .Single()
            .GeneratedSources
            .Single(source => source.HintName.Contains(".orleans.metadata.g.cs", StringComparison.Ordinal));
        Assert.Contains("Invokable_IMyGrain", metadataSource.SourceText.ToString(), StringComparison.Ordinal);

        // Metadata names don't contain the escape character.
        var generatedNamespace = "OrleansCodeGen." + namespaceName.Replace("@", string.Empty, StringComparison.Ordinal);
        Assert.NotNull(outputCompilation.GetTypeByMetadataName($"{generatedNamespace}.Codec_Payload"));
        Assert.NotNull(outputCompilation.GetTypeByMetadataName($"{generatedNamespace}.Codec_Generic`1"));
        Assert.NotNull(outputCompilation.GetTypeByMetadataName($"{generatedNamespace}.Proxy_IMyGrain"));
    }

    [Fact]
    public async Task TypeNestedInReservedKeywordProducesValidGeneratedCode()
    {
        const string code = """
            using Orleans;

            namespace TestProject;

            public static class @default
            {
                [GenerateSerializer]
                public sealed class Nested
                {
                    [Id(0)]
                    public int Value { get; set; }
                }
            }
            """;

        var cancellationToken = TestContext.Current.CancellationToken;
        var compilation = await TestCompilationHelper.CreateCompilation(code);
        AssertNoErrors(compilation.GetDiagnostics(cancellationToken));

        var generator = new OrleansSerializationSourceGenerator().AsSourceGenerator();
        GeneratorDriver driver = CSharpGeneratorDriver.Create(
            generators: [generator],
            driverOptions: new GeneratorDriverOptions(default));

        driver.RunGeneratorsAndUpdateCompilation(compilation, out var outputCompilation, out var generatorDiagnostics, cancellationToken);
        AssertNoErrors(generatorDiagnostics);
        AssertNoErrors(outputCompilation.GetDiagnostics(cancellationToken));
    }

    [Fact]
    public async Task SerializerContextWithReservedKeywordNamespaceCompilesForLocalAndReferencedModels()
    {
        const string producerCode = """
            using Orleans;

            namespace @event.@class;

            [GenerateSerializer]
            public sealed class ReferencedData
            {
                [Id(0)]
                public int Value { get; set; }
            }
            """;

        var cancellationToken = TestContext.Current.CancellationToken;
        var producerCompilation = await TestCompilationHelper.CreateCompilation(producerCode, "KeywordProducer");
        AssertNoErrors(producerCompilation.GetDiagnostics(cancellationToken));

        var generator = new OrleansSerializationSourceGenerator().AsSourceGenerator();
        CSharpGeneratorDriver.Create([generator], driverOptions: new GeneratorDriverOptions(default))
            .RunGeneratorsAndUpdateCompilation(producerCompilation, out var producerOutput, out var producerDiagnostics, cancellationToken);
        Assert.Empty(producerDiagnostics);
        AssertNoErrors(producerOutput.GetDiagnostics(cancellationToken));

        using var producerImage = new System.IO.MemoryStream();
        var emitResult = producerOutput.Emit(producerImage, cancellationToken: cancellationToken);
        Assert.True(emitResult.Success, string.Join(Environment.NewLine, emitResult.Diagnostics));

        const string consumerCode = """
            using Orleans;
            using Orleans.Serialization;

            namespace @default.@namespace;

            [GenerateSerializer]
            public sealed class LocalData
            {
                [Id(0)]
                public global::@event.@class.ReferencedData? Inner { get; set; }
            }

            [GeneratedContextType<LocalData>]
            [GeneratedContextType<global::@event.@class.ReferencedData>]
            public partial class @event : GeneratedContext
            {
            }
            """;

        var consumerCompilation = await TestCompilationHelper.CreateCompilation(
            consumerCode,
            "KeywordConsumer",
            MetadataReference.CreateFromImage(producerImage.ToArray()));

        var driver = CSharpGeneratorDriver.Create([generator], driverOptions: new GeneratorDriverOptions(default))
            .RunGeneratorsAndUpdateCompilation(consumerCompilation, out var consumerOutput, out var consumerDiagnostics, cancellationToken);
        Assert.True(consumerDiagnostics.IsEmpty, string.Join(Environment.NewLine, consumerDiagnostics.Select(static d => d.ToString())));
        AssertNoErrors(consumerOutput.GetDiagnostics(cancellationToken));

        var contextSource = driver.GetRunResult().Results
            .Single()
            .GeneratedSources
            .Single(source => source.HintName.Contains(".orleans.context.", StringComparison.Ordinal))
            .SourceText.ToString();
        Assert.Contains("OrleansCodeGen.@default.@namespace.Codec_LocalData", contextSource, StringComparison.Ordinal);
        Assert.Contains("OrleansCodeGen.@event.@class.Codec_ReferencedData", contextSource, StringComparison.Ordinal);
    }

    [Fact]
    public void ClosedHierarchyAndInheritedInterfacesInReservedKeywordNamespacesCompile()
    {
        const string code = """
            using System.Threading.Tasks;

            namespace @class
            {
                public interface IBaseGrain : IGrainWithIntegerKey
                {
                    Task<int> Ping();
                }
            }

            namespace @event
            {
                [GenerateSerializer]
                public closed record Shape;

                [GenerateSerializer, Case(0)]
                public sealed record Circle([property: Id(0)] int Radius) : Shape;

                public interface IDerivedGrain : global::@class.IBaseGrain
                {
                    Task<Shape> GetShape();
                }
            }
            """;

        var (outputCompilation, runResult) = TaggedUnionTestCompilation.Generate(code);
        Assert.Empty(runResult.Diagnostics);
        AssertNoErrors(outputCompilation.GetDiagnostics(TestContext.Current.CancellationToken));

        var metadataSource = runResult.Results
            .Single()
            .GeneratedSources
            .Single(source => source.HintName.Contains(".orleans.metadata.g.cs", StringComparison.Ordinal))
            .SourceText.ToString();
        Assert.Contains("Invokable_IBaseGrain", metadataSource, StringComparison.Ordinal);
        Assert.Contains("Invokable_IDerivedGrain", metadataSource, StringComparison.Ordinal);
        Assert.NotNull(outputCompilation.GetTypeByMetadataName("OrleansCodeGen.event.Codec_Shape"));
        Assert.NotNull(outputCompilation.GetTypeByMetadataName("OrleansCodeGen.event.Codec_Circle"));
        Assert.NotNull(outputCompilation.GetTypeByMetadataName("OrleansCodeGen.class.Proxy_IBaseGrain"));
        Assert.NotNull(outputCompilation.GetTypeByMetadataName("OrleansCodeGen.event.Proxy_IDerivedGrain"));
    }

    private static void AssertNoErrors(IEnumerable<Diagnostic> diagnostics)
    {
        var errors = diagnostics
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .ToArray();

        Assert.True(errors.Length == 0, string.Join(Environment.NewLine, errors.Select(static error => error.ToString())));
    }
}
