#nullable enable

using Microsoft.CodeAnalysis;
using Orleans.CodeGenerator.Hashing;
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;

namespace Orleans.Analyzers;

/// <summary>
/// A serialized member of a type annotated with <c>[GenerateSerializer]</c>, as the Orleans code generator lays it out on the wire.
/// </summary>
/// <param name="Id">The field identifier written to the wire.</param>
/// <param name="IsPrimaryConstructorMember">
/// Whether the member belongs to the primary-constructor section, which precedes the body section and has its own identifier space.
/// </param>
/// <param name="Name">The member name, using the property name for compiler-generated backing fields.</param>
/// <param name="Type">The member type.</param>
/// <param name="Symbol">The field or property the generated serializer reads.</param>
internal readonly record struct SerializableSchemaMember(
    uint Id,
    bool IsPrimaryConstructorMember,
    string Name,
    ITypeSymbol Type,
    ISymbol Symbol);

/// <summary>
/// The serialization layout of a type annotated with <c>[GenerateSerializer]</c>.
/// </summary>
/// <param name="ComplexBaseType">The base type whose fields are serialized before this type's fields, if any.</param>
/// <param name="IncludesPrimaryConstructorParameters">Whether the layout contains a primary-constructor section.</param>
/// <param name="Members">The serialized members: primary-constructor members by identifier, then body members by identifier.</param>
internal sealed record SerializableSchemaLayout(
    INamedTypeSymbol? ComplexBaseType,
    bool IncludesPrimaryConstructorParameters,
    ImmutableArray<SerializableSchemaMember> Members);

/// <summary>
/// Mirrors the Orleans code generator's member selection, field identifier assignment, and layout rules
/// (see <c>FieldIdAssignmentHelper</c>, <c>PropertyUtility</c>, and <c>SerializableTypeModelExtractor</c>).
/// Keep these in sync: the analyzers which use this type reason about the wire layout the generator emits.
/// </summary>
internal static class SerializableSchema
{
    private static readonly Regex PropertyMatchRegex = new("^<([^>]+)>.*$", RegexOptions.Compiled);
    private static readonly Func<ITypeSymbol, bool>? IsUnionAccessor = CreateIsUnionAccessor();

    public static bool HasGenerateSerializerAttribute(INamedTypeSymbol type)
        => GetAttribute(type, Constants.GenerateSerializerAttributeFullyQualifiedName) is not null;

    /// <summary>
    /// Gets whether the type is a C# union, which the code generator serializes by case rather than by members.
    /// </summary>
    public static bool IsUnion(INamedTypeSymbol type)
    {
        if (IsUnionAccessor is { } isUnion)
        {
            return isUnion(type);
        }

        return type.TypeKind is TypeKind.Struct or TypeKind.Class
            && type.GetAttributes().Any(attribute => attribute.AttributeClass is
            {
                Name: "UnionAttribute",
                ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } }
            });
    }

    /// <summary>
    /// Gets the explicit <c>[Id]</c> value of a member or parameter.
    /// </summary>
    public static uint? GetId(ISymbol symbol)
        => GetAttribute(symbol, Constants.IdAttributeFullyQualifiedName) is { ConstructorArguments.Length: > 0 } attribute
            && attribute.ConstructorArguments[0].Value is uint id
                ? id
                : null;

    /// <summary>
    /// Gets whether the generated serializer writes a primary-constructor section for the type.
    /// </summary>
    public static bool GetIncludePrimaryConstructorParameters(INamedTypeSymbol type)
    {
        if (GetAttribute(type, Constants.GenerateSerializerAttributeFullyQualifiedName) is { } attribute)
        {
            foreach (var namedArgument in attribute.NamedArguments)
            {
                if (namedArgument.Key == "IncludePrimaryConstructorParameters"
                    && namedArgument.Value.Kind == TypedConstantKind.Primitive
                    && namedArgument.Value.Value is bool value)
                {
                    return value;
                }
            }
        }

        if (type.IsRecord)
        {
            return true;
        }

        return FindConstructorMatchingCompilerGeneratedProperties(type) is not null;
    }

    /// <summary>
    /// Gets the constructor parameters which the generated serializer treats as primary-constructor members.
    /// </summary>
    public static ImmutableArray<IParameterSymbol> ResolveConstructorParameters(INamedTypeSymbol type, bool includePrimaryConstructorParameters)
    {
        if (!includePrimaryConstructorParameters)
        {
            return ImmutableArray<IParameterSymbol>.Empty;
        }

        if (type.IsRecord)
        {
            // The primary constructor is declared before the copy constructor for records.
            var candidate = type.Constructors[0];
            return !candidate.IsImplicitlyDeclared && !IsCompilerGenerated(candidate)
                ? candidate.Parameters
                : ImmutableArray<IParameterSymbol>.Empty;
        }

        var annotatedConstructors = type.Constructors
            .Where(constructor => GetAttribute(constructor, Constants.OrleansConstructorAttributeFullyQualifiedName) is not null
                || GetAttribute(constructor, Constants.ActivatorUtilitiesConstructorAttributeFullyQualifiedName) is not null)
            .ToList();
        if (annotatedConstructors.Count == 1)
        {
            return annotatedConstructors[0].Parameters;
        }

        return FindConstructorMatchingCompilerGeneratedProperties(type)?.Parameters ?? ImmutableArray<IParameterSymbol>.Empty;
    }

    public static IParameterSymbol? GetMatchingPrimaryConstructorParameter(IPropertySymbol property, ImmutableArray<IParameterSymbol> constructorParameters)
        => constructorParameters.FirstOrDefault(parameter =>
            string.Equals(GetCanonicalName(parameter.Name), GetCanonicalName(property.Name), StringComparison.Ordinal)
            && SymbolEqualityComparer.Default.Equals(parameter.Type, property.Type));

    /// <summary>
    /// Computes the serialization layout of a type annotated with <c>[GenerateSerializer]</c>.
    /// </summary>
    /// <param name="type">The type.</param>
    /// <param name="generateFieldIdsForPublicProperties">Whether the project enables <c>GenerateFieldIds.PublicProperties</c>.</param>
    /// <returns>The layout, or <see langword="null"/> if the code generator does not generate a member-wise serializer for the type.</returns>
    public static SerializableSchemaLayout? GetLayout(INamedTypeSymbol type, bool generateFieldIdsForPublicProperties)
    {
        if (type.TypeKind is not (TypeKind.Class or TypeKind.Struct) || IsUnion(type))
        {
            return null;
        }

        var includePrimaryConstructorParameters = GetIncludePrimaryConstructorParameters(type);
        var constructorParameters = ResolveConstructorParameters(type, includePrimaryConstructorParameters);
        var usePublicProperties = generateFieldIdsForPublicProperties || GetGenerateFieldIdsFromType(type) == 1;
        var members = GetMembers(type);
        var assignedIds = new Dictionary<ISymbol, (uint Id, bool IsPrimaryConstructorMember)>(SymbolEqualityComparer.Default);
        var isValid = usePublicProperties && !HasMemberWithIdAnnotation(members, constructorParameters)
            ? AssignImplicitIds(members, constructorParameters, assignedIds)
            : AssignExplicitIds(members, constructorParameters, assignedIds);
        if (!isValid || assignedIds.Count == 0 && HasCandidateSerializableMembers(members, constructorParameters, usePublicProperties))
        {
            return null;
        }

        // Fields replace properties with the same key, matching the code generator's member collection.
        var dataMembers = new Dictionary<(uint, bool), ISymbol>();
        foreach (var member in members)
        {
            if (!assignedIds.TryGetValue(member, out var key))
            {
                continue;
            }

            if (member is IPropertySymbol && !dataMembers.ContainsKey(key)
                || member is IFieldSymbol && (!dataMembers.TryGetValue(key, out var existing) || existing is IPropertySymbol))
            {
                dataMembers[key] = member;
            }
        }

        var schemaMembers = dataMembers
            .Select(pair => new SerializableSchemaMember(
                pair.Key.Item1,
                pair.Key.Item2,
                GetMemberName(pair.Value),
                pair.Value is IFieldSymbol field ? field.Type : ((IPropertySymbol)pair.Value).Type,
                pair.Value))
            .OrderBy(member => member.IsPrimaryConstructorMember ? 0 : 1)
            .ThenBy(member => member.Id)
            .ToImmutableArray();
        return new SerializableSchemaLayout(GetComplexBaseType(type), includePrimaryConstructorParameters, schemaMembers);
    }

    private static INamedTypeSymbol? GetComplexBaseType(INamedTypeSymbol type)
    {
        if (type.IsValueType)
        {
            return null;
        }

        var baseType = type.BaseType;
        while (baseType is not null && GetAttribute(baseType, Constants.SerializerTransparentAttributeFullyQualifiedName) is not null)
        {
            baseType = baseType.BaseType;
        }

        return baseType is { SpecialType: not SpecialType.System_Object } ? baseType : null;
    }

    private static string GetMemberName(ISymbol member)
    {
        var match = PropertyMatchRegex.Match(member.Name);
        return match.Success ? match.Groups[1].Value : member.Name;
    }

    public static List<ISymbol> GetMembers(INamedTypeSymbol type)
        => type.GetMembers()
            .OrderBy(member => member.MetadataName)
            .Where(member => !member.IsStatic
                && !member.IsAbstract
                && member is IFieldSymbol or IPropertySymbol
                && GetAttribute(member, Constants.NonSerializedAttributeFullyQualifiedName) is null)
            .ToList();

    private static bool HasMemberWithIdAnnotation(List<ISymbol> members, ImmutableArray<IParameterSymbol> constructorParameters)
        => members.Any(member => GetId(member).HasValue
            || member is IPropertySymbol property
                && GetMatchingPrimaryConstructorParameter(property, constructorParameters) is { } parameter
                && GetId(parameter).HasValue);

    private static bool HasCandidateSerializableMembers(
        List<ISymbol> members,
        ImmutableArray<IParameterSymbol> constructorParameters,
        bool usePublicProperties)
        => members.Any(member => member is IFieldSymbol
            || member is IPropertySymbol property
                && (usePublicProperties
                    || GetId(property).HasValue
                    || GetMatchingPrimaryConstructorParameter(property, constructorParameters) is not null
                    || GetMatchingField(property, members) is not null));

    private static bool AssignExplicitIds(
        List<ISymbol> members,
        ImmutableArray<IParameterSymbol> constructorParameters,
        Dictionary<ISymbol, (uint, bool)> assignedIds)
    {
        foreach (var member in members)
        {
            if (member is IPropertySymbol property)
            {
                var constructorParameter = GetMatchingPrimaryConstructorParameter(property, constructorParameters);
                if (GetId(property) is { } propertyId)
                {
                    assignedIds[member] = (propertyId, false);
                }
                else if (constructorParameter is not null)
                {
                    if (GetMatchingField(property, members) is { } matchingField && GetId(matchingField).HasValue)
                    {
                        continue;
                    }

                    assignedIds[member] = (GetId(constructorParameter) ?? (uint)constructorParameters.IndexOf(constructorParameter), true);
                }
            }

            if (member is IFieldSymbol field)
            {
                var id = GetId(field);
                var isConstructorParameter = false;
                var matchingProperty = GetMatchingProperty(field, members);
                var constructorParameter = matchingProperty is null
                    ? null
                    : GetMatchingPrimaryConstructorParameter(matchingProperty, constructorParameters);
                if (!id.HasValue && matchingProperty is not null)
                {
                    id = GetId(matchingProperty);
                    if (!id.HasValue && constructorParameter is not null)
                    {
                        id = GetId(constructorParameter) ?? (uint)constructorParameters.IndexOf(constructorParameter);
                        isConstructorParameter = true;
                    }
                }

                if (id.HasValue)
                {
                    assignedIds[member] = (id.Value, isConstructorParameter);
                }
            }
        }

        return true;
    }

    private static bool AssignImplicitIds(
        List<ISymbol> members,
        ImmutableArray<IParameterSymbol> constructorParameters,
        Dictionary<ISymbol, (uint, bool)> assignedIds)
    {
        var constructorFieldIds = new Dictionary<string, uint>();
        foreach (var parameter in constructorParameters)
        {
            var (canonicalName, fieldId) = GetCanonicalNameAndFieldId(parameter.Type, parameter.Name);
            constructorFieldIds[canonicalName] = fieldId;
        }

        foreach (var property in members.OfType<IPropertySymbol>())
        {
            var (canonicalName, fieldId) = GetCanonicalNameAndFieldId(property.Type, property.Name);
            var isConstructorParameter = constructorFieldIds.TryGetValue(canonicalName, out var constructorFieldId);
            if (isConstructorParameter && fieldId != constructorFieldId)
            {
                return false;
            }

            var mustUseField = property.SetMethod is null
                || property.IsReadOnly
                || property.SetMethod.IsInitOnly
                || property.IsStatic
                || property.SetMethod.IsAbstract;
            ISymbol? symbol = mustUseField ? GetMatchingField(property, members) : property;
            if (symbol is not null)
            {
                assignedIds[symbol] = (fieldId, isConstructorParameter);
            }
        }

        return assignedIds.Count > 0 && assignedIds.Values.Distinct().Count() == assignedIds.Count;
    }

    private static (string CanonicalName, uint FieldId) GetCanonicalNameAndFieldId(ITypeSymbol type, string name)
    {
        name = GetCanonicalName(name);
        var typeName = type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var hash = XxHash32.Hash(Encoding.Unicode.GetBytes($"{typeName}%{name}"));

        // The code generator reads the hash bytes as a little-endian integer.
        return (name, (uint)(hash[0] | hash[1] << 8 | hash[2] << 16 | hash[3] << 24));
    }

    private static int GetGenerateFieldIdsFromType(INamedTypeSymbol type)
    {
        var attribute = GetAttribute(type, Constants.GenerateSerializerAttributeFullyQualifiedName);
        if (attribute is null)
        {
            return 0;
        }

        foreach (var namedArgument in attribute.NamedArguments)
        {
            if (namedArgument.Key == "GenerateFieldIds")
            {
                return namedArgument.Value.Value is int value ? value : 0;
            }
        }

        return 0;
    }

    private static IMethodSymbol? FindConstructorMatchingCompilerGeneratedProperties(INamedTypeSymbol type)
    {
        var properties = type.GetMembers().OfType<IPropertySymbol>().ToArray();
        return type.GetMembers()
            .OfType<IMethodSymbol>()
            .Where(method => method.MethodKind == MethodKind.Constructor && method.Parameters.Length > 0)
            .FirstOrDefault(constructor => constructor.Parameters.All(parameter =>
                properties.Any(property => property.Name.Equals(parameter.Name, StringComparison.Ordinal)
                    && IsCompilerGenerated(property.GetMethod)
                    && IsCompilerGenerated(property.SetMethod))));
    }

    private static IPropertySymbol? GetMatchingProperty(IFieldSymbol field, List<ISymbol> members)
    {
        var match = PropertyMatchRegex.Match(field.Name);
        if (!match.Success)
        {
            return null;
        }

        var name = match.Groups[1].Value;
        var candidates = members.OfType<IPropertySymbol>()
            .Where(property => string.Equals(name, property.Name, StringComparison.Ordinal)
                && SymbolEqualityComparer.Default.Equals(field.Type, property.Type))
            .Take(2)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    public static IFieldSymbol? GetMatchingField(IPropertySymbol property, List<ISymbol> members)
    {
        var backingFieldName = $"<{property.Name}>k__BackingField";
        var canonicalName = GetCanonicalName(property.Name);
        var candidates = members.OfType<IFieldSymbol>()
            .Where(field => SymbolEqualityComparer.Default.Equals(field.Type, property.Type)
                && (field.Name == backingFieldName || GetCanonicalName(field.Name) == canonicalName))
            .Take(2)
            .ToArray();
        return candidates.Length == 1 ? candidates[0] : null;
    }

    private static string GetCanonicalName(string name)
    {
        name = name.TrimStart('_');
        return name.Length > 0 && char.IsUpper(name[0])
            ? $"{char.ToLowerInvariant(name[0])}{name.Substring(1)}"
            : name;
    }

    private static bool IsCompilerGenerated(ISymbol? symbol)
        => symbol?.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "CompilerGeneratedAttribute") == true;

    private static AttributeData? GetAttribute(ISymbol symbol, string fullyQualifiedName)
        => symbol.GetAttributes().FirstOrDefault(attribute =>
            string.Equals(attribute.AttributeClass?.ToDisplayString(), fullyQualifiedName, StringComparison.Ordinal));

    private static Func<ITypeSymbol, bool>? CreateIsUnionAccessor()
    {
        // Newer compilers expose union types through ITypeSymbol.IsUnion; the code generator uses the same probe.
        var property = typeof(ITypeSymbol).GetProperty("IsUnion", BindingFlags.Public | BindingFlags.Instance);
        return property?.GetMethod is { } getter && property.PropertyType == typeof(bool)
            ? (Func<ITypeSymbol, bool>)Delegate.CreateDelegate(typeof(Func<ITypeSymbol, bool>), getter)
            : null;
    }
}
