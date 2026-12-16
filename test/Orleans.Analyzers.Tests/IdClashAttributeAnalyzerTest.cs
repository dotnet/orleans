using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using Orleans.Analyzers;
using Xunit;

namespace Analyzers.Tests;

/// <summary>
/// Tests for the analyzer that detects duplicate [Id] attributes in serializable types.
/// In Orleans serialization, each field must have a unique [Id] attribute value to ensure
/// proper deserialization and version tolerance. Duplicate IDs would cause serialization
/// conflicts and data corruption when messages are exchanged between grains.
/// </summary>
[TestCategory("BVT"), TestCategory("Analyzer")]
[TestSuite("BVT")]
[TestProvider("None")]
[TestArea("Analyzer")]
public class IdClashAttributeAnalyzerTest : DiagnosticAnalyzerTestBase<IdClashAttributeAnalyzer>
{
    private async Task VerifyHasDiagnostic(string code, int diagnosticsCount)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(code, Array.Empty<string>());

        Assert.NotEmpty(diagnostics);
        Assert.Equal(diagnosticsCount, diagnostics.Length);

        var diagnostic = diagnostics.First();

        Assert.Equal(IdClashAttributeAnalyzer.RuleId, diagnostic.Id);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
    }

    private async Task VerifyHasNoDiagnostic(string code)
    {
        var (diagnostics, _) = await GetDiagnosticsAsync(code, Array.Empty<string>());
        Assert.Empty(diagnostics);
    }

    /// <summary>
    /// Verifies that the analyzer detects when multiple fields in a [GenerateSerializer] type
    /// have the same [Id] value. This would cause serialization conflicts as the serializer
    /// wouldn't know which field to map to which ID during deserialization.
    /// </summary>
    [Fact]
    public Task TypesWithGenerateSerializerAndDuplicatedIds_ShouldTriggerDiagnostic()
    {
        var code = """
                    [GenerateSerializer]
                    public class C
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(1)] public string P3 { get; set; }
                    }

                    [GenerateSerializer]
                    public struct S
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(1)] public string P3 { get; set; }
                    }

                    [GenerateSerializer]
                    public record R(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(0)] public string P5 { get; set; }
                    }

                    [GenerateSerializer]
                    public record struct RS(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(0)] public string P5 { get; set; }
                    }
                    """;

        return VerifyHasDiagnostic(code, 8);
    }

    /// <summary>
    /// Verifies that the analyzer doesn't report issues when all fields in a [GenerateSerializer]
    /// type have unique [Id] values. This is the correct pattern for Orleans serialization.
    /// </summary>
    [Fact]
    public Task TypesWithGenerateSerializerAndNoDuplicatedIds_ShouldNoTriggerDiagnostic()
    {
        var code = """
                    [GenerateSerializer]
                    public class C
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(2)] public string P3 { get; set; }
                    }

                    [GenerateSerializer]
                    public struct S
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(2)] public string P3 { get; set; }
                    }

                    [GenerateSerializer]
                    public record R(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(1)] public string P5 { get; set; }
                    }

                    [GenerateSerializer]
                    public record struct RS(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(1)] public string P5 { get; set; }
                    }
                    """;

        return VerifyHasNoDiagnostic(code);
    }

    /// <summary>
    /// Verifies that the analyzer ignores types without [GenerateSerializer] attribute,
    /// even if they have duplicate [Id] attributes. The analyzer only validates types
    /// that participate in Orleans serialization.
    /// </summary>
    [Fact]
    public Task TypesWithoutGenerateSerializerAndDuplicatedIds_ShouldNotTriggerDiagnostic()
    {
        var code = """
                    public class C
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(1)] public string P3 { get; set; }
                    }

                    public struct S
                    {
                        [Id(0)] public string P1 { get; set; }
                        [Id(1)] public string P2 { get; set; }
                        [Id(1)] public string P3 { get; set; }
                    }

                    public record R(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(0)] public string P5 { get; set; }
                    }

                    public record struct RS(string P1, string P2, string P3)
                    {
                        [Id(0)] public string P4 { get; set; }
                        [Id(0)] public string P5 { get; set; }
                    }
                    """;

        return VerifyHasNoDiagnostic(code);
    }

    /// <summary>
    /// Verifies that primary-constructor parameter IDs, which the serializer writes in their own section,
    /// are checked for clashes, including the positional ID of a parameter without an [Id] attribute.
    /// </summary>
    [Fact]
    public async Task PrimaryConstructorParameters_WithDuplicatedEffectiveIds_ShouldTriggerDiagnostic()
    {
        var source = """
            [GenerateSerializer]
            public record Explicit([Id(0)] int A, [Id(0)] int B);

            [GenerateSerializer]
            public record Positional([Id(1)] int A, int B);
            """;

        var (diagnostics, _) = await GetDiagnosticsAsync(source, Array.Empty<string>());

        Assert.Equal(4, diagnostics.Length);
        Assert.All(diagnostics, diagnostic => Assert.Equal(IdClashAttributeAnalyzer.RuleId, diagnostic.Id));
        Assert.Equal(["0", "0", "1", "1"], diagnostics.Select(diagnostic => diagnostic.Properties["IdValue"]).Order());
    }

    /// <summary>
    /// Verifies that a primary-constructor parameter and a body member may share an ID,
    /// because the serializer writes the two sections with independent ID spaces.
    /// </summary>
    [Fact]
    public Task PrimaryConstructorParameterAndBodyMember_WithSameId_ShouldNotTriggerDiagnostic()
    {
        var code = """
                    [GenerateSerializer]
                    public record R([Id(0)] int A, [Id(1)] int B)
                    {
                        [Id(0)] public int C { get; set; }
                    }

                    [GenerateSerializer(IncludePrimaryConstructorParameters = false)]
                    public record Excluded(int A, int B)
                    {
                        [Id(1)] public int C { get; set; }
                    }

                    [GenerateSerializer]
                    public record BackingFieldId([field: Id(0)] int A, [Id(0)] int B);
                    """;

        return VerifyHasNoDiagnostic(code);
    }

    [Fact]
    public async Task PartialType_WithAliasedAttributes_ShouldReportExactDuplicateIdLocations()
    {
        const string firstId = "FieldId(7)";
        const string secondId = "global::Orleans.Id(7)";
        var source = $$"""
            using Serializer = Orleans.GenerateSerializerAttribute;
            using FieldId = Orleans.IdAttribute;

            [Serializer]
            public partial class C
            {
                [{{firstId}}] public int First;
                [FieldId(8)] public int Unique;
            }

            public partial class C
            {
                [{{secondId}}] public int Second;
            }
            """;

        var diagnostics = await GetDiagnosticsFullSourceAsync(source);

        Assert.Collection(diagnostics,
            diagnostic => AssertDuplicateId(diagnostic, firstId),
            diagnostic => AssertDuplicateId(diagnostic, secondId));

        void AssertDuplicateId(Diagnostic diagnostic, string attribute)
        {
            Assert.Equal(IdClashAttributeAnalyzer.RuleId, diagnostic.Id);
            Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
            Assert.Equal(new TextSpan(source.IndexOf(attribute, StringComparison.Ordinal), attribute.Length), diagnostic.Location.SourceSpan);
            Assert.Equal("7", diagnostic.Properties["IdValue"]);
        }
    }
}
