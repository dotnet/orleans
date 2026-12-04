using System.Collections.Concurrent;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Orleans.CodeGenerator.SyntaxGeneration;

namespace Orleans.CodeGenerator;

internal sealed class LibraryTypes
{
    private static readonly ConditionalWeakTable<Compilation, LibraryTypes> Cache = new();

    private readonly ConcurrentDictionary<ITypeSymbol, bool> _shallowCopyableTypes = new(SymbolEqualityComparer.Default);

    public static LibraryTypes FromCompilation(Compilation compilation, CodeGeneratorOptions options)
        => Cache.GetValue(compilation, static compilation => new LibraryTypes(compilation));

    /// <summary>Spellings of the serialization library types which every generated codec and copier uses.</summary>
    internal Model.EmissionLibraryTypes EmissionTypes => field ??= Model.EmissionLibraryTypes.Create(this);

    private LibraryTypes(Compilation compilation)
    {
        Compilation = compilation;
        ApplicationPartAttribute = Type("Orleans.ApplicationPartAttribute");
        Action_2 = Type("System.Action`2");
        TypeManifestProviderBase = Type("Orleans.Serialization.Configuration.TypeManifestProviderBase");
        Field = Type("Orleans.Serialization.WireProtocol.Field");
        FieldCodec_1 = Type("Orleans.Serialization.Codecs.IFieldCodec`1");
        AbstractTypeSerializer = Type("Orleans.Serialization.Serializers.AbstractTypeSerializer`1");
        DeepCopier_1 = Type("Orleans.Serialization.Cloning.IDeepCopier`1");
        ShallowCopier = Type("Orleans.Serialization.Cloning.ShallowCopier`1");
        CompoundTypeAliasAttribute = Type("Orleans.CompoundTypeAliasAttribute");
        CopyContext = Type("Orleans.Serialization.Cloning.CopyContext");
        MethodInfo = Type("System.Reflection.MethodInfo");
        Func_2 = Type("System.Func`2");
        GenerateMethodSerializersAttribute = Type("Orleans.GenerateMethodSerializersAttribute");
        GenerateSerializerAttribute = Type("Orleans.GenerateSerializerAttribute");
        CaseAttributeOrDefault = TypeOrDefault("Orleans.CaseAttribute");
        CaseIdsAttributeOrDefault = TypeOrDefault("Orleans.CaseIdsAttribute");
        SerializationCallbacksAttribute = Type("Orleans.SerializationCallbacksAttribute");
        IActivator_1 = Type("Orleans.Serialization.Activators.IActivator`1");
        IBufferWriter = Type("System.Buffers.IBufferWriter`1");
        IdAttributeType = Type(CodeGeneratorOptions.IdAttribute);
        ConstructorAttributeTypes = [.. CodeGeneratorOptions.ConstructorAttributes.Select(Type)];
        AliasAttribute = Type("Orleans.AliasAttribute");
        IInvokable = Type("Orleans.Serialization.Invocation.IInvokable");
        InvokeMethodNameAttribute = Type("Orleans.InvokeMethodNameAttribute");
        RuntimeHelpers = Type("System.Runtime.CompilerServices.RuntimeHelpers");
        HasUnsafeAccessorAttribute = TypeOrDefault("System.Runtime.CompilerServices.UnsafeAccessorAttribute") is not null;
        InvokableCustomInitializerAttribute = Type("Orleans.InvokableCustomInitializerAttribute");
        DefaultInvokableBaseTypeAttribute = Type("Orleans.DefaultInvokableBaseTypeAttribute");
        GenerateCodeForDeclaringAssemblyAttribute = Type("Orleans.GenerateCodeForDeclaringAssemblyAttribute");
        InvokableBaseTypeAttribute = Type("Orleans.InvokableBaseTypeAttribute");
        ReturnValueProxyAttribute = Type("Orleans.Invocation.ReturnValueProxyAttribute");
        RegisterSerializerAttribute = Type("Orleans.RegisterSerializerAttribute");
        ResponseTimeoutAttribute = Type("Orleans.ResponseTimeoutAttribute");
        GeneratedActivatorConstructorAttribute = Type("Orleans.GeneratedActivatorConstructorAttribute");
        SerializerTransparentAttribute = Type("Orleans.SerializerTransparentAttribute");
        RegisterActivatorAttribute = Type("Orleans.RegisterActivatorAttribute");
        RegisterConverterAttribute = Type("Orleans.RegisterConverterAttribute");
        RegisterCopierAttribute = Type("Orleans.RegisterCopierAttribute");
        RegisterProviderAttribute = Type("Orleans.RegisterProviderAttribute");
        UseActivatorAttribute = Type("Orleans.UseActivatorAttribute");
        SuppressReferenceTrackingAttribute = Type("Orleans.SuppressReferenceTrackingAttribute");
        OmitDefaultMemberValuesAttribute = Type("Orleans.OmitDefaultMemberValuesAttribute");
        ITargetHolder = Type("Orleans.Serialization.Invocation.ITargetHolder");
        TypeManifestProviderAttribute = Type("Orleans.Serialization.Configuration.TypeManifestProviderAttribute");
        NonSerializedAttribute = Type("System.NonSerializedAttribute");
        ObsoleteAttribute = Type("System.ObsoleteAttribute");
        BaseCodec_1 = Type("Orleans.Serialization.Serializers.IBaseCodec`1");
        BaseCopier_1 = Type("Orleans.Serialization.Cloning.IBaseCopier`1");
        ArrayCodec = Type("Orleans.Serialization.Codecs.ArrayCodec`1");
        ArrayCopier = Type("Orleans.Serialization.Codecs.ArrayCopier`1");
        Reader = Type("Orleans.Serialization.Buffers.Reader`1");
        TypeManifestOptions = Type("Orleans.Serialization.Configuration.TypeManifestOptions");
        Task = Type("System.Threading.Tasks.Task");
        Task_1 = Type("System.Threading.Tasks.Task`1");
        this.Type = Type("System.Type");
        _uri = Type("System.Uri");
        _int128 = TypeOrDefault("System.Int128");
        _uInt128 = TypeOrDefault("System.UInt128");
        _half = TypeOrDefault("System.Half");
        _dateOnly = TypeOrDefault("System.DateOnly");
        _dateTimeOffset = Type("System.DateTimeOffset");
        _bitVector32 = Type("System.Collections.Specialized.BitVector32");
        _compareInfo = Type("System.Globalization.CompareInfo");
        _cultureInfo = Type("System.Globalization.CultureInfo");
        _version = Type("System.Version");
        _timeOnly = TypeOrDefault("System.TimeOnly");
        Guid = Type("System.Guid");
        ICodecProvider = Type("Orleans.Serialization.Serializers.ICodecProvider");
        ValueSerializer = Type("Orleans.Serialization.Serializers.IValueSerializer`1");
        ValueTask = Type("System.Threading.Tasks.ValueTask");
        ValueTask_1 = Type("System.Threading.Tasks.ValueTask`1");
        ValueTypeGetter_2 = Type("Orleans.Serialization.Utilities.ValueTypeGetter`2");
        ValueTypeSetter_2 = Type("Orleans.Serialization.Utilities.ValueTypeSetter`2");
        Writer = Type("Orleans.Serialization.Buffers.Writer`1");
        FSharpSourceConstructFlagsOrDefault = TypeOrDefault("Microsoft.FSharp.Core.SourceConstructFlags");
        FSharpCompilationMappingAttributeOrDefault = TypeOrDefault("Microsoft.FSharp.Core.CompilationMappingAttribute");
        StaticCodecs = [.. new List<WellKnownCodecDescription>
            {
                new(compilation.GetSpecialType(SpecialType.System_Object), Type("Orleans.Serialization.Codecs.ObjectCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Boolean), Type("Orleans.Serialization.Codecs.BoolCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Char), Type("Orleans.Serialization.Codecs.CharCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Byte), Type("Orleans.Serialization.Codecs.ByteCodec")),
                new(compilation.GetSpecialType(SpecialType.System_SByte), Type("Orleans.Serialization.Codecs.SByteCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Int16), Type("Orleans.Serialization.Codecs.Int16Codec")),
                new(compilation.GetSpecialType(SpecialType.System_Int32), Type("Orleans.Serialization.Codecs.Int32Codec")),
                new(compilation.GetSpecialType(SpecialType.System_Int64), Type("Orleans.Serialization.Codecs.Int64Codec")),
                new(compilation.GetSpecialType(SpecialType.System_UInt16), Type("Orleans.Serialization.Codecs.UInt16Codec")),
                new(compilation.GetSpecialType(SpecialType.System_UInt32), Type("Orleans.Serialization.Codecs.UInt32Codec")),
                new(compilation.GetSpecialType(SpecialType.System_UInt64), Type("Orleans.Serialization.Codecs.UInt64Codec")),
                new(compilation.GetSpecialType(SpecialType.System_String), Type("Orleans.Serialization.Codecs.StringCodec")),
                new(compilation.CreateArrayTypeSymbol(compilation.GetSpecialType(SpecialType.System_Byte), 1), Type("Orleans.Serialization.Codecs.ByteArrayCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Single), Type("Orleans.Serialization.Codecs.FloatCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Double), Type("Orleans.Serialization.Codecs.DoubleCodec")),
                new(compilation.GetSpecialType(SpecialType.System_Decimal), Type("Orleans.Serialization.Codecs.DecimalCodec")),
                new(compilation.GetSpecialType(SpecialType.System_DateTime), Type("Orleans.Serialization.Codecs.DateTimeCodec")),
                new(Type("System.TimeSpan"), Type("Orleans.Serialization.Codecs.TimeSpanCodec")),
                new(Type("System.DateTimeOffset"), Type("Orleans.Serialization.Codecs.DateTimeOffsetCodec")),
                new(TypeOrDefault("System.DateOnly"), TypeOrDefault("Orleans.Serialization.Codecs.DateOnlyCodec")),
                new(TypeOrDefault("System.TimeOnly"), TypeOrDefault("Orleans.Serialization.Codecs.TimeOnlyCodec")),
                new(Type("System.Guid"), Type("Orleans.Serialization.Codecs.GuidCodec")),
                new(Type("System.Type"), Type("Orleans.Serialization.Codecs.TypeSerializerCodec")),
                new(Type("System.ReadOnlyMemory`1").Construct(compilation.GetSpecialType(SpecialType.System_Byte)), Type("Orleans.Serialization.Codecs.ReadOnlyMemoryOfByteCodec")),
                new(Type("System.Memory`1").Construct(compilation.GetSpecialType(SpecialType.System_Byte)), Type("Orleans.Serialization.Codecs.MemoryOfByteCodec")),
                new(Type("System.Net.IPAddress"), Type("Orleans.Serialization.Codecs.IPAddressCodec")),
                new(Type("System.Net.IPEndPoint"), Type("Orleans.Serialization.Codecs.IPEndPointCodec")),
                new(TypeOrDefault("System.UInt128"), TypeOrDefault("Orleans.Serialization.Codecs.UInt128Codec")),
                new(TypeOrDefault("System.Int128"), TypeOrDefault("Orleans.Serialization.Codecs.Int128Codec")),
                new(TypeOrDefault("System.Half"), TypeOrDefault("Orleans.Serialization.Codecs.HalfCodec")),
                new(Type("System.Uri"), Type("Orleans.Serialization.Codecs.UriCodec")),
            }.Where(desc => desc.UnderlyingType is { } && desc.CodecType is { })];
        WellKnownCodecs =
        [
                new(Type("System.Exception"), Type("Orleans.Serialization.ExceptionCodec")),
                new(Type("System.Collections.Generic.Dictionary`2"), Type("Orleans.Serialization.Codecs.DictionaryCodec`2")),
                new(Type("System.Collections.Generic.List`1"), Type("Orleans.Serialization.Codecs.ListCodec`1")),
                new(Type("System.Collections.Generic.HashSet`1"), Type("Orleans.Serialization.Codecs.HashSetCodec`1")),
                new(compilation.GetSpecialType(SpecialType.System_Nullable_T), Type("Orleans.Serialization.Codecs.NullableCodec`1")),
        ];
        StaticCopiers =
        [
                new(compilation.GetSpecialType(SpecialType.System_Object), Type("Orleans.Serialization.Codecs.ObjectCopier")),
                new(compilation.CreateArrayTypeSymbol(compilation.GetSpecialType(SpecialType.System_Byte), 1), Type("Orleans.Serialization.Codecs.ByteArrayCopier")),
                new(Type("System.ReadOnlyMemory`1").Construct(compilation.GetSpecialType(SpecialType.System_Byte)), Type("Orleans.Serialization.Codecs.ReadOnlyMemoryOfByteCopier")),
                new(Type("System.Memory`1").Construct(compilation.GetSpecialType(SpecialType.System_Byte)), Type("Orleans.Serialization.Codecs.MemoryOfByteCopier")),
        ];
        WellKnownCopiers =
        [
                new(Type("System.Exception"), Type("Orleans.Serialization.ExceptionCodec")),
                new(Type("System.Collections.Generic.Dictionary`2"), Type("Orleans.Serialization.Codecs.DictionaryCopier`2")),
                new(Type("System.Collections.Generic.List`1"), Type("Orleans.Serialization.Codecs.ListCopier`1")),
                new(Type("System.Collections.Generic.HashSet`1"), Type("Orleans.Serialization.Codecs.HashSetCopier`1")),
                new(compilation.GetSpecialType(SpecialType.System_Nullable_T), Type("Orleans.Serialization.Codecs.NullableCopier`1")),
        ];
        GraphCodecs =
        [
                .. WellKnownCodecs,
                new(Type("System.Collections.Generic.KeyValuePair`2"), Type("Orleans.Serialization.Codecs.KeyValuePairCodec`2")),
                new(Type("System.Collections.Immutable.ImmutableArray`1"), Type("Orleans.Serialization.Codecs.ImmutableArrayCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableList`1"), Type("Orleans.Serialization.Codecs.ImmutableListCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableQueue`1"), Type("Orleans.Serialization.Codecs.ImmutableQueueCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableStack`1"), Type("Orleans.Serialization.Codecs.ImmutableStackCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableHashSet`1"), Type("Orleans.Serialization.Codecs.ImmutableHashSetCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableSortedSet`1"), Type("Orleans.Serialization.Codecs.ImmutableSortedSetCodec`1")),
                new(Type("System.Collections.Immutable.ImmutableDictionary`2"), Type("Orleans.Serialization.Codecs.ImmutableDictionaryCodec`2")),
                new(Type("System.Collections.Immutable.ImmutableSortedDictionary`2"), Type("Orleans.Serialization.Codecs.ImmutableSortedDictionaryCodec`2")),
        ];
        GraphCopiers =
        [
                .. WellKnownCopiers,
                new(Type("System.Collections.Generic.KeyValuePair`2"), Type("Orleans.Serialization.Codecs.KeyValuePairCopier`2")),
                new(Type("System.Collections.Immutable.ImmutableArray`1"), Type("Orleans.Serialization.Codecs.ImmutableArrayCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableList`1"), Type("Orleans.Serialization.Codecs.ImmutableListCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableQueue`1"), Type("Orleans.Serialization.Codecs.ImmutableQueueCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableStack`1"), Type("Orleans.Serialization.Codecs.ImmutableStackCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableHashSet`1"), Type("Orleans.Serialization.Codecs.ImmutableHashSetCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableSortedSet`1"), Type("Orleans.Serialization.Codecs.ImmutableSortedSetCopier`1")),
                new(Type("System.Collections.Immutable.ImmutableDictionary`2"), Type("Orleans.Serialization.Codecs.ImmutableDictionaryCopier`2")),
                new(Type("System.Collections.Immutable.ImmutableSortedDictionary`2"), Type("Orleans.Serialization.Codecs.ImmutableSortedDictionaryCopier`2")),
        ];
        Exception = Type("System.Exception");
        ImmutableAttribute = Type(CodeGeneratorOptions.ImmutableAttribute);
        TimeSpan = Type("System.TimeSpan");
        _ipAddress = Type("System.Net.IPAddress");
        _ipEndPoint = Type("System.Net.IPEndPoint");
        CancellationToken = Type("System.Threading.CancellationToken");
        CancellationTokenSource = Type("System.Threading.CancellationTokenSource");
        GrainCancellationTokenOrDefault = TypeOrDefault("Orleans.GrainCancellationToken");
        RequestBaseOrDefault = TypeOrDefault("Orleans.Runtime.RequestBase");
        _immutableContainerTypes =
        [
                compilation.GetSpecialType(SpecialType.System_Nullable_T),
                Type("System.Tuple`1"),
                Type("System.Tuple`2"),
                Type("System.Tuple`3"),
                Type("System.Tuple`4"),
                Type("System.Tuple`5"),
                Type("System.Tuple`6"),
                Type("System.Tuple`7"),
                Type("System.Tuple`8"),
                Type("System.ValueTuple`1"),
                Type("System.ValueTuple`2"),
                Type("System.ValueTuple`3"),
                Type("System.ValueTuple`4"),
                Type("System.ValueTuple`5"),
                Type("System.ValueTuple`6"),
                Type("System.ValueTuple`7"),
                Type("System.ValueTuple`8"),
                Type("System.Collections.Immutable.ImmutableArray`1"),
                Type("System.Collections.Immutable.ImmutableDictionary`2"),
                Type("System.Collections.Immutable.ImmutableHashSet`1"),
                Type("System.Collections.Immutable.ImmutableList`1"),
                Type("System.Collections.Immutable.ImmutableQueue`1"),
                Type("System.Collections.Immutable.ImmutableSortedDictionary`2"),
                Type("System.Collections.Immutable.ImmutableSortedSet`1"),
                Type("System.Collections.Immutable.ImmutableStack`1"),
            ];

        LanguageVersion = (compilation.SyntaxTrees.FirstOrDefault()?.Options as CSharpParseOptions)?.LanguageVersion;

        INamedTypeSymbol Type(string metadataName)
        {
            var result = compilation.GetTypeByMetadataName(metadataName);
            if (result is null)
            {
                throw new InvalidOperationException("Cannot find type with metadata name " + metadataName);
            }

            return result;
        }

        INamedTypeSymbol? TypeOrDefault(string metadataName)
        {
            var result = compilation.GetTypeByMetadataName(metadataName);
            return result;
        }
    }

    public INamedTypeSymbol Action_2 { get; private set; }
    public bool HasUnsafeAccessorAttribute { get; }
    public INamedTypeSymbol TypeManifestProviderBase { get; private set; }
    public INamedTypeSymbol Field { get; private set; }
    public INamedTypeSymbol DeepCopier_1 { get; private set; }
    public INamedTypeSymbol ShallowCopier { get; private set; }
    public INamedTypeSymbol FieldCodec_1 { get; private set; }
    public INamedTypeSymbol AbstractTypeSerializer { get; private set; }
    public INamedTypeSymbol Func_2 { get; private set; }
    public INamedTypeSymbol CompoundTypeAliasAttribute { get; private set; }
    public INamedTypeSymbol GenerateMethodSerializersAttribute { get; private set; }
    public INamedTypeSymbol GenerateSerializerAttribute { get; private set; }
    public INamedTypeSymbol? CaseAttributeOrDefault { get; private set; }
    public INamedTypeSymbol? CaseIdsAttributeOrDefault { get; private set; }
    public INamedTypeSymbol IActivator_1 { get; private set; }
    public INamedTypeSymbol IBufferWriter { get; private set; }
    public INamedTypeSymbol IInvokable { get; private set; }
    public INamedTypeSymbol ITargetHolder { get; private set; }
    public INamedTypeSymbol TypeManifestProviderAttribute { get; private set; }
    public INamedTypeSymbol NonSerializedAttribute { get; private set; }
    public INamedTypeSymbol ObsoleteAttribute { get; private set; }
    public INamedTypeSymbol BaseCodec_1 { get; private set; }
    public INamedTypeSymbol BaseCopier_1 { get; private set; }
    public INamedTypeSymbol ArrayCodec { get; private set; }
    public INamedTypeSymbol ArrayCopier { get; private set; }
    public INamedTypeSymbol Reader { get; private set; }
    public INamedTypeSymbol TypeManifestOptions { get; private set; }
    public INamedTypeSymbol Task { get; private set; }
    public INamedTypeSymbol Task_1 { get; private set; }
    public INamedTypeSymbol Type { get; private set; }
    private INamedTypeSymbol _uri;
    private INamedTypeSymbol? _dateOnly;
    private INamedTypeSymbol _dateTimeOffset;
    private INamedTypeSymbol? _timeOnly;
    public INamedTypeSymbol MethodInfo { get; private set; }
    public INamedTypeSymbol ICodecProvider { get; private set; }
    public INamedTypeSymbol ValueSerializer { get; private set; }
    public INamedTypeSymbol ValueTask { get; private set; }
    public INamedTypeSymbol ValueTask_1 { get; private set; }
    public INamedTypeSymbol ValueTypeGetter_2 { get; private set; }
    public INamedTypeSymbol ValueTypeSetter_2 { get; private set; }
    public INamedTypeSymbol Writer { get; private set; }
    public INamedTypeSymbol IdAttributeType { get; private set; }
    public INamedTypeSymbol[] ConstructorAttributeTypes { get; private set; }
    public INamedTypeSymbol AliasAttribute { get; private set; }
    public WellKnownCodecDescription[] StaticCodecs { get; private set; }
    public WellKnownCodecDescription[] WellKnownCodecs { get; private set; }
    public WellKnownCopierDescription[] StaticCopiers { get; private set; }
    public WellKnownCopierDescription[] WellKnownCopiers { get; private set; }

    /// <summary>
    /// Canonical codecs for closed serializer factory graphs. Generated model members keep selection-aware dispatch
    /// for types outside <see cref="WellKnownCodecs"/>, so the additional mappings apply only to factory construction.
    /// </summary>
    public WellKnownCodecDescription[] GraphCodecs { get; private set; }

    /// <summary>
    /// Canonical copiers for closed serializer factory graphs. See <see cref="GraphCodecs"/>.
    /// </summary>
    public WellKnownCopierDescription[] GraphCopiers { get; private set; }

    public INamedTypeSymbol RegisterCopierAttribute { get; private set; }
    public INamedTypeSymbol RegisterSerializerAttribute { get; private set; }
    public INamedTypeSymbol ResponseTimeoutAttribute { get; private set; }
    public INamedTypeSymbol RegisterConverterAttribute { get; private set; }
    public INamedTypeSymbol RegisterActivatorAttribute { get; private set; }
    public INamedTypeSymbol RegisterProviderAttribute { get; private set; }
    public INamedTypeSymbol UseActivatorAttribute { get; private set; }
    public INamedTypeSymbol SuppressReferenceTrackingAttribute { get; private set; }
    public INamedTypeSymbol OmitDefaultMemberValuesAttribute { get; private set; }
    public INamedTypeSymbol CopyContext { get; private set; }
    public INamedTypeSymbol CancellationToken { get; private set; }
    public INamedTypeSymbol CancellationTokenSource { get; }
    public INamedTypeSymbol? GrainCancellationTokenOrDefault { get; }
    public INamedTypeSymbol? RequestBaseOrDefault { get; }
    public INamedTypeSymbol Guid { get; private set; }
    public Compilation Compilation { get; private set; }
    public INamedTypeSymbol TimeSpan { get; private set; }
    private INamedTypeSymbol _ipAddress;
    private INamedTypeSymbol _ipEndPoint;
    private INamedTypeSymbol[] _immutableContainerTypes;
    private INamedTypeSymbol _bitVector32;
    private INamedTypeSymbol _compareInfo;
    private INamedTypeSymbol _cultureInfo;
    private INamedTypeSymbol _version;
    private INamedTypeSymbol? _int128;
    private INamedTypeSymbol? _uInt128;
    private INamedTypeSymbol? _half;

    private INamedTypeSymbol[] RegularShallowCopyableType => field ??= new List<INamedTypeSymbol?>
    {
        TimeSpan,
        _dateOnly,
        _timeOnly,
        _dateTimeOffset,
        Guid,
        _bitVector32,
        _compareInfo,
        _cultureInfo,
        _version,
        _ipAddress,
        _ipEndPoint,
        CancellationToken,
        Type,
        _uri,
        _uInt128,
        _int128,
        _half
    }.OfType<INamedTypeSymbol>().ToArray();

    public INamedTypeSymbol ImmutableAttribute { get; private set; }
    public INamedTypeSymbol Exception { get; private set; }
    public INamedTypeSymbol ApplicationPartAttribute { get; private set; }
    public INamedTypeSymbol InvokeMethodNameAttribute { get; private set; }
    public INamedTypeSymbol InvokableCustomInitializerAttribute { get; private set; }
    public INamedTypeSymbol InvokableBaseTypeAttribute { get; private set; }
    public INamedTypeSymbol ReturnValueProxyAttribute { get; private set; }
    public INamedTypeSymbol DefaultInvokableBaseTypeAttribute { get; private set; }
    public INamedTypeSymbol GenerateCodeForDeclaringAssemblyAttribute { get; private set; }
    public INamedTypeSymbol SerializationCallbacksAttribute { get; private set; }
    public INamedTypeSymbol GeneratedActivatorConstructorAttribute { get; private set; }
    public INamedTypeSymbol SerializerTransparentAttribute { get; private set; }
    public INamedTypeSymbol? FSharpCompilationMappingAttributeOrDefault { get; private set; }
    public INamedTypeSymbol? FSharpSourceConstructFlagsOrDefault { get; private set; }
    public INamedTypeSymbol RuntimeHelpers { get; private set; }

    public LanguageVersion? LanguageVersion { get; private set; }

    public bool IsShallowCopyable(ITypeSymbol type) => IsShallowCopyable(type, visiting: null);

    private bool IsShallowCopyable(ITypeSymbol type, HashSet<ITypeSymbol>? visiting)
    {
        switch (type.SpecialType)
        {
            case SpecialType.System_Boolean:
            case SpecialType.System_Char:
            case SpecialType.System_SByte:
            case SpecialType.System_Byte:
            case SpecialType.System_Int16:
            case SpecialType.System_UInt16:
            case SpecialType.System_Int32:
            case SpecialType.System_UInt32:
            case SpecialType.System_Int64:
            case SpecialType.System_UInt64:
            case SpecialType.System_Decimal:
            case SpecialType.System_Single:
            case SpecialType.System_Double:
            case SpecialType.System_String:
            case SpecialType.System_DateTime:
                return true;
        }

        if (_shallowCopyableTypes.TryGetValue(type, out var result))
        {
            return result;
        }

        if (type is INamedTypeSymbol unionType && LanguageFeatureSymbols.IsUnion(type))
        {
            // Copy callbacks can replace even immutable union values, so callers must use their copier.
            if (type.HasAttribute(SerializationCallbacksAttribute))
            {
                return _shallowCopyableTypes[type] = false;
            }

            if (type.HasAttribute(ImmutableAttribute))
            {
                return _shallowCopyableTypes[type] = true;
            }

            // Referenced unions provide their copy policy through registration, independently of this compiler's case metadata.
            if (!type.HasAttribute(GenerateSerializerAttribute)
                || !SymbolEqualityComparer.Default.Equals(type.ContainingAssembly, Compilation.Assembly))
            {
                return _shallowCopyableTypes[type] = false;
            }

            visiting ??= new(SymbolEqualityComparer.Default);
            if (!visiting.Add(unionType.OriginalDefinition))
            {
                // Recursive case graphs require deep copying rather than sharing their boxed values.
                return false;
            }

            var cases = UnionCaseResolver.GetUnionTypeCases(unionType, Compilation, this)!;
            result = cases.All(unionCase => IsShallowCopyable(unionCase.CaseType, visiting));
            visiting.Remove(unionType.OriginalDefinition);
            return _shallowCopyableTypes[type] = result;
        }

        foreach (var shallowCopyable in RegularShallowCopyableType)
        {
            if (SymbolEqualityComparer.Default.Equals(shallowCopyable, type))
            {
                return _shallowCopyableTypes[type] = true;
            }
        }

        if (type.IsSealed && type.HasAttribute(ImmutableAttribute))
        {
            return _shallowCopyableTypes[type] = true;
        }

        if (type.HasBaseType(Exception))
        {
            return _shallowCopyableTypes[type] = true;
        }

        if (!(type is INamedTypeSymbol namedType))
        {
            return _shallowCopyableTypes[type] = false;
        }

        if (namedType.IsTupleType)
        {
            return _shallowCopyableTypes[type] = AreShallowCopyable(namedType.TupleElements, visiting);
        }
        else if (namedType.IsGenericType)
        {
            var def = namedType.ConstructedFrom;
            foreach (var t in _immutableContainerTypes)
            {
                if (SymbolEqualityComparer.Default.Equals(t, def))
                    return _shallowCopyableTypes[type] = AreShallowCopyable(namedType.TypeArguments, visiting);
            }
        }
        else
        {
            if (type.TypeKind == TypeKind.Enum)
            {
                return _shallowCopyableTypes[type] = true;
            }

            if (type.TypeKind == TypeKind.Struct && !namedType.IsUnboundGenericType)
            {
                return _shallowCopyableTypes[type] = IsValueTypeFieldsShallowCopyable(type, visiting);
            }
        }

        return _shallowCopyableTypes[type] = false;
    }

    private bool IsValueTypeFieldsShallowCopyable(ITypeSymbol type, HashSet<ITypeSymbol>? visiting)
    {
        foreach (var field in type.GetDeclaredInstanceMembers<IFieldSymbol>())
        {
            if (field.Type is not INamedTypeSymbol fieldType)
            {
                return false;
            }

            if (SymbolEqualityComparer.Default.Equals(type, fieldType))
            {
                return false;
            }

            if (!IsShallowCopyable(fieldType, visiting))
            {
                return false;
            }
        }

        return true;
    }

    private bool AreShallowCopyable(ImmutableArray<ITypeSymbol> types, HashSet<ITypeSymbol>? visiting)
    {
        foreach (var t in types)
            if (!IsShallowCopyable(t, visiting))
                return false;

        return true;
    }

    private bool AreShallowCopyable(ImmutableArray<IFieldSymbol> fields, HashSet<ITypeSymbol>? visiting)
    {
        foreach (var f in fields)
            if (!IsShallowCopyable(f.Type, visiting))
                return false;

        return true;
    }
}

internal static class LibraryExtensions
{
    public static WellKnownCodecDescription? FindByUnderlyingType(this WellKnownCodecDescription[] values, ISymbol type)
    {
        foreach (var c in values)
            if (SymbolEqualityComparer.Default.Equals(c.UnderlyingType, type))
                return c;

        return null;
    }

    public static WellKnownCopierDescription? FindByUnderlyingType(this WellKnownCopierDescription[] values, ISymbol type)
    {
        foreach (var c in values)
            if (SymbolEqualityComparer.Default.Equals(c.UnderlyingType, type))
                return c;

        return null;
    }

    public static bool HasScopedKeyword(this LibraryTypes libraryTypes) => libraryTypes.LanguageVersion is null or >= LanguageVersion.CSharp11;
}
