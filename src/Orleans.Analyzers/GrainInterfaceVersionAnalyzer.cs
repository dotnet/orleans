#nullable enable

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Text;
using Orleans.CodeGenerator;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace Orleans.Analyzers;

/// <summary>
/// An analyzer that tracks grain interface definitions and their versions.
/// It ensures that interface changes are accompanied by version increments.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed partial class GrainInterfaceVersionAnalyzer : DiagnosticAnalyzer
{
    private const string DiagnosticCategory = "Versioning";

    /// <summary>
    /// The MSBuild property which enables Orleans contract compatibility analysis.
    /// </summary>
    public const string EnableAnalyzerPropertyName = "EnableOrleansContractsAnalyzer";

    /// <summary>
    /// The diagnostic identifier for grain interfaces without an active declaration in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0016 = "ORLEANS0016";

    /// <summary>
    /// The diagnostic identifier for grain interface versions which differ from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0017 = "ORLEANS0017";

    /// <summary>
    /// The diagnostic identifier for grain interface members which are not declared in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0018 = "ORLEANS0018";

    /// <summary>
    /// The diagnostic identifier for removed grain interfaces which are not marked as retired in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0019 = "ORLEANS0019";

    /// <summary>
    /// The diagnostic identifier for a missing OrleansContracts.txt file.
    /// </summary>
    public const string RuleId0020 = "ORLEANS0020";

    /// <summary>
    /// The diagnostic identifier for duplicate grain interface declarations in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0021 = "ORLEANS0021";

    /// <summary>
    /// The diagnostic identifier for grain classes without an active declaration in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0022 = "ORLEANS0022";

    /// <summary>
    /// The diagnostic identifier for grain class identities which differ from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0023 = "ORLEANS0023";

    /// <summary>
    /// The diagnostic identifier for removed grain classes which are not marked as retired in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0024 = "ORLEANS0024";

    /// <summary>
    /// The diagnostic identifier for duplicate grain class declarations in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0025 = "ORLEANS0025";

    /// <summary>
    /// The diagnostic identifier for grain interface members which remain in OrleansContracts.txt after removal from source.
    /// </summary>
    public const string RuleId0027 = "ORLEANS0027";

    /// <summary>
    /// The diagnostic identifier for serializable types whose schema is not recorded, or is out of date, in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0031 = "ORLEANS0031";

    /// <summary>
    /// The diagnostic identifier for serializable types whose serialized base type differs from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0032 = "ORLEANS0032";

    /// <summary>
    /// The diagnostic identifier for serializable types whose primary-constructor serialization layout differs from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0033 = "ORLEANS0033";

    /// <summary>
    /// The diagnostic identifier for serialized fields whose type changed incompatibly from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0034 = "ORLEANS0034";

    /// <summary>
    /// The diagnostic identifier for serialized members whose field identifier or section differs from OrleansContracts.txt.
    /// </summary>
    public const string RuleId0035 = "ORLEANS0035";

    /// <summary>
    /// The diagnostic identifier for removed serializable types which are not marked as retired in OrleansContracts.txt.
    /// </summary>
    public const string RuleId0036 = "ORLEANS0036";

    // Property bag keys for code fixes
    internal const string InterfaceNamePropertyKey = "InterfaceName";
    internal const string MemberNamePropertyKey = "MemberName";
    internal const string MemberWireIdentityPropertyKey = "MemberWireIdentity";
    internal const string ExpectedVersionPropertyKey = "ExpectedVersion";
    internal const string ActualVersionPropertyKey = "ActualVersion";
    internal const string ExpectedSignaturePropertyKey = "ExpectedSignature";
    internal const string ActualSignaturePropertyKey = "ActualSignature";
    internal const string ClassNamePropertyKey = "ClassName";
    internal const string ActualAliasPropertyKey = "ActualAlias";
    internal const string GrainInterfaceTypePropertyKey = "GrainInterfaceType";

    internal const string RetiredPrefix = "*RETIRED*";

    private static readonly DiagnosticDescriptor InterfaceNotDeclaredRule = new(
        id: RuleId0016,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceNotDeclaredTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceNotDeclaredMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceNotDeclaredDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0016));

    private static readonly DiagnosticDescriptor InterfaceVersionMismatchRule = new(
        id: RuleId0017,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceVersionMismatchTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceVersionMismatchMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceVersionMismatchDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0017));

    private static readonly DiagnosticDescriptor MemberNotDeclaredRule = new(
        id: RuleId0018,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberNotDeclaredTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberNotDeclaredMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberNotDeclaredDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0018));

    private static readonly DiagnosticDescriptor RemovedMemberRule = new(
        id: RuleId0027,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberRemovedTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberRemovedMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceMemberRemovedDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0027),
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor RemovedInterfaceNotRetiredRule = new(
        id: RuleId0019,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceRemovedNotRetiredTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceRemovedNotRetiredMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceRemovedNotRetiredDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0019),
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    private static readonly DiagnosticDescriptor OrleansContractsFileMissingRule = new(
        id: RuleId0020,
        title: new LocalizableResourceString(nameof(Resources.OrleansContractsFileMissingTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.OrleansContractsFileMissingMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Info,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.OrleansContractsFileMissingDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0020),
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    internal static readonly DiagnosticDescriptor DuplicateInterfaceDeclarationRule = new(
        id: RuleId0021,
        title: new LocalizableResourceString(nameof(Resources.GrainInterfaceDuplicateDeclarationTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainInterfaceDuplicateDeclarationMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainInterfaceDuplicateDeclarationDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0021));

    private static readonly DiagnosticDescriptor GrainClassNotDeclaredRule = new(
        id: RuleId0022,
        title: new LocalizableResourceString(nameof(Resources.GrainClassNotDeclaredTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainClassNotDeclaredMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainClassNotDeclaredDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0022));

    private static readonly DiagnosticDescriptor GrainClassAliasMismatchRule = new(
        id: RuleId0023,
        title: new LocalizableResourceString(nameof(Resources.GrainClassAliasMismatchTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainClassAliasMismatchMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainClassAliasMismatchDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0023));

    private static readonly DiagnosticDescriptor RemovedGrainClassNotRetiredRule = new(
        id: RuleId0024,
        title: new LocalizableResourceString(nameof(Resources.GrainClassRemovedNotRetiredTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainClassRemovedNotRetiredMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainClassRemovedNotRetiredDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0024),
        customTags: WellKnownDiagnosticTags.CompilationEnd);

    internal static readonly DiagnosticDescriptor DuplicateGrainClassDeclarationRule = new(
        id: RuleId0025,
        title: new LocalizableResourceString(nameof(Resources.GrainClassDuplicateDeclarationTitle), Resources.ResourceManager, typeof(Resources)),
        messageFormat: new LocalizableResourceString(nameof(Resources.GrainClassDuplicateDeclarationMessageFormat), Resources.ResourceManager, typeof(Resources)),
        category: DiagnosticCategory,
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: new LocalizableResourceString(nameof(Resources.GrainClassDuplicateDeclarationDescription), Resources.ResourceManager, typeof(Resources)),
        helpLinkUri: Constants.GetDiagnosticHelpLink(RuleId0025));

    private static readonly DiagnosticDescriptor SerializableTypeNotRecordedRule = CreateSerializableRule(
        RuleId0031,
        nameof(Resources.SerializableTypeNotRecordedTitle),
        nameof(Resources.SerializableTypeNotRecordedMessageFormat),
        nameof(Resources.SerializableTypeNotRecordedDescription));

    private static readonly DiagnosticDescriptor SerializableBaseTypeChangedRule = CreateSerializableRule(
        RuleId0032,
        nameof(Resources.SerializableBaseTypeChangedTitle),
        nameof(Resources.SerializableBaseTypeChangedMessageFormat),
        nameof(Resources.SerializableBaseTypeChangedDescription));

    private static readonly DiagnosticDescriptor SerializableLayoutChangedRule = CreateSerializableRule(
        RuleId0033,
        nameof(Resources.SerializableLayoutChangedTitle),
        nameof(Resources.SerializableLayoutChangedMessageFormat),
        nameof(Resources.SerializableLayoutChangedDescription));

    private static readonly DiagnosticDescriptor SerializableFieldTypeChangedRule = CreateSerializableRule(
        RuleId0034,
        nameof(Resources.SerializableFieldTypeChangedTitle),
        nameof(Resources.SerializableFieldTypeChangedMessageFormat),
        nameof(Resources.SerializableFieldTypeChangedDescription));

    private static readonly DiagnosticDescriptor SerializableFieldIdChangedRule = CreateSerializableRule(
        RuleId0035,
        nameof(Resources.SerializableFieldIdChangedTitle),
        nameof(Resources.SerializableFieldIdChangedMessageFormat),
        nameof(Resources.SerializableFieldIdChangedDescription));

    private static readonly DiagnosticDescriptor RemovedSerializableTypeNotRetiredRule = CreateSerializableRule(
        RuleId0036,
        nameof(Resources.SerializableTypeRemovedNotRetiredTitle),
        nameof(Resources.SerializableTypeRemovedNotRetiredMessageFormat),
        nameof(Resources.SerializableTypeRemovedNotRetiredDescription),
        WellKnownDiagnosticTags.CompilationEnd);

    private static DiagnosticDescriptor CreateSerializableRule(
        string id,
        string titleResource,
        string messageFormatResource,
        string descriptionResource,
        params string[] customTags)
        => new(
            id: id,
            title: new LocalizableResourceString(titleResource, Resources.ResourceManager, typeof(Resources)),
            messageFormat: new LocalizableResourceString(messageFormatResource, Resources.ResourceManager, typeof(Resources)),
            category: DiagnosticCategory,
            defaultSeverity: DiagnosticSeverity.Warning,
            isEnabledByDefault: true,
            description: new LocalizableResourceString(descriptionResource, Resources.ResourceManager, typeof(Resources)),
            helpLinkUri: Constants.GetDiagnosticHelpLink(id),
            customTags: customTags);

    /// <inheritdoc/>
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(
            InterfaceNotDeclaredRule,
            InterfaceVersionMismatchRule,
            MemberNotDeclaredRule,
            RemovedInterfaceNotRetiredRule,
            OrleansContractsFileMissingRule,
            DuplicateInterfaceDeclarationRule,
            GrainClassNotDeclaredRule,
            GrainClassAliasMismatchRule,
            RemovedGrainClassNotRetiredRule,
            DuplicateGrainClassDeclarationRule,
            RemovedMemberRule,
            SerializableTypeNotRecordedRule,
            SerializableBaseTypeChangedRule,
            SerializableLayoutChangedRule,
            SerializableFieldTypeChangedRule,
            SerializableFieldIdChangedRule,
            RemovedSerializableTypeNotRetiredRule);

    /// <inheritdoc/>
    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(OnCompilationStart);
    }

    private void OnCompilationStart(CompilationStartAnalysisContext context)
    {
        if (!context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
                $"build_property.{EnableAnalyzerPropertyName}",
                out var enabled)
            || !string.Equals(enabled, "true", StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        // Try to find the OrleansContracts.txt file
        var grainInterfacesFile = context.Options.AdditionalFiles
            .FirstOrDefault(file =>
                Path.GetFileName(file.Path).Equals(Constants.OrleansContractsFileName, StringComparison.OrdinalIgnoreCase)
                || context.Options.AnalyzerConfigOptionsProvider.GetOptions(file)
                    .TryGetValue("build_metadata.AdditionalFiles.OrleansContractsFile", out var value)
                    && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase));

        GrainInterfaceData? data = null;
        SourceText? sourceText = null;
        List<Diagnostic>? fileParseErrors = null;

        if (grainInterfacesFile is not null)
        {
            sourceText = grainInterfacesFile.GetText(context.CancellationToken);
            if (sourceText is not null)
            {
                (data, fileParseErrors) = GrainInterfaceFileParser.Parse(sourceText, grainInterfacesFile.Path);
            }
        }

        var generateFieldIdsForPublicProperties =
            context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(Constants.GenerateFieldIdsBuildProperty, out var generateFieldIds)
            && IsPublicPropertiesFieldIdStrategy(generateFieldIds);
        var impl = new Impl(context.Compilation, data, grainInterfacesFile, sourceText, fileParseErrors, generateFieldIdsForPublicProperties);

        context.RegisterSymbolAction(impl.AnalyzeNamedType, SymbolKind.NamedType);
        context.RegisterCompilationEndAction(impl.OnCompilationEnd);
    }

    private sealed class Impl
    {
        private readonly GrainInterfaceData? _data;
        private readonly AdditionalText? _grainInterfacesFile;
        private readonly SourceText? _grainInterfacesFileText;
        private readonly List<Diagnostic>? _fileParseErrors;
        private readonly ConcurrentDictionary<string, bool> _visitedInterfaces = new(StringComparer.Ordinal);

        private readonly ConcurrentDictionary<DeclaredGrainInterface, bool> _matchedInterfaces = new();
        private readonly LegacyGrainInterfaceTypeResolver _legacyGrainInterfaceTypes;
        private readonly ConcurrentDictionary<string, bool> _visitedClasses = new(StringComparer.Ordinal);
        private readonly ConcurrentBag<Diagnostic> _removedMemberDiagnostics = new();
        private readonly INamedTypeSymbol? _iAddressableType;
        private readonly INamedTypeSymbol? _aliasAttributeType;
        private readonly INamedTypeSymbol? _versionAttributeType;
        private readonly Compilation _compilation;
        private readonly bool _generateFieldIdsForPublicProperties;
        private readonly ConcurrentDictionary<string, bool> _visitedSerializables = new(StringComparer.Ordinal);
        private Location? _firstContractLocation;

        public Impl(
            Compilation compilation,
            GrainInterfaceData? data,
            AdditionalText? grainInterfacesFile,
            SourceText? grainInterfacesFileText,
            List<Diagnostic>? fileParseErrors,
            bool generateFieldIdsForPublicProperties)
        {
            _data = data;
            _compilation = compilation;
            _generateFieldIdsForPublicProperties = generateFieldIdsForPublicProperties;
            _grainInterfacesFile = grainInterfacesFile;
            _grainInterfacesFileText = grainInterfacesFileText;
            _legacyGrainInterfaceTypes = new LegacyGrainInterfaceTypeResolver(compilation);
            _fileParseErrors = AddLegacyDuplicateDeclarations(fileParseErrors);

            _iAddressableType = compilation.GetTypeByMetadataName(Constants.IAddressibleFullyQualifiedName);
            _aliasAttributeType = compilation.GetTypeByMetadataName(Constants.AliasAttributeFullyQualifiedName);
            _versionAttributeType = compilation.GetTypeByMetadataName(Constants.VersionAttributeFullyQualifiedName);
        }

        public void AnalyzeNamedType(SymbolAnalysisContext context)
        {
            var namedType = (INamedTypeSymbol)context.Symbol;

            if (namedType.TypeKind is TypeKind.Class or TypeKind.Struct && SerializableSchema.HasGenerateSerializerAttribute(namedType))
            {
                AnalyzeSerializableType(context, namedType);
            }

            if (namedType.TypeKind == TypeKind.Class && !namedType.IsAbstract && namedType.IsGrainClass())
            {
                AnalyzeGrainClass(context, namedType);
                return;
            }

            if (namedType.TypeKind != TypeKind.Interface)
            {
                return;
            }

            // Check if this is an RPC contract (extends IAddressable)
            if (!IsRpcContract(namedType))
            {
                return;
            }

            var interfaceName = namedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat)
                .Replace("global::", "");

            // If no file exists, report that interfaces are not being tracked
            if (_data is null)
            {
                _visitedInterfaces.TryAdd(interfaceName, true);
                RecordContractLocation(namedType);
                // We'll report file missing at compilation end
                return;
            }

            // Check if interface is declared in the file
            var grainInterfaceType = GetGrainInterfaceType(namedType);
            var interfaceProperties = ImmutableDictionary<string, string?>.Empty
                .Add(InterfaceNamePropertyKey, interfaceName)
                .Add(GrainInterfaceTypePropertyKey, grainInterfaceType);

            var declaredInterface = FindDeclaredInterface(grainInterfaceType);
            if (declaredInterface is null)
            {
                // Interface not found in file
                var properties = interfaceProperties;

                foreach (var location in namedType.Locations.Where(l => l.IsInSource))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InterfaceNotDeclaredRule,
                        location,
                        properties,
                        interfaceName));
                }
                return;
            }

            _matchedInterfaces.TryAdd(declaredInterface, true);

            // Check if retired
            if (declaredInterface.IsRetired)
            {
                // Interface exists in code but is marked as retired in file
                // This could be a diagnostic, but for now we treat it as a mismatch
                var properties = interfaceProperties;

                foreach (var location in namedType.Locations.Where(l => l.IsInSource))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InterfaceNotDeclaredRule,
                        location,
                        properties,
                        interfaceName));
                }
                return;
            }

            // Check version attribute matches
            var codeVersion = GetVersionFromAttribute(namedType);
            if (codeVersion != declaredInterface.Version)
            {
                var properties = interfaceProperties
                    .Add(ExpectedVersionPropertyKey, declaredInterface.Version.ToString())
                    .Add(ActualVersionPropertyKey, codeVersion.ToString());

                foreach (var location in namedType.Locations.Where(l => l.IsInSource))
                {
                    context.ReportDiagnostic(Diagnostic.Create(
                        InterfaceVersionMismatchRule,
                        location,
                        properties,
                        interfaceName,
                        declaredInterface.Version,
                        codeVersion));
                }
            }

            // Check alias matches
            var codeAlias = GetAliasFromAttribute(namedType);
            if (!string.Equals(codeAlias, declaredInterface.Alias, StringComparison.Ordinal))
            {
                // Alias mismatch - could add a separate diagnostic for this
            }

            var sourceMembers = namedType.GetMembers()
                .OfType<IMethodSymbol>()
                .Where(member => member.MethodKind == MethodKind.Ordinary && !member.IsStatic)
                .ToArray();

            // Check members
            foreach (var member in sourceMembers)
            {
                var declaredMember = declaredInterface.Members.Values
                    .Where(candidate => GrainInterfaceVersionAnalyzer.IsMatchingMember(
                        declaredInterface.Name,
                        candidate.Signature,
                        candidate.WireIdentity,
                        member))
                    .FirstOrDefault();

                if (declaredMember is null)
                {
                    // Member not found - interface has changed
                    var properties = interfaceProperties
                        .Add(MemberNamePropertyKey, GetManifestMethodSignature(member))
                        .Add(MemberWireIdentityPropertyKey, GetMethodWireIdentity(member).ToManifestMetadata());

                    foreach (var location in member.Locations.Where(l => l.IsInSource))
                    {
                        context.ReportDiagnostic(Diagnostic.Create(
                            MemberNotDeclaredRule,
                            location,
                            properties,
                            GetClrMethodSignature(member),
                            GetMethodWireIdentity(member).Value,
                            interfaceName));
                    }
                }
            }

            if (_grainInterfacesFile is not null && _grainInterfacesFileText is { } sourceText)
            {
                foreach (var declaredMember in declaredInterface.Members.Values)
                {
                    if (sourceMembers.Any(member =>
                        GrainInterfaceVersionAnalyzer.IsMatchingHistoricalMember(
                            declaredInterface.Name,
                            declaredMember.Signature,
                            declaredMember.WireIdentity,
                            member)))
                    {
                        continue;
                    }

                    var properties = interfaceProperties
                        .Add(MemberNamePropertyKey, declaredMember.Signature);
                    var declaredMemberLine = GrainInterfaceFileParser.FormatMemberDeclaration(
                        declaredMember.Signature,
                        declaredMember.WireIdentity);
                    _removedMemberDiagnostics.Add(Diagnostic.Create(
                        RemovedMemberRule,
                        declaredMember.GetLocation(sourceText, _grainInterfacesFile.Path),
                        properties,
                        declaredMemberLine,
                        interfaceName));
                }
            }
        }

        public void OnCompilationEnd(CompilationAnalysisContext context)
        {
            // Report file parse errors
            if (_fileParseErrors is not null)
            {
                foreach (var error in _fileParseErrors)
                {
                    context.ReportDiagnostic(error);
                }
            }

            foreach (var diagnostic in _removedMemberDiagnostics)
            {
                context.ReportDiagnostic(diagnostic);
            }

            // Report file missing if any grain interfaces were found but no file exists
            if (_data is null && (_visitedInterfaces.Count > 0 || _visitedClasses.Count > 0 || _visitedSerializables.Count > 0))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    OrleansContractsFileMissingRule,
                    _firstContractLocation ?? Location.None,
                    Constants.OrleansContractsFileName));
            }

            // Check for removed interfaces (in file but not in code)
            if (_data is not null && _grainInterfacesFile is not null)
            {
                if (_grainInterfacesFileText is { } sourceText)
                {
                    foreach (var declaredInterface in _data.Interfaces)
                    {
                        if (declaredInterface.IsRetired)
                        {
                            continue;
                        }

                        if (!_matchedInterfaces.ContainsKey(declaredInterface))
                        {
                            // Interface in file but not in code - needs to be retired
                            var location = declaredInterface.GetLocation(sourceText, _grainInterfacesFile.Path);

                            var properties = ImmutableDictionary<string, string?>.Empty
                                .Add(InterfaceNamePropertyKey, declaredInterface.Name)
                                .Add(GrainInterfaceTypePropertyKey, declaredInterface.GrainInterfaceType);

                            context.ReportDiagnostic(Diagnostic.Create(
                                RemovedInterfaceNotRetiredRule,
                                location,
                                properties,
                                declaredInterface.Name));
                        }
                    }

                    foreach (var declaredClass in _data.Classes)
                    {
                        if (declaredClass.IsRetired || _visitedClasses.ContainsKey(GetDeclarationKey(declaredClass)))
                        {
                            continue;
                        }

                        var location = declaredClass.GetLocation(sourceText, _grainInterfacesFile.Path);
                        var properties = ImmutableDictionary<string, string?>.Empty
                            .Add(ClassNamePropertyKey, declaredClass.Name)
                            .Add(ActualAliasPropertyKey, declaredClass.Alias);

                        context.ReportDiagnostic(Diagnostic.Create(
                            RemovedGrainClassNotRetiredRule,
                            location,
                            properties,
                            declaredClass.Name));
                    }

                    foreach (var declaredType in _data.Serializables)
                    {
                        if (declaredType.IsRetired || _visitedSerializables.ContainsKey(declaredType.Identity))
                        {
                            continue;
                        }

                        context.ReportDiagnostic(Diagnostic.Create(
                            RemovedSerializableTypeNotRetiredRule,
                            declaredType.GetLocation(sourceText, _grainInterfacesFile.Path),
                            declaredType.Name));
                    }
                }
            }
        }

        private void AnalyzeSerializableType(SymbolAnalysisContext context, INamedTypeSymbol namedType)
        {
            if (GetSerializableTypeSchema(_compilation, namedType, _generateFieldIdsForPublicProperties) is not { } schema)
            {
                return;
            }

            _visitedSerializables.TryAdd(schema.Identity, true);
            if (_data is null)
            {
                RecordContractLocation(namedType);
                return;
            }

            var typeLocations = namedType.Locations.Where(location => location.IsInSource).ToArray();
            var declaredType = FindDeclaredSerializable(_data, schema.Identity);
            if (declaredType is null)
            {
                ReportAll(context, SerializableTypeNotRecordedRule, typeLocations, schema.Name);
                return;
            }

            var comparison = CompareSerializableSchema(schema, declaredType);
            if (comparison.BaseTypeChanged)
            {
                ReportAll(context, SerializableBaseTypeChangedRule, typeLocations, schema.Name, declaredType.BaseType ?? "<none>", schema.BaseType ?? "<none>");
            }

            if (comparison.LayoutChanged)
            {
                ReportAll(
                    context,
                    SerializableLayoutChangedRule,
                    typeLocations,
                    schema.Name,
                    FormatLayout(declaredType.IsRecord, declaredType.HasPrimaryConstructorLayout),
                    FormatLayout(schema.IsRecord, schema.HasPrimaryConstructorLayout));
            }

            foreach (var (member, recorded) in comparison.FieldTypeChanges)
            {
                ReportAll(
                    context,
                    SerializableFieldTypeChangedRule,
                    GetMemberLocations(member.Symbol, typeLocations),
                    member.Name,
                    schema.Name,
                    FormatFieldSlot(recorded.IsPrimary, recorded.Id),
                    recorded.TypeName,
                    member.TypeName);
            }

            foreach (var (member, recorded) in comparison.FieldIdChanges)
            {
                ReportAll(
                    context,
                    SerializableFieldIdChangedRule,
                    GetMemberLocations(member.Symbol, typeLocations),
                    member.Name,
                    schema.Name,
                    FormatFieldSlot(recorded.IsPrimary, recorded.Id),
                    FormatFieldSlot(member.IsPrimary, member.Id));
            }

            if (comparison.IsOutOfDate && !comparison.HasBreakingChanges)
            {
                ReportAll(context, SerializableTypeNotRecordedRule, typeLocations, schema.Name);
            }

            static string FormatLayout(bool isRecord, bool hasPrimaryConstructorLayout)
                => (isRecord ? "a record" : "a non-record type")
                    + (hasPrimaryConstructorLayout ? " with primary-constructor and body sections" : " with a body section only");

            static string FormatFieldSlot(bool isPrimary, uint id)
                => isPrimary ? $"primary-constructor ID {id}" : $"ID {id}";

            static void ReportAll(SymbolAnalysisContext context, DiagnosticDescriptor rule, IEnumerable<Location> locations, params object?[] arguments)
            {
                foreach (var location in locations)
                {
                    context.ReportDiagnostic(Diagnostic.Create(rule, location, arguments));
                }
            }

            static Location[] GetMemberLocations(ISymbol member, Location[] typeLocations)
            {
                var symbol = member is IFieldSymbol { AssociatedSymbol: { } associated } ? associated : member;
                var locations = symbol.Locations.Where(location => location.IsInSource).ToArray();
                return locations.Length > 0 ? locations : typeLocations;
            }
        }

        private void AnalyzeGrainClass(SymbolAnalysisContext context, INamedTypeSymbol namedType)
        {
            var className = namedType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");

            if (_data is null)
            {
                _visitedClasses.TryAdd(className, true);
                RecordContractLocation(namedType);
                return;
            }

            var codeAlias = GetGrainType(namedType);
            var declaredClass = FindDeclaredClass(className, codeAlias);
            if (declaredClass is null || declaredClass.IsRetired)
            {
                _visitedClasses.TryAdd(className, true);
                var properties = ImmutableDictionary<string, string?>.Empty.Add(ClassNamePropertyKey, className);
                foreach (var location in namedType.Locations.Where(location => location.IsInSource))
                {
                    context.ReportDiagnostic(Diagnostic.Create(GrainClassNotDeclaredRule, location, properties, className));
                }

                return;
            }

            _visitedClasses.TryAdd(GetDeclarationKey(declaredClass), true);
            if (declaredClass.Alias is null
                || string.Equals(codeAlias, declaredClass.Alias, StringComparison.Ordinal))
            {
                return;
            }

            var aliasProperties = ImmutableDictionary<string, string?>.Empty
                .Add(ClassNamePropertyKey, className)
                .Add(ActualAliasPropertyKey, codeAlias);
            foreach (var location in namedType.Locations.Where(location => location.IsInSource))
            {
                context.ReportDiagnostic(Diagnostic.Create(
                    GrainClassAliasMismatchRule,
                    location,
                    aliasProperties,
                    className,
                    declaredClass.Alias ?? "<none>",
                    codeAlias ?? "<none>"));
            }
        }

        private bool IsRpcContract(INamedTypeSymbol type)
        {
            if (_iAddressableType is null)
            {
                return false;
            }

            return !SymbolEqualityComparer.Default.Equals(type, _iAddressableType)
                && type.AllInterfaces.Any(i => SymbolEqualityComparer.Default.Equals(i, _iAddressableType));
        }

        private void RecordContractLocation(INamedTypeSymbol type)
        {
            var location = type.Locations.FirstOrDefault(candidate => candidate.IsInSource);
            if (location is not null)
            {
                Interlocked.CompareExchange(ref _firstContractLocation, location, null);
            }
        }

        private DeclaredGrainInterface? FindDeclaredInterface(string grainInterfaceType)
        {
            return _data!.Interfaces.FirstOrDefault(candidate =>
                    string.Equals(candidate.GrainInterfaceType, grainInterfaceType, StringComparison.Ordinal))
                ?? _data.Interfaces.FirstOrDefault(candidate =>
                    candidate.GrainInterfaceType is null
                    && string.Equals(
                        _legacyGrainInterfaceTypes.Resolve(candidate.Name),
                        grainInterfaceType,
                        StringComparison.Ordinal));
        }

        // Parsing compares legacy declarations only with each other, since their identities depend on source types.
        private List<Diagnostic>? AddLegacyDuplicateDeclarations(List<Diagnostic>? errors)
        {
            if (_data is null || _grainInterfacesFile is null || _grainInterfacesFileText is null)
            {
                return errors;
            }

            foreach (var legacy in _data.Interfaces.Where(declaration => declaration.GrainInterfaceType is null))
            {
                var grainInterfaceType = _legacyGrainInterfaceTypes.Resolve(legacy.Name);
                foreach (var recorded in _data.Interfaces.Where(declaration =>
                    string.Equals(declaration.GrainInterfaceType, grainInterfaceType, StringComparison.Ordinal)))
                {
                    // Report the later declaration, as parsing does.
                    var duplicate = legacy.Span.Start > recorded.Span.Start ? legacy : recorded;
                    errors ??= new List<Diagnostic>();
                    errors.Add(Diagnostic.Create(
                        DuplicateInterfaceDeclarationRule,
                        duplicate.GetLocation(_grainInterfacesFileText, _grainInterfacesFile.Path),
                        duplicate.Name));
                }
            }

            return errors;
        }

        private DeclaredGrainClass? FindDeclaredClass(string className, string? alias)
        {
            if (alias is not null)
            {
                var stableMatch = _data!.Classes.FirstOrDefault(candidate =>
                    string.Equals(GetDeclarationKey(candidate), alias, StringComparison.Ordinal));
                if (stableMatch is not null)
                {
                    return stableMatch;
                }

                return _data.Classes.FirstOrDefault(candidate =>
                    string.Equals(candidate.Name, className, StringComparison.Ordinal));
            }

            return _data!.Classes.FirstOrDefault(candidate =>
                string.Equals(candidate.Name, className, StringComparison.Ordinal));
        }

        private static string GetDeclarationKey(DeclaredGrainClass declaration)
            => declaration.Alias ?? GetDefaultGrainType(declaration.Name);

        private ushort GetVersionFromAttribute(INamedTypeSymbol type)
        {
            if (_versionAttributeType is null)
            {
                return 0;
            }

            foreach (var attribute in type.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _versionAttributeType))
                {
                    if (attribute.ConstructorArguments.Length > 0 &&
                        attribute.ConstructorArguments[0].Value is ushort version)
                    {
                        return version;
                    }
                }
            }

            return 0;
        }

        private string? GetAliasFromAttribute(ISymbol symbol)
        {
            if (_aliasAttributeType is null)
            {
                return null;
            }

            foreach (var attribute in symbol.GetAttributes())
            {
                if (SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, _aliasAttributeType))
                {
                    if (attribute.ConstructorArguments.Length > 0 &&
                        attribute.ConstructorArguments[0].Value is string alias)
                    {
                        return alias;
                    }
                }
            }

            return null;
        }

    }

    internal static string GetGrainType(INamedTypeSymbol type)
    {
        if (GetStringAttributeValue(type, Constants.GrainTypeAttributeFullyQualifiedName) is { } grainType)
        {
            return grainType;
        }

        return GetDefaultGrainType(type);
    }

    internal static string GetDefaultGrainType(INamedTypeSymbol type)
    {
        var name = type.Name.ToLowerInvariant();

        const string GrainSuffix = "grain";
        if (name.EndsWith(GrainSuffix, StringComparison.Ordinal) && name.Length > GrainSuffix.Length)
        {
            name = name.Substring(0, name.Length - GrainSuffix.Length);
        }

        var arity = 0;
        for (var current = type; current is not null; current = current.ContainingType)
        {
            arity += current.Arity;
        }

        return arity > 0 ? $"{name}`{arity}" : name;
    }

    internal static string GetDefaultGrainType(string typeName)
    {
        var simpleNameStart = typeName.LastIndexOf('.') + 1;
        var simpleName = typeName.Substring(simpleNameStart);
        var genericStart = simpleName.IndexOf('<');
        if (genericStart >= 0)
        {
            simpleName = simpleName.Substring(0, genericStart);
        }

        var name = simpleName.ToLowerInvariant();
        const string GrainSuffix = "grain";
        if (name.EndsWith(GrainSuffix, StringComparison.Ordinal) && name.Length > GrainSuffix.Length)
        {
            name = name.Substring(0, name.Length - GrainSuffix.Length);
        }

        var arity = 0;
        var searchIndex = 0;
        while ((genericStart = typeName.IndexOf('<', searchIndex)) >= 0)
        {
            var genericEnd = typeName.IndexOf('>', genericStart + 1);
            if (genericEnd < 0)
            {
                break;
            }

            arity++;
            for (var index = genericStart + 1; index < genericEnd; index++)
            {
                if (typeName[index] == ',')
                {
                    arity++;
                }
            }

            searchIndex = genericEnd + 1;
        }

        return arity > 0 ? $"{name}`{arity}" : name;
    }

    internal static string GetGrainInterfaceType(INamedTypeSymbol type)
    {
        if (GetStringAttributeValue(type, Constants.GrainInterfaceTypeAttributeFullyQualifiedName) is { } grainInterfaceType)
        {
            return grainInterfaceType;
        }

        return GetGrainInterfaceTypeByConvention(type);
    }

    /// <summary>
    /// Mirrors <c>GrainInterfaceTypeResolver.GetGrainInterfaceTypeByConvention</c>, whose type formatting substitutes
    /// the <c>[Alias]</c> of the interface, or of a containing type, for its CLR name.
    /// </summary>
    private static string GetGrainInterfaceTypeByConvention(INamedTypeSymbol type)
    {
        if (GetStringAttributeValue(type, Constants.AliasAttributeFullyQualifiedName) is { } alias)
        {
            return alias;
        }

        if (type.ContainingType is { } containingType)
        {
            return $"{GetGrainInterfaceTypeByConvention(containingType)}+{type.MetadataName}";
        }

        return GetDefaultGrainInterfaceType(type);
    }

    /// <summary>
    /// Gets the grain interface type when it differs from the CLR naming convention, or <see langword="null"/> otherwise.
    /// </summary>
    internal static string? GetNonDefaultGrainInterfaceType(INamedTypeSymbol type)
    {
        var grainInterfaceType = GetGrainInterfaceType(type);
        return GetStringAttributeValue(type, Constants.GrainInterfaceTypeAttributeFullyQualifiedName) is not null
            || !string.Equals(grainInterfaceType, GetDefaultGrainInterfaceType(type), StringComparison.Ordinal)
                ? grainInterfaceType
                : null;
    }

    internal static string GetDefaultGrainInterfaceType(INamedTypeSymbol type)
    {
        if (type.ContainingType is { } containingType)
        {
            return $"{GetDefaultGrainInterfaceType(containingType)}+{type.MetadataName}";
        }

        return type.ContainingNamespace.IsGlobalNamespace
            ? type.MetadataName
            : $"{type.ContainingNamespace.ToDisplayString()}.{type.MetadataName}";
    }

    internal static string GetDefaultGrainInterfaceType(string typeName)
    {
        var segments = typeName.Split('.');
        var firstGenericSegment = Array.FindIndex(segments, segment => segment.IndexOf('<') >= 0);
        if (firstGenericSegment < 0)
        {
            return typeName;
        }

        for (var index = firstGenericSegment; index < segments.Length; index++)
        {
            var genericStart = segments[index].IndexOf('<');
            if (genericStart < 0)
            {
                continue;
            }

            var genericEnd = segments[index].LastIndexOf('>');
            var arity = 1;
            for (var characterIndex = genericStart + 1; characterIndex < genericEnd; characterIndex++)
            {
                if (segments[index][characterIndex] == ',')
                {
                    arity++;
                }
            }

            segments[index] = $"{segments[index].Substring(0, genericStart)}`{arity}";
        }

        return string.Join(".", segments.Take(firstGenericSegment))
            + (firstGenericSegment > 0 ? "." : string.Empty)
            + string.Join("+", segments.Skip(firstGenericSegment));
    }

    internal static string GetMethodSignature(IMethodSymbol method)
    {
        var identity = GetMethodWireIdentity(method);
        return GetMethodSignature(method, identity.Value);
    }

    private static string GetMethodSignature(IMethodSymbol method, object methodId)
    {
        var sb = new StringBuilder();
        sb.Append(methodId);
        if (method.Arity > 0)
        {
            sb.Append('`');
            sb.Append(method.Arity);
        }
        sb.Append('(');

        for (int i = 0; i < method.Parameters.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(GetContractTypeName(method.Parameters[i].Type));
        }

        sb.Append(')');
        sb.Append(" -> ");
        sb.Append(GetContractTypeName(method.ReturnType));

        return sb.ToString();
    }

    internal static string GetManifestMethodSignature(IMethodSymbol method)
        => GetMethodSignature(method, method.Name);

    internal static MethodWireIdentity GetMethodWireIdentity(IMethodSymbol method)
    {
        if (GetAttributeValue(method, Constants.IdAttributeFullyQualifiedName) is { } methodId)
        {
            return new MethodWireIdentity(Convert.ToString(methodId, CultureInfo.InvariantCulture)!);
        }

        if (GetStringAttributeValue(method, Constants.AliasAttributeFullyQualifiedName) is { } methodAlias)
        {
            return new MethodWireIdentity(methodAlias);
        }

        return new MethodWireIdentity(MethodIdProvider.Create(method));
    }

    internal static string GetClrMethodSignature(IMethodSymbol method)
    {
        var sb = new StringBuilder();
        sb.Append(method.ContainingType.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", ""));
        sb.Append('.');
        sb.Append(method.Name);
        if (method.Arity > 0)
        {
            sb.Append('<');
            sb.Append(string.Join(", ", method.TypeParameters.Select(parameter => parameter.Name)));
            sb.Append('>');
        }
        sb.Append('(');

        for (var i = 0; i < method.Parameters.Length; i++)
        {
            if (i > 0) sb.Append(", ");
            sb.Append(method.Parameters[i].Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
            sb.Append(' ');
            sb.Append(method.Parameters[i].Name);
        }

        sb.Append(") -> ");
        sb.Append(method.ReturnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        return sb.ToString();
    }

    internal static bool IdentityDiffersFromClrName(string? identity, INamedTypeSymbol type)
    {
        if (identity is null)
        {
            return false;
        }

        var fullName = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat).Replace("global::", "");
        return !string.Equals(identity, type.Name, StringComparison.Ordinal)
            && !string.Equals(identity, type.MetadataName, StringComparison.Ordinal)
            && !string.Equals(identity, fullName, StringComparison.Ordinal);
    }

    internal static string NormalizeStoredMemberSignature(string signature, string interfaceName)
    {
        var result = signature;
        if (result.StartsWith($"{interfaceName}.", StringComparison.Ordinal))
        {
            result = result.Substring(interfaceName.Length + 1);
        }

        result = Regex.Replace(result, @"^grain-interface\(""[^""]+""\)\.", "");
        return Regex.Replace(result, @"alias\(""([^""]+)""\)", "$1");
    }

    internal static bool IsMatchingMember(
        string declaredInterfaceName,
        string storedSignature,
        MethodWireIdentity storedWireIdentity,
        IMethodSymbol member)
    {
        var sourceWireIdentity = GetMethodWireIdentity(member);
        return string.Equals(
                storedWireIdentity.Value,
                sourceWireIdentity.Value,
                StringComparison.Ordinal)
            && string.Equals(
                GrainInterfaceFileParser.GetMethodAritySuffix(storedSignature),
                GrainInterfaceFileParser.GetMethodAritySuffix(GetManifestMethodSignature(member)),
                StringComparison.Ordinal)
            && string.Equals(
                GetSignatureSuffix(storedSignature),
                GetSignatureSuffix(GetManifestMethodSignature(member)),
                StringComparison.Ordinal);
    }

    internal static bool IsMatchingHistoricalMember(
        string declaredInterfaceName,
        string storedSignature,
        MethodWireIdentity storedWireIdentity,
        IMethodSymbol member)
    {
        return IsMatchingMember(declaredInterfaceName, storedSignature, storedWireIdentity, member);
    }

    private static string GetSignatureSuffix(string signature)
    {
        var parameterListStart = signature.IndexOf('(');
        return parameterListStart < 0 ? signature : signature.Substring(parameterListStart);
    }

    private static string GetContractTypeName(
        ITypeSymbol type,
        bool stripNullableReferenceAnnotations = false,
        bool canonicalizeForSerialization = false)
    {
        if (type is IArrayTypeSymbol array)
        {
            return $"{GetContractTypeName(array.ElementType, stripNullableReferenceAnnotations, canonicalizeForSerialization)}[{new string(',', array.Rank - 1)}]";
        }

        if (type is ITypeParameterSymbol typeParameter)
        {
            if (canonicalizeForSerialization)
            {
                var depth = 0;
                for (var containing = typeParameter.ContainingType?.ContainingType; containing is not null; containing = containing.ContainingType)
                {
                    depth++;
                }

                // Brackets cannot occur in a type alias, so a parameter cannot collide with an aliased type.
                return $"[!{depth}:{typeParameter.Ordinal}]";
            }

            return typeParameter.Name;
        }

        if (stripNullableReferenceAnnotations && type.IsReferenceType)
        {
            type = type.WithNullableAnnotation(NullableAnnotation.None);
        }

        if (type is not INamedTypeSymbol namedType)
        {
            return type.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }

        if (namedType.IsTupleType)
        {
            return $"({string.Join(", ", namedType.TupleElements.Select(element => GetContractTypeName(element.Type, stripNullableReferenceAnnotations, canonicalizeForSerialization)))})";
        }

        var alias = GetStringAttributeValue(namedType.OriginalDefinition, Constants.AliasAttributeFullyQualifiedName);
        if (canonicalizeForSerialization)
        {
            if (namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
            {
                return $"{GetContractTypeName(namedType.TypeArguments[0], stripNullableReferenceAnnotations, canonicalizeForSerialization)}?";
            }

            if (namedType.SpecialType != SpecialType.None && namedType.TypeArguments.IsEmpty)
            {
                return namedType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
            }

            var containingTypes = new Stack<INamedTypeSymbol>();
            for (INamedTypeSymbol? current = namedType; current is not null; current = current.ContainingType)
            {
                containingTypes.Push(current);
            }

            var arguments = string.Join(", ", containingTypes.SelectMany(current => current.TypeArguments)
                .Select(argument => GetContractTypeName(argument, stripNullableReferenceAnnotations, canonicalizeForSerialization)));
            var identity = alias ?? GetDefaultGrainInterfaceType(namedType);
            return arguments.Length == 0 ? identity : $"{identity}<{arguments}>";
        }

        var typeArguments = string.Join(", ", namedType.TypeArguments.Select(argument => GetContractTypeName(argument, stripNullableReferenceAnnotations)));
        if (alias is not null)
        {
            return namedType.TypeArguments.IsEmpty
                ? alias
                : $"{alias}<{typeArguments}>";
        }

        if (namedType is
            {
                Name: "Task" or "ValueTask",
                ContainingNamespace: { } containingNamespace
            }
            && containingNamespace.ToDisplayString() == "System.Threading.Tasks")
        {
            if (namedType.TypeArguments.IsEmpty)
            {
                return namedType.Name;
            }

            return $"{namedType.Name}<{typeArguments}>";
        }

        if (namedType.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T)
        {
            return $"{GetContractTypeName(namedType.TypeArguments[0], stripNullableReferenceAnnotations)}?";
        }

        if (namedType.TypeArguments.IsEmpty)
        {
            return namedType.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        }

        var genericName = namedType.ConstructedFrom.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat);
        var typeArgumentStart = genericName.IndexOf('<');
        if (typeArgumentStart >= 0)
        {
            genericName = genericName.Substring(0, typeArgumentStart);
        }

        return $"{genericName}<{typeArguments}>";
    }

    internal static bool IsPublicPropertiesFieldIdStrategy(string value)
    {
        // Mirrors Enum.TryParse<GenerateFieldIds>, which the code generator uses for this property.
        value = value.Trim();
        return string.Equals(value, "PublicProperties", StringComparison.Ordinal)
            || int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) && number == 1;
    }

    /// <summary>
    /// Gets the serialization schema of a source type annotated with <c>[GenerateSerializer]</c>, as recorded in OrleansContracts.txt.
    /// </summary>
    internal static SerializableTypeSchema? GetSerializableTypeSchema(
        Compilation compilation,
        INamedTypeSymbol type,
        bool generateFieldIdsForPublicProperties)
    {
        if (!type.Locations.Any(location => location.IsInSource)
            || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)
            || SerializableSchema.GetLayout(type, generateFieldIdsForPublicProperties) is not { } layout)
        {
            return null;
        }

        var fields = layout.Members
            .Select(member => new SerializableFieldSchema(
                member.IsPrimaryConstructorMember,
                member.Id,
                member.Name,
                GetContractTypeName(member.Type, stripNullableReferenceAnnotations: true, canonicalizeForSerialization: true),
                member.Symbol))
            .ToImmutableArray();
        return new SerializableTypeSchema(
            GetDefaultGrainInterfaceType(type),
            GetStringAttributeValue(type, Constants.AliasAttributeFullyQualifiedName),
            layout.ComplexBaseType is { } baseType ? GetContractTypeName(baseType, stripNullableReferenceAnnotations: true, canonicalizeForSerialization: true) : null,
            layout.IncludesPrimaryConstructorParameters,
            type.IsRecord,
            fields);
    }

    internal static DeclaredSerializableType? FindDeclaredSerializable(GrainInterfaceData data, string identity)
        => data.Serializables.FirstOrDefault(candidate => !candidate.IsRetired && candidate.Identity == identity)
            ?? data.Serializables.FirstOrDefault(candidate => candidate.Identity == identity);

    /// <summary>
    /// Compares a type's current serialization schema with the schema recorded in OrleansContracts.txt.
    /// </summary>
    internal static SerializableSchemaComparison CompareSerializableSchema(SerializableTypeSchema schema, DeclaredSerializableType declared)
    {
        var comparison = new SerializableSchemaComparison();

        // Retired types can still exist in persisted data and constrain reintroductions.
        comparison.BaseTypeChanged = !string.Equals(declared.BaseType, schema.BaseType, StringComparison.Ordinal);
        comparison.LayoutChanged = declared.HasPrimaryConstructorLayout != schema.HasPrimaryConstructorLayout
            || declared.IsRecord != schema.IsRecord;

        var activeFields = declared.IsRetired
            ? new List<DeclaredSerializableField>()
            : declared.Fields.Where(field => !field.IsRetired).ToList();
        foreach (var field in schema.Fields)
        {
            if (declared.Fields.FirstOrDefault(recorded => recorded.IsPrimary == field.IsPrimary
                    && recorded.Id == field.Id
                    && !IsCompatibleFieldType(recorded.TypeName, field.TypeName)) is { } incompatible)
            {
                comparison.FieldTypeChanges.Add((field, incompatible));
            }

            var recordedByName = activeFields.Where(recorded => recorded.Name == field.Name).ToList();
            if (recordedByName.Count > 0 && !recordedByName.Any(recorded => recorded.IsPrimary == field.IsPrimary && recorded.Id == field.Id))
            {
                comparison.FieldIdChanges.Add((field, recordedByName[0]));
            }
        }

        comparison.IsOutOfDate = declared.IsRetired
            || schema.Fields.Any(field => !activeFields.Any(recorded => recorded.IsPrimary == field.IsPrimary
                && recorded.Id == field.Id
                && recorded.Name == field.Name
                && recorded.TypeName == field.TypeName))
            || activeFields.Any(recorded => !schema.Fields.Any(field => field.IsPrimary == recorded.IsPrimary && field.Id == recorded.Id));
        return comparison;
    }

    /// <summary>
    /// Gets whether a serialized field can change from one recorded type to another while remaining readable,
    /// following the documented numeric widening and narrowing rules.
    /// </summary>
    internal static bool IsCompatibleFieldType(string recorded, string current)
    {
        // Nullable value types can encode null, which the underlying type's codec cannot read.
        if (recorded.EndsWith("?", StringComparison.Ordinal) != current.EndsWith("?", StringComparison.Ordinal))
        {
            return false;
        }

        recorded = recorded.TrimEnd('?');
        current = current.TrimEnd('?');
        if (string.Equals(recorded, current, StringComparison.Ordinal))
        {
            return true;
        }

        var recordedFamily = GetNumericFamily(recorded);
        return recordedFamily != 0 && recordedFamily == GetNumericFamily(current);

        static int GetNumericFamily(string typeName) => typeName switch
        {
            "byte" or "ushort" or "uint" or "ulong" or "System.UInt128" or "UInt128" => 1,
            "sbyte" or "short" or "int" or "long" or "System.Int128" or "Int128" => 2,
            "System.Half" or "Half" or "float" or "double" or "decimal" => 3,
            _ => 0,
        };
    }

    private static object? GetAttributeValue(ISymbol symbol, string attributeName)
        => symbol.GetAttributes()
            .FirstOrDefault(attribute => string.Equals(attribute.AttributeClass?.ToDisplayString(), attributeName, StringComparison.Ordinal))
            ?.ConstructorArguments.FirstOrDefault().Value;

    private static string? GetStringAttributeValue(ISymbol symbol, string attributeName)
        => GetAttributeValue(symbol, attributeName) as string;
}

/// <summary>
/// Resolves the grain interface type described by a legacy declaration, which records only a CLR name.
/// </summary>
/// <remarks>
/// A CLR name cannot distinguish nested types from namespaces, so the name is resolved against the source interface
/// it denotes, and the identity is derived from the name alone only when no such interface exists.
/// </remarks>
internal sealed class LegacyGrainInterfaceTypeResolver
{
    private readonly IAssemblySymbol _assembly;
    private readonly ConcurrentDictionary<string, string> _grainInterfaceTypes = new(StringComparer.Ordinal);

    public LegacyGrainInterfaceTypeResolver(Compilation compilation)
    {
        _assembly = compilation.Assembly;
    }

    public string Resolve(string declaredName)
        => _grainInterfaceTypes.GetOrAdd(
            declaredName,
            name => FindSourceInterface(name) is { } type
                ? GrainInterfaceVersionAnalyzer.GetDefaultGrainInterfaceType(type)
                : GrainInterfaceVersionAnalyzer.GetDefaultGrainInterfaceType(name));

    private INamedTypeSymbol? FindSourceInterface(string declaredName)
    {
        var segments = declaredName.Split('.');

        // Try each split between namespace and (possibly nested) type names, longest namespace first.
        for (var namespaceLength = segments.Length - 1; namespaceLength >= 0; namespaceLength--)
        {
            if (segments.Take(namespaceLength).Any(segment => segment.IndexOf('<') >= 0))
            {
                continue;
            }

            var typeName = string.Join("+", segments.Skip(namespaceLength).Select(GetMetadataName));
            var metadataName = namespaceLength == 0
                ? typeName
                : $"{string.Join(".", segments.Take(namespaceLength))}.{typeName}";
            if (_assembly.GetTypeByMetadataName(metadataName) is { TypeKind: TypeKind.Interface } type)
            {
                return type;
            }
        }

        return null;
    }

    private static string GetMetadataName(string segment)
    {
        var genericStart = segment.IndexOf('<');
        return genericStart < 0
            ? segment
            : $"{segment.Substring(0, genericStart)}`{segment.Count(character => character == ',') + 1}";
    }
}

/// <summary>
/// Represents the parsed data from an OrleansContracts.txt file.
/// </summary>
internal sealed class GrainInterfaceData
{
    public List<DeclaredGrainInterface> Interfaces { get; } = new();

    public List<DeclaredGrainClass> Classes { get; } = new();

    public List<DeclaredSerializableType> Serializables { get; } = new();
}

/// <summary>
/// The current serialization schema of a source type annotated with <c>[GenerateSerializer]</c>.
/// </summary>
internal sealed record SerializableTypeSchema(
    string Name,
    string? Alias,
    string? BaseType,
    bool HasPrimaryConstructorLayout,
    bool IsRecord,
    ImmutableArray<SerializableFieldSchema> Fields)
{
    /// <summary>
    /// Gets the identity which matches the type with its recorded schema: its <c>[Alias]</c>, which survives renames, or its name.
    /// </summary>
    public string Identity => Alias ?? Name;
}

/// <summary>
/// A serialized field of a <see cref="SerializableTypeSchema"/>.
/// </summary>
internal readonly record struct SerializableFieldSchema(bool IsPrimary, uint Id, string Name, string TypeName, ISymbol Symbol);

/// <summary>
/// The differences between a type's current serialization schema and its recorded schema.
/// </summary>
internal sealed class SerializableSchemaComparison
{
    public bool BaseTypeChanged { get; set; }

    public bool LayoutChanged { get; set; }

    public List<(SerializableFieldSchema Field, DeclaredSerializableField Recorded)> FieldTypeChanges { get; } = new();

    public List<(SerializableFieldSchema Field, DeclaredSerializableField Recorded)> FieldIdChanges { get; } = new();

    /// <summary>
    /// Gets or sets whether the recorded schema omits current fields or lists fields which no longer exist.
    /// </summary>
    public bool IsOutOfDate { get; set; }

    /// <summary>
    /// Gets whether the current schema cannot read data written with the recorded schema.
    /// </summary>
    public bool HasBreakingChanges => BaseTypeChanged || LayoutChanged || FieldTypeChanges.Count > 0 || FieldIdChanges.Count > 0;
}

/// <summary>
/// Represents a declared serializable type in the OrleansContracts.txt file.
/// </summary>
internal sealed class DeclaredSerializableType
{
    public DeclaredSerializableType(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public string? Alias { get; set; }

    public string Identity => Alias ?? Name;

    public bool IsRetired { get; set; }

    public string? BaseType { get; set; }

    public bool HasPrimaryConstructorLayout { get; set; }

    public bool IsRecord { get; set; }

    public List<DeclaredSerializableField> Fields { get; } = new();

    public TextSpan Span { get; set; }

    public Location GetLocation(SourceText sourceText, string filePath)
    {
        var lineSpan = sourceText.Lines.GetLinePositionSpan(Span);
        return Location.Create(filePath, Span, lineSpan);
    }
}

/// <summary>
/// Represents a declared serialized field in the OrleansContracts.txt file.
/// </summary>
internal sealed record DeclaredSerializableField(bool IsPrimary, uint Id, string Name, string TypeName, bool IsRetired);

/// <summary>
/// Represents a declared grain interface in the OrleansContracts.txt file.
/// </summary>
internal sealed class DeclaredGrainInterface
{
    public DeclaredGrainInterface(string name)
    {
        Name = name;
    }

    public string Name { get; }
    public string? Alias { get; set; }

    public string? GrainInterfaceType { get; set; }
    public ushort Version { get; set; }
    public bool IsRetired { get; set; }
    public TextSpan Span { get; set; }
    public Dictionary<string, DeclaredGrainMember> Members { get; } = new Dictionary<string, DeclaredGrainMember>(StringComparer.Ordinal);

    public Location GetLocation(SourceText sourceText, string filePath)
    {
        var lineSpan = sourceText.Lines.GetLinePositionSpan(Span);
        return Location.Create(filePath, Span, lineSpan);
    }
}

/// <summary>
/// Represents a declared grain interface member in the OrleansContracts.txt file.
/// </summary>
internal sealed class DeclaredGrainMember
{
    public DeclaredGrainMember(string signature, MethodWireIdentity wireIdentity)
    {
        Signature = signature;
        WireIdentity = wireIdentity;
    }

    public string Signature { get; }
    public MethodWireIdentity WireIdentity { get; }
    public TextSpan Span { get; set; }

    public Location GetLocation(SourceText sourceText, string filePath)
    {
        var lineSpan = sourceText.Lines.GetLinePositionSpan(Span);
        return Location.Create(filePath, Span, lineSpan);
    }
}

internal readonly struct MethodWireIdentity
{
    public MethodWireIdentity(string value)
    {
        Value = value;
    }

    public string Value { get; }

    public string ToManifestMetadata()
    {
        var result = new StringBuilder(Value.Length);
        foreach (var character in Value)
        {
            result.Append(character switch
            {
                '\\' => @"\\",
                ':' => @"\:",
                '#' => @"\#",
                ' ' => @"\s",
                '\r' => @"\r",
                '\n' => @"\n",
                '\t' => @"\t",
                _ when char.IsControl(character) || char.IsWhiteSpace(character)
                    => $"\\u{((int)character).ToString("X4", CultureInfo.InvariantCulture)}",
                _ => character.ToString()
            });
        }

        return result.ToString();
    }

}

/// <summary>
/// Represents a declared grain class in the OrleansContracts.txt file.
/// </summary>
internal sealed class DeclaredGrainClass
{
    public DeclaredGrainClass(string name)
    {
        Name = name;
    }

    public string Name { get; }

    public string? Alias { get; set; }

    public bool IsRetired { get; set; }

    public TextSpan Span { get; set; }

    public Location GetLocation(SourceText sourceText, string filePath)
    {
        var lineSpan = sourceText.Lines.GetLinePositionSpan(Span);
        return Location.Create(filePath, Span, lineSpan);
    }
}

/// <summary>
/// Parses OrleansContracts.txt files.
/// </summary>
internal static class GrainInterfaceFileParser
{
    // Regex patterns for parsing
    // Interface line: interface [GrainInterfaceType("x")] Namespace.IInterface<T> [Version(N)]
    // Or with retired: *RETIRED* interface [GrainInterfaceType("x")] Namespace.IInterface<T> [Version(N)]
    // The name can include generic type parameters like IMyGrain<T> or IMyGrain<TKey, TValue>
    private static readonly Regex InterfacePattern = new(
        @"^(?<retired>\*RETIRED\*\s*)?(?:interface\s+)?(\[GrainInterfaceType\(""(?<grainInterfaceType>[^""]+)""\)\]\s*)?(\[Alias\(""(?<alias>[^""]+)""\)\]\s*)?(?<name>[\w]+(?:<[\w,\s]+>)?(?:\.[\w]+(?:<[\w,\s]+>)?)*)\s*\[Version\((?<version>\d+)\)\]$",
        RegexOptions.Compiled);

    // Grain class line: class [GrainType("x")] Namespace.GrainClass
    // Or with retired: *RETIRED* class [GrainType("x")] Namespace.GrainClass
    private static readonly Regex GrainClassPattern = new(
        @"^(?<retired>\*RETIRED\*\s*)?class\s+(\[(?:GrainType|Alias)\(""(?<alias>[^""]+)""\)\]\s*)?(?<name>[\w]+(?:<[\w,\s]+>)?(?:\.[\w]+(?:<[\w,\s]+>)?)*)$",
        RegexOptions.Compiled);

    // Member line: 0123ABCD: Method(params) -> ReturnType
    // The value is the effective wire identity, independent of how source declares it.
    private static readonly Regex MemberPattern = new(
        @"^(?<signature>.+\(.*\)\s*->\s*.+)$",
        RegexOptions.Compiled);

    // Serializable type line: serializable [Alias("x")] Namespace.Type
    // Or with retired: *RETIRED* serializable [Alias("x")] Namespace.Type
    // Serializable lines never contain "->" and do not start with "class" or "interface", so parsers which predate them ignore them.
    private static readonly Regex SerializablePattern = new(
        @"^(?<retired>\*RETIRED\*\s*)?serializable\s+(\[Alias\(""(?<alias>[^""]+)""\)\]\s*)?(?<name>\S.*)$",
        RegexOptions.Compiled);

    // Serialized field line: [*RETIRED* ][primary ]ID: Name Type
    private static readonly Regex SerializableFieldPattern = new(
        @"^(?<retired>\*RETIRED\*\s+)?(?<primary>primary\s+)?(?<id>\d+):\s+(?<name>\S+)\s+(?<type>\S.*)$",
        RegexOptions.Compiled);

    private const string SerializableBaseTypePrefix = "base ";
    private const string SerializablePrimaryConstructorLayoutLine = "layout primary-constructor";
    private const string SerializableRecordKindLine = "kind record";

    internal static bool IsSerializableDeclaration(string line) => SerializablePattern.IsMatch(StripClrComment(line));

    internal static bool IsContractDeclaration(string line)
    {
        line = StripClrComment(line);
        return SerializablePattern.IsMatch(line) || GrainClassPattern.IsMatch(line) || InterfacePattern.IsMatch(line);
    }

    internal static string FormatSerializableDeclaration(string name, string? alias, bool isRetired)
        => (isRetired ? $"{GrainInterfaceVersionAnalyzer.RetiredPrefix} " : string.Empty)
            + "serializable "
            + (alias is null ? string.Empty : $"[Alias(\"{alias}\")] ")
            + name;

    internal static string FormatSerializableBaseType(string baseType) => SerializableBaseTypePrefix + baseType;

    internal static string FormatSerializablePrimaryConstructorLayout() => SerializablePrimaryConstructorLayoutLine;

    internal static string FormatSerializableRecordKind() => SerializableRecordKindLine;

    internal static string FormatSerializableField(bool isPrimary, uint id, string name, string typeName, bool isRetired)
        => (isRetired ? $"{GrainInterfaceVersionAnalyzer.RetiredPrefix} " : string.Empty)
            + (isPrimary ? "primary " : string.Empty)
            + $"{id.ToString(CultureInfo.InvariantCulture)}: {name} {typeName}";

    internal static bool TryGetInterfaceName(string line, out string name)
    {
        var match = InterfacePattern.Match(StripClrComment(line));
        if (match.Success)
        {
            name = match.Groups["name"].Value;
            return true;
        }

        name = string.Empty;
        return false;
    }

    internal static bool TryGetGrainInterfaceType(string line, out string grainInterfaceType)
    {
        var match = InterfacePattern.Match(StripClrComment(line));
        if (match.Success && GetRecordedGrainInterfaceType(match) is { } recorded)
        {
            grainInterfaceType = recorded;
            return true;
        }

        grainInterfaceType = string.Empty;
        return false;
    }

    // Legacy declarations record an interface's [Alias], which is its runtime identity when it has no [GrainInterfaceType].
    private static string? GetRecordedGrainInterfaceType(Match match)
    {
        if (match.Groups["grainInterfaceType"].Success)
        {
            return match.Groups["grainInterfaceType"].Value;
        }

        return match.Groups["alias"].Success ? match.Groups["alias"].Value : null;
    }

    /// <summary>
    /// Formats an active interface declaration as retired, recording a legacy declaration's resolved identity.
    /// </summary>
    internal static string FormatRetiredInterfaceDeclaration(
        string declaration,
        LegacyGrainInterfaceTypeResolver? legacyGrainInterfaceTypes)
        => $"{GrainInterfaceVersionAnalyzer.RetiredPrefix} "
            + (TryRecordLegacyGrainInterfaceType(declaration, legacyGrainInterfaceTypes, out var recorded)
                ? recorded
                : declaration);

    /// <summary>
    /// Rewrites a legacy interface declaration whose name resolves to an identity other than the one the name implies
    /// so that it records the resolved identity. Renaming the source interface the name denotes then cannot change the
    /// declaration's meaning. A retired declaration stays retired.
    /// </summary>
    internal static bool TryRecordLegacyGrainInterfaceType(
        string declaration,
        LegacyGrainInterfaceTypeResolver? legacyGrainInterfaceTypes,
        out string recordedDeclaration)
    {
        var match = InterfacePattern.Match(StripClrComment(declaration));
        if (match.Success && legacyGrainInterfaceTypes is not null && GetRecordedGrainInterfaceType(match) is null)
        {
            var name = match.Groups["name"].Value;
            var grainInterfaceType = legacyGrainInterfaceTypes.Resolve(name);
            if (!string.Equals(
                grainInterfaceType,
                GrainInterfaceVersionAnalyzer.GetDefaultGrainInterfaceType(name),
                StringComparison.Ordinal))
            {
                recordedDeclaration = (match.Groups["retired"].Success ? $"{GrainInterfaceVersionAnalyzer.RetiredPrefix} " : string.Empty)
                    + $"interface [GrainInterfaceType(\"{grainInterfaceType}\")] {name} "
                    + $"[Version({match.Groups["version"].Value})]{GetClrComment(declaration)}";
                return true;
            }
        }

        recordedDeclaration = declaration;
        return false;
    }

    internal static bool TryGetGrainClassName(string line, out string name)
    {
        var match = GrainClassPattern.Match(StripClrComment(line));
        if (match.Success)
        {
            name = match.Groups["name"].Value;
            return true;
        }

        name = string.Empty;
        return false;
    }

    internal static bool TryGetGrainClassType(string line, out string grainType)
    {
        var match = GrainClassPattern.Match(StripClrComment(line));
        if (match.Success && match.Groups["alias"].Success)
        {
            grainType = match.Groups["alias"].Value;
            return true;
        }

        grainType = string.Empty;
        return false;
    }

    internal static bool TryGetContractName(string line, out string name)
        => TryGetGrainClassName(line, out name) || TryGetInterfaceName(line, out name);

    internal static bool TryGetMemberSignature(string line, out string signature)
    {
        if (TryGetMemberDeclaration(line, out signature, out var wireIdentity))
        {
            signature = GetCanonicalMemberSignature(signature, wireIdentity);
            return true;
        }

        signature = string.Empty;
        return false;
    }

    internal static bool TryGetMemberDeclaration(
        string line,
        out string signature,
        out MethodWireIdentity wireIdentity)
    {
        var declaration = StripClrComment(line);
        var identityDelimiter = FindIdentityDelimiter(declaration);
        if (identityDelimiter < 0)
        {
            signature = string.Empty;
            wireIdentity = default;
            return false;
        }

        wireIdentity = new MethodWireIdentity(
            UnescapeWireIdentity(declaration.Substring(0, identityDelimiter)));
        declaration = declaration.Substring(identityDelimiter + 2);
        var match = MemberPattern.Match(declaration);
        if (match.Success)
        {
            signature = match.Groups["signature"].Value;
            return true;
        }

        signature = string.Empty;
        wireIdentity = default;
        return false;
    }

    internal static string GetCanonicalMemberSignature(
        string signature,
        MethodWireIdentity wireIdentity)
    {
        var parameterListStart = signature.IndexOf('(');
        return parameterListStart < 0
            ? signature
            : $"{wireIdentity.Value.Length}:{wireIdentity.Value}"
                + GetMethodAritySuffix(signature)
                + signature.Substring(parameterListStart);
    }

    internal static string FormatMemberDeclaration(
        string signature,
        MethodWireIdentity wireIdentity)
    {
        return $"{wireIdentity.ToManifestMetadata()}: {signature}";
    }

    internal static string GetMethodAritySuffix(string signature)
    {
        var parameterListStart = signature.IndexOf('(');
        if (parameterListStart < 0)
        {
            return string.Empty;
        }

        var methodStart = signature.LastIndexOf('.', parameterListStart - 1) + 1;
        var methodName = signature.Substring(methodStart, parameterListStart - methodStart);
        var arityMarker = methodName.LastIndexOf('`');
        if (arityMarker >= 0)
        {
            return methodName.Substring(arityMarker);
        }

        var genericStart = methodName.IndexOf('<');
        var genericEnd = methodName.LastIndexOf('>');
        if (genericStart < 0 || genericEnd <= genericStart)
        {
            return string.Empty;
        }

        var arity = 1;
        for (var index = genericStart + 1; index < genericEnd; index++)
        {
            if (methodName[index] == ',')
            {
                arity++;
            }
        }

        return $"`{arity}";
    }

    private const string ClrCommentPrefix = " # CLR: ";

    internal static string GetClrComment(string line)
    {
        var index = line.IndexOf(ClrCommentPrefix, StringComparison.Ordinal);
        return index < 0 ? string.Empty : line.Substring(index);
    }

    internal static string StripClrComment(string line)
    {
        var index = line.IndexOf(ClrCommentPrefix, StringComparison.Ordinal);
        return (index < 0 ? line : line.Substring(0, index)).Trim();
    }

    private static int FindIdentityDelimiter(string declaration)
    {
        var escaped = false;
        for (var index = 0; index < declaration.Length - 1; index++)
        {
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (declaration[index] == '\\')
            {
                escaped = true;
                continue;
            }

            if (declaration[index] == ':' && declaration[index + 1] == ' ')
            {
                return index;
            }
        }

        return -1;
    }

    private static string UnescapeWireIdentity(string value)
    {
        var result = new StringBuilder(value.Length);
        for (var index = 0; index < value.Length; index++)
        {
            if (value[index] == '\\' && index + 1 < value.Length)
            {
                if (value[index + 1] == 'u'
                    && index + 5 < value.Length
                    && ushort.TryParse(
                        value.Substring(index + 2, 4),
                        NumberStyles.HexNumber,
                        CultureInfo.InvariantCulture,
                        out var codePoint))
                {
                    result.Append((char)codePoint);
                    index += 5;
                    continue;
                }

                index++;
                result.Append(value[index] switch
                {
                    'r' => '\r',
                    'n' => '\n',
                    't' => '\t',
                    's' => ' ',
                    _ => value[index]
                });
                continue;
            }

            result.Append(value[index]);
        }

        return result.ToString();
    }

    public static (GrainInterfaceData Data, List<Diagnostic>? Errors) Parse(SourceText sourceText, string filePath)
    {
        var data = new GrainInterfaceData();
        List<Diagnostic>? errors = null;
        DeclaredGrainInterface? currentInterface = null;
        DeclaredSerializableType? currentSerializable = null;

        foreach (var textLine in sourceText.Lines)
        {
            var lineText = StripClrComment(textLine.ToString());

            // Skip empty lines and comments
            if (string.IsNullOrWhiteSpace(lineText) || lineText.StartsWith("#", StringComparison.Ordinal))
            {
                continue;
            }

            var serializableMatch = SerializablePattern.Match(lineText);
            if (serializableMatch.Success)
            {
                currentInterface = null;
                currentSerializable = new DeclaredSerializableType(serializableMatch.Groups["name"].Value.Trim())
                {
                    Alias = serializableMatch.Groups["alias"].Success ? serializableMatch.Groups["alias"].Value : null,
                    IsRetired = serializableMatch.Groups["retired"].Success,
                    Span = textLine.Span
                };

                // The first block for an identity and retirement state is authoritative.
                if (data.Serializables.Any(candidate => candidate.Identity == currentSerializable.Identity
                    && candidate.IsRetired == currentSerializable.IsRetired))
                {
                    currentSerializable = null;
                    continue;
                }

                data.Serializables.Add(currentSerializable);
                continue;
            }

            if (currentSerializable is not null)
            {
                if (lineText.StartsWith(SerializableBaseTypePrefix, StringComparison.Ordinal))
                {
                    currentSerializable.BaseType = lineText.Substring(SerializableBaseTypePrefix.Length).Trim();
                    continue;
                }

                if (string.Equals(lineText, SerializablePrimaryConstructorLayoutLine, StringComparison.Ordinal))
                {
                    currentSerializable.HasPrimaryConstructorLayout = true;
                    continue;
                }

                if (string.Equals(lineText, SerializableRecordKindLine, StringComparison.Ordinal))
                {
                    currentSerializable.IsRecord = true;
                    continue;
                }

                var fieldMatch = SerializableFieldPattern.Match(lineText);
                if (fieldMatch.Success
                    && uint.TryParse(fieldMatch.Groups["id"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var fieldId))
                {
                    currentSerializable.Fields.Add(new DeclaredSerializableField(
                        fieldMatch.Groups["primary"].Success,
                        fieldId,
                        fieldMatch.Groups["name"].Value,
                        fieldMatch.Groups["type"].Value.Trim(),
                        fieldMatch.Groups["retired"].Success));
                    continue;
                }
            }

            // Try to match interface declaration
            var grainClassMatch = GrainClassPattern.Match(lineText);
            if (grainClassMatch.Success)
            {
                currentInterface = null;
                currentSerializable = null;
                var name = grainClassMatch.Groups["name"].Value;
                var alias = grainClassMatch.Groups["alias"].Success ? grainClassMatch.Groups["alias"].Value : null;
                var identity = alias ?? GrainInterfaceVersionAnalyzer.GetDefaultGrainType(name);
                if (data.Classes.Any(candidate =>
                    string.Equals(
                        candidate.Alias ?? GrainInterfaceVersionAnalyzer.GetDefaultGrainType(candidate.Name),
                        identity,
                        StringComparison.Ordinal)))
                {
                    errors ??= new List<Diagnostic>();
                    var location = Location.Create(
                        filePath,
                        textLine.Span,
                        sourceText.Lines.GetLinePositionSpan(textLine.Span));
                    errors.Add(Diagnostic.Create(GrainInterfaceVersionAnalyzer.DuplicateGrainClassDeclarationRule, location, name));
                    continue;
                }

                data.Classes.Add(new DeclaredGrainClass(name)
                {
                    Alias = alias,
                    IsRetired = grainClassMatch.Groups["retired"].Success,
                    Span = textLine.Span
                });
                continue;
            }

            // Try to match interface declaration
            var interfaceMatch = InterfacePattern.Match(lineText);
            if (interfaceMatch.Success)
            {
                currentSerializable = null;
                var name = interfaceMatch.Groups["name"].Value;
                var alias = interfaceMatch.Groups["alias"].Success ? interfaceMatch.Groups["alias"].Value : null;
                var grainInterfaceType = GetRecordedGrainInterfaceType(interfaceMatch);
                if (!ushort.TryParse(interfaceMatch.Groups["version"].Value, out var version))
                {
                    currentInterface = null;
                    continue;
                }
                var isRetired = interfaceMatch.Groups["retired"].Success;

                // Legacy keys are derived from names, so they are only compared with other legacy keys.
                if (data.Interfaces.Any(candidate => grainInterfaceType is not null
                    ? string.Equals(candidate.GrainInterfaceType, grainInterfaceType, StringComparison.Ordinal)
                    : candidate.GrainInterfaceType is null
                        && string.Equals(
                            GrainInterfaceVersionAnalyzer.GetDefaultGrainInterfaceType(candidate.Name),
                            GrainInterfaceVersionAnalyzer.GetDefaultGrainInterfaceType(name),
                            StringComparison.Ordinal)))
                {
                    // Duplicate declaration
                    errors ??= new List<Diagnostic>();
                    var location = Location.Create(
                        filePath,
                        textLine.Span,
                        sourceText.Lines.GetLinePositionSpan(textLine.Span));
                    errors.Add(Diagnostic.Create(
                        GrainInterfaceVersionAnalyzer.DuplicateInterfaceDeclarationRule,
                        location,
                        name));
                    continue;
                }

                currentInterface = new DeclaredGrainInterface(name)
                {
                    Alias = alias,
                    GrainInterfaceType = grainInterfaceType,
                    Version = version,
                    IsRetired = isRetired,
                    Span = textLine.Span
                };
                data.Interfaces.Add(currentInterface);
                continue;
            }

            // Try to match member declaration
            if (currentInterface is not null
                && TryGetMemberDeclaration(lineText, out var signature, out var wireIdentity))
            {
                var key = GetCanonicalMemberSignature(signature, wireIdentity);
                currentInterface.Members[key] = new DeclaredGrainMember(signature, wireIdentity)
                {
                    Span = textLine.Span
                };
            }
        }

        return (data, errors);
    }
}
