using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;

namespace Orleans.Analyzers;

/// <summary>
/// Discovers explicit serializer and surrogate registrations, including the built-in Orleans codecs.
/// Runtime predicates and dependency-injection factories are intentionally outside this static contract.
/// </summary>
internal sealed class SerializationSupport
{
    private const int MaxTypeDepth = 32;
    private const int MaxTypeNodes = 256;

    private readonly Compilation _compilation;
    private readonly INamedTypeSymbol _generateSerializer;
    private readonly Dictionary<INamedTypeSymbol, List<Registration>> _registrations = new(SymbolEqualityComparer.Default);
    private readonly List<Registration> _parameterRegistrations = [];
    private readonly List<Registration> _arrayRegistrations = [];
    private readonly HashSet<ITypeSymbol> _staticCodecTargets = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<INamedTypeSymbol, GeneratedCodecInfo> _wellKnownCodecs = new(SymbolEqualityComparer.Default);
    private readonly ConcurrentDictionary<(ITypeSymbol Type, Requirement Requirement), SupportResult> _supportCache = new(SupportKeyComparer.Instance);
    private readonly GeneratedCodecInfo? _arrayCodecInfo;

    private SerializationSupport(Compilation compilation, INamedTypeSymbol generateSerializer,
        GeneratedCodecInfo? arrayCodecInfo)
    {
        _compilation = compilation;
        _generateSerializer = generateSerializer;
        _arrayCodecInfo = arrayCodecInfo;
    }

    internal enum Requirement
    {
        Field,
        Base,
        Value
    }

    internal readonly record struct CodecDependency(ITypeSymbol Type, Requirement Requirement);

    public static SerializationSupport Create(Compilation compilation, INamedTypeSymbol generateSerializer, CancellationToken cancellationToken)
    {
        var annotations = generateSerializer.ContainingAssembly;
        var registerSerializer = compilation.GetTypeByMetadataName("Orleans.RegisterSerializerAttribute");
        var registerConverter = compilation.GetTypeByMetadataName("Orleans.RegisterConverterAttribute");
        var fieldCodec = compilation.GetTypeByMetadataName("Orleans.Serialization.Codecs.IFieldCodec`1");
        var baseCodec = compilation.GetTypeByMetadataName("Orleans.Serialization.Serializers.IBaseCodec`1");
        var valueSerializer = compilation.GetTypeByMetadataName("Orleans.Serialization.Serializers.IValueSerializer`1");
        var converter = compilation.GetTypeByMetadataName("Orleans.IConverter`2");
        var derivedTypeCodec = compilation.GetTypeByMetadataName("Orleans.Serialization.Codecs.IDerivedTypeCodec");
        var arrayCodec = compilation.GetTypeByMetadataName("Orleans.Serialization.Codecs.ArrayCodec`1");
        var arrayCodecInfo = arrayCodec is not null
            ? new GeneratedCodecInfo(arrayCodec, GetCodecDependencies(arrayCodec, fieldCodec, baseCodec, valueSerializer))
            : null;
        var result = new SerializationSupport(compilation, generateSerializer, arrayCodecInfo);
        PopulateStaticCodecTargets(compilation, result._staticCodecTargets);
        PopulateWellKnownCodecs(compilation, fieldCodec, baseCodec, valueSerializer, result._wellKnownCodecs);
        var pendingNamespaces = new Stack<INamespaceSymbol>();
        var pendingTypes = new Stack<INamedTypeSymbol>();
        foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Prepend(compilation.Assembly))
        {
            // Assemblies without a reference to the annotations cannot declare a registration.
            if (!SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly)
                && !assembly.Modules.Any(module => module.ReferencedAssemblySymbols.Contains(annotations, SymbolEqualityComparer.Default)))
            {
                continue;
            }

            var isBuiltInSerialization = assembly.Name == "Orleans.Serialization";
            pendingNamespaces.Push(assembly.GlobalNamespace);
            while (pendingNamespaces.Count > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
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
                    cancellationToken.ThrowIfCancellationRequested();
                    var type = pendingTypes.Pop();
                    if (type.DeclaredAccessibility is not (Accessibility.Public or Accessibility.Internal))
                    {
                        continue;
                    }

                    foreach (var nested in type.GetTypeMembers())
                    {
                        pendingTypes.Push(nested);
                    }

                    if (type.IsAbstract || type.TypeKind is not (TypeKind.Class or TypeKind.Struct))
                    {
                        continue;
                    }

                    var serializer = false;
                    var surrogateConverter = false;
                    foreach (var attr in type.GetAttributes())
                    {
                        var attrClass = attr.AttributeClass;
                        if (registerSerializer is not null && SymbolEqualityComparer.Default.Equals(attrClass, registerSerializer))
                        {
                            serializer = true;
                        }
                        else if (registerConverter is not null && SymbolEqualityComparer.Default.Equals(attrClass, registerConverter))
                        {
                            surrogateConverter = true;
                        }
                    }

                    if (!serializer && !surrogateConverter) continue;

                    var allInterfaces = type.AllInterfaces;
                    var supportsDerivedTypes = false;
                    if (serializer && derivedTypeCodec is not null)
                    {
                        for (var i = 0; i < allInterfaces.Length; i++)
                        {
                            if (SymbolEqualityComparer.Default.Equals(allInterfaces[i], derivedTypeCodec))
                            {
                                supportsDerivedTypes = true;
                                break;
                            }
                        }
                    }

                    var implementationTypeParameters = GetTypeParameters(type);
                    var builtInDependencies = isBuiltInSerialization
                        ? GetCodecDependencies(type, fieldCodec, baseCodec, valueSerializer)
                        : ImmutableArray<CodecDependency>.Empty;

                    for (var i = 0; i < allInterfaces.Length; i++)
                    {
                        var implemented = allInterfaces[i];
                        if (!implemented.IsGenericType)
                        {
                            continue;
                        }

                        var originalDefinition = implemented.OriginalDefinition;
                        var kind = serializer && SymbolEqualityComparer.Default.Equals(originalDefinition, fieldCodec)
                            ? RegistrationKind.FieldCodec
                            : serializer && SymbolEqualityComparer.Default.Equals(originalDefinition, baseCodec)
                                ? RegistrationKind.BaseCodec
                                : serializer && SymbolEqualityComparer.Default.Equals(originalDefinition, valueSerializer)
                                    ? RegistrationKind.ValueSerializer
                                    : surrogateConverter && SymbolEqualityComparer.Default.Equals(originalDefinition, converter)
                                        ? RegistrationKind.Converter
                                        : (RegistrationKind?)null;
                        if (kind is { } registrationKind && implemented.TypeArguments[0] is { } target
                            && target is INamedTypeSymbol or IArrayTypeSymbol or ITypeParameterSymbol)
                        {
                            if (target.SpecialType == SpecialType.System_Object)
                            {
                                continue;
                            }

                            if (registrationKind == RegistrationKind.FieldCodec && target is IArrayTypeSymbol
                                && arrayCodec is not null && SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, arrayCodec))
                            {
                                continue;
                            }

                            var registration = new Registration(target,
                                registrationKind == RegistrationKind.Converter ? implemented.TypeArguments[1] : null,
                                builtInDependencies,
                                implementationTypeParameters,
                                registrationKind,
                                supportsDerivedTypes && registrationKind == RegistrationKind.FieldCodec);
                            if (target is IArrayTypeSymbol)
                            {
                                result._arrayRegistrations.Add(registration);
                            }
                            else if (target is ITypeParameterSymbol)
                            {
                                result._parameterRegistrations.Add(registration);
                            }
                            else
                            {
                                var namedTarget = (INamedTypeSymbol)target;
                                if (!result._registrations.TryGetValue(namedTarget.OriginalDefinition, out var registrations))
                                {
                                    result._registrations.Add(namedTarget.OriginalDefinition, registrations = []);
                                }

                                registrations.Add(registration);
                            }
                        }
                    }
                }
            }
        }

        return result;
    }

    /// <summary>
    /// Matches concrete static, array, and well-known codecs emitted directly by <c>SerializerGenerator</c>,
    /// bypassing <c>CodecProvider</c> lookup for the declared field type.
    /// </summary>
    public bool UsesGeneratedFieldCodec(ITypeSymbol declaredType)
    {
        if (_staticCodecTargets.Contains(declaredType))
        {
            return true;
        }

        if (declaredType is IArrayTypeSymbol { IsSZArray: true })
        {
            return true;
        }

        return declaredType is INamedTypeSymbol named
            && (_wellKnownCodecs.ContainsKey(named) || _wellKnownCodecs.ContainsKey(named.OriginalDefinition));
    }

    public bool TryGetGeneratedFieldSupport(ITypeSymbol constructedType, ITypeSymbol declaredType,
        out ImmutableArray<CodecDependency> dependencies, out bool exceededLimit)
    {
        if (_staticCodecTargets.Contains(declaredType))
        {
            dependencies = ImmutableArray<CodecDependency>.Empty;
            exceededLimit = false;
            return true;
        }

        if (declaredType is IArrayTypeSymbol { IsSZArray: true } && constructedType is IArrayTypeSymbol constructedArray)
        {
            if (_arrayCodecInfo is { } arrayInfo && arrayInfo.Implementation.TypeParameters.Length == 1)
            {
                var arguments = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default)
                {
                    [arrayInfo.Implementation.TypeParameters[0]] = constructedArray.ElementType
                };
                exceededLimit = !TrySubstituteDependencies(arrayInfo.Dependencies, arguments, out dependencies);
                return true;
            }

            dependencies = [new(constructedArray.ElementType, Requirement.Field)];
            exceededLimit = false;
            return true;
        }

        if (declaredType is INamedTypeSymbol declaredNamed && constructedType is INamedTypeSymbol constructedNamed
            && (_wellKnownCodecs.TryGetValue(declaredNamed, out var wellKnown)
                || _wellKnownCodecs.TryGetValue(declaredNamed.OriginalDefinition, out wellKnown)))
        {
            var arguments = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
            var typeParameters = wellKnown.Implementation.TypeParameters;
            if (typeParameters.Length == constructedNamed.TypeArguments.Length)
            {
                for (var i = 0; i < typeParameters.Length; i++)
                {
                    arguments[typeParameters[i]] = constructedNamed.TypeArguments[i];
                }
            }

            exceededLimit = !TrySubstituteDependencies(wellKnown.Dependencies, arguments, out dependencies);
            return true;
        }

        dependencies = ImmutableArray<CodecDependency>.Empty;
        exceededLimit = false;
        return false;
    }

    public bool TryGetSupport(ITypeSymbol type, Requirement requirement, out ImmutableArray<CodecDependency> dependencies,
        out ITypeSymbol? surrogate, out bool ambiguous, out bool exceededLimit)
    {
        if (requirement == Requirement.Field && type.SpecialType == SpecialType.System_Object)
        {
            // CodecProvider returns the intrinsic ObjectCodec before consulting registrations.
            dependencies = ImmutableArray<CodecDependency>.Empty;
            surrogate = null;
            ambiguous = false;
            exceededLimit = false;
            return true;
        }

        var key = (type, requirement);
        if (!_supportCache.TryGetValue(key, out var result))
        {
            result = ComputeSupport(type, requirement);
            _supportCache.TryAdd(key, result);
        }
        dependencies = result.Dependencies;
        surrogate = result.Surrogate;
        ambiguous = result.Ambiguous;
        exceededLimit = result.ExceededLimit;
        return result.Found;
    }

    private SupportResult ComputeSupport(ITypeSymbol type, Requirement requirement)
    {
        List<SupportCandidate>? candidates = null;
        if (type is INamedTypeSymbol named)
        {
            AddMatches(named, false);
            for (var i = 0; i < _parameterRegistrations.Count; i++)
            {
                AddCandidate(_parameterRegistrations[i], named, false);
            }

            // Derived-type base fallback has priority 4, so it can never outrank a direct match (priorities 0..3).
            if (candidates is null && requirement == Requirement.Field && named.IsReferenceType)
            {
                for (var baseType = named.BaseType;
                    baseType is { SpecialType: not SpecialType.System_Object };
                    baseType = baseType.BaseType)
                {
                    if (AddMatches(baseType, true))
                    {
                        break;
                    }
                }
            }
        }
        else if (type is IArrayTypeSymbol array)
        {
            for (var i = 0; i < _arrayRegistrations.Count; i++)
            {
                AddCandidate(_arrayRegistrations[i], array, false);
            }

            for (var i = 0; i < _parameterRegistrations.Count; i++)
            {
                AddCandidate(_parameterRegistrations[i], array, false);
            }
        }

        if (candidates is { Count: > 0 })
        {
            var selected = SelectBest(candidates);
            var exceededLimit = selected.ExceededLimit;
            var ambiguous = false;
            if (selected.Registration.Kind == RegistrationKind.Converter)
            {
                for (var i = 0; i < candidates.Count; i++)
                {
                    var candidate = candidates[i];
                    if (candidate.Priority != selected.Priority
                        || candidate.TargetSpecificity != selected.TargetSpecificity
                        || candidate.Registration.Kind != RegistrationKind.Converter)
                    {
                        continue;
                    }

                    if (candidate.ExceededLimit)
                    {
                        exceededLimit = true;
                        ambiguous = false;
                        break;
                    }

                    if (!SymbolEqualityComparer.Default.Equals(candidate.Surrogate, selected.Surrogate))
                    {
                        ambiguous = true;
                    }
                }
            }

            return new(
                Found: true,
                Dependencies: exceededLimit ? ImmutableArray<CodecDependency>.Empty : selected.Dependencies,
                Surrogate: ambiguous || exceededLimit ? null : selected.Surrogate,
                Ambiguous: ambiguous,
                ExceededLimit: exceededLimit);
        }

        return SupportResult.NotFound;

        bool AddMatches(INamedTypeSymbol candidateType, bool derivedType)
        {
            List<SupportCandidate>? matches = null;
            if (_registrations.TryGetValue(candidateType.OriginalDefinition, out var registrations))
            {
                for (var i = 0; i < registrations.Count; i++)
                {
                    if (TryCreateCandidate(registrations[i], candidateType, false, out var candidate))
                    {
                        (matches ??= []).Add(candidate);
                    }
                }
            }

            if (derivedType)
            {
                for (var i = 0; i < _parameterRegistrations.Count; i++)
                {
                    if (TryCreateCandidate(_parameterRegistrations[i], candidateType, false, out var candidate))
                    {
                        (matches ??= []).Add(candidate);
                    }
                }
            }

            var hasGenerated = derivedType && HasAttribute(candidateType, _generateSerializer);
            if (matches is null) return hasGenerated;
            if (!derivedType)
            {
                (candidates ??= []).AddRange(matches);
                return true;
            }

            // The runtime selects a codec for the nearest constructed base before checking whether it supports derived values.
            // A non-derived named, generated, or parameter-target registration on a base therefore blocks farther fallback.
            var selected = SelectBest(matches);
            if (hasGenerated && (selected.Priority > 0 || selected.TargetSpecificity > 0))
            {
                return true;
            }

            if (selected.Registration.SupportsDerivedTypes)
            {
                (candidates ??= []).Add(selected with { Priority = Priority(selected.Registration.Kind, requirement, true) });
            }

            return true;
        }

        void AddCandidate(Registration registration, ITypeSymbol candidateType, bool derivedType)
        {
            if (TryCreateCandidate(registration, candidateType, derivedType, out var candidate))
            {
                (candidates ??= []).Add(candidate);
            }
        }

        bool TryCreateCandidate(Registration registration, ITypeSymbol candidateType, bool derivedType, out SupportCandidate candidate)
        {
            if (!Supports(registration.Kind, requirement, type.IsValueType)
                || requirement == Requirement.Field && type.TypeKind == TypeKind.Enum && registration.Kind == RegistrationKind.Converter)
            {
                candidate = null!;
                return false;
            }

            Dictionary<ITypeParameterSymbol, ITypeSymbol>? arguments = null;
            if (registration.TypeParameters.IsEmpty)
            {
                if (!SymbolEqualityComparer.Default.Equals(registration.Target, candidateType))
                {
                    candidate = null!;
                    return false;
                }
            }
            else
            {
                arguments = new Dictionary<ITypeParameterSymbol, ITypeSymbol>(SymbolEqualityComparer.Default);
                if (!Matches(registration.Target, candidateType, arguments))
                {
                    candidate = null!;
                    return false;
                }

                // Do not infer support from a constrained open registration for an ineligible construction.
                for (var i = 0; i < registration.TypeParameters.Length; i++)
                {
                    var parameter = registration.TypeParameters[i];
                    if (!arguments.TryGetValue(parameter, out var argument) || !SatisfiesConstraints(parameter, argument))
                    {
                        candidate = null!;
                        return false;
                    }
                }
            }

            var targetSpecificity = registration.TypeParameters.IsEmpty || SymbolEqualityComparer.Default.Equals(registration.Target, candidateType) ? 0
                : registration.Target is ITypeParameterSymbol ? 2
                : 1;
            ITypeSymbol? substitutedSurrogate;
            ImmutableArray<CodecDependency> substitutedDependencies;
            var surrogateExceededLimit = false;
            var dependenciesExceededLimit = false;
            if (arguments is null)
            {
                substitutedSurrogate = registration.Surrogate;
                substitutedDependencies = registration.Dependencies;
            }
            else
            {
                surrogateExceededLimit = !TrySubstitute(registration.Surrogate, arguments, out substitutedSurrogate);
                dependenciesExceededLimit = !TrySubstituteDependencies(registration.Dependencies, arguments, out substitutedDependencies);
            }

            candidate = new(registration, Priority(registration.Kind, requirement, derivedType),
                targetSpecificity, substitutedSurrogate, surrogateExceededLimit || dependenciesExceededLimit, substitutedDependencies);
            return true;
        }

        static SupportCandidate SelectBest(List<SupportCandidate> items)
        {
            var best = items[0];
            for (var i = 1; i < items.Count; i++)
            {
                var current = items[i];
                if (current.Priority < best.Priority
                    || current.Priority == best.Priority && current.TargetSpecificity < best.TargetSpecificity)
                {
                    best = current;
                }
            }

            return best;
        }
    }

    private static void PopulateStaticCodecTargets(Compilation compilation, HashSet<ITypeSymbol> targets)
    {
        foreach (var specialType in new[]
        {
            SpecialType.System_Object, SpecialType.System_Boolean, SpecialType.System_Char,
            SpecialType.System_Byte, SpecialType.System_SByte, SpecialType.System_Int16,
            SpecialType.System_Int32, SpecialType.System_Int64, SpecialType.System_UInt16,
            SpecialType.System_UInt32, SpecialType.System_UInt64, SpecialType.System_String,
            SpecialType.System_Single, SpecialType.System_Double, SpecialType.System_Decimal,
            SpecialType.System_DateTime
        })
        {
            targets.Add(compilation.GetSpecialType(specialType));
        }

        var byteType = compilation.GetSpecialType(SpecialType.System_Byte);
        targets.Add(compilation.CreateArrayTypeSymbol(byteType, 1));
        if (compilation.GetTypeByMetadataName("System.ReadOnlyMemory`1") is { } readOnlyMemory)
        {
            targets.Add(readOnlyMemory.Construct(byteType));
        }

        if (compilation.GetTypeByMetadataName("System.Memory`1") is { } memory)
        {
            targets.Add(memory.Construct(byteType));
        }

        foreach (var name in new[]
        {
            "System.TimeSpan", "System.DateTimeOffset", "System.DateOnly", "System.TimeOnly",
            "System.Guid", "System.Type", "System.Net.IPAddress", "System.Net.IPEndPoint",
            "System.UInt128", "System.Int128", "System.Half", "System.Uri"
        })
        {
            if (compilation.GetTypeByMetadataName(name) is { } type)
            {
                targets.Add(type);
            }
        }
    }

    private static void PopulateWellKnownCodecs(Compilation compilation, INamedTypeSymbol? fieldCodec,
        INamedTypeSymbol? baseCodec, INamedTypeSymbol? valueSerializer,
        Dictionary<INamedTypeSymbol, GeneratedCodecInfo> wellKnownCodecs)
    {
        Add("System.Exception", "Orleans.Serialization.ExceptionCodec");
        Add("System.Collections.Generic.Dictionary`2", "Orleans.Serialization.Codecs.DictionaryCodec`2");
        Add("System.Collections.Generic.List`1", "Orleans.Serialization.Codecs.ListCodec`1");
        Add("System.Collections.Generic.HashSet`1", "Orleans.Serialization.Codecs.HashSetCodec`1");
        Add(compilation.GetSpecialType(SpecialType.System_Nullable_T), "Orleans.Serialization.Codecs.NullableCodec`1");

        void Add(object targetOrName, string codecName)
        {
            var target = targetOrName as INamedTypeSymbol ?? compilation.GetTypeByMetadataName((string)targetOrName);
            if (target is not null && compilation.GetTypeByMetadataName(codecName) is { } codec)
            {
                wellKnownCodecs[target] = new(codec, GetCodecDependencies(codec, fieldCodec, baseCodec, valueSerializer));
            }
        }
    }

    private static ImmutableArray<CodecDependency> GetCodecDependencies(INamedTypeSymbol implementation,
        INamedTypeSymbol? fieldCodec, INamedTypeSymbol? baseCodec, INamedTypeSymbol? valueSerializer)
    {
        // Preserve each complete injected serializer dependency type and required contract kind.
        var result = ImmutableArray.CreateBuilder<CodecDependency>();
        var seen = new List<CodecDependency>();
        foreach (var constructor in implementation.InstanceConstructors)
        {
            foreach (var parameter in constructor.Parameters)
            {
                if (parameter.Type is not INamedTypeSymbol { TypeArguments.Length: 1 } named)
                {
                    continue;
                }

                var requirement = fieldCodec is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, fieldCodec)
                    ? Requirement.Field
                    : baseCodec is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, baseCodec)
                        ? Requirement.Base
                        : valueSerializer is not null && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, valueSerializer)
                            ? Requirement.Value
                            : (Requirement?)null;
                if (requirement is not { } requiredKind)
                {
                    continue;
                }

                var dependency = new CodecDependency(named.TypeArguments[0], requiredKind);
                if (!seen.Any(existing => existing.Requirement == dependency.Requirement
                    && SymbolEqualityComparer.Default.Equals(existing.Type, dependency.Type)))
                {
                    seen.Add(dependency);
                    result.Add(dependency);
                }
            }
        }

        return result.ToImmutable();
    }

    private bool TrySubstituteDependencies(ImmutableArray<CodecDependency> dependencies,
        Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments, out ImmutableArray<CodecDependency> substituted)
    {
        if (dependencies.IsEmpty)
        {
            substituted = ImmutableArray<CodecDependency>.Empty;
            return true;
        }

        var builder = ImmutableArray.CreateBuilder<CodecDependency>(dependencies.Length);
        foreach (var dependency in dependencies)
        {
            if (!TrySubstitute(dependency.Type, arguments, out var substitutedType) || substitutedType is null)
            {
                substituted = ImmutableArray<CodecDependency>.Empty;
                return false;
            }

            builder.Add(new(substitutedType, dependency.Requirement));
        }

        substituted = builder.MoveToImmutable();
        return true;
    }

    private static bool Supports(RegistrationKind kind, Requirement requirement, bool isValueType) => requirement switch
    {
        Requirement.Field => true,
        Requirement.Base => kind == RegistrationKind.BaseCodec || kind == RegistrationKind.Converter && !isValueType,
        Requirement.Value => kind == RegistrationKind.ValueSerializer || kind == RegistrationKind.Converter && isValueType,
        _ => false
    };

    private static int Priority(RegistrationKind kind, Requirement requirement, bool derivedType) =>
        (requirement, derivedType, kind) switch
        {
            (_, true, _) => 4,
            (Requirement.Field, false, RegistrationKind.FieldCodec) => 0,
            (Requirement.Field, false, RegistrationKind.BaseCodec) => 1,
            (Requirement.Field, false, RegistrationKind.ValueSerializer) => 2,
            (Requirement.Field, false, RegistrationKind.Converter) => 3,
            (Requirement.Base, false, RegistrationKind.BaseCodec) => 0,
            (Requirement.Base, false, RegistrationKind.Converter) => 1,
            (Requirement.Value, false, RegistrationKind.ValueSerializer) => 0,
            (Requirement.Value, false, RegistrationKind.Converter) => 1,
            _ => int.MaxValue
        };

    private static bool HasAttribute(INamedTypeSymbol type, INamedTypeSymbol? attribute)
    {
        if (attribute is null)
        {
            return false;
        }

        var attributes = type.GetAttributes();
        for (var i = 0; i < attributes.Length; i++)
        {
            if (SymbolEqualityComparer.Default.Equals(attributes[i].AttributeClass, attribute))
            {
                return true;
            }
        }

        return false;
    }

    private static ImmutableArray<ITypeParameterSymbol> GetTypeParameters(INamedTypeSymbol type)
    {
        if (!type.IsGenericType)
        {
            return ImmutableArray<ITypeParameterSymbol>.Empty;
        }

        var builder = ImmutableArray.CreateBuilder<ITypeParameterSymbol>();
        for (var declaringType = type; declaringType is not null; declaringType = declaringType.ContainingType)
        {
            builder.AddRange(declaringType.TypeParameters);
        }

        return builder.ToImmutable();
    }

    private static bool Matches(ITypeSymbol pattern, ITypeSymbol type, Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments)
    {
        if (pattern is ITypeParameterSymbol parameter)
        {
            if (arguments.TryGetValue(parameter, out var previous)) return SymbolEqualityComparer.Default.Equals(previous, type);
            arguments.Add(parameter, type);
            return true;
        }

        if (pattern is IArrayTypeSymbol leftArray && type is IArrayTypeSymbol rightArray)
        {
            return leftArray.Rank == rightArray.Rank
                && leftArray.IsSZArray == rightArray.IsSZArray
                && Matches(leftArray.ElementType, rightArray.ElementType, arguments);
        }

        if (pattern is not INamedTypeSymbol left || type is not INamedTypeSymbol right
            || !SymbolEqualityComparer.Default.Equals(left.OriginalDefinition, right.OriginalDefinition))
        {
            return SymbolEqualityComparer.Default.Equals(pattern, type);
        }

        return left.TypeArguments.Zip(right.TypeArguments, (a, b) => Matches(a, b, arguments)).All(static match => match)
            && (left.ContainingType is null || right.ContainingType is not null && Matches(left.ContainingType, right.ContainingType, arguments));
    }

    private static bool SatisfiesConstraints(ITypeParameterSymbol parameter, ITypeSymbol argument) =>
        (!parameter.HasReferenceTypeConstraint || argument.IsReferenceType)
        && (!parameter.HasValueTypeConstraint || argument.IsValueType && argument.OriginalDefinition.SpecialType != SpecialType.System_Nullable_T)
        && (!parameter.HasUnmanagedTypeConstraint || argument.IsUnmanagedType)
        // Arbitrary substituted base/interface constraints require runtime registration knowledge. Be conservative.
        && parameter.ConstraintTypes.Length == 0
        && (!parameter.HasConstructorConstraint || argument.IsValueType
            || argument is ITypeParameterSymbol { HasConstructorConstraint: true }
            || argument is INamedTypeSymbol { IsAbstract: false } named && named.InstanceConstructors.Any(static constructor =>
                constructor.DeclaredAccessibility == Accessibility.Public && constructor.Parameters.Length == 0));

    internal static bool ExceedsTypeComplexity(ITypeSymbol type)
    {
        var remainingNodes = MaxTypeNodes;
        return !TryCountTypeComplexity(type, 0, ref remainingNodes);
    }

    private static bool TryCountTypeComplexity(ITypeSymbol type, int depth, ref int remainingNodes)
    {
        if (depth > MaxTypeDepth || --remainingNodes < 0)
        {
            return false;
        }

        if (type is IArrayTypeSymbol array)
        {
            return TryCountTypeComplexity(array.ElementType, depth + 1, ref remainingNodes);
        }

        if (type is INamedTypeSymbol { IsGenericType: true } named)
        {
            if (named.ContainingType is { IsGenericType: true } containing
                && !TryCountTypeComplexity(containing, depth + 1, ref remainingNodes))
            {
                return false;
            }

            foreach (var argument in named.TypeArguments)
            {
                if (!TryCountTypeComplexity(argument, depth + 1, ref remainingNodes))
                {
                    return false;
                }
            }
        }

        return true;
    }

    private bool TrySubstitute(ITypeSymbol? type, Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments,
        out ITypeSymbol? substituted)
    {
        var remainingNodes = MaxTypeNodes;
        return TrySubstituteCore(type, arguments, 0, ref remainingNodes, out substituted);
    }

    private bool TrySubstituteCore(ITypeSymbol? type, Dictionary<ITypeParameterSymbol, ITypeSymbol> arguments,
        int depth, ref int remainingNodes, out ITypeSymbol? substituted)
    {
        if (type is null)
        {
            substituted = null;
            return true;
        }

        if (depth > MaxTypeDepth || --remainingNodes < 0)
        {
            substituted = null;
            return false;
        }

        if (type is ITypeParameterSymbol parameter && arguments.TryGetValue(parameter, out var argument))
        {
            remainingNodes++;
            if (!TryCountTypeComplexity(argument, depth, ref remainingNodes))
            {
                substituted = null;
                return false;
            }

            substituted = argument;
            return true;
        }

        if (type is IArrayTypeSymbol array)
        {
            if (!TrySubstituteCore(array.ElementType, arguments, depth + 1, ref remainingNodes, out var element))
            {
                substituted = null;
                return false;
            }

            substituted = _compilation.CreateArrayTypeSymbol(element!, array.Rank);
            return true;
        }

        if (type is INamedTypeSymbol { IsGenericType: true } named)
        {
            INamedTypeSymbol definition;
            if (named.ContainingType is { } containingType)
            {
                if (!TrySubstituteCore(containingType, arguments, depth + 1, ref remainingNodes, out var substitutedContaining))
                {
                    substituted = null;
                    return false;
                }

                definition = ((INamedTypeSymbol)substitutedContaining!).GetTypeMembers(named.Name, named.Arity).Single();
            }
            else
            {
                definition = named.ConstructedFrom;
            }

            if (named.Arity == 0)
            {
                substituted = definition;
                return true;
            }

            var substitutedArguments = new ITypeSymbol[named.TypeArguments.Length];
            for (var i = 0; i < named.TypeArguments.Length; i++)
            {
                if (!TrySubstituteCore(named.TypeArguments[i], arguments, depth + 1, ref remainingNodes, out var substitutedArgument))
                {
                    substituted = null;
                    return false;
                }

                substitutedArguments[i] = substitutedArgument!;
            }

            substituted = definition.Construct(substitutedArguments);
            return true;
        }

        substituted = type;
        return true;
    }

    private enum RegistrationKind
    {
        FieldCodec,
        BaseCodec,
        ValueSerializer,
        Converter
    }

    private sealed record GeneratedCodecInfo(INamedTypeSymbol Implementation, ImmutableArray<CodecDependency> Dependencies);

    private sealed record Registration(ITypeSymbol Target, ITypeSymbol? Surrogate, ImmutableArray<CodecDependency> Dependencies,
        ImmutableArray<ITypeParameterSymbol> TypeParameters, RegistrationKind Kind, bool SupportsDerivedTypes);

    private sealed record SupportCandidate(Registration Registration, int Priority, int TargetSpecificity, ITypeSymbol? Surrogate,
        bool ExceededLimit, ImmutableArray<CodecDependency> Dependencies);

    private readonly record struct SupportResult(bool Found, ImmutableArray<CodecDependency> Dependencies, ITypeSymbol? Surrogate,
        bool Ambiguous, bool ExceededLimit)
    {
        public static SupportResult NotFound => new(false, ImmutableArray<CodecDependency>.Empty, null, false, false);
    }

    private sealed class SupportKeyComparer : IEqualityComparer<(ITypeSymbol Type, Requirement Requirement)>
    {
        public static readonly SupportKeyComparer Instance = new();

        public bool Equals((ITypeSymbol Type, Requirement Requirement) x, (ITypeSymbol Type, Requirement Requirement) y) =>
            x.Requirement == y.Requirement && SymbolEqualityComparer.Default.Equals(x.Type, y.Type);

        public int GetHashCode((ITypeSymbol Type, Requirement Requirement) obj) =>
            unchecked((SymbolEqualityComparer.Default.GetHashCode(obj.Type) * 397) ^ (int)obj.Requirement);
    }
}
