using System;
using System.Net;
using System.Net.Sockets;

namespace Orleans;

internal readonly struct SpanFormattableIPEndPoint : ISpanFormattable
{
    private readonly IPEndPoint? _value;

    public SpanFormattableIPEndPoint(IPEndPoint? value) => _value = value;

    public override string ToString() => $"{this}";
    public string ToString(string? format, IFormatProvider? formatProvider) => ToString();

    public bool TryFormat(Span<char> destination, out int charsWritten, ReadOnlySpan<char> format, IFormatProvider? provider)
    {
        if (_value is null)
        {
            charsWritten = 0;
            return true;
        }

#if NET11_0_OR_GREATER
        return _value.TryFormat(destination, out charsWritten);
#else
        return _value.Address.AddressFamily == AddressFamily.InterNetworkV6
            ? destination.TryWrite($"[{_value.Address}]:{_value.Port}", out charsWritten)
            : destination.TryWrite($"{_value.Address}:{_value.Port}", out charsWritten);
#endif
    }
}
