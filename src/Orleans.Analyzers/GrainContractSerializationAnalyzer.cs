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
            var serializers = new LazySerializationSupport(context.Compilation, generateSerializer);
            context.RegisterSymbolAction(context => AnalyzeType(context, symbols, serializers), SymbolKind.NamedType);
        });
    }

    private static void AnalyzeType(SymbolAnalysisContext context, SerializationSymbols symbols, LazySerializationSupport lazySerializers)
    {
        var type = (INamedTypeSymbol)context.Symbol;
        if (type.TypeKind == TypeKind.Interface && symbols.IsGrainContract(type))
        {
            AnalyzeContracts(context, [type], type, symbols, lazySerializers.Get(context.CancellationToken));
        }
        else if (type.TypeKind == TypeKind.Class && symbols.IsGrainImplementation(type))
        {
            var serializers = lazySerializers.Get(context.CancellationToken);

            // Source interfaces own their diagnostics. A grain class also checks contracts supplied by another assembly.
            AnalyzeContracts(context, type.AllInterfaces.Where(contract => symbols.IsGrainContract(contract)
                && (!contract.Locations.Any(static location => location.IsInSource)
                    || !SymbolEqualityComparer.Default.Equals(contract, contract.OriginalDefinition))), type, symbols, serializers);

            AnalyzeState(context, type, symbols, serializers);
        }
    }

    private static void AnalyzeContracts(SymbolAnalysisContext context, IEnumerable<INamedTypeSymbol> contracts, INamedTypeSymbol owner,
        SerializationSymbols symbols, SerializationSupport serializers)
    {
        var methods = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var contract in contracts)
            foreach (var declaringType in contract.AllInterfaces.Prepend(contract))
            {
                if (owner.TypeKind == TypeKind.Interface && !SymbolEqualityComparer.Default.Equals(declaringType, contract)
                    && symbols.IsGrainContract(declaringType) && declaringType.Locations.Any(static location => location.IsInSource)
                    && SymbolEqualityComparer.Default.Equals(declaringType, declaringType.OriginalDefinition))
                {
                    continue;
                }

                foreach (var method in declaringType.GetMembers().OfType<IMethodSymbol>())
                {
                    if (method.MethodKind != MethodKind.Ordinary || method.IsStatic
                        || method.DeclaredAccessibility != Accessibility.Public || !methods.Add(method))
                    {
                        continue;
                    }

                    var implementation = owner.TypeKind == TypeKind.Class ? owner.FindImplementationForInterfaceMember(method) : null;
                    var fallback = implementation?.Locations.FirstOrDefault(static location => location.IsInSource)
                        ?? owner.Locations.First(static location => location.IsInSource);
                    var declaration = method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(context.CancellationToken) as MethodDeclarationSyntax;
                    var returnType = method.ReturnType;
                    if (!symbols.IsReturnWrapper(returnType) || returnType is INamedTypeSymbol { TypeArguments.Length: 1 })
                    {
                        if (symbols.IsReturnWrapper(returnType) && returnType is INamedTypeSymbol { TypeArguments.Length: 1 } wrapper)
                        {
                            returnType = wrapper.TypeArguments[0];
                        }

                        AnalyzeGraph(context, returnType, declaration?.ReturnType.GetLocation() ?? fallback,
                            method, ContractRule, symbols, serializers);
                    }

                    foreach (var parameter in method.Parameters)
                    {
                        if (symbols.IsCancellationToken(parameter.OriginalDefinition.Type))
                        {
                            continue;
                        }

                        var parameterSyntax = parameter.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(context.CancellationToken) as ParameterSyntax;
                        AnalyzeGraph(context, parameter.Type, parameterSyntax?.Type?.GetLocation() ?? fallback,
                            method, ContractRule, symbols, serializers, parameter.OriginalDefinition.Type);
                    }
                }
            }
    }

    private static void AnalyzeState(SymbolAnalysisContext context, INamedTypeSymbol grain,
        SerializationSymbols symbols, SerializationSupport serializers)
    {
        var states = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        for (var type = grain; type is not null; type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, symbols.StatefulGrain))
            {
                Check(type.TypeArguments[0], grain);
            }

            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor)
                {
                    foreach (var parameter in constructor.Parameters)
                    {
                        CheckContainer(parameter.Type, parameter);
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
            if (type is INamedTypeSymbol named)
            {
                foreach (var candidate in named.AllInterfaces.Prepend(named))
                {
                    if (SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, symbols.PersistentState))
                    {
                        Check(candidate.TypeArguments[0], member);
                    }
                }
            }
        }

        void Check(ITypeSymbol state, ISymbol member)
        {
            if (states.Add(state))
            {
                var location = member.Locations.FirstOrDefault(static location => location.IsInSource)
                    ?? grain.Locations.First(static location => location.IsInSource);
                AnalyzeGraph(context, state, location, grain, StateRule, symbols, serializers);
            }
        }
    }

    private static void AnalyzeGraph(SymbolAnalysisContext context, ITypeSymbol root, Location location, ISymbol owner,
        DiagnosticDescriptor rule, SerializationSymbols symbols, SerializationSupport serializers,
        ITypeSymbol? rootDeclaredType = null)
    {
        const int generatedFieldRequirementBit = 1 << 3;
        var pending = new Stack<PendingType>();
        var visited = new Dictionary<ITypeSymbol, int>(SymbolEqualityComparer.Default);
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

                foreach (var dependency in generatedDependencies)
                {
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

                foreach (var dependency in dependencies)
                {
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
                    foreach (var caseType in caseTypes)
                    {
                        pending.Push(new(caseType, item.Depth + 1, SerializationSupport.Requirement.Field, null));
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
                    foreach (var caseType in caseTypes)
                    {
                        pending.Push(new(caseType, item.Depth + 1, SerializationSupport.Requirement.Field, null));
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

            var baseType = namedType.BaseType;
            while (baseType is not null && symbols.IsSerializerTransparent(baseType))
            {
                baseType = baseType.BaseType;
            }

            if (baseType is { SpecialType: not SpecialType.System_Object and not SpecialType.System_ValueType })
            {
                pending.Push(new(baseType, item.Depth + 1, SerializationSupport.Requirement.Base, null));
            }

            foreach (var (memberType, declaredMemberType) in symbols.GetSerializedMembers(namedType, attribute))
            {
                pending.Push(new(memberType, item.Depth + 1, SerializationSupport.Requirement.Field, null, declaredMemberType));
            }
        }

        void Report(ITypeSymbol type, string reason) => context.ReportDiagnostic(Diagnostic.Create(rule, location,
            type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat),
            owner.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat), reason));

        static bool Contains(ConverterPath? path, ITypeSymbol type)
        {
            for (; path is not null; path = path.Parent)
            {
                if (SymbolEqualityComparer.Default.Equals(path.Type, type)) return true;
            }

            return false;
        }
    }

    private sealed record PendingType(ITypeSymbol Type, int Depth, SerializationSupport.Requirement Requirement,
        ConverterPath? ConverterPath, ITypeSymbol? DeclaredType = null);

    private sealed record ConverterPath(ITypeSymbol Type, ConverterPath? Parent);

    private sealed class LazySerializationSupport(Compilation compilation, INamedTypeSymbol generateSerializer)
    {
        private readonly object _gate = new();
        private SerializationSupport? _value;

        public SerializationSupport Get(CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref _value) is { } existing)
            {
                return existing;
            }

            lock (_gate)
            {
                if (_value is { } value)
                {
                    return value;
                }

                value = SerializationSupport.Create(compilation, generateSerializer, cancellationToken);
                Volatile.Write(ref _value, value);
                return value;
            }
        }
    }

    private sealed class SerializationSymbols
    {
        private readonly INamedTypeSymbol _grain;
        private readonly INamedTypeSymbol? _observer;
        private readonly INamedTypeSymbol? _addressable;
        private readonly INamedTypeSymbol? _grainBase;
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
        private readonly ConcurrentDictionary<INamedTypeSymbol, ImmutableArray<INamedTypeSymbol>> _closedSubtypes = new(SymbolEqualityComparer.Default);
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
        }

        public INamedTypeSymbol GenerateSerializer { get; }
        public IArrayTypeSymbol IntArrayType { get; }
        public INamedTypeSymbol? StatefulGrain { get; }
        public INamedTypeSymbol? PersistentState { get; }
        public bool IsGrainContract(INamedTypeSymbol type) => Implements(type, _grain) || Implements(type, _observer);
        public bool IsGrainImplementation(INamedTypeSymbol type) => IsGrainContract(type) || Implements(type, _grainBase);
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
            var pending = new Stack<INamespaceOrTypeSymbol>();
            pending.Push(assembly.GlobalNamespace);
            while (pending.Count > 0)
            {
                var current = pending.Pop();
                foreach (var member in current.GetMembers().OfType<INamespaceOrTypeSymbol>())
                {
                    pending.Push(member);
                }

                if (current is INamedTypeSymbol type)
                {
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

        private static bool Implements(INamedTypeSymbol type, INamedTypeSymbol? contract) => contract is not null
            && (SymbolEqualityComparer.Default.Equals(type, contract)
                || type.AllInterfaces.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, contract)));

        public AttributeData? GetAttribute(ISymbol symbol, INamedTypeSymbol? attribute) => symbol.GetAttributes()
            .FirstOrDefault(candidate => SymbolEqualityComparer.Default.Equals(candidate.AttributeClass, attribute));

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
    }
}
