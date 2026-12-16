using Orleans;
using Orleans.Serialization;

namespace Orleans.Serialization.UnitTests.StructVersionModels;

[GenerateSerializer]
public struct VersionedPayload
{
    [Id(0)]
    public int Value { get; set; }
}

[GenerateSerializer]
public record struct VersionedRecordPayload(int Value);

[GenerateSerializer]
public sealed class VersionedHolder
{
    [Id(0)]
    public VersionedPayload First { get; set; }

    [Id(1)]
    public VersionedPayload Second { get; set; }
}

[GeneratedContextType<VersionedPayload>]
[GeneratedContextType<VersionedRecordPayload>]
[GeneratedContextType<VersionedHolder>]
public partial class VersionedContext : GeneratedContext;
