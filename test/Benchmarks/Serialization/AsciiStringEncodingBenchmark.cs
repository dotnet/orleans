using System.Buffers;
using BenchmarkDotNet.Attributes;
using Microsoft.Extensions.DependencyInjection;
using Orleans.Serialization;
using Orleans.Serialization.Buffers;
using Orleans.Serialization.Session;

namespace Benchmarks.Serialization;

/// <summary>
/// Measures object serialization with four distinct ASCII strings: 80% are 5-64 characters,
/// 15% are 65-256, 4% are 257-1024, and 1% are 8000. Results are reported per object.
/// </summary>
[BenchmarkCategory("Serialization")]
public class AsciiStringEncodingBenchmark : IDisposable
{
    private const int ObjectCount = 100;
    private readonly ServiceProvider _services;
    private readonly Serializer<AsciiStringObject> _serializer;
    private readonly SerializerSession _session;
    private readonly ArrayBufferWriter<byte> _buffer = new();
    private readonly AsciiStringObject[] _values = new AsciiStringObject[ObjectCount];

    public AsciiStringEncodingBenchmark()
    {
        _services = new ServiceCollection().AddSerializer().BuildServiceProvider();
        _serializer = _services.GetRequiredService<Serializer<AsciiStringObject>>();
        _session = _services.GetRequiredService<SerializerSessionPool>().GetSession();

        var lengths = new int[ObjectCount * 4];
        for (var i = 0; i < lengths.Length; i++)
        {
            var percentile = i % 100;
            lengths[i] = percentile switch
            {
                < 80 => 5 + percentile * 59 / 79,
                < 95 => 65 + (percentile - 80) * 191 / 14,
                < 99 => 257 + (percentile - 95) * 767 / 3,
                _ => 8000
            };
        }

        new Random(42).Shuffle(lengths);
        for (var i = 0; i < _values.Length; i++)
        {
            _values[i] = new AsciiStringObject(
                i + 1,
                i * 37 + 100,
                CreateString(i * 4),
                CreateString(i * 4 + 1),
                CreateString(i * 4 + 2),
                CreateString(i * 4 + 3));
        }

        string CreateString(int index) => string.Create(lengths[index], index, static (span, seed) =>
        {
            const string alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789 -_./:@";
            for (var i = 0; i < span.Length; i++)
            {
                span[i] = alphabet[(seed * 17 + i * 13) % alphabet.Length];
            }
        });
    }

    [Benchmark(OperationsPerInvoke = ObjectCount)]
    public long Serialize()
    {
        var bytesWritten = 0L;
        foreach (var value in _values)
        {
            _buffer.Clear();
            _session.Reset();
            var writer = _buffer.CreateWriter(_session);
            _serializer.Serialize(value, ref writer);
            writer.Commit();
            bytesWritten += _buffer.WrittenCount;
        }

        return bytesWritten;
    }

    [GlobalCleanup]
    public void Dispose()
    {
        _session.Dispose();
        _services.Dispose();
    }

    [GenerateSerializer]
    public sealed record AsciiStringObject(
        [property: Id(0)] int Id,
        [property: Id(1)] int Count,
        [property: Id(2)] string Name,
        [property: Id(3)] string Category,
        [property: Id(4)] string Path,
        [property: Id(5)] string Description);
}
