using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.IntegrationTests.Units;

/// <summary>F-003 FR-1: registry bytes ↔ RegistryValue, lossless; malformed typed data → Other.</summary>
public sealed class RegistryValueCodecTests
{
    public static TheoryData<RegistryValue> RoundTripValues() =>
    [
        RegistryValue.String("text"),
        RegistryValue.String(string.Empty),
        RegistryValue.ExpandString(@"%SystemRoot%\x"),
        RegistryValue.MultiString("a", string.Empty, "b"),
        RegistryValue.MultiString(),
        RegistryValue.MultiString(string.Empty),
        RegistryValue.DWord(0xDEADBEEF),
        RegistryValue.QWord(0x0102030405060708),
        RegistryValue.Binary(1, 2, 3),
        RegistryValue.None(),
        RegistryValue.None(9),
        RegistryValue.Raw(0x20, 1, 2),
        RegistryValue.Raw(5, 0, 0, 0, 1),
    ];

    [Theory]
    [MemberData(nameof(RoundTripValues))]
    public void EncodeDecode_RoundTripsExactly(RegistryValue value)
    {
        var (type, data) = RegistryValueCodec.Encode(value);

        Assert.Equal(value, RegistryValueCodec.Decode(type, data));
    }

    [Fact]
    public void Encode_MultiString_EmptyListVsOneEmptyString_DifferentBytes()
    {
        Assert.Equal(Utf16("\0"), RegistryValueCodec.Encode(RegistryValue.MultiString()).Data);
        Assert.Equal(Utf16("\0\0"), RegistryValueCodec.Encode(RegistryValue.MultiString(string.Empty)).Data);
        Assert.Equal(Utf16("a\0\0b\0\0"), RegistryValueCodec.Encode(RegistryValue.MultiString("a", string.Empty, "b")).Data);
    }

    [Fact]
    public void Decode_String_InnerNulKept_OneTerminatorRemoved_UnterminatedReadAsIs()
    {
        Assert.Equal(RegistryValue.String("a\0b"), RegistryValueCodec.Decode(1, Utf16("a\0b\0")));
        Assert.Equal(RegistryValue.String("ab"), RegistryValueCodec.Decode(1, Utf16("ab")));
        Assert.Equal(RegistryValue.ExpandString("%X%"), RegistryValueCodec.Decode(2, Utf16("%X%\0")));
    }

    [Fact]
    public void Decode_MultiString_MissingFinalTerminator_Tolerated()
    {
        Assert.Equal(RegistryValue.MultiString("a", "b"), RegistryValueCodec.Decode(7, Utf16("a\0b\0")));
        Assert.Equal(RegistryValue.MultiString(), RegistryValueCodec.Decode(7, []));
    }

    [Theory]
    [InlineData(1u, 3)]
    [InlineData(7u, 5)]
    [InlineData(4u, 3)]
    [InlineData(4u, 8)]
    [InlineData(11u, 4)]
    public void Decode_WrongSize_Other(uint type, int length)
    {
        var e = Assert.Throws<SystemIoException>(() => RegistryValueCodec.Decode(type, new byte[length], @"HKCU\x"));
        Assert.Equal(IoErrorKind.Other, e.Kind);
    }

    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);
}
