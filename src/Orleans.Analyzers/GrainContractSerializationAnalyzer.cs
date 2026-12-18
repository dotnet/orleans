using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Orleans.Analyzers;

/// <summary>
/// Checks the statically declared data graph of grain contracts and Orleans-serialized state.
/// These strict rules are opt-in since runtime serializer and storage configuration is not available to Roslyn.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GrainContractSerializationAnalyzer : DiagnosticAnalyzer
{
    public const string ContractRuleId = "ORLEANS0029";
    public const string StateRuleId = "ORLEANS0030";
    private const int MaxGraphDepth = 64;
    private const int MaxGraphTypes = 1024;

    private static readonly DiagnosticDescriptor ContractRule = CreateRule(ContractRuleId,
        "Grain contract data types must have serialization support");
    private static readonly DiagnosticDescriptor StateRule = CreateRule(StateRuleId,
        "Grain state data types must have serialization support");

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [ContractRule, StateRule];

    private static DiagnosticDescriptor CreateRule(string id, string title) => new(
        id, title,
        "Serialization support for type '{0}' used by '{1}' cannot be verified: {2}",
        "Usage", DiagnosticSeverity.Warning, isEnabledByDefault: false,
        description: "Concrete data types reachable from a grain contract require generated serialization or a statically registered serializer. Runtime serializer configuration and runtime subtypes cannot be verified by this rule.",
        helpLinkUri: Constants.GetDiagnosticHelpLink(id));

    public override void Initialize(AnalysisContext context)
    {
        context.EnableConcurrentExecution();
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.RegisterCompilationStartAction(context =>
        {
            if (context.Compilation.GetTypeByMetadataName(Constants.IGrainFullyQualifiedName) is not { } grain
                || context.Compilation.GetTypeByMetadataName(Constants.GenerateSerializerAttributeFullyQualifiedName) is not { } generateSerializer)
            {
                return;
            }

            var implicitProperties = context.Options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(
                "build_property.Orleans_GenerateFieldIds", out var fieldIds) && fieldIds is "PublicProperties" or "1";
            var symbols = new SerializationSymbols(context.Compilation, grain, generateSerializer, implicitProperties);
            var serializers = SerializationSupport.Create(context.Compilation, generateSerializer, context.CancellationToken);
            context.RegisterSymbolAction(context => AnalyzeType(context, symbols, serializers), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, SerializationSymbols symbols, SerializationSupport serializers)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind == TypeKind.Interface)
        {
            if (symbols.IsGrainContract(type))
            {
                AnalyzeContracts(context, [type], type, symbols, serializers);
            }
        }
        else if (type.TypeKind == TypeKind.Class && !type.IsStatic && symbols.IsGrainImplementation(type))
        {
            // Source interfaces in this assembly own their diagnostics. A grain class also checks contracts from other assemblies.
            List<INamedTypeSymbol>? externalOrConstructedContracts = null;
            var interfaces = type.AllInterfaces;
            for (var i = 0; i < interfaces.Length; i++)
            {
                var contract = interfaces[i];
                if (symbols.IsGrainContract(contract)
                    && (!symbols.IsInCurrentAssembly(contract) || !SymbolEqualityComparer.Default.Equals(contract, contract.OriginalDefinition)))
                {
                    (externalOrConstructedContracts ??= []).Add(contract);
                }
            }

            if (externalOrConstructedContracts is not null)
            {
                AnalyzeContracts(context, externalOrConstructedContracts, type, symbols, serializers);
            }

            AnalyzeState(context, type, symbols, serializers);
        }
    }

    private static void AnalyzeContracts(SymbolAnalysisContext context, IReadOnlyList<INamedTypeSymbol> contracts, INamedTypeSymbol owner,
        SerializationSymbols symbols, SerializationSupport serializers)
    {
        HashSet<IMethodSymbol>? methods = null;
        HashSet<INamedTypeSymbol>? inspectedInterfaces = null;
        for (var c = 0; c < contracts.Count; c++)
        {
            var contract = contracts[c];
            InspectInterface(contract, isRootContract: true);
            var inherited = contract.AllInterfaces;
            for (var j = 0; j < inherited.Length; j++)
            {
                InspectInterface(inherited[j], isRootContract: false);
            }
        }

        void InspectInterface(INamedTypeSymbol declaringType, bool isRootContract)
        {
            if (symbols.IsWellKnownEmptyGrainInterface(declaringType))
            {
                return;
            }

            if (contracts.Count > 1 || !isRootContract)
            {
                inspectedInterfaces ??= new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                if (!inspectedInterfaces.Add(declaringType))
                {
                    return;
                }
            }

            if (owner.TypeKind == TypeKind.Interface && !isRootContract
                && symbols.IsGrainContract(declaringType) && symbols.IsInCurrentAssembly(declaringType)
                && SymbolEqualityComparer.Default.Equals(declaringType, declaringType.OriginalDefinition))
            {
                return;
            }

            var members = declaringType.GetMembers();
            for (var i = 0; i < members.Length; i++)
            {
                if (members[i] is not IMethodSymbol method
                    || method.MethodKind != MethodKind.Ordinary || method.IsStatic
                    || method.DeclaredAccessibility != Accessibility.Public)
                {
                    continue;
                }

                methods ??= new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
                if (!methods.Add(method))
                {
                    continue;
                }

                var returnType = method.ReturnType;
                if (!symbols.IsReturnWrapper(returnType) || returnType is INamedTypeSymbol { TypeArguments.Length: 1 })
                {
                    if (symbols.IsReturnWrapper(returnType) && returnType is INamedTypeSymbol { TypeArguments.Length: 1 } wrapper)
                    {
                        returnType = wrapper.TypeArguments[0];
                    }

                    AnalyzeGraph(context, returnType, new LocationSource(owner, method, null),
                        method, ContractRule, symbols, serializers);
                }

                var parameters = method.Parameters;
                for (var p = 0; p < parameters.Length; p++)
                {
                    var parameter = parameters[p];
                    var declaredParameterType = parameter.OriginalDefinition.Type;
                    if (symbols.IsCancellationToken(declaredParameterType))
                    {
                        continue;
                    }

                    AnalyzeGraph(context, parameter.Type, new LocationSource(owner, method, parameter),
                        method, ContractRule, symbols, serializers, declaredParameterType);
                }
            }
        }
    }

    private static void AnalyzeState(SymbolAnalysisContext context, INamedTypeSymbol grain,
        SerializationSymbols symbols, SerializationSupport serializers)
    {
        HashSet<ITypeSymbol>? states = null;
        for (var type = grain;
            type is { SpecialType: not SpecialType.System_Object } && !symbols.IsBaseGrainClass(type);
            type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, symbols.StatefulGrain))
            {
                Check(type.TypeArguments[0], grain);
                continue;
            }

            var members = type.GetMembers();
            for (var i = 0; i < members.Length; i++)
            {
                var member = members[i];
                if (member is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
                {
                    var parameters = constructor.Parameters;
                    for (var p = 0; p < parameters.Length; p++)
                    {
                        CheckContainer(parameters[p].Type, parameters[p]);
                    }
                }
                else if (member is IFieldSymbol { IsStatic: false } field)
                {
                    CheckContainer(field.Type, field);
                }
                else if (member is IPropertySymbol { IsStatic: false } property)
                {
                    CheckContainer(property.Type, property);
                }
            }
        }

        void CheckContainer(ITypeSymbol type, ISymbol member)
        {
            if (type is INamedTypeSymbol { SpecialType: SpecialType.None } named
                && named.TypeKind is not (TypeKind.Enum or TypeKind.Delegate))
            {
                if (SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, symbols.PersistentState))
                {
                    Check(named.TypeArguments[0], member);
                }

                var interfaces = named.AllInterfaces;
                for (var i = 0; i < interfaces.Length; i++)
                {
                    var candidate = interfaces[i];
                    if (SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, symbols.PersistentState))
                    {
                        Check(candidate.TypeArguments[0], member);
                    }
                }
            }
        }

        void Check(ITypeSymbol state, ISymbol member)
        {
            states ??= new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
            if (states.Add(state))
            {
                AnalyzeGraph(context, state, new LocationSource(grain, null, member), grain, StateRule, symbols, serializers);
            }
        }
    }

    private static void AnalyzeGraph(SymbolAnalysisContext context, ITypeSymbol root, LocationSource locationSource, ISymbol owner,
        DiagnosticDescriptor rule, SerializationSymbols symbols, SerializationSupport serializers,
        ITypeSymbol? rootDeclaredType = null)
    {
        if (symbols.IsVerifiedCleanRoot(root, rootDeclaredType))
        {
            return;
        }

        const int generatedFieldRequirementBit = 1 << 3;
        var pending = new Stack<PendingType>();
        var visited = new Dictionary<ITypeSymbol, int>(SymbolEqualityComparer.Default);
        var reported = false;
        Location? resolvedLocation = null;
        pending.Push(new(root, 0, SerializationSupport.Requirement.Field, null, rootDeclaredType));
        while (pending.Count > 0)
        {
            context.CancellationToken.ThrowIfCancellationRequested();
            var item = pending.Pop();
            var type = item.Type;
            if (SerializationSupport.ExceedsTypeComplexity(type))
            {
                Report(root, "the serialized type graph exceeds the static traversal limit; verify serialization and suppress this warning if appropriate");
                break;
            }

            if (Contains(item.ConverterPath, type))
            {
                Report(type, "registered converter dependencies form a cycle; verify serialization support");
                continue;
            }

            var usesGeneratedField = item.Requirement == SerializationSupport.Requirement.Field
                && item.DeclaredType is { } declaredFieldType
                && serializers.UsesGeneratedFieldCodec(declaredFieldType);
            var requirementMask = usesGeneratedField ? generatedFieldRequirementBit : 1 << (int)item.Requirement;
            if (visited.TryGetValue(type, out var visitedRequirements) && (visitedRequirements & requirementMask) != 0)
            {
                continue;
            }

            visited[type] = visitedRequirements | requirementMask;

            // Check actual constructions, not just generic definitions: different arguments can select different codecs.
            // A bounded traversal also covers expanding converter chains without inventing serialization requirements
            // for unused generic arguments. Report the analysis limit instead of claiming a codec is missing.
            if (item.Depth >= MaxGraphDepth || visited.Count >= MaxGraphTypes)
            {
                Report(root, "the serialized type graph exceeds the static traversal limit; verify serialization and suppress this warning if appropriate");
                break;
            }

            var named = type as INamedTypeSymbol;
            if (type is not IArrayTypeSymbol && (named is null || named.TypeKind == TypeKind.Error))
            {
                continue;
            }

            if (usesGeneratedField && serializers.TryGetGeneratedFieldSupport(type, item.DeclaredType!,
                out var generatedDependencies, out var generatedExceededLimit))
            {
                if (generatedExceededLimit)
                {
                    Report(root, "the serialized type graph exceeds the static traversal limit; verify serialization and suppress this warning if appropriate");
                    break;
                }

                for (var i = 0; i < generatedDependencies.Length; i++)
                {
                    var dependency = generatedDependencies[i];
                    pending.Push(new(dependency.Type, item.Depth + 1, dependency.Requirement, null));
                }

                continue;
            }

            // Generated enum serializers implement only IFieldCodec<T>, not IValueSerializer<T> or IBaseCodec<T>.
            var attribute = named is not null
                && (named.TypeKind != TypeKind.Enum || item.Requirement == SerializationSupport.Requirement.Field)
                ? symbols.GetAttribute(named, symbols.GenerateSerializer)
                : null;
            if (attribute is null && serializers.TryGetSupport(type, item.Requirement,
                out var dependencies, out var surrogate, out var ambiguous, out var exceededLimit))
            {
                if (exceededLimit)
                {
                    Report(root, "the serialized type graph exceeds the static traversal limit; verify serialization and suppress this warning if appropriate");
                    break;
                }

                if (ambiguous)
                {
                    Report(type, "equally prioritized converter registrations use different surrogates; verify serializer registration order");
                    continue;
                }

                if (surrogate is not null)
                {
                    pending.Push(new(surrogate, item.Depth + 1, SerializationSupport.Requirement.Value,
                        new(type, item.ConverterPath)));
                }

                for (var i = 0; i < dependencies.Length; i++)
                {
                    var dependency = dependencies[i];
                    pending.Push(new(dependency.Type, item.Depth + 1, dependency.Requirement, null));
                }

                continue;
            }

            if (type is IArrayTypeSymbol array)
            {
                pending.Push(new(array.ElementType, item.Depth + 1, SerializationSupport.Requirement.Field, null));
                if (!array.IsSZArray)
                {
                    pending.Push(new(symbols.IntArrayType, item.Depth + 1, SerializationSupport.Requirement.Field, null));
                }

                continue;
            }

            var namedType = (INamedTypeSymbol)type;
            if (item.Requirement == SerializationSupport.Requirement.Field
                && (namedType.TypeKind == TypeKind.Enum || symbols.IsLeaf(namedType)))
            {
                continue;
            }

            if (attribute is not null)
            {
                var taggedCases = symbols.GetTaggedCases(namedType, item.Requirement, out var caseTypes);
                if (taggedCases == SerializationSymbols.TaggedCaseStatus.UnionIncomplete)
                {
                    Report(namedType, "tagged serializer case types are unavailable to static analysis; verify serialization support");
                    continue;
                }

                if (taggedCases == SerializationSymbols.TaggedCaseStatus.UnionCases)
                {
                    for (var i = 0; i < caseTypes.Length; i++)
                    {
                        pending.Push(new(caseTypes[i], item.Depth + 1, SerializationSupport.Requirement.Field, null));
                    }

                    continue;
                }

                if (taggedCases == SerializationSymbols.TaggedCaseStatus.ClosedHierarchyIncomplete
                    && visitedRequirements == 0)
                {
                    Report(namedType, "tagged serializer case types are unavailable to static analysis; verify serialization support");
                }
                else if (taggedCases == SerializationSymbols.TaggedCaseStatus.ClosedHierarchyCases)
                {
                    for (var i = 0; i < caseTypes.Length; i++)
                    {
                        pending.Push(new(caseTypes[i], item.Depth + 1, SerializationSupport.Requirement.Field, null));
                    }
                }
            }

            if (attribute is null && item.Requirement == SerializationSupport.Requirement.Field
                && symbols.IsAbstractReference(namedType))
            {
                // Abstract references use runtime subtype codecs; without a schema, their type arguments are opaque.
                continue;
            }

            if (attribute is null)
            {
                Report(namedType, "no statically declared serializer was found; add [GenerateSerializer] or register a serializer");
                continue;
            }

            if (visitedRequirements == 0 && !symbols.CanInspectMembers(namedType))
            {
                Report(namedType, "its serialized schema is in metadata whose non-public members are unavailable; verify the producer's schema");
            }

            var schema = symbols.GetSerializedModelSchema(namedType, attribute);
            if (schema.EffectiveBaseType is { } baseType)
            {
                pending.Push(new(baseType, item.Depth + 1, SerializationSupport.Requirement.Base, null));
            }

            var serializedMembers = schema.Members;
            for (var i = 0; i < serializedMembers.Length; i++)
            {
                var (memberType, declaredMemberType) = serializedMembers[i];
                pending.Push(new(memberType, item.Depth + 1, SerializationSupport.Requirement.Field, null, declaredMemberType));
            }
        }

        if (!reported)
        {
            symbols.MarkVerifiedCleanRoot(root, rootDeclaredType);
        }

        void Report(ITypeSymbol type, string reason)
        {
            reported = true;
            resolvedLocation ??= locationSource.GetLocation(context.Compilation, context.CancellationToken);
            context.ReportDiagnostic(Diagnostic.Create(rule, resolvedLocation,
                type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
                owner.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), reason));
        }

        static bool Contains(ConverterPath? path, ITypeSymbol type)
        {
            for (; path is not null; path = path.Parent)
            {
                if (SymbolEqualityComparer.Default.Equals(path.Type, type)) return true;
            }

            return false;
        }
    }

    private readonly struct LocationSource(INamedTypeSymbol owner, IMethodSymbol? method, ISymbol? member)
    {
        public Location GetLocation(Compilation compilation, CancellationToken cancellationToken)
        {
            if (method is not null)
            {
                if (member is IParameterSymbol parameter)
                {
                    if (GetLocalSyntaxReference(parameter, compilation)?.GetSyntax(cancellationToken) is ParameterSyntax { Type: { } parameterTypeSyntax })
                    {
                        return parameterTypeSyntax.GetLocation();
                    }
                }
                else if (GetLocalSyntaxReference(method, compilation)?.GetSyntax(cancellationToken) is MethodDeclarationSyntax declaration)
                {
                    return declaration.ReturnType.GetLocation();
                }

                var implementation = owner.TypeKind == TypeKind.Class ? owner.FindImplementationForInterfaceMember(method) : null;
                return GetLocalLocation(implementation, compilation)
                    ?? GetLocalLocation(owner, compilation)
                    ?? Location.None;
            }

            return GetLocalLocation(member, compilation)
                ?? GetLocalLocation(owner, compilation)
                ?? Location.None;
        }

        private static SyntaxReference? GetLocalSyntaxReference(ISymbol symbol, Compilation compilation)
        {
            var references = symbol.DeclaringSyntaxReferences;
            for (var i = 0; i < references.Length; i++)
            {
                if (compilation.ContainsSyntaxTree(references[i].SyntaxTree))
                {
                    return references[i];
                }
            }

            return null;
        }

        private static Location? GetLocalLocation(ISymbol? symbol, Compilation compilation)
        {
            if (symbol is null)
            {
                return null;
            }

            var locations = symbol.Locations;
            for (var i = 0; i < locations.Length; i++)
            {
                var location = locations[i];
                if (location.IsInSource && location.SourceTree is { } tree && compilation.ContainsSyntaxTree(tree))
                {
                    return location;
                }
            }

            return null;
        }
    }

    private readonly record struct PendingType(ITypeSymbol Type, int Depth, SerializationSupport.Requirement Requirement,
        ConverterPath? ConverterPath, ITypeSymbol? DeclaredType = null);

    private sealed record ConverterPath(ITypeSymbol Type, ConverterPath? Parent);

    private sealed class SerializationSymbols
    {
        private readonly INamedTypeSymbol _grain;
        private readonly INamedTypeSymbol? _observer;
        private readonly INamedTypeSymbol? _addressable;
        private readonly INamedTypeSymbol? _grainBase;
        private readonly INamedTypeSymbol? _grainClass;
        private readonly INamedTypeSymbol? _id;
        private readonly INamedTypeSymbol? _nonSerialized;
        private readonly INamedTypeSymbol? _serializerTransparent;
        private readonly INamedTypeSymbol? _compilerGenerated;
        private readonly INamedTypeSymbol? _constructor;
        private readonly INamedTypeSymbol? _activatorConstructor;
        private readonly INamedTypeSymbol? _case;
        private readonly INamedTypeSymbol? _cancellationToken;
        private readonly IAssemblySymbol _assembly;
        private readonly bool _implicitProperties;
        private readonly bool _metadataImportAll;
        private readonly HashSet<INamedTypeSymbol> _leaves = new(SymbolEqualityComparer.Default);
        private readonly HashSet<INamedTypeSymbol> _returnWrappers = new(SymbolEqualityComparer.Default);
        private readonly HashSet<INamedTypeSymbol> _wellKnownEmptyGrainInterfaces = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<INamedTypeSymbol, ImmutableArray<INamedTypeSymbol>> _closedSubtypes = new(SymbolEqualityComparer.Default);
        private readonly ConcurrentDictionary<(ITypeSymbol Type, ITypeSymbol? DeclaredType), byte> _verifiedCleanRoots = new(RootKeyComparer.Instance);
        private readonly ConcurrentDictionary<INamedTypeSymbol, SerializedModelSchema> _serializedModels = new(SymbolEqualityComparer.Default);
        private static readonly PropertyInfo? IsClosedAccessor = typeof(ITypeSymbol).GetProperty("IsClosed");
        private static readonly PropertyInfo? IsUnionAccessor = typeof(ITypeSymbol).GetProperty("IsUnion");
        private static readonly PropertyInfo? UnionCaseTypesAccessor = typeof(ITypeSymbol).GetProperty("UnionCaseTypes");
        private static readonly ConcurrentDictionary<Type, PropertyInfo?> UnderlyingSymbolAccessors = new();
        private static readonly ConcurrentDictionary<Type, PropertyInfo?> IsNotSerializedAccessors = new();

        public SerializationSymbols(Compilation compilation, INamedTypeSymbol grain, INamedTypeSymbol generateSerializer, bool implicitProperties)
        {
            _grain = grain;
            _assembly = compilation.Assembly;
            _implicitProperties = implicitProperties;
            _metadataImportAll = compilation.Options is CSharpCompilationOptions options
                && options.MetadataImportOptions == MetadataImportOptions.All;
            GenerateSerializer = generateSerializer;
            _observer = compilation.GetTypeByMetadataName("Orleans.IGrainObserver");
            _addressable = compilation.GetTypeByMetadataName(Constants.IAddressibleFullyQualifiedName);
            _grainBase = compilation.GetTypeByMetadataName(Constants.IGrainBaseFullyQualifiedName);
            _grainClass = compilation.GetTypeByMetadataName(Constants.GrainBaseFullyQualifiedName);
            _id = compilation.GetTypeByMetadataName(Constants.IdAttributeFullyQualifiedName);
            _nonSerialized = compilation.GetTypeByMetadataName(Constants.NonSerializedAttributeFullyQualifiedName);
            _serializerTransparent = compilation.GetTypeByMetadataName("Orleans.SerializerTransparentAttribute");
            _compilerGenerated = compilation.GetTypeByMetadataName("System.Runtime.CompilerServices.CompilerGeneratedAttribute");
            _constructor = compilation.GetTypeByMetadataName("Orleans.OrleansConstructorAttribute");
            _activatorConstructor = compilation.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.ActivatorUtilitiesConstructorAttribute");
            _case = compilation.GetTypeByMetadataName("Orleans.CaseAttribute");
            _cancellationToken = compilation.GetTypeByMetadataName("System.Threading.CancellationToken");
            IntArrayType = compilation.CreateArrayTypeSymbol(compilation.GetSpecialType(SpecialType.System_Int32), 1);
            StatefulGrain = compilation.GetTypeByMetadataName("Orleans.Grain`1");
            PersistentState = compilation.GetTypeByMetadataName("Orleans.Runtime.IPersistentState`1");
            if (compilation.GetTypeByMetadataName("Orleans.GrainCancellationToken") is { } grainCancellationToken)
            {
                _leaves.Add(grainCancellationToken);
            }

            foreach (var name in new[] { "System.Threading.Tasks.Task", "System.Threading.Tasks.Task`1",
                "System.Threading.Tasks.ValueTask", "System.Threading.Tasks.ValueTask`1", "System.Collections.Generic.IAsyncEnumerable`1" })
            {
                if (compilation.GetTypeByMetadataName(name) is { } type) _returnWrappers.Add(type);
            }

            _wellKnownEmptyGrainInterfaces.Add(grain);
            if (_observer is not null) _wellKnownEmptyGrainInterfaces.Add(_observer);
            if (_addressable is not null) _wellKnownEmptyGrainInterfaces.Add(_addressable);
            foreach (var name in new[] { "Orleans.IGrainWithGuidKey", "Orleans.IGrainWithIntegerKey",
                "Orleans.IGrainWithStringKey", "Orleans.IGrainWithGuidCompoundKey", "Orleans.IGrainWithIntegerCompoundKey" })
            {
                if (compilation.GetTypeByMetadataName(name) is { } type) _wellKnownEmptyGrainInterfaces.Add(type);
            }
        }

        public INamedTypeSymbol GenerateSerializer { get; }
        public IArrayTypeSymbol IntArrayType { get; }
        public INamedTypeSymbol? StatefulGrain { get; }
        public INamedTypeSymbol? PersistentState { get; }
        public bool IsWellKnownEmptyGrainInterface(INamedTypeSymbol type) => _wellKnownEmptyGrainInterfaces.Contains(type);
        public bool IsInCurrentAssembly(ISymbol symbol) => SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, _assembly);
        public bool IsBaseGrainClass(INamedTypeSymbol type) => _grainClass is not null
            && SymbolEqualityComparer.Default.Equals(type, _grainClass);
        public bool IsVerifiedCleanRoot(ITypeSymbol root, ITypeSymbol? declaredType) => _verifiedCleanRoots.ContainsKey((root, declaredType));
        public void MarkVerifiedCleanRoot(ITypeSymbol root, ITypeSymbol? declaredType) => _verifiedCleanRoots.TryAdd((root, declaredType), 0);

        public bool IsGrainContract(INamedTypeSymbol type)
        {
            if (SymbolEqualityComparer.Default.Equals(type, _grain)
                || _observer is not null && SymbolEqualityComparer.Default.Equals(type, _observer))
            {
                return true;
            }

            var interfaces = type.AllInterfaces;
            for (var i = 0; i < interfaces.Length; i++)
            {
                var candidate = interfaces[i];
                if (SymbolEqualityComparer.Default.Equals(candidate, _grain)
                    || _observer is not null && SymbolEqualityComparer.Default.Equals(candidate, _observer))
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsGrainImplementation(INamedTypeSymbol type)
        {
            var interfaces = type.AllInterfaces;
            for (var i = 0; i < interfaces.Length; i++)
            {
                var candidate = interfaces[i];
                if (SymbolEqualityComparer.Default.Equals(candidate, _grain)
                    || _observer is not null && SymbolEqualityComparer.Default.Equals(candidate, _observer)
                    || _grainBase is not null && SymbolEqualityComparer.Default.Equals(candidate, _grainBase))
                {
                    return true;
                }
            }

            return false;
        }

        public bool IsReturnWrapper(ITypeSymbol type) => type is INamedTypeSymbol named && _returnWrappers.Contains(named.OriginalDefinition);
        public bool IsCancellationToken(ITypeSymbol type) => _cancellationToken is not null
            && SymbolEqualityComparer.Default.Equals(type, _cancellationToken);
        public bool IsLeaf(INamedTypeSymbol type) => !type.IsGenericType && IsBuiltInSpecialType(type.SpecialType)
            || _leaves.Contains(type) || Implements(type, _addressable);
        public bool IsAbstractReference(INamedTypeSymbol type) => type.TypeKind == TypeKind.Interface
            || type.TypeKind == TypeKind.Class && type.IsAbstract;
        public bool IsSerializerTransparent(INamedTypeSymbol type) => GetAttribute(type, _serializerTransparent) is not null;
        public bool CanInspectMembers(INamedTypeSymbol type) => !type.DeclaringSyntaxReferences.IsEmpty
            || _metadataImportAll
            || type.IsValueType && type.ContainingAssembly.Name == "Orleans.Serialization"
                && type.ContainingNamespace.ToDisplayString() == "Orleans.Serialization.Codecs";

        public SerializedModelSchema GetSerializedModelSchema(INamedTypeSymbol type, AttributeData attribute)
        {
            if (_serializedModels.TryGetValue(type, out var cached))
            {
                return cached;
            }

            var baseType = type.BaseType;
            while (baseType is not null && IsSerializerTransparent(baseType))
            {
                baseType = baseType.BaseType;
            }

            var effectiveBase = baseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType }
                ? baseType
                : null;
            var schema = new SerializedModelSchema(effectiveBase, GetSerializedMembers(type, attribute).ToImmutableArray());
            _serializedModels.TryAdd(type, schema);
            return schema;
        }

        private static bool IsBuiltInSpecialType(SpecialType specialType) => specialType is
            SpecialType.System_Object or SpecialType.System_Void or SpecialType.System_Boolean or SpecialType.System_Char
            or SpecialType.System_SByte or SpecialType.System_Byte or SpecialType.System_Int16 or SpecialType.System_UInt16
            or SpecialType.System_Int32 or SpecialType.System_UInt32 or SpecialType.System_Int64 or SpecialType.System_UInt64
            or SpecialType.System_Decimal or SpecialType.System_Single or SpecialType.System_Double
            or SpecialType.System_String or SpecialType.System_DateTime;

        public enum TaggedCaseStatus
        {
            None,
            UnionCases,
            UnionIncomplete,
            ClosedHierarchyCases,
            ClosedHierarchyIncomplete
        }

        public TaggedCaseStatus GetTaggedCases(INamedTypeSymbol type, SerializationSupport.Requirement requirement, out ImmutableArray<ITypeSymbol> cases)
        {
            cases = [];
            if (IsUnion(type))
            {
                if (requirement is not (SerializationSupport.Requirement.Field or SerializationSupport.Requirement.Value))
                {
                    return TaggedCaseStatus.None;
                }

                if (UnionCaseTypesAccessor?.GetValue(type) is not ImmutableArray<ITypeSymbol> unionCases || unionCases.IsDefaultOrEmpty)
                {
                    return TaggedCaseStatus.UnionIncomplete;
                }

                var result = ImmutableArray.CreateBuilder<ITypeSymbol>(unionCases.Length);
                foreach (var unionCase in unionCases)
                {
                    result.Add(unionCase is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
                        ? nullable.TypeArguments[0]
                        : unionCase);
                }

                cases = result.ToImmutable();
                return TaggedCaseStatus.UnionCases;
            }

            if (!type.IsAbstract || !IsClosed(type)
                || requirement is not (SerializationSupport.Requirement.Field or SerializationSupport.Requirement.Base))
            {
                return TaggedCaseStatus.None;
            }

            var definition = type.OriginalDefinition;
            var subtypes = _closedSubtypes.GetOrAdd(definition, _ => [.. GetDeclaredTypes(type.ContainingAssembly)
                .Where(candidate => candidate.BaseType is { } baseType
                    && SymbolEqualityComparer.Default.Equals(baseType.OriginalDefinition, definition))]);
            if (subtypes.Length == 0)
            {
                return TaggedCaseStatus.None;
            }

            var hasCase = subtypes.Any(subtype => GetAttribute(subtype, _case) is not null);
            if (!hasCase)
            {
                return TaggedCaseStatus.None;
            }

            if (subtypes.Any(subtype => GetAttribute(subtype, _case) is null))
            {
                return TaggedCaseStatus.ClosedHierarchyIncomplete;
            }

            var closedCases = ImmutableArray.CreateBuilder<ITypeSymbol>(subtypes.Length);
            foreach (var subtype in subtypes)
            {
                if (GetClosedCaseType(subtype, type) is not { } closedCase)
                {
                    return TaggedCaseStatus.ClosedHierarchyIncomplete;
                }

                closedCases.Add(closedCase);
            }

            cases = closedCases.ToImmutable();
            return TaggedCaseStatus.ClosedHierarchyCases;
        }

        private static bool IsUnion(INamedTypeSymbol type) =>
            IsUnionAccessor is { } accessor
                ? accessor.GetValue(type) is true
                : HasAttribute(type, "System.Runtime.CompilerServices.UnionAttribute");

        private static bool IsClosed(INamedTypeSymbol type) =>
            IsClosedAccessor?.GetValue(type) is true || HasAttribute(type, "System.Runtime.CompilerServices.IsClosedTypeAttribute");

        private static bool HasAttribute(ISymbol symbol, string metadataName) => symbol.GetAttributes()
            .Any(attribute => attribute.AttributeClass?.ToDisplayString() == metadataName);

        private static IEnumerable<INamedTypeSymbol> GetDeclaredTypes(IAssemblySymbol assembly)
        {
            var pendingNamespaces = new Stack<INamespaceSymbol>();
            var pendingTypes = new Stack<INamedTypeSymbol>();
            pendingNamespaces.Push(assembly.GlobalNamespace);
            while (pendingNamespaces.Count > 0)
            {
                var currentNamespace = pendingNamespaces.Pop();
                foreach (var childNamespace in currentNamespace.GetNamespaceMembers())
                {
                    pendingNamespaces.Push(childNamespace);
                }

                foreach (var rootType in currentNamespace.GetTypeMembers())
                {
                    pendingTypes.Push(rootType);
                }

                while (pendingTypes.Count > 0)
                {
                    var type = pendingTypes.Pop();
                    foreach (var nested in type.GetTypeMembers())
                    {
                        pendingTypes.Push(nested);
                    }

                    yield return type;
                }
            }
        }

        private static INamedTypeSymbol? GetClosedCaseType(INamedTypeSymbol subtype, INamedTypeSymbol closedType)
        {
            if (!closedType.IsGenericType && !subtype.IsGenericType)
            {
                return subtype;
            }

            if (closedType.ContainingType is { IsGenericType: true }
                || subtype.ContainingType is { IsGenericType: true }
                || subtype.BaseType is not { } baseType
                || baseType.TypeArguments.Length != subtype.TypeParameters.Length
                || baseType.TypeArguments.Length != closedType.TypeArguments.Length)
            {
                return null;
            }

            var subtypeArguments = new ITypeSymbol[subtype.TypeParameters.Length];
            for (var index = 0; index < baseType.TypeArguments.Length; index++)
            {
                if (baseType.TypeArguments[index] is not ITypeParameterSymbol parameter
                    || !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, subtype)
                    || subtypeArguments[parameter.Ordinal] is not null)
                {
                    return null;
                }

                subtypeArguments[parameter.Ordinal] = closedType.TypeArguments[index];
            }

            return subtype.TypeParameters.Length == 0 || subtypeArguments.All(static argument => argument is not null)
                ? subtype.Construct(subtypeArguments)
                : null;
        }

        private static bool Implements(INamedTypeSymbol type, INamedTypeSymbol? contract)
        {
            if (contract is null)
            {
                return false;
            }

            if (SymbolEqualityComparer.Default.Equals(type, contract))
            {
                return true;
            }

            var interfaces = type.AllInterfaces;
            for (var i = 0; i < interfaces.Length; i++)
            {
                if (SymbolEqualityComparer.Default.Equals(interfaces[i], contract))
                {
                    return true;
                }
            }

            return false;
        }

        public AttributeData? GetAttribute(ISymbol symbol, INamedTypeSymbol? attribute)
        {
            if (attribute is null)
            {
                return null;
            }

            var attributes = symbol.GetAttributes();
            for (var i = 0; i < attributes.Length; i++)
            {
                if (SymbolEqualityComparer.Default.Equals(attributes[i].AttributeClass, attribute))
                {
                    return attributes[i];
                }
            }

            return null;
        }

        private bool IsNonSerialized(ISymbol member)
        {
            if (GetAttribute(member, _nonSerialized) is not null)
            {
                return true;
            }

            if (member is IFieldSymbol { DeclaringSyntaxReferences.IsEmpty: true } field)
            {
                // [NonSerialized] is stored in PE metadata as FieldAttributes.NotSerialized rather than a custom attribute.
                var underlying = UnderlyingSymbolAccessors.GetOrAdd(field.GetType(), static type =>
                    type.GetProperty("UnderlyingSymbol", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(field);
                if (underlying is not null)
                {
                    return IsNotSerializedAccessors.GetOrAdd(underlying.GetType(), static type =>
                        type.GetProperty("IsNotSerialized", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))?.GetValue(underlying) is true;
                }
            }

            return false;
        }

        public IEnumerable<(ITypeSymbol Type, ITypeSymbol DeclaredType)> GetSerializedMembers(INamedTypeSymbol type, AttributeData attribute)
        {
            // FieldIdAssignmentHelper removes excluded members before deciding whether explicit IDs disable implicit IDs.
            var members = type.GetMembers().Where(member => !member.IsStatic && !member.IsAbstract
                && member is IFieldSymbol or IPropertySymbol && !IsNonSerialized(member)).ToImmutableArray();
            var constructorParameters = GetConstructorParameters(type, attribute);
            var implicitProperties = (attribute.NamedArguments.Any(static argument => argument.Key == "GenerateFieldIds" && argument.Value.Value is 1)
                    || _implicitProperties && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, _assembly))
                && !members.Any(member => GetAttribute(member, _id) is not null
                    || member is IPropertySymbol property && constructorParameters.Any(parameter =>
                        MatchesParameter(property, parameter) && GetAttribute(parameter, _id) is not null));
            foreach (var member in members)
            {
                if (member is IFieldSymbol field && GetAttribute(field, _id) is not null)
                {
                    yield return (field.Type, field.OriginalDefinition.Type);
                }
                else if (member is IPropertySymbol { IsIndexer: false } property
                    && (GetAttribute(property, _id) is not null
                        || (implicitProperties
                            ? IsImplicitlySerialized(property, members)
                            : constructorParameters.Any(parameter => MatchesParameter(property, parameter)))))
                {
                    yield return (property.Type, property.OriginalDefinition.Type);
                }
            }
        }

        private ImmutableArray<IParameterSymbol> GetConstructorParameters(INamedTypeSymbol type, AttributeData attribute)
        {
            // Match SerializableTypeModelExtractor's constructor selection, including explicit class opt-in,
            // the record primary constructor, and canonical property/parameter names.
            var include = attribute.NamedArguments.FirstOrDefault(static argument =>
                argument.Key == "IncludePrimaryConstructorParameters").Value.Value as bool?;
            var properties = type.GetMembers().OfType<IPropertySymbol>().ToArray();
            bool IsGenerated(ISymbol? symbol) => symbol is not null && GetAttribute(symbol, _compilerGenerated) is not null;
            bool IsPropertyConstructor(IMethodSymbol constructor) => constructor.Parameters.Length > 0
                && constructor.Parameters.All(parameter => properties.Any(property => property.Name == parameter.Name
                    && IsGenerated(property.GetMethod) && IsGenerated(property.SetMethod)));

            if (include is false || include is null && !type.IsRecord && !type.InstanceConstructors.Any(IsPropertyConstructor))
            {
                return [];
            }

            if (type.IsRecord)
            {
                var constructor = type.InstanceConstructors.FirstOrDefault();
                return constructor is { IsImplicitlyDeclared: false } && !IsGenerated(constructor) ? constructor.Parameters : [];
            }

            var annotated = type.InstanceConstructors.Where(constructor =>
                GetAttribute(constructor, _constructor) is not null || GetAttribute(constructor, _activatorConstructor) is not null).ToArray();
            return annotated.Length == 1 ? annotated[0].Parameters
                : type.InstanceConstructors.FirstOrDefault(IsPropertyConstructor)?.Parameters ?? [];
        }

        private static bool MatchesParameter(IPropertySymbol property, IParameterSymbol parameter) =>
            CanonicalName(parameter.Name) == CanonicalName(property.Name)
            && SymbolEqualityComparer.Default.Equals(parameter.OriginalDefinition.Type, property.OriginalDefinition.Type);

        private bool IsImplicitlySerialized(IPropertySymbol property, ImmutableArray<ISymbol> members)
        {
            if (property.SetMethod is { IsInitOnly: false })
            {
                return true;
            }

            // FieldIdAssignmentHelper selects members on the generic definition, using a unique backing field for
            // read-only and init-only properties, including conventional hand-written backing fields.
            var fields = members.OfType<IFieldSymbol>().Where(field => !field.IsStatic
                && SymbolEqualityComparer.Default.Equals(field.OriginalDefinition.Type, property.OriginalDefinition.Type)
                && (field.Name == $"<{property.Name}>k__BackingField"
                    || CanonicalName(field.Name) == CanonicalName(property.Name))).ToArray();
            if (fields.Length == 1)
            {
                return !IsNonSerialized(fields[0]);
            }

            // Public-only metadata imports hide private backing fields. Include a known auto-property
            // conservatively; a producer's hidden field-level exclusion needs an explicit consumer suppression.
            return !_metadataImportAll && fields.Length == 0 && property.DeclaringSyntaxReferences.IsEmpty
                && property.GetMethod is { } getter && GetAttribute(getter, _compilerGenerated) is not null;
        }

        private static string CanonicalName(string name)
        {
            name = name.TrimStart('_');
            return name.Length > 0 && char.IsUpper(name[0]) ? char.ToLowerInvariant(name[0]) + name.Substring(1) : name;
        }

        public readonly record struct SerializedModelSchema(INamedTypeSymbol? EffectiveBaseType,
            ImmutableArray<(ITypeSymbol Type, ITypeSymbol DeclaredType)> Members);

        private sealed class RootKeyComparer : IEqualityComparer<(ITypeSymbol Type, ITypeSymbol? DeclaredType)>
        {
            public static readonly RootKeyComparer Instance = new();

            public bool Equals((ITypeSymbol Type, ITypeSymbol? DeclaredType) x, (ITypeSymbol Type, ITypeSymbol? DeclaredType) y) =>
                SymbolEqualityComparer.Default.Equals(x.Type, y.Type)
                && SymbolEqualityComparer.Default.Equals(x.DeclaredType, y.DeclaredType);

            public int GetHashCode((ITypeSymbol Type, ITypeSymbol? DeclaredType) obj) =>
                unchecked((SymbolEqualityComparer.Default.GetHashCode(obj.Type) * 397)
                    ^ (obj.DeclaredType is not null ? SymbolEqualityComparer.Default.GetHashCode(obj.DeclaredType) : 0));
        }
    }
}
