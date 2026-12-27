using System.Collections.Immutable;

namespace Uninstaller.Core.Abstractions;

/// <summary>
/// Lossless registry value (FR-3). Exactly one representation per type: typed records for known types, raw for the rest.
/// Records holding arrays compare element by element, so a written and a read value are equal iff their data is identical.
/// </summary>
public abstract record RegistryValue
{
    private protected RegistryValue()
    {
    }

    /// <summary>
    /// Copy constructor used by <c>with</c>. It has to be protected (the record is not sealed), so it is the only constructor
    /// another assembly can reach; it rejects such derived types to keep the hierarchy closed (exactly one representation per type).
    /// </summary>
    /// <exception cref="InvalidOperationException">The derived type is declared outside this assembly.</exception>
    protected RegistryValue(RegistryValue original)
    {
        ArgumentNullException.ThrowIfNull(original);
        if (GetType().Assembly != typeof(RegistryValue).Assembly)
        {
            throw new InvalidOperationException($"{GetType()} cannot derive from RegistryValue: the hierarchy is closed.");
        }
    }

    public abstract RegistryValueType Type { get; }

    public static RegistryStringValue String(string value) => new(value);

    public static RegistryExpandStringValue ExpandString(string value) => new(value);

    public static RegistryMultiStringValue MultiString(params IEnumerable<string> values)
    {
        ArgumentNullException.ThrowIfNull(values);
        return new([.. values]);
    }

    public static RegistryDWordValue DWord(uint value) => new(value);

    public static RegistryQWordValue QWord(ulong value) => new(value);

    public static RegistryBinaryValue Binary(params ReadOnlySpan<byte> data) => new([.. data]);

    public static RegistryNoneValue None(params ReadOnlySpan<byte> data) => new([.. data]);

    /// <exception cref="ArgumentException">typeCode is one of the typed codes — use the typed record.</exception>
    public static RegistryRawValue Raw(uint typeCode, params ReadOnlySpan<byte> data) => new((RegistryValueType)typeCode, [.. data]);

    private protected static string NotNull(string value, string name) =>
        value ?? throw new ArgumentNullException(name);

    private protected static ImmutableArray<T> NotDefault<T>(ImmutableArray<T> array, string name) =>
        array.IsDefault ? throw new ArgumentException("A default (uninitialized) array is not allowed.", name) : array;

    private protected static int SequenceHash<T>(ImmutableArray<T> items, IEqualityComparer<T> comparer)
    {
        var hash = new HashCode();
        hash.Add(items.Length);
        foreach (var item in items)
        {
            hash.Add(item, comparer);
        }

        return hash.ToHashCode();
    }
}

/// <summary>REG_SZ.</summary>
public sealed record RegistryStringValue(string Value) : RegistryValue
{
    public string Value { get; } = NotNull(Value, nameof(Value));

    public override RegistryValueType Type => RegistryValueType.String;
}

/// <summary>REG_EXPAND_SZ in its stored form, NOT expanded (FR-3, S-19). Expansion is ISystemEnvironment's / F-007's job.</summary>
public sealed record RegistryExpandStringValue(string Value) : RegistryValue
{
    public string Value { get; } = NotNull(Value, nameof(Value));

    public override RegistryValueType Type => RegistryValueType.ExpandString;
}

/// <summary>REG_MULTI_SZ. Empty strings inside the list are preserved.</summary>
public sealed record RegistryMultiStringValue : RegistryValue
{
    public RegistryMultiStringValue(ImmutableArray<string> values)
    {
        NotDefault(values, nameof(values));
        foreach (var item in values)
        {
            if (item is null)
            {
                throw new ArgumentException("REG_MULTI_SZ items cannot be null.", nameof(values));
            }
        }

        Values = values;
    }

    public ImmutableArray<string> Values { get; }

    public override RegistryValueType Type => RegistryValueType.MultiString;

    public bool Equals(RegistryMultiStringValue? other) =>
        other is not null && Values.AsSpan().SequenceEqual(other.Values.AsSpan());

    public override int GetHashCode() => SequenceHash(Values, StringComparer.Ordinal);
}

/// <summary>REG_DWORD (little-endian, as Win32).</summary>
public sealed record RegistryDWordValue(uint Value) : RegistryValue
{
    public override RegistryValueType Type => RegistryValueType.DWord;
}

/// <summary>REG_QWORD.</summary>
public sealed record RegistryQWordValue(ulong Value) : RegistryValue
{
    public override RegistryValueType Type => RegistryValueType.QWord;
}

/// <summary>REG_BINARY.</summary>
public sealed record RegistryBinaryValue : RegistryValue
{
    public RegistryBinaryValue(ImmutableArray<byte> data) => Data = NotDefault(data, nameof(data));

    public ImmutableArray<byte> Data { get; }

    public override RegistryValueType Type => RegistryValueType.Binary;

    public bool Equals(RegistryBinaryValue? other) =>
        other is not null && Data.AsSpan().SequenceEqual(other.Data.AsSpan());

    public override int GetHashCode() => SequenceHash(Data, EqualityComparer<byte>.Default);
}

/// <summary>REG_NONE with its raw bytes.</summary>
public sealed record RegistryNoneValue : RegistryValue
{
    public RegistryNoneValue(ImmutableArray<byte> data) => Data = NotDefault(data, nameof(data));

    public ImmutableArray<byte> Data { get; }

    public override RegistryValueType Type => RegistryValueType.None;

    public bool Equals(RegistryNoneValue? other) =>
        other is not null && Data.AsSpan().SequenceEqual(other.Data.AsSpan());

    public override int GetHashCode() => SequenceHash(Data, EqualityComparer<byte>.Default);
}

/// <summary>Any type code not covered above (REG_DWORD_BIG_ENDIAN, REG_LINK, REG_RESOURCE_LIST, 0x20, ...). Raw bytes.</summary>
public sealed record RegistryRawValue : RegistryValue
{
    /// <exception cref="ArgumentException">type is one of the typed codes (0, 1, 2, 3, 4, 7, 11) — use the typed record.</exception>
    public RegistryRawValue(RegistryValueType type, ImmutableArray<byte> data)
    {
        if (Enum.IsDefined(type))
        {
            throw new ArgumentException($"Type {type} has a typed representation; use it instead of a raw value.", nameof(type));
        }

        Type = type;
        Data = NotDefault(data, nameof(data));
    }

    public override RegistryValueType Type { get; }

    public ImmutableArray<byte> Data { get; }

    public bool Equals(RegistryRawValue? other) =>
        other is not null && Type == other.Type && Data.AsSpan().SequenceEqual(other.Data.AsSpan());

    public override int GetHashCode() => HashCode.Combine(Type, SequenceHash(Data, EqualityComparer<byte>.Default));
}
