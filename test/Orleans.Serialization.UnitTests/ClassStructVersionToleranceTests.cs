using System;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Serialization.Configuration;
using Orleans.Serialization.TypeSystem;
using Xunit;
using ClassPayload = Orleans.Serialization.UnitTests.ClassVersionModels.VersionedPayload;
using ClassRecordPayload = Orleans.Serialization.UnitTests.ClassVersionModels.VersionedRecordPayload;
using ClassVersionContext = Orleans.Serialization.UnitTests.ClassVersionModels.VersionedContext;
using StructPayload = Orleans.Serialization.UnitTests.StructVersionModels.VersionedPayload;
using StructRecordPayload = Orleans.Serialization.UnitTests.StructVersionModels.VersionedRecordPayload;
using StructVersionContext = Orleans.Serialization.UnitTests.StructVersionModels.VersionedContext;

namespace Orleans.Serialization.UnitTests;

public sealed class ClassStructVersionToleranceTests : IDisposable
{
    private readonly ServiceProvider _classServiceProvider = CreateServiceProvider(
        new ClassVersionContext(),
        typeof(ClassPayload),
        typeof(ClassRecordPayload),
        typeof(ClassVersionModels.VersionedHolder));
    private readonly ServiceProvider _structServiceProvider = CreateServiceProvider(
        new StructVersionContext(),
        typeof(StructPayload),
        typeof(StructRecordPayload),
        typeof(StructVersionModels.VersionedHolder));
    private readonly Serializer _classSerializer;
    private readonly Serializer _structSerializer;

    private static ServiceProvider CreateServiceProvider(
        GeneratedContext context,
        Type payloadType,
        Type recordType,
        Type holderType)
    {
        var services = new ServiceCollection().AddGeneratedContext(context);
        services.Configure<TypeManifestOptions>(options =>
        {
            options.WellKnownTypeAliases["class-struct-version-tolerance.payload"] = payloadType;
            options.WellKnownTypeAliases["class-struct-version-tolerance.record"] = recordType;
            options.WellKnownTypeAliases["class-struct-version-tolerance.holder"] = holderType;
        });

        return services.BuildServiceProvider();
    }

    public ClassStructVersionToleranceTests()
    {
        _classSerializer = _classServiceProvider.GetRequiredService<Serializer>();
        _structSerializer = _structServiceProvider.GetRequiredService<Serializer>();
    }

    [Fact]
    public void ClassToStruct_UsesSameVersionedWireLayout()
    {
        var payload = _classSerializer.SerializeToArray(new ClassPayload { Value = 42 });

        var result = _structSerializer.Deserialize<StructPayload>(payload);

        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void StructToClass_UsesSameVersionedWireLayout()
    {
        var payload = _structSerializer.SerializeToArray(new StructPayload { Value = 42 });

        var result = _classSerializer.Deserialize<ClassPayload>(payload)!;

        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void RecordClassToRecordStruct_UsesSameVersionedWireLayout()
    {
        var payload = _classSerializer.SerializeToArray(new ClassRecordPayload(42));

        var result = _structSerializer.Deserialize<StructRecordPayload>(payload);

        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void RecordStructToRecordClass_UsesSameVersionedWireLayout()
    {
        var payload = _structSerializer.SerializeToArray(new StructRecordPayload(42));

        var result = _classSerializer.Deserialize<ClassRecordPayload>(payload)!;

        Assert.Equal(42, result.Value);
    }

    [Fact]
    public void ClassAndStructContextsUseTheSameWireAliases()
    {
        var classTypeConverter = _classServiceProvider.GetRequiredService<TypeConverter>();
        var structTypeConverter = _structServiceProvider.GetRequiredService<TypeConverter>();

        Assert.Equal("class-struct-version-tolerance.payload", classTypeConverter.Format(typeof(ClassPayload)));
        Assert.Equal("class-struct-version-tolerance.payload", structTypeConverter.Format(typeof(StructPayload)));
        Assert.Equal("class-struct-version-tolerance.record", classTypeConverter.Format(typeof(ClassRecordPayload)));
        Assert.Equal("class-struct-version-tolerance.record", structTypeConverter.Format(typeof(StructRecordPayload)));
        Assert.Equal("class-struct-version-tolerance.holder", classTypeConverter.Format(typeof(ClassVersionModels.VersionedHolder)));
        Assert.Equal("class-struct-version-tolerance.holder", structTypeConverter.Format(typeof(StructVersionModels.VersionedHolder)));
    }

    [Fact]
    public void ClassToStruct_NullReference_ThrowsUnsupportedWireTypeException()
    {
        var payload = _classSerializer.SerializeToArray<ClassPayload?>(null);

        Assert.Throws<UnsupportedWireTypeException>(() => _structSerializer.Deserialize<StructPayload>(payload));
    }

    [Fact]
    public void ClassToStruct_DistinctReferences_DeserializeAsDistinctValues()
    {
        var payload = _classSerializer.SerializeToArray(new ClassVersionModels.VersionedHolder
        {
            First = new ClassPayload { Value = 17 },
            Second = new ClassPayload { Value = 42 }
        });

        var result = _structSerializer.Deserialize<StructVersionModels.VersionedHolder>(payload)!;

        Assert.Equal(17, result.First.Value);
        Assert.Equal(42, result.Second.Value);
    }

    [Fact]
    public void ClassToStruct_SharedReference_ThrowsUnsupportedWireTypeException()
    {
        var shared = new ClassPayload { Value = 42 };
        var payload = _classSerializer.SerializeToArray(new ClassVersionModels.VersionedHolder
        {
            First = shared,
            Second = shared
        });

        Assert.Throws<UnsupportedWireTypeException>(
            () => _structSerializer.Deserialize<StructVersionModels.VersionedHolder>(payload));
    }

    public void Dispose()
    {
        _classServiceProvider.Dispose();
        _structServiceProvider.Dispose();
    }
}
