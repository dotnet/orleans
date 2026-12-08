using Orleans;
using Orleans.Serialization;

namespace Orleans.Serialization.UnitTests.ClassVersionModels;

[GenerateSerializer]
public class VersionedPayload
{
    [Id(0)]
    public int Value { get; set; }
}

[GenerateSerializer]
public record VersionedRecordPayload(int Value)
{
    public VersionedRecordPayload() : this(0)
    {
    }
}

[GenerateSerializer]
public sealed class VersionedHolder
{
    [Id(0)]
    public VersionedPayload? First { get; set; }

    [Id(1)]
    public VersionedPayload? Second { get; set; }
}

[GeneratedContextType<VersionedPayload>]
[GeneratedContextType<VersionedRecordPayload>]
[GeneratedContextType<VersionedHolder>]
public partial class VersionedContext : GeneratedContext;
