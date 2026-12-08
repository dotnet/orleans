using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.CodeAnalysis;
using Orleans.CodeGenerator.Hashing;
using Orleans.CodeGenerator.Model;
using Orleans.CodeGenerator.SyntaxGeneration;

namespace Orleans.CodeGenerator;

internal class FieldIdAssignmentHelper
{
    private const string NoAssignedFieldIdsFailureReason = "no field ids were assigned to any candidate serializable members";
    private readonly GenerateFieldIds _implicitMemberSelectionStrategy;
    private readonly ImmutableArray<IParameterSymbol> _constructorParameters;
    private readonly LibraryTypes _libraryTypes;
    private readonly ISymbol[] _memberSymbols;
    private readonly Dictionary<ISymbol, (uint, bool)> _symbols = new(SymbolEqualityComparer.Default);

    public bool IsValidForSerialization { get; }
    public string? FailureReason { get; private set; }
    public IEnumerable<ISymbol> Members => _memberSymbols;

    public FieldIdAssignmentHelper(INamedTypeSymbol typeSymbol, ImmutableArray<IParameterSymbol> constructorParameters,
        GenerateFieldIds implicitMemberSelectionStrategy, LibraryTypes libraryTypes)
    {
        _constructorParameters = constructorParameters;
        _libraryTypes = libraryTypes;
        if (typeSymbol.TypeKind == TypeKind.Enum)
        {
            // Enums serialize as their underlying integral type and have no serializable members.
            _implicitMemberSelectionStrategy = GenerateFieldIds.None;
            _memberSymbols = [];
            IsValidForSerialization = true;
            return;
        }

        _implicitMemberSelectionStrategy = implicitMemberSelectionStrategy;
        _memberSymbols = [.. GetMembers(typeSymbol)];

        var isValidForSerialization = _implicitMemberSelectionStrategy != GenerateFieldIds.None && !HasMemberWithIdAnnotation()
            ? GenerateImplicitFieldIds()
            : ExtractFieldIdAnnotations();
        if (HasCandidateSerializableMembers() && _symbols.Count == 0)
        {
            FailureReason ??= NoAssignedFieldIdsFailureReason;
            isValidForSerialization = false;
        }

        IsValidForSerialization = isValidForSerialization;
    }

    public bool TryGetSymbolKey(ISymbol symbol, out (uint, bool) key) => _symbols.TryGetValue(symbol, out key);

    private bool HasMemberWithIdAnnotation() => Array.Exists(
        _memberSymbols,
        member => member.HasAttribute(_libraryTypes.IdAttributeType)
            || member is IPropertySymbol property
                && PropertyUtility.GetMatchingPrimaryConstructorParameter(property, _constructorParameters) is { } parameter
                && parameter.HasAttribute(_libraryTypes.IdAttributeType));

    private bool HasCandidateSerializableMembers()
    {
        foreach (var member in _memberSymbols)
        {
            if (member is IFieldSymbol)
            {
                return true;
            }

            if (member is IPropertySymbol property
                && (_implicitMemberSelectionStrategy != GenerateFieldIds.None
                    || property.HasAttribute(_libraryTypes.IdAttributeType)
                    || PropertyUtility.GetMatchingPrimaryConstructorParameter(property, _constructorParameters) is not null
                    || PropertyUtility.GetMatchingField(property, _memberSymbols) is not null))
            {
                return true;
            }
        }

        return false;
    }

    private IEnumerable<ISymbol> GetMembers(INamedTypeSymbol symbol)
    {
        foreach (var member in symbol.GetMembers().OrderBy(m => m.MetadataName))
        {
            if (member.IsStatic || member.IsAbstract)
            {
                continue;
            }

            if (member is not (IFieldSymbol or IPropertySymbol))
            {
                continue;
            }

            if (member.HasAttribute(_libraryTypes.NonSerializedAttribute))
            {
                continue;
            }

            yield return member;
        }
    }

    private bool ExtractFieldIdAnnotations()
    {
        foreach (var member in _memberSymbols)
        {
            if (member is IPropertySymbol prop)
            {
                var constructorParameter = PropertyUtility.GetMatchingPrimaryConstructorParameter(prop, _constructorParameters);
                var id = GeneratedCodeUtilities.GetId(_libraryTypes, prop);

                if (id.HasValue)
                {
                    _symbols[member] = (id.Value, false);
                }
                else if (constructorParameter is not null)
                {
                    var matchingField = PropertyUtility.GetMatchingField(prop, _memberSymbols);
                    if (matchingField is not null && GeneratedCodeUtilities.GetId(_libraryTypes, matchingField).HasValue)
                    {
                        continue;
                    }

                    id = GeneratedCodeUtilities.GetId(_libraryTypes, constructorParameter);
                    if (id.HasValue)
                    {
                        _symbols[member] = (id.Value, true);
                    }
                    else
                    {
                        _symbols[member] = ((uint)_constructorParameters.IndexOf(constructorParameter), true);
                    }
                }
            }

            if (member is IFieldSymbol field)
            {
                var id = GeneratedCodeUtilities.GetId(_libraryTypes, field);
                var isConstructorParameter = false;
                IPropertySymbol? property = null;
                IParameterSymbol? constructorParameter = null;

                property = PropertyUtility.GetMatchingProperty(field, _memberSymbols);
                if (property is not null)
                {
                    constructorParameter = PropertyUtility.GetMatchingPrimaryConstructorParameter(property, _constructorParameters);
                }

                if (!id.HasValue && property is not null)
                {
                    id = GeneratedCodeUtilities.GetId(_libraryTypes, property);
                    if (!id.HasValue && constructorParameter is not null)
                    {
                        id = GeneratedCodeUtilities.GetId(_libraryTypes, constructorParameter)
                            ?? (uint)_constructorParameters.IndexOf(constructorParameter);
                        isConstructorParameter = true;
                    }
                }

                if (id.HasValue)
                {
                    _symbols[member] = (id.Value, isConstructorParameter);
                }
            }
        }
        return true;
    }

    private static (string, uint) GetCanonicalNameAndFieldId(ITypeSymbol typeSymbol, string name)
    {
        name = PropertyUtility.GetCanonicalName(name);

        // compute the hash from the type name (without namespace, to allow it to move around) and name
        var typeName = typeSymbol.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
        var hashCode = ComputeHash($"{typeName}%{name}");
        return (name, (uint)hashCode);

        static unsafe uint ComputeHash(string data)
        {
            uint hash;
            var input = BitConverter.IsLittleEndian ? MemoryMarshal.AsBytes(data.AsSpan()) : Encoding.Unicode.GetBytes(data);
            XxHash32.TryHash(input, new Span<byte>((byte*)&hash, sizeof(uint)), out _);
            return BitConverter.IsLittleEndian ? hash : BinaryPrimitives.ReverseEndianness(hash);
        }
    }

    private bool GenerateImplicitFieldIds()
    {
        var constructorFieldIds = new Dictionary<string, uint>();
        foreach (var parameter in _constructorParameters)
        {
            var (canonicalName, fieldId) = GetCanonicalNameAndFieldId(parameter.Type, parameter.Name);
            constructorFieldIds[canonicalName] = fieldId;
        }

        var success = _implicitMemberSelectionStrategy switch
        {
            GenerateFieldIds.PublicProperties => GenerateFromProperties(_memberSymbols.OfType<IPropertySymbol>()),
            _ => false
        };

        // validate - we can only use generated field ids if there were no collisions
        if (success && _symbols.Values.Distinct().Count() != _symbols.Count)
        {
            FailureReason = "hash collision (consider using explicit [Id] annotations for this type)";
            return false;
        }

        return success;

        bool GenerateFromProperties(IEnumerable<IPropertySymbol> properties)
        {
            foreach (var property in properties)
            {
                var (canonicalName, fieldId) = GetCanonicalNameAndFieldId(property.Type, property.Name);
                var isConstructorParameter = constructorFieldIds.TryGetValue(canonicalName, out var constructorFieldId);

                // abort when inconsistencies are detected
                if (isConstructorParameter && fieldId != constructorFieldId)
                {
                    FailureReason = $"type mismatch for property {property.Name} and its corresponding constructor parameter";
                    return false;
                }

                // for immutable types we must currently use the backing field of the public property, as the serialization
                // engine does not call a custom constructor to recreate the instance
                var mustUseField = property.SetMethod == null || property.IsReadOnly
                                                              || property.SetMethod.IsInitOnly
                                                              || property.IsStatic
                                                              || property.SetMethod.IsAbstract;
                ISymbol? symbol = mustUseField ? PropertyUtility.GetMatchingField(property, _memberSymbols) : property;
                if (symbol == null)
                    continue;

                _symbols[symbol] = (fieldId, isConstructorParameter);
            }
            return _symbols.Count > 0;
        }
    }
}
