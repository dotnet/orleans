using System;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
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
    private readonly ServiceProvider _classServiceProvider = new ServiceCollection()
        .AddGeneratedContext(new ClassVersionContext())
        .BuildServiceProvider();
    private readonly ServiceProvider _structServiceProvider = new ServiceCollection()
        .AddGeneratedContext(new StructVersionContext())
        .BuildServiceProvider();
    private readonly Serializer _classSerializer;
    private readonly Serializer _structSerializer;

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
