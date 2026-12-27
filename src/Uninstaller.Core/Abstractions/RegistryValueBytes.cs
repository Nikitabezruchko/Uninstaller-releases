using System.Collections.Immutable;

namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Exact stored type code and bytes of a registry value (F-039, ADR-009 p.4): no decoding, no terminator handling. Equality is
/// byte by byte, as in <see cref="RegistryValue"/>.
/// </summary>
public sealed record RegistryValueBytes
{
    public RegistryValueBytes(uint typeCode, ImmutableArray<byte> data)
    {
        if (data.IsDefault)
        {
            throw new ArgumentException("A default (uninitialized) array is not allowed.", nameof(data));
        }

        TypeCode = typeCode;
        Data = data;
    }

    public uint TypeCode { get; }

    public ImmutableArray<byte> Data { get; }

    public bool Equals(RegistryValueBytes? other) =>
        other is not null && TypeCode == other.TypeCode && Data.AsSpan().SequenceEqual(other.Data.AsSpan());

    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(TypeCode);
        hash.AddBytes(Data.AsSpan());
        return hash.ToHashCode();
    }
}
