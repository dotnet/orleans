using System.Collections.Immutable;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Orleans.CodeGenerator.Model;
using Orleans.CodeGenerator.SyntaxGeneration;

namespace Orleans.CodeGenerator;

internal static class SerializerFactoryGenerator
{
    // Configuration statements are written inside the context's partial class and configuration method.
    private const int ContextStatementIndentation = 2;

    internal sealed class Registration(ITypeSymbol type, bool isProvided = false)
    {
        public ITypeSymbol Type { get; } = type;
        public bool IsProvided { get; } = isProvided;
        public string Codec { get; set; } = "";
        public string Copier { get; set; } = "";
        public string CodecConstruction { get; set; } = "";
        public string CopierConstruction { get; set; } = "";
        public ImmutableArray<string> CodecDependencies { get; set; } = [];
        public ImmutableArray<string> CopierDependencies { get; set; } = [];
        public bool HasBaseCodec { get; set; }
        public bool HasBaseCopier { get; set; }
        public List<ITypeSymbol> Dependencies { get; } = [];
        public ISerializableTypeDescription? Model { get; set; }
        public ITypeSymbol? ResponseResult { get; set; }
        public INamedTypeSymbol? ReferencedCodec { get; set; }
        public INamedTypeSymbol? ReferencedCopier { get; set; }
        public List<IArrayTypeSymbol> CanonicalArrays { get; } = [];

        internal Registration Clone()
        {
            var result = new Registration(Type, IsProvided)
            {
                Codec = Codec,
                Copier = Copier,
                CodecConstruction = CodecConstruction,
                CopierConstruction = CopierConstruction,
                CodecDependencies = CodecDependencies,
                CopierDependencies = CopierDependencies,
                HasBaseCodec = HasBaseCodec,
                HasBaseCopier = HasBaseCopier,
                Model = Model,
                ResponseResult = ResponseResult,
                ReferencedCodec = ReferencedCodec,
                ReferencedCopier = ReferencedCopier
            };
            result.Dependencies.AddRange(Dependencies);
            result.CanonicalArrays.AddRange(CanonicalArrays);
            return result;
        }
    }

    internal sealed class Graph(IReadOnlyDictionary<ITypeSymbol, Registration> registrations, string configurationStatements)
    {
        public IReadOnlyDictionary<ITypeSymbol, Registration> Registrations { get; } = registrations;
        public string ConfigurationStatements { get; } = configurationStatements;
    }

    internal sealed record Failure(ITypeSymbol Type, string Reason, bool RequiresImplementation = false);

    internal static bool HasSupportedModelConstruction(ISerializableTypeDescription model)
        => !model.HasComplexBaseType && !model.UseActivator && model.SerializationHooks.Count == 0;

    private sealed record ServiceConstruction(string Implementation, string Expression, ImmutableArray<string> Dependencies)
    {
        internal static ServiceConstruction Create(string implementation, string expression, IEnumerable<string> dependencies)
            => new(implementation, expression, [.. dependencies
                .Where(static type => type != "global::Orleans.Serialization.Serializers.ICodecProvider")
                .Distinct(StringComparer.Ordinal)]);
    }

    private static void AppendService(SourceWriter source, ServiceConstruction construction, bool useDefaults,
        string? service = null, bool describeEmptyDependencies = false)
    {
        var statement = new StringBuilder("options.").Append(useDefaults ? "AddDefaultSerializerService" : "AddSerializerService")
            .Append('<').Append(service ?? construction.Implementation);
        if (useDefaults && service is not null) statement.Append(", ").Append(construction.Implementation);
        statement.Append(">(static provider => ").Append(service is null ? construction.Expression : Resolve(construction.Implementation));
        if (useDefaults && (describeEmptyDependencies || !construction.Dependencies.IsEmpty))
            statement.Append(", dependencies: ").Append(DefaultServiceDependencies(construction.Dependencies));
        source.WriteLine(statement.Append(");").ToString());
    }

    private static void AppendRegistration(SourceWriter source, string type, ServiceConstruction codec, ServiceConstruction copier,
        bool useDefaults, bool servicesOnly = false, bool describeEmptyDependencies = false)
    {
        AppendService(source, codec, useDefaults, describeEmptyDependencies: describeEmptyDependencies);
        AppendService(source, copier, useDefaults, describeEmptyDependencies: describeEmptyDependencies);
        if (servicesOnly)
        {
            AppendService(source, codec, useDefaults, $"global::Orleans.Serialization.Codecs.IFieldCodec<{type}>", describeEmptyDependencies);
            AppendService(source, copier, useDefaults, $"global::Orleans.Serialization.Cloning.IDeepCopier<{type}>", describeEmptyDependencies);
            return;
        }
        var statement = new StringBuilder("options.").Append(useDefaults ? "AddDefaultSerializer" : "AddSerializer").Append('<').Append(type);
        if (useDefaults) statement.Append(", ").Append(codec.Implementation).Append(", ").Append(copier.Implementation);
        statement.Append(">(static provider => ").Append(Resolve(codec.Implementation))
            .Append(", static provider => ").Append(Resolve(copier.Implementation));
        if (useDefaults && (describeEmptyDependencies || !codec.Dependencies.IsEmpty || !copier.Dependencies.IsEmpty))
            statement.Append(", codecDependencies: ").Append(DefaultServiceDependencies(codec.Dependencies))
                .Append(", copierDependencies: ").Append(DefaultServiceDependencies(copier.Dependencies));
        source.WriteLine(statement.Append(");").ToString());
    }

    private static void AppendReferencedRegistration(SourceWriter source, ITypeSymbol type, INamedTypeSymbol codec, INamedTypeSymbol copier,
        bool preferCompleteCodecConstructor = false)
        => AppendRegistration(source, Name(type),
            ServiceConstruction.Create(Name(codec), ConstructReferenced(Name(codec), codec, preferCompleteCodecConstructor),
                ConstructorDependencies(codec, preferCompleteCodecConstructor)),
            ServiceConstruction.Create(Name(copier), ConstructReferenced(Name(copier), copier), ConstructorDependencies(copier)),
            useDefaults: true, describeEmptyDependencies: true);

    private static void AppendArgumentMetadata(SourceWriter source, ITypeSymbol type, HashSet<ITypeSymbol> registered, Compilation compilation)
    {
        if (!registered.Add(type) || ContainsTypeParameter(type)
            || !compilation.IsSymbolAccessibleWithin(type, compilation.Assembly)) return;
        source.WriteLine($"options.AddGenericArgumentMetadata(typeof({Name(type)}));");
        if (type is INamedTypeSymbol named)
        {
            foreach (var argument in named.TypeArguments) AppendArgumentMetadata(source, argument, registered, compilation);
        }
        else if (type is IArrayTypeSymbol array)
        {
            AppendArgumentMetadata(source, array.ElementType, registered, compilation);
        }
    }

    internal static Graph? CreateRpcModelRoot(
        IGeneratorServices services,
        INamedTypeSymbol type,
        CancellationToken cancellationToken)
        => CreateRpcModelRoot(services, type, cancellationToken, new ConstructionScope(), includeResponse: true);

    /// <summary>
    /// Tracks the construction fallback's visited types and the generated models whose members it is visiting.
    /// </summary>
    private sealed class ConstructionScope
    {
        public HashSet<ITypeSymbol> Types { get; } = new(SymbolEqualityComparer.Default);

        public List<ITypeSymbol> Models { get; } = [];
    }

    private static Graph? CreateRpcModelRoot(
        IGeneratorServices services,
        INamedTypeSymbol type,
        CancellationToken cancellationToken,
        ConstructionScope scope,
        bool includeResponse)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var originalBinding = services.Compilation.GetSemanticModel(services.Compilation.SyntaxTrees.First());
        type = originalBinding.GetSpeculativeTypeInfo(0, type.ToTypeSyntax(), SpeculativeBindingOption.BindAsTypeOrNamespace).Type as INamedTypeSymbol
            ?? throw new InvalidOperationException($"Unable to bind serialization construction type {type}.");
        // Built-in collection codecs depend only on their elements, so model members are the only edges which grow types.
        // Expanding models therefore end the fallback graph.
        if (!scope.Types.Add(type) || ContainsTypeParameter(type) || type.ContainingType is { IsGenericType: true }
            || FindExpansion(type, scope.Models) is not null
            || type.IsAbstract || type.TypeKind == TypeKind.Interface || LanguageFeatureSymbols.IsUnion(type)
            || !type.HasAttribute(services.LibraryTypes.GenerateSerializerAttribute))
        {
            return null;
        }

        var registration = new Registration(type);
        var result = new SourceWriter(initialIndentation: ContextStatementIndentation);
        AppendArgumentMetadata(result, type, new(SymbolEqualityComparer.Default), services.Compilation);
        var inspectionCompilation = services.Compilation;
        var inspectionType = type;
        var inspectionLibrary = services.LibraryTypes;
        if (!SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, services.Compilation.Assembly))
        {
            inspectionCompilation = services.Compilation.WithOptions(services.Compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All));
            var binding = inspectionCompilation.GetSemanticModel(inspectionCompilation.SyntaxTrees.First());
            inspectionType = binding.GetSpeculativeTypeInfo(0, type.ToTypeSyntax(), SpeculativeBindingOption.BindAsTypeOrNamespace).Type as INamedTypeSymbol
                ?? throw new InvalidOperationException($"Unable to bind referenced serialization type {type}.");
            inspectionLibrary = LibraryTypes.FromCompilation(inspectionCompilation, services.Options);
        }
        ISerializableTypeDescription? constructionModel;
        try
        {
            if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, services.Compilation.Assembly))
            {
                constructionModel = SerializableSourceOutputGenerator.CreateSerializableTypeDescription(services, type);
            }
            else
            {
                // Reference assemblies preserve constructor contracts, but can omit serialized private fields.
                var fields = new FieldIdAssignmentHelper(inspectionType, [], GenerateFieldIds.None, inspectionLibrary);
                constructionModel = new SerializableTypeDescription(inspectionCompilation, inspectionType, false,
                    SerializableSourceOutputGenerator.GetDataMembers(fields), inspectionLibrary);
            }
        }
        catch (OrleansGeneratorDiagnosticAnalysisException)
        {
            return null;
        }
        if (constructionModel is null)
        {
            return null;
        }

        var requiresActivator = false;
        INamedTypeSymbol? referencedActivator = null;
        var codecDependencies = new List<string>();
        var copierDependencies = new List<string>();
        if (SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, services.Compilation.Assembly))
        {
            var model = type.IsGenericType
                ? SerializableSourceOutputGenerator.CreateSerializableTypeDescription(services, type.OriginalDefinition)!
                : constructionModel;
            DescribeGeneratedModel(registration, type, model);
            var modelCodecConstruction = new SerializerGenerator(services).GetConstruction(model);
            var modelCopierConstruction = new CopierGenerator(services).GetConstruction(model);
            registration.CodecConstruction = ConstructGenerated(registration.Codec, modelCodecConstruction, model, type);
            registration.CopierConstruction = ConstructGenerated(registration.Copier, modelCopierConstruction, model, type);
            requiresActivator = model.UseActivator;
            codecDependencies.AddRange(ConstructorDependencies(modelCodecConstruction, model, type));
            copierDependencies.AddRange(ConstructorDependencies(modelCopierConstruction, model, type));
        }
        else
        {
            var generatedNamespace = SerializerGenerator.GetGeneratedNamespaceName(type);
            var codecType = ResolveModelImplementation(SerializerGenerator.GetSimpleClassName(type.Name));
            if (codecType is null)
            {
                return null;
            }

            registration.Codec = Name(codecType);
            registration.CodecConstruction = ConstructReferenced(registration.Codec, codecType);
            codecDependencies.AddRange(ConstructorDependencies(codecType));
            requiresActivator = HasActivatorDependency(codecType);
            if (services.LibraryTypes.IsShallowCopyable(type))
            {
                registration.Copier = $"global::Orleans.Serialization.Cloning.ShallowCopier<{Name(type)}>";
                registration.CopierConstruction = $"new {registration.Copier}()";
            }
            else
            {
                var copierType = ResolveModelImplementation(CopierGenerator.GetSimpleClassName(type.Name));
                if (copierType is null)
                {
                    return null;
                }

                registration.Copier = Name(copierType);
                registration.CopierConstruction = ConstructReferenced(registration.Copier, copierType);
                copierDependencies.AddRange(ConstructorDependencies(copierType));
                requiresActivator |= HasActivatorDependency(copierType);
            }

            INamedTypeSymbol? ResolveModelImplementation(string name)
            {
                var arity = type.TypeArguments.Length;
                var definition = inspectionCompilation.GetTypeByMetadataName($"{generatedNamespace}.{name}{(arity > 0 ? $"`{arity}" : "")}");
                return definition is null || arity == 0 ? definition : definition.Construct([.. type.TypeArguments]);
            }
            if (requiresActivator)
                referencedActivator = ResolveModelImplementation(ActivatorGenerator.GetSimpleClassName(constructionModel));
        }

        if (requiresActivator
            && (type.HasAttribute(services.LibraryTypes.UseActivatorAttribute) && !constructionModel.HasActivatorConstructor && referencedActivator is null
                || constructionModel.HasActivatorConstructor && !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, services.Compilation.Assembly)
                    && (referencedActivator is null || !inspectionCompilation.IsSymbolAccessibleWithin(referencedActivator, inspectionCompilation.Assembly))))
        {
            return null;
        }

        var responseType = services.Compilation.GetTypeByMetadataName("Orleans.Serialization.Invocation.Response`1")!.Construct(type);
        var codec = $"global::Orleans.Serialization.Invocation.ResponseCodec<{Name(type)}, {registration.Codec}>";
        var copier = $"global::Orleans.Serialization.Invocation.ResponseCopier<{Name(type)}, {registration.Copier}>";
        foreach (var member in constructionModel.Members)
        {
            var memberName = Name(member.Type);
            if (member.IsSerializable)
                codecDependencies.Add($"global::Orleans.Serialization.Codecs.IFieldCodec<{memberName}>");
            if (member.IsCopyable && !services.LibraryTypes.IsShallowCopyable(type))
                copierDependencies.Add($"global::Orleans.Serialization.Cloning.IDeepCopier<{memberName}>");
        }
        scope.Models.Add(type);
        foreach (var memberType in constructionModel.Members
            .Where(static member => member.IsSerializable || member.IsCopyable)
            .Select(static member => member.Type)
            .Distinct<ITypeSymbol>(SymbolEqualityComparer.Default))
        {
            var originalType = originalBinding.GetSpeculativeTypeInfo(0, memberType.ToTypeSyntax(), SpeculativeBindingOption.BindAsTypeOrNamespace).Type
                ?? throw new InvalidOperationException($"Unable to bind serialization construction dependency {memberType}.");
            AppendConstructionDependency(services, originalType, cancellationToken, scope, result);
        }
        scope.Models.RemoveAt(scope.Models.Count - 1);

        if (referencedActivator is not null)
        {
            result.WriteLine($"options.AddDefaultSerializerService<global::Orleans.Serialization.Activators.IActivator<{Name(type)}>, {Name(referencedActivator)}>(static provider => {ConstructReferenced(Name(referencedActivator), referencedActivator)}, dependencies: {DefaultServiceDependencies(ConstructorDependencies(referencedActivator))});");
        }
        else if (requiresActivator && constructionModel.HasActivatorConstructor
            && SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, services.Compilation.Assembly))
        {
            var activatorName = $"global::{constructionModel.GeneratedNamespace}.{ActivatorGenerator.GetSimpleClassName(constructionModel)}";
            if (type.IsGenericType)
                activatorName += $"<{string.Join(", ", type.TypeArguments.Select(Name))}>";
            var activatorDependencies = constructionModel.ActivatorConstructorParameters.Select(CodeText.Type).ToArray();
            var activatorArguments = activatorDependencies.Select(static dependency =>
                dependency == "global::Orleans.Serialization.Serializers.ICodecProvider" ? "provider" : Resolve(dependency));
            result.WriteLine($"options.AddDefaultSerializerService<global::Orleans.Serialization.Activators.IActivator<{Name(type)}>, {activatorName}>(static provider => new {activatorName}({string.Join(", ", activatorArguments)}), dependencies: {DefaultServiceDependencies(activatorDependencies)});");
        }
        else if (requiresActivator && !type.HasAttribute(services.LibraryTypes.UseActivatorAttribute)
            && !constructionModel.HasActivatorConstructor)
        {
            var factory = type.IsValueType ? "CreateDefaultValueTypeActivator" : "CreateDefaultReferenceTypeActivator";
            result.WriteLine($"options.AddDefaultSerializerService<global::Orleans.Serialization.Activators.IActivator<{Name(type)}>, global::Orleans.Serialization.Activators.IActivator<{Name(type)}>>(static provider => global::Orleans.Serialization.GeneratedCodeHelpers.OrleansGeneratedCodeHelper.{factory}<{Name(type)}>());");
        }

        var codecConstruction = ServiceConstruction.Create(registration.Codec, registration.CodecConstruction, codecDependencies);
        var copierConstruction = ServiceConstruction.Create(registration.Copier, registration.CopierConstruction, copierDependencies);
        AppendRegistration(result, Name(type), codecConstruction, copierConstruction, useDefaults: true, servicesOnly: true, describeEmptyDependencies: true);
        if (type.IsValueType && type.TypeKind != TypeKind.Enum)
        {
            AppendService(result, codecConstruction, useDefaults: true,
                $"global::Orleans.Serialization.Serializers.IValueSerializer<{Name(type)}>", describeEmptyDependencies: true);
        }
        if (!includeResponse)
        {
            return new Graph(new Dictionary<ITypeSymbol, Registration>(SymbolEqualityComparer.Default) { [type] = registration }, result.ToString());
        }

        AppendRegistration(result, Name(responseType),
            ServiceConstruction.Create(codec, $"new {codec}(caller => {Resolve(registration.Codec, "caller")})", [registration.Codec]),
            ServiceConstruction.Create(copier, $"new {copier}(caller => {Resolve(registration.Copier, "caller")})", [registration.Copier]),
            useDefaults: true, describeEmptyDependencies: true);
        result.WriteLine($"options.AddAllowedType(typeof({Name(responseType)}));");
        return new Graph(new Dictionary<ITypeSymbol, Registration>(SymbolEqualityComparer.Default) { [type] = registration }, result.ToString());

        bool HasActivatorDependency(INamedTypeSymbol implementation)
            => implementation.InstanceConstructors.SelectMany(static constructor => constructor.Parameters)
                .Any(parameter => parameter.Type is INamedTypeSymbol dependency
                    && SymbolEqualityComparer.Default.Equals(dependency.OriginalDefinition, inspectionLibrary.IActivator_1)
                    && SymbolEqualityComparer.Default.Equals(dependency.TypeArguments[0], inspectionType));

    }

    internal static Graph CreateRpcConstructionRoot(IGeneratorServices services, ITypeSymbol type, CancellationToken cancellationToken)
    {
        var result = new SourceWriter(initialIndentation: ContextStatementIndentation);
        AppendConstructionDependency(services, type, cancellationToken, new ConstructionScope(), result);
        return new Graph(new Dictionary<ITypeSymbol, Registration>(SymbolEqualityComparer.Default), result.ToString());
    }

    private static void AppendConstructionDependency(IGeneratorServices services, ITypeSymbol dependency, CancellationToken cancellationToken,
        ConstructionScope scope, SourceWriter result)
    {
        cancellationToken.ThrowIfCancellationRequested();
        dependency = dependency.WithNullableAnnotation(NullableAnnotation.None);
        if (scope.Types.Contains(dependency)) return;
        if (TryCreate(services, [dependency], cancellationToken, out var finite, out _, useDefaultFactories: true)
            && !finite.Registrations.Keys.OfType<INamedTypeSymbol>().Any(named =>
                SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, services.Compilation.GetTypeByMetadataName("System.Collections.Generic.Dictionary`2"))))
        {
            foreach (var registered in finite.Registrations.Keys) scope.Types.Add(registered);
            result.WriteFragment(finite.ConfigurationStatements);
            return;
        }

        if (dependency is INamedTypeSymbol modelType && modelType.HasAttribute(services.LibraryTypes.GenerateSerializerAttribute)
            && CreateRpcModelRoot(services, modelType, cancellationToken, scope, includeResponse: false) is { } modelGraph)
        {
            result.WriteFragment(modelGraph.ConfigurationStatements);
            return;
        }
        else
        {
            scope.Types.Add(dependency);
        }

        if (dependency is INamedTypeSymbol tupleType && TryGetTupleServices(services, tupleType, out var tupleCodec, out var tupleCopier))
        {
            foreach (var element in tupleType.TypeArguments) AppendConstructionDependency(services, element, cancellationToken, scope, result);
            AppendReferencedRegistration(result, tupleType, tupleCodec, tupleCopier);
            return;
        }

        if (dependency is IArrayTypeSymbol { IsSZArray: true } arrayType)
        {
            AppendConstructionDependency(services, arrayType.ElementType, cancellationToken, scope, result);
            var codec = services.LibraryTypes.ArrayCodec.Construct(arrayType.ElementType);
            var copier = services.LibraryTypes.ArrayCopier.Construct(arrayType.ElementType);
            AppendReferencedRegistration(result, arrayType, codec, copier);
            return;
        }

        if (dependency is INamedTypeSymbol collection
            && TryGetConstructionCollectionServices(services, collection, out var collectionCodec, out var collectionCopier))
        {
            var codec = collectionCodec;
            var copier = collectionCopier;
            foreach (var argument in collection.TypeArguments) AppendConstructionDependency(services, argument, cancellationToken, scope, result);
            foreach (var parameter in codec.InstanceConstructors.SelectMany(static constructor => constructor.Parameters))
            {
                if (parameter.Type is INamedTypeSymbol contract
                    && (SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, services.LibraryTypes.FieldCodec_1)
                        || SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, services.LibraryTypes.ValueSerializer)))
                    AppendConstructionDependency(services, contract.TypeArguments[0], cancellationToken, scope, result);
            }
            AppendReferencedRegistration(result, collection, codec, copier, preferCompleteCodecConstructor: true);
            return;
        }

        var name = Name(dependency);
        IEnumerable<ITypeSymbol> bridgeDependencies = dependency switch
        {
            INamedTypeSymbol bridge => bridge.TypeArguments.AsEnumerable(),
            IArrayTypeSymbol bridge => [bridge.ElementType],
            _ => []
        };
        // Metadata bridges add service contracts, while type dispatch stays with ordinary metadata.
        result.WriteLine($"options.AddDefaultSerializerService<global::Orleans.Serialization.Codecs.IFieldCodec<{name}>>(static provider => provider.GetCodec<{name}>(), dependencies: {DefaultDependencyServices(bridgeDependencies, codec: true)});");
        result.WriteLine($"options.AddDefaultSerializerService<global::Orleans.Serialization.Cloning.IDeepCopier<{name}>>(static provider => provider.GetDeepCopier<{name}>(), dependencies: {DefaultDependencyServices(bridgeDependencies, codec: false)});");
        if (dependency is INamedTypeSymbol named)
        {
            foreach (var argument in named.TypeArguments) AppendConstructionDependency(services, argument, cancellationToken, scope, result);
            if (services.LibraryTypes.GraphCodecs.FindByUnderlyingType(named.OriginalDefinition) is { } knownCodec
                && knownCodec.CodecType.IsGenericType)
            {
                var codec = knownCodec.CodecType.Construct([.. named.TypeArguments]);
                foreach (var parameter in codec.InstanceConstructors.SelectMany(static constructor => constructor.Parameters))
                {
                    if (parameter.Type is INamedTypeSymbol service
                        && (SymbolEqualityComparer.Default.Equals(service.OriginalDefinition, services.LibraryTypes.FieldCodec_1)
                            || SymbolEqualityComparer.Default.Equals(service.OriginalDefinition, services.LibraryTypes.DeepCopier_1)))
                    {
                        AppendConstructionDependency(services, service.TypeArguments[0], cancellationToken, scope, result);
                    }
                }
            }
        }
        else if (dependency is IArrayTypeSymbol array)
        {
            AppendConstructionDependency(services, array.ElementType, cancellationToken, scope, result);
        }
    }

    internal static bool TryCreate(
        IGeneratorServices services,
        IEnumerable<ITypeSymbol> roots,
        CancellationToken cancellationToken,
        [NotNullWhen(true)] out Graph? graph,
        [NotNullWhen(false)] out Failure? failure,
        bool useDefaultFactories = false,
        ISet<ITypeSymbol>? declaredRoots = null)
        => TryCreate(services, roots, [], cancellationToken, out graph, out failure, useDefaultFactories, declaredRoots);

    internal static bool TryCreate(
        IGeneratorServices services,
        IEnumerable<ITypeSymbol> roots,
        IReadOnlyCollection<ITypeSymbol> providedRoots,
        CancellationToken cancellationToken,
        [NotNullWhen(true)] out Graph? graph,
        [NotNullWhen(false)] out Failure? failure,
        bool useDefaultFactories = false,
        ISet<ITypeSymbol>? declaredRoots = null)
    {
        graph = null;
        failure = null;
        var implementationCompilation = services.Compilation is CSharpCompilation csharp
            ? csharp.WithOptions(csharp.Options.WithMetadataImportOptions(MetadataImportOptions.All))
            : services.Compilation;
        var registrations = new Dictionary<ITypeSymbol, Registration>(SymbolEqualityComparer.Default);
        foreach (var root in providedRoots)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var type = root.WithNullableAnnotation(NullableAnnotation.None);
            if (registrations.ContainsKey(type)) continue;
            registrations.Add(type, new Registration(type, isProvided: true));
        }
        var declaredTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var pending = new Queue<ITypeSymbol>();
        foreach (var root in roots)
        {
            AddClosedType(root);
            pending.Enqueue(root);
        }
        if (declaredRoots is not null)
        {
            foreach (var root in declaredRoots) AddClosedType(root);
        }

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var root = pending.Dequeue();
            var type = root.WithNullableAnnotation(NullableAnnotation.None);
            if (registrations.ContainsKey(type)) continue;
            var registration = new Registration(type);
            if (Describe(registration, services, implementationCompilation, cancellationToken, out var requiresImplementation) is { } reason)
            {
                if (!requiresImplementation)
                {
                    failure = new(type, reason);
                    return false;
                }

                // Keep checking contracts whose types are available even when runtime metadata is omitted.
                failure ??= new(type, reason, RequiresImplementation: true);
            }
            registrations.Add(type, registration);

            foreach (var dependency in registration.Dependencies)
            {
                var dependencyType = dependency.WithNullableAnnotation(NullableAnnotation.None);
                if (registrations.ContainsKey(dependencyType)) continue;

                // A root's type arguments are a finite part of its declaration. Model-member
                // dependencies outside that set require their own closed root.
                if (!declaredTypes.Contains(dependencyType)
                    && services.LibraryTypes.StaticCodecs.FindByUnderlyingType(dependencyType) is null)
                {
                    failure = new(dependencyType, $"it is a dependency of '{type}'; declare it as a serializer context root");
                    return false;
                }

                pending.Enqueue(dependencyType);
            }
        }

        if (failure is not null)
        {
            var metadata = new SourceWriter(initialIndentation: ContextStatementIndentation);
            var visited = new HashSet<ITypeSymbol>(providedRoots, SymbolEqualityComparer.Default);
            foreach (var type in registrations.Keys)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (AppendTypeMetadata(metadata, type, services.LibraryTypes, visited) is { } metadataFailure)
                {
                    failure = metadataFailure;
                    break;
                }
            }

            return false;
        }

        return TryBuildGraph(services, registrations, implementationCompilation, cancellationToken, out graph, out failure, useDefaultFactories);

        void AddClosedType(ITypeSymbol type)
        {
            type = type.WithNullableAnnotation(NullableAnnotation.None);
            if (!declaredTypes.Add(type)) return;
            if (type is INamedTypeSymbol named)
            {
                foreach (var argument in named.TypeArguments) AddClosedType(argument);
            }
            else if (type is IArrayTypeSymbol array)
            {
                AddClosedType(array.ElementType);
            }
        }
    }

    // The JIT RPC fallback can inspect model members without a closed context, so stop expanding shapes there.
    private static ITypeSymbol? FindExpansion(ITypeSymbol type, IEnumerable<ITypeSymbol> ancestors)
    {
        if (type is not INamedTypeSymbol { IsGenericType: true } generic) return null;
        var size = GetSize(generic);
        return ancestors.FirstOrDefault(ancestor => ancestor is INamedTypeSymbol candidate
            && SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, generic.OriginalDefinition)
            && GetSize(candidate) < size);

        static int GetSize(ITypeSymbol symbol) => symbol switch
        {
            INamedTypeSymbol named => 1 + named.TypeArguments.Sum(GetSize) + (named.ContainingType is { } containing ? GetSize(containing) : 0),
            IArrayTypeSymbol array => 1 + GetSize(array.ElementType),
            _ => 1,
        };
    }

    internal static Graph Combine(IGeneratorServices services, IEnumerable<Graph> graphs, CancellationToken cancellationToken)
    {
        var registrations = new Dictionary<ITypeSymbol, Registration>(SymbolEqualityComparer.Default);
        foreach (var candidate in graphs)
        {
            foreach (var entry in candidate.Registrations)
            {
                if (registrations.ContainsKey(entry.Key)) continue;
                registrations.Add(entry.Key, entry.Value.Clone());
            }
        }
        var compilation = services.Compilation.WithOptions(services.Compilation.Options.WithMetadataImportOptions(MetadataImportOptions.All));
        // Default-factory graphs skip metadata admission, the only way graph building fails.
        var built = TryBuildGraph(services, registrations, compilation, cancellationToken, out var graph, out _, useDefaultFactories: true);
        Debug.Assert(built);
        return graph!;
    }

    private static bool TryBuildGraph(IGeneratorServices services, Dictionary<ITypeSymbol, Registration> registrations,
        Compilation implementationCompilation, CancellationToken cancellationToken,
        [NotNullWhen(true)] out Graph? graph, [NotNullWhen(false)] out Failure? failure, bool useDefaultFactories)
    {
        graph = null;
        failure = null;
        var result = new SourceWriter(initialIndentation: ContextStatementIndentation);
        foreach (var registration in registrations.Values) ResolveResponseImplementations(registration);
        var addService = useDefaultFactories ? "AddDefaultSerializerService" : "AddSerializerService";
        var metadataTypes = new HashSet<ITypeSymbol>(
            registrations.Values.Where(static registration => registration.IsProvided).Select(static registration => registration.Type),
            SymbolEqualityComparer.Default);
        var argumentTypes = new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default);
        var auxiliaryServices = new HashSet<string>(StringComparer.Ordinal);

        foreach (var registration in registrations.Values.OrderBy(value => Name(value.Type), StringComparer.Ordinal))
        {
            if (registration.IsProvided) continue;
            cancellationToken.ThrowIfCancellationRequested();
            AppendArgumentMetadata(result, registration.Type, argumentTypes, services.Compilation);
            var typeName = Name(registration.Type);
            var hasBaseCodec = registration.HasBaseCodec;
            var hasBaseCopier = registration.HasBaseCopier;
            var codecDependencies = new List<string>(registration.CodecDependencies);
            var copierDependencies = new List<string>(registration.CopierDependencies);
            if (registration.ReferencedCodec is { } referencedCodec)
            {
                var implementationLibrary = LibraryTypes.FromCompilation(implementationCompilation, services.Options);
                hasBaseCodec = referencedCodec.AllInterfaces.Any(contract =>
                    SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, implementationLibrary.BaseCodec_1));
                hasBaseCopier = registration.ReferencedCopier?.AllInterfaces.Any(contract =>
                    SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, implementationLibrary.BaseCopier_1)) == true;
                registration.CodecConstruction = ConstructReferenced(registration.Codec, referencedCodec);
                registration.CopierConstruction = registration.ReferencedCopier is { } referencedCopier
                    ? ConstructReferenced(registration.Copier, referencedCopier)
                    : $"new {registration.Copier}()";
                codecDependencies.AddRange(ConstructorDependencies(referencedCodec));
                if (registration.ReferencedCopier is { } copierType)
                    copierDependencies.AddRange(ConstructorDependencies(copierType));
            }
            else if (registration.Model is null && registration.Dependencies.Count > 0)
            {
                var codecArguments = new List<string>();
                var copierArguments = new List<string>();
                foreach (var dependency in registration.Dependencies)
                {
                    var target = registrations[dependency.WithNullableAnnotation(NullableAnnotation.None)];
                    var cyclic = MayReach(target, registration.Type, registrations, new(SymbolEqualityComparer.Default));
                    var consumesConcreteService = (!cyclic && useDefaultFactories) || registration.ResponseResult is not null;
                    codecDependencies.Add(consumesConcreteService
                        ? target.Codec
                        : $"global::Orleans.Serialization.Codecs.IFieldCodec<{Name(dependency)}>");
                    copierDependencies.Add(consumesConcreteService
                        ? target.Copier
                        : $"global::Orleans.Serialization.Cloning.IDeepCopier<{Name(dependency)}>");
                    codecArguments.Add(cyclic && registration.ResponseResult is not null
                        ? $"caller => {Resolve(target.Codec, "caller")}"
                        : cyclic
                        ? $"CreateCodecHolder<{Name(dependency)}>(provider)"
                        : useDefaultFactories || registration.ResponseResult is not null ? Resolve(target.Codec) : $"provider.GetCodec<{Name(dependency)}>()");
                    copierArguments.Add(cyclic && registration.ResponseResult is not null
                        ? $"caller => {Resolve(target.Copier, "caller")}"
                        : cyclic
                        ? $"CreateCopierHolder<{Name(dependency)}>(provider)"
                        : useDefaultFactories || registration.ResponseResult is not null ? Resolve(target.Copier) : $"provider.GetDeepCopier<{Name(dependency)}>()");
                }

                registration.CodecConstruction = $"new {registration.Codec}({string.Join(", ", codecArguments)})";
                registration.CopierConstruction = $"new {registration.Copier}({string.Join(", ", copierArguments)})";
            }

            var codecConstruction = ServiceConstruction.Create(registration.Codec, registration.CodecConstruction, codecDependencies);
            var copierConstruction = ServiceConstruction.Create(registration.Copier, registration.CopierConstruction, copierDependencies);
            AppendRegistration(result, typeName, codecConstruction, copierConstruction, useDefaultFactories);
            if (registration.Model is { IsValueType: true, IsEnumType: false })
            {
                AppendService(result, codecConstruction with { Dependencies = [] }, useDefaultFactories,
                    $"global::Orleans.Serialization.Serializers.IValueSerializer<{typeName}>");
            }
            if (hasBaseCodec)
            {
                AppendService(result, codecConstruction, useDefaultFactories,
                    $"global::Orleans.Serialization.Serializers.IBaseCodec<{typeName}>", describeEmptyDependencies: true);
            }
            if (hasBaseCopier)
            {
                AppendService(result, copierConstruction, useDefaultFactories,
                    $"global::Orleans.Serialization.Cloning.IBaseCopier<{typeName}>", describeEmptyDependencies: true);
            }

            foreach (var array in registration.CanonicalArrays)
            {
                var arrayRegistration = registrations[array.WithNullableAnnotation(NullableAnnotation.None)];
                var element = registrations[array.ElementType.WithNullableAnnotation(NullableAnnotation.None)];
                var canonicalCodec = Name(services.LibraryTypes.ArrayCodec.Construct(array.ElementType));
                var canonicalCopier = Name(services.LibraryTypes.ArrayCopier.Construct(array.ElementType));
                var cyclic = MayReach(element, registration.Type, registrations, new(SymbolEqualityComparer.Default));
                if (arrayRegistration.Codec != canonicalCodec && auxiliaryServices.Add(canonicalCodec))
                {
                    var codecDependency = cyclic ? $"CreateCodecHolder<{Name(array.ElementType)}>(provider)" : $"provider.GetCodec<{Name(array.ElementType)}>()";
                    result.WriteLine($"options.{addService}<{canonicalCodec}>(static provider => new {canonicalCodec}({codecDependency}));");
                }
                if (arrayRegistration.Copier != canonicalCopier && auxiliaryServices.Add(canonicalCopier))
                {
                    var copierDependency = cyclic ? $"CreateCopierHolder<{Name(array.ElementType)}>(provider)" : $"provider.GetDeepCopier<{Name(array.ElementType)}>()";
                    result.WriteLine($"options.{addService}<{canonicalCopier}>(static provider => new {canonicalCopier}({copierDependency}));");
                }
            }

            result.WriteLine($"options.AddAllowedType(typeof({typeName}));");
            if (!useDefaultFactories && AppendTypeMetadata(result, registration.Type, services.LibraryTypes, metadataTypes) is { } metadataFailure)
            {
                failure = metadataFailure;
                return false;
            }
        }

        graph = new Graph(registrations, result.ToString());
        return true;

        void ResolveResponseImplementations(Registration registration)
        {
            if (registration.ResponseResult is not { } resultType || registration.Codec.Length > 0) return;
            var target = registrations[resultType.WithNullableAnnotation(NullableAnnotation.None)];
            ResolveResponseImplementations(target);
            registration.Codec = $"global::Orleans.Serialization.Invocation.ResponseCodec<{Name(resultType)}, {target.Codec}>";
            registration.Copier = $"global::Orleans.Serialization.Invocation.ResponseCopier<{Name(resultType)}, {target.Copier}>";
        }
    }

    private static string DefaultDependencyServices(IEnumerable<ITypeSymbol> dependencies, bool codec)
        => DefaultServiceDependencies(dependencies.Select(dependency =>
            $"global::Orleans.Serialization.{(codec ? "Codecs.IFieldCodec" : "Cloning.IDeepCopier")}<{Name(dependency)}>"));

    private static string DefaultServiceDependencies(IEnumerable<string> dependencies)
    {
        var types = string.Join(", ", dependencies
            .Where(static type => type != "global::Orleans.Serialization.Serializers.ICodecProvider")
            .Distinct(StringComparer.Ordinal).Select(static type => $"typeof({type})"));
        return types.Length == 0 ? "new global::System.Type[] { }" : $"new global::System.Type[] {{ {types} }}";
    }

    private static IEnumerable<string> ConstructorDependencies(INamedTypeSymbol implementation, bool preferCompleteConstructor = false)
        => GetReferencedConstructor(implementation, preferCompleteConstructor).Parameters.Select(static parameter => Name(parameter.Type));

    private static IEnumerable<string> ConstructorDependencies(
        GeneratedTypeConstruction construction, ISerializableTypeDescription definition, INamedTypeSymbol type)
        => construction.RequiredServices.Select(service => CodeText.Type(SpecializeGeneratedSyntax(service, definition, type)));

    private static string? Describe(
        Registration registration, IGeneratorServices services, Compilation implementationCompilation,
        CancellationToken cancellationToken, out bool requiresImplementation)
    {
        requiresImplementation = false;
        var type = registration.Type;
        if (type is INamedTypeSymbol { IsUnboundGenericType: true } || ContainsTypeParameter(type))
            return "use a closed type with explicit generic arguments";
        if (services.LibraryTypes.StaticCodecs.FindByUnderlyingType(type) is { } primitive
            && type.SpecialType != SpecialType.System_Object)
        {
            if (primitive.CodecType.InstanceConstructors.All(constructor => constructor.Parameters.Length > 0))
                return "this built-in type requires runtime service configuration";
            var copier = services.LibraryTypes.StaticCopiers.FindByUnderlyingType(type);
            if (copier is null && !services.LibraryTypes.IsShallowCopyable(type))
                return "this built-in type requires a statically registered deep copier";
            registration.Codec = Name(primitive.CodecType);
            registration.Copier = copier is { }
                ? Name(copier.CopierType)
                : $"global::Orleans.Serialization.Cloning.ShallowCopier<{Name(type)}>";
            registration.CodecConstruction = $"new {registration.Codec}()";
            registration.CopierConstruction = $"new {registration.Copier}()";
            return null;
        }

        if (type is IArrayTypeSymbol array)
        {
            if (!array.IsSZArray) return "use a single-dimensional zero-based array";
            registration.Codec = $"global::Orleans.Serialization.Codecs.ArrayCodec<{Name(array.ElementType)}>";
            registration.Copier = $"global::Orleans.Serialization.Codecs.ArrayCopier<{Name(array.ElementType)}>";
            registration.Dependencies.Add(array.ElementType);
            return null;
        }

        if (type is not INamedTypeSymbol named || named.IsRefLikeType)
            return "use a serializable class, struct, enum, or supported collection";
        if (named.ContainingType is { IsGenericType: true })
            return "use a model declared outside a generic containing type";
        var definition = named.OriginalDefinition.ToDisplayString();
        if (definition == "Orleans.Serialization.Invocation.Response<TResult>")
        {
            registration.ResponseResult = named.TypeArguments[0];
            registration.Dependencies.Add(named.TypeArguments[0]);
            return null;
        }

        if (TryGetTupleServices(services, named, out var tupleCodec, out var tupleCopier))
        {
            registration.Codec = Name(tupleCodec);
            registration.Copier = Name(tupleCopier);
            registration.Dependencies.AddRange(named.TypeArguments);
            return null;
        }

        var collection = definition switch
        {
            "System.Collections.Generic.List<T>" => "List",
            "System.Collections.Generic.Dictionary<TKey, TValue>" => "Dictionary",
            "System.Collections.Generic.KeyValuePair<TKey, TValue>" => "KeyValuePair",
            "System.Nullable<T>" => "Nullable",
            _ => null
        };
        if (collection is not null)
        {
            var arguments = string.Join(", ", named.TypeArguments.Select(Name));
            registration.Codec = $"global::Orleans.Serialization.Codecs.{collection}Codec<{arguments}>";
            registration.Copier = $"global::Orleans.Serialization.Codecs.{collection}Copier<{arguments}>";
            registration.Dependencies.AddRange(named.TypeArguments);
            return null;
        }

        if (!named.HasAttribute(services.LibraryTypes.GenerateSerializerAttribute))
            return "apply GenerateSerializerAttribute to the model, or use List<T>, Dictionary<TKey, TValue>, Nullable<T>, or T[]";
        if (named.IsAbstract || named.TypeKind == TypeKind.Interface)
            return "declare concrete model types";
        if (LanguageFeatureSymbols.IsUnion(named))
            return "use a model which is not a union type";
        if (!SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, services.Compilation.Assembly))
            return DescribeReferenced(registration, named, services, implementationCompilation, cancellationToken, out requiresImplementation);
        ISerializableTypeDescription? model;
        try
        {
            model = SerializableSourceOutputGenerator.CreateSerializableTypeDescription(services, named);
        }
        catch (OrleansGeneratorDiagnosticAnalysisException exception)
        {
            return exception.Diagnostic.GetMessage();
        }
        if (model is null) return "the model has no generated serialization implementation";
        if (!HasSupportedModelConstruction(model))
            return "this context supports models with default construction, an object base, and generated member serialization";
        foreach (var member in model.Members)
        {
            if (!member.IsSerializable && !member.IsCopyable) continue;
            if (SymbolEqualityComparer.Default.Equals(named.ContainingAssembly, services.Compilation.Assembly))
            {
                var generatedMember = new SerializerGenerator.SerializableMember(services, member);
                if (generatedMember.GetGetterFieldDescription() is { Initialization: not null }
                    || generatedMember.GetSetterFieldDescription() is { Initialization: not null })
                    return $"serialized member '{member.Symbol.Name}' requires statically generated field accessor support";
            }
            registration.Dependencies.Add(member.Type);
        }

        var argumentsSuffix = named.IsGenericType
            ? $"<{string.Join(", ", named.TypeArguments.Select(Name))}>"
            : "";
        var generatedNamespace = SerializerGenerator.GetGeneratedNamespaceName(named);
        registration.Codec = $"global::{generatedNamespace}.{SerializerGenerator.GetSimpleClassName(named.Name)}{argumentsSuffix}";
        var definitionModel = named.IsGenericType
            ? SerializableSourceOutputGenerator.CreateSerializableTypeDescription(services, named.OriginalDefinition)!
            : model;
        registration.Copier = definitionModel.IsShallowCopyable
            ? $"global::Orleans.Serialization.Cloning.ShallowCopier<{Name(type)}>"
            : $"global::{generatedNamespace}.{CopierGenerator.GetSimpleClassName(named.Name)}{argumentsSuffix}";
        registration.Model = definitionModel;
        var codecConstruction = new SerializerGenerator(services).GetConstruction(definitionModel);
        var copierConstruction = new CopierGenerator(services).GetConstruction(definitionModel);
        registration.CodecConstruction = ConstructGenerated(registration.Codec, codecConstruction, definitionModel, named);
        registration.CopierConstruction = ConstructGenerated(registration.Copier, copierConstruction, definitionModel, named);
        registration.CodecDependencies = [.. ConstructorDependencies(codecConstruction, definitionModel, named)];
        registration.CopierDependencies = [.. ConstructorDependencies(copierConstruction, definitionModel, named)];
        registration.HasBaseCodec = codecConstruction.HasBaseContract;
        registration.HasBaseCopier = copierConstruction.HasBaseContract;
        return AddCanonicalArrays(registration, named, definitionModel, codecConstruction, copierConstruction, services, cancellationToken);
    }

    private static string? AddCanonicalArrays(
        Registration registration, INamedTypeSymbol named, ISerializableTypeDescription definitionModel,
        GeneratedTypeConstruction codecConstruction, GeneratedTypeConstruction copierConstruction,
        IGeneratorServices services, CancellationToken cancellationToken)
    {
        var substitutions = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var (parameter, argument) in definitionModel.TypeParameters.Zip(named.GetAllTypeArguments(),
            static (parameter, argument) => (parameter.Parameter, argument)))
            substitutions.Add(parameter, argument);
        foreach (var request in codecConstruction.CanonicalArrays.Concat(copierConstruction.CanonicalArrays))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var binding = services.Compilation.GetSemanticModel(services.Compilation.SyntaxTrees.First());
            var canonicalArray = binding.GetSpeculativeTypeInfo(0, CloseType(request).ToTypeSyntax(),
                SpeculativeBindingOption.BindAsTypeOrNamespace).Type as IArrayTypeSymbol;
            if (canonicalArray is null)
            {
                return "provide complete model metadata for its canonical array service requests";
            }
            if (!registration.CanonicalArrays.Any(existing => SymbolEqualityComparer.Default.Equals(existing, canonicalArray)))
                registration.CanonicalArrays.Add(canonicalArray);
            registration.Dependencies.Add(canonicalArray);
            registration.Dependencies.Add(canonicalArray.ElementType);
        }

        return null;

        ITypeSymbol CloseType(ITypeSymbol symbol)
        {
            switch (symbol)
            {
                case ITypeParameterSymbol parameter:
                    return substitutions[parameter];
                case IArrayTypeSymbol array:
                    return services.Compilation.CreateArrayTypeSymbol(CloseType(array.ElementType), array.Rank);
                case INamedTypeSymbol { IsGenericType: true } generic:
                    var definition = generic is { TypeKind: not TypeKind.Error, ContainingType.IsGenericType: true }
                        ? ((INamedTypeSymbol)CloseType(generic.ContainingType)).GetTypeMembers(generic.Name, generic.Arity)
                            .Single(candidate => SymbolEqualityComparer.Default.Equals(candidate.OriginalDefinition, generic.OriginalDefinition))
                        : generic.ConstructedFrom;
                    return generic.Arity > 0
                        ? definition.Construct([.. generic.TypeArguments.Select(CloseType)])
                        : definition;
                default:
                    return symbol;
            }
        }
    }

    private static string? DescribeReferenced(
        Registration registration, INamedTypeSymbol named, IGeneratorServices services,
        Compilation implementationCompilation,
        CancellationToken cancellationToken, out bool requiresImplementation)
    {
        requiresImplementation = false;
        var binding = implementationCompilation.GetSemanticModel(implementationCompilation.SyntaxTrees.First());
        var implementationType = binding.GetSpeculativeTypeInfo(0, named.ToTypeSyntax(),
            SpeculativeBindingOption.BindAsTypeOrNamespace).Type as INamedTypeSymbol;
        if (implementationType is null)
        {
            requiresImplementation = true;
            return "provide the referenced model's implementation metadata";
        }
        if (TypeMetadataIdentity.Create(implementationType) != TypeMetadataIdentity.Create(named))
        {
            return $"type '{named}' cannot be named unambiguously from generated code";
        }
        var library = LibraryTypes.FromCompilation(implementationCompilation, services.Options);
        // Contexts inspect only retained model header/base facts; all serialized dependencies below
        // come from complete generated C# services. This also covers F# model reference images,
        // whose compiler omits ReferenceAssemblyAttribute while retaining these declaration facts.
        if (SerializableSourceOutputGenerator.HasReferenceAssemblyAttribute(named.ContainingAssembly))
        {
            return "provide full implementation metadata for external serializer-context generation";
        }

        var model = new SerializableTypeDescription(implementationCompilation, implementationType,
            SerializableSourceOutputGenerator.ShouldIncludePrimaryConstructorParameters(implementationType, library), [], library);
        if (!HasSupportedModelConstruction(model))
            return "this context supports models with default construction, an object base, and generated member serialization";
        registration.Model = model;
        registration.ReferencedCodec = ResolveImplementation(SerializerGenerator.GetSimpleClassName(named.Name));
        registration.ReferencedCopier = ResolveImplementation(CopierGenerator.GetSimpleClassName(named.Name));
        var consumerBinding = services.Compilation.GetSemanticModel(services.Compilation.SyntaxTrees.First());
        if (registration.ReferencedCodec is null || registration.ReferencedCopier is null && !model.IsShallowCopyable)
        {
            requiresImplementation = true;
            var constructorParameters = SerializableSourceOutputGenerator.ResolveConstructorParameters(
                implementationType, model.IncludePrimaryConstructorParameters, library);
            var members = new FieldIdAssignmentHelper(
                implementationType,
                constructorParameters,
                SerializableSourceOutputGenerator.GetGenerateFieldIdsOptionFromType(implementationType, library),
                library);
            foreach (var member in SerializableSourceOutputGenerator.GetDataMembers(members))
            {
                if (!member.IsSerializable && !member.IsCopyable) continue;
                cancellationToken.ThrowIfCancellationRequested();
                var dependency = consumerBinding.GetSpeculativeTypeInfo(0, member.Type.ToTypeSyntax(),
                    SpeculativeBindingOption.BindAsTypeOrNamespace).Type;
                if (dependency is null)
                    return "provide complete referenced model metadata to discover the producer's serialization dependencies";
                registration.Dependencies.Add(dependency);
            }
            return "provide the referenced assembly's generated codec and copier implementations";
        }
        registration.Codec = Name(registration.ReferencedCodec);
        registration.Copier = registration.ReferencedCopier is { } referencedCopier
            ? Name(referencedCopier)
            : Name(services.LibraryTypes.ShallowCopier.Construct(named));

        foreach (var implementation in new[] { registration.ReferencedCodec, registration.ReferencedCopier })
        {
            if (implementation is null) continue;
            cancellationToken.ThrowIfCancellationRequested();
            if (SerializableSourceOutputGenerator.HasReferenceAssemblyAttribute(implementation.ContainingAssembly))
            {
                return "provide full generated codec and copier implementation metadata for external serializer-context generation";
            }

            foreach (var member in implementation.GetMembers())
            {
                IEnumerable<ITypeSymbol> serviceTypes = member switch
                {
                    IFieldSymbol field => new[] { field.Type },
                    IPropertySymbol property => new[] { property.Type },
                    IMethodSymbol method => method.Parameters.Select(static parameter => parameter.Type).Prepend(method.ReturnType),
                    _ => []
                };
                foreach (var serviceType in serviceTypes.OfType<INamedTypeSymbol>())
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var service = consumerBinding.GetSpeculativeTypeInfo(0, serviceType.ToTypeSyntax(),
                        SpeculativeBindingOption.BindAsTypeOrNamespace).Type as INamedTypeSymbol;
                    if (service is null) continue;
                    foreach (var contract in service.AllInterfaces.Prepend(service))
                    {
                        if (SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, services.LibraryTypes.FieldCodec_1)
                            || SymbolEqualityComparer.Default.Equals(contract.OriginalDefinition, services.LibraryTypes.DeepCopier_1))
                        {
                            registration.Dependencies.Add(contract.TypeArguments[0]);
                        }
                    }

                    if (SymbolEqualityComparer.Default.Equals(service.OriginalDefinition, services.LibraryTypes.ArrayCodec)
                        || SymbolEqualityComparer.Default.Equals(service.OriginalDefinition, services.LibraryTypes.ArrayCopier))
                    {
                        var array = services.Compilation.CreateArrayTypeSymbol(service.TypeArguments[0]);
                        if (!registration.CanonicalArrays.Any(existing => SymbolEqualityComparer.Default.Equals(existing, array)))
                            registration.CanonicalArrays.Add(array);
                        registration.Dependencies.Add(array);
                        registration.Dependencies.Add(array.ElementType);
                    }
                }
            }
        }

        return null;

        INamedTypeSymbol? ResolveImplementation(string name)
        {
            var metadataName = $"{GeneratedCodeUtilities.GetMetadataNamespaceName(SerializerGenerator.GetGeneratedNamespaceName(named))}.{name}"
                + (named.TypeArguments.Length > 0 ? $"`{named.TypeArguments.Length}" : "");
            var implementation = implementationCompilation.GetTypeByMetadataName(metadataName);
            return implementation is { IsGenericType: true } ? implementation.Construct([.. implementationType.TypeArguments]) : implementation;
        }
    }

    private static void DescribeGeneratedModel(Registration registration, INamedTypeSymbol named, ISerializableTypeDescription model)
    {
        var argumentsSuffix = named.IsGenericType ? $"<{string.Join(", ", named.TypeArguments.Select(Name))}>" : "";
        var generatedNamespace = SerializerGenerator.GetGeneratedNamespaceName(named);
        registration.Codec = $"global::{generatedNamespace}.{SerializerGenerator.GetSimpleClassName(named.Name)}{argumentsSuffix}";
        registration.Copier = model.IsShallowCopyable
            ? $"global::Orleans.Serialization.Cloning.ShallowCopier<{Name(named)}>"
            : $"global::{generatedNamespace}.{CopierGenerator.GetSimpleClassName(named.Name)}{argumentsSuffix}";
        registration.Model = model;
    }

    private static bool TryGetTupleServices(IGeneratorServices services, INamedTypeSymbol type,
        [NotNullWhen(true)] out INamedTypeSymbol? codec, [NotNullWhen(true)] out INamedTypeSymbol? copier)
    {
        codec = null;
        copier = null;
        var arity = type.TypeArguments.Length;
        if (arity == 0)
        {
            return false;
        }

        var family = SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,
            services.Compilation.GetTypeByMetadataName($"System.Tuple`{arity}")) ? "Tuple"
            : SymbolEqualityComparer.Default.Equals(type.OriginalDefinition,
                services.Compilation.GetTypeByMetadataName($"System.ValueTuple`{arity}")) ? "ValueTuple" : null;
        if (family is null) return false;
        codec = services.Compilation.GetTypeByMetadataName($"Orleans.Serialization.Codecs.{family}Codec`{arity}")!.Construct([.. type.TypeArguments]);
        copier = services.Compilation.GetTypeByMetadataName($"Orleans.Serialization.Codecs.{family}Copier`{arity}")!.Construct([.. type.TypeArguments]);
        return true;
    }

    private static bool TryGetConstructionCollectionServices(IGeneratorServices services, INamedTypeSymbol type,
        [NotNullWhen(true)] out INamedTypeSymbol? codec, [NotNullWhen(true)] out INamedTypeSymbol? copier)
    {
        codec = null;
        copier = null;
        var codecDefinition = services.LibraryTypes.GraphCodecs.FindByUnderlyingType(type.OriginalDefinition)?.CodecType;
        var copierDefinition = services.LibraryTypes.GraphCopiers.FindByUnderlyingType(type.OriginalDefinition)?.CopierType;
        if (codecDefinition is null || copierDefinition is null)
        {
            var name = type.OriginalDefinition.ToDisplayString() switch
            {
                "System.Collections.Generic.SortedDictionary<TKey, TValue>" => "SortedDictionary",
                "System.Collections.Generic.SortedList<TKey, TValue>" => "SortedList",
                "System.Collections.Generic.SortedSet<T>" => "SortedSet",
                "System.Collections.Generic.Queue<T>" => "Queue",
                "System.Collections.Generic.Stack<T>" => "Stack",
                "System.Collections.Concurrent.ConcurrentDictionary<TKey, TValue>" => "ConcurrentDictionary",
                "System.Collections.Concurrent.ConcurrentQueue<T>" => "ConcurrentQueue",
                "System.Collections.ObjectModel.Collection<T>" => "Collection",
                "System.Collections.ObjectModel.ReadOnlyCollection<T>" => "ReadOnlyCollection",
                "System.Collections.ObjectModel.ReadOnlyDictionary<TKey, TValue>" => "ReadOnlyDictionary",
                "System.Collections.Frozen.FrozenDictionary<TKey, TValue>" => "FrozenDictionary",
                "System.Collections.Frozen.FrozenSet<T>" => "FrozenSet",
                "System.ArraySegment<T>" => "ArraySegment",
                "System.Memory<T>" => "Memory",
                "System.ReadOnlyMemory<T>" => "ReadOnlyMemory",
                _ => null
            };
            if (name is null) return false;
            codecDefinition = services.Compilation.GetTypeByMetadataName($"Orleans.Serialization.Codecs.{name}Codec`{type.Arity}");
            copierDefinition = services.Compilation.GetTypeByMetadataName($"Orleans.Serialization.Codecs.{name}Copier`{type.Arity}");
        }
        if (codecDefinition is not { IsGenericType: true } || copierDefinition is not { IsGenericType: true }) return false;
        codec = codecDefinition.Construct([.. type.TypeArguments]);
        copier = copierDefinition.Construct([.. type.TypeArguments]);
        return true;
    }

    private static string ConstructReferenced(string name, INamedTypeSymbol implementation, bool preferCompleteConstructor = false)
    {
        var constructor = GetReferencedConstructor(implementation, preferCompleteConstructor);
        var arguments = constructor.Parameters.Select(parameter =>
            parameter.Type.ToDisplayString() == "Orleans.Serialization.Serializers.ICodecProvider"
                ? "provider"
                : Resolve(Name(parameter.Type)));
        return $"new {name}({string.Join(", ", arguments)})";
    }

    private static IMethodSymbol GetReferencedConstructor(INamedTypeSymbol implementation, bool preferCompleteConstructor)
    {
        var constructors = implementation.InstanceConstructors.Where(static constructor => constructor.DeclaredAccessibility == Accessibility.Public);
        return preferCompleteConstructor
            ? constructors.OrderByDescending(static constructor => constructor.Parameters.Length).First()
            : constructors.Single();
    }

    private static string ConstructGenerated(
        string name, GeneratedTypeConstruction construction, ISerializableTypeDescription definition, INamedTypeSymbol type)
    {
        var arguments = construction.Parameters.Select(parameter =>
            parameter.IsCodecProvider
                ? "provider"
                : Resolve(CodeText.Type(SpecializeGeneratedSyntax(parameter.Type, definition, type))));
        return $"new {name}({string.Join(", ", arguments)})";
    }

    private static TSyntax SpecializeGeneratedSyntax<TSyntax>(TSyntax syntax, ISerializableTypeDescription definition, INamedTypeSymbol type)
        where TSyntax : SyntaxNode
    {
        var substitutions = definition.TypeParameters
            .Zip(type.GetAllTypeArguments(), static (parameter, argument) => (parameter.Parameter.Name, Type: argument.ToTypeSyntax()))
            .ToDictionary(static entry => entry.Name, static entry => entry.Type, StringComparer.Ordinal);
        return syntax.ReplaceNodes(syntax.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .Where(identifier => identifier.Parent is not QualifiedNameSyntax and not AliasQualifiedNameSyntax
                && substitutions.ContainsKey(identifier.Identifier.ValueText)),
            (original, _) => substitutions[original.Identifier.ValueText]);
    }

    private static Failure? AppendTypeMetadata(SourceWriter result, ITypeSymbol symbol, LibraryTypes library, HashSet<ITypeSymbol> visited, int depth = 0)
    {
        if (visited.Contains(symbol)) return null;
        if (depth >= 128)
            return new Failure(symbol, "the metadata dependency graph exceeds 128 nested dependencies; declare finite type metadata");
        visited.Add(symbol);
        if (symbol is IArrayTypeSymbol array)
        {
            return AppendTypeMetadata(result, array.ElementType, library, visited, depth + 1);
        }
        if (symbol is not INamedTypeSymbol type) return null;
        if (!library.Compilation.IsSymbolAccessibleWithin(type.OriginalDefinition, library.Compilation.Assembly))
        {
            return type.HasAttribute(library.AliasAttribute)
                || type.HasAttribute(library.CompoundTypeAliasAttribute)
                || GeneratedCodeUtilities.GetId(library, type) is not null
                ? new Failure(type, "required alias or type-identifier metadata is inaccessible to the generated context")
                : null;
        }
        if (type.ContainingType is { } declaring)
        {
            if (AppendTypeMetadata(result, declaring, library, visited, depth + 1) is { } declaringFailure) return declaringFailure;
        }
        foreach (var contract in type.AllInterfaces)
        {
            if (AppendTypeMetadata(result, contract, library, visited, depth + 1) is { } contractFailure) return contractFailure;
        }
        foreach (var argument in type.TypeArguments)
        {
            if (!ContainsTypeParameter(argument))
            {
                if (library.Compilation.IsSymbolAccessibleWithin(argument, library.Compilation.Assembly))
                    result.WriteLine($"options.AddAllowedType(typeof({Name(argument)}));");
                if (AppendTypeMetadata(result, argument, library, visited, depth + 1) is { } argumentFailure) return argumentFailure;
            }
        }
        // Only metadata-bearing types need their open spelling; predefined types have no generic definition to spell.
        string? openTypeText = null;
        string OpenType() => openTypeText ??= CodeText.Type(type.ToOpenTypeSyntax());
        if (type.HasAttribute(library.AliasAttribute) || type.HasAttribute(library.CompoundTypeAliasAttribute)
            || GeneratedCodeUtilities.GetId(library, type) is not null)
        {
            result.WriteLine($"options.AddAllowedType(typeof({OpenType()}));");
        }
        if (GeneratedCodeUtilities.GetAlias(library, type) is { } alias)
        {
            MetadataGenerator.WriteTypeMetadataRegistration(result, "options.WellKnownTypeAliases", CodeText.QuotedText(alias), $"typeof({OpenType()})");
        }

        if (GeneratedCodeUtilities.GetId(library, type) is { } id)
        {
            MetadataGenerator.WriteTypeMetadataRegistration(result, "options.WellKnownTypeIds", CodeText.Literal(id), $"typeof({OpenType()})");
        }

        foreach (var compound in type.GetAttributes().Where(attribute =>
            SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, library.CompoundTypeAliasAttribute)
            && attribute.ConstructorArguments.Length == 1))
        {
            var components = compound.ConstructorArguments[0].Values;
            foreach (var componentType in components.Select(component => component.Value).OfType<ITypeSymbol>())
            {
                if (!library.Compilation.IsSymbolAccessibleWithin(componentType, library.Compilation.Assembly))
                    return new Failure(componentType, "required compound-alias component metadata is inaccessible to the generated context");
                result.WriteLine($"options.AddAllowedType(typeof({Name(componentType)}));");
                if (AppendTypeMetadata(result, componentType, library, visited, depth + 1) is { } componentFailure) return componentFailure;
            }

            var compoundAlias = new StringBuilder("options.CompoundTypeAliases");
            for (var index = 0; index < components.Length; index++)
            {
                var component = components[index].Value switch
                {
                    string value => CodeText.QuotedText(value),
                    ITypeSymbol componentSymbol => $"typeof({Name(componentSymbol)})",
                    _ => throw new InvalidOperationException("Compound aliases contain type or string components.")
                };
                compoundAlias.Append(index == components.Length - 1 ? ".Add(" : ".GetOrAdd(").Append(component);
                if (index == components.Length - 1)
                    compoundAlias.Append(", typeof(").Append(OpenType()).Append(')');
                compoundAlias.Append(')');
            }

            result.WriteLine(compoundAlias.Append(';').ToString());
        }
        return null;
    }

    private static bool MayReach(Registration current, ITypeSymbol target,
        Dictionary<ITypeSymbol, Registration> registrations, HashSet<ITypeSymbol> visited)
    {
        if (SymbolEqualityComparer.Default.Equals(current.Type, target)) return true;
        // Linked graphs are opaque. A closed holder preserves construction safety across hidden back-edges.
        if (current.IsProvided) return true;
        if (!visited.Add(current.Type)) return false;
        return current.Dependencies.Any(dependency =>
            MayReach(registrations[dependency.WithNullableAnnotation(NullableAnnotation.None)], target, registrations, visited));
    }

    // Unresolved types cannot be closed statically, so error types are treated like unbound type parameters.
    internal static bool ContainsTypeParameter(ITypeSymbol type)
        => type is ITypeParameterSymbol or IErrorTypeSymbol
            || type is IArrayTypeSymbol array && ContainsTypeParameter(array.ElementType)
            || type is INamedTypeSymbol named && (named.TypeArguments.Any(ContainsTypeParameter)
                || named.ContainingType is { } containing && ContainsTypeParameter(containing));

    private static string Resolve(string type, string caller = "null!")
        => $"global::Orleans.Serialization.GeneratedCodeHelpers.OrleansGeneratedCodeHelper.GetService<{type}>({caller}, provider)";

    private static string Name(ITypeSymbol type)
        => type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

}
