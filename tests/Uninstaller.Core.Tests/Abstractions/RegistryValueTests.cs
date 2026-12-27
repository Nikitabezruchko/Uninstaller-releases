using System.Collections.Immutable;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Abstractions;

public sealed class RegistryValueTests
{
    [Fact]
    public void Factories_ProduceMatchingTypes()
    {
        Assert.Equal(RegistryValueType.String, RegistryValue.String("a").Type);
        Assert.Equal(RegistryValueType.ExpandString, RegistryValue.ExpandString("%A%").Type);
        Assert.Equal(RegistryValueType.MultiString, RegistryValue.MultiString("a", "").Type);
        Assert.Equal(RegistryValueType.DWord, RegistryValue.DWord(1).Type);
        Assert.Equal(RegistryValueType.QWord, RegistryValue.QWord(1).Type);
        Assert.Equal(RegistryValueType.Binary, RegistryValue.Binary(1, 2).Type);
        Assert.Equal(RegistryValueType.None, RegistryValue.None().Type);
        Assert.Equal((RegistryValueType)0x20, RegistryValue.Raw(0x20, 1).Type);
    }

    [Fact]
    public void ArrayValues_AreEqualByContent()
    {
        Assert.Equal(RegistryValue.Binary(1, 2, 3), RegistryValue.Binary(1, 2, 3));
        Assert.Equal(RegistryValue.Binary(1, 2, 3).GetHashCode(), RegistryValue.Binary(1, 2, 3).GetHashCode());
        Assert.NotEqual(RegistryValue.Binary(1, 2, 3), RegistryValue.Binary(1, 2, 4));
        Assert.Equal(RegistryValue.None(9), RegistryValue.None(9));
        Assert.Equal(RegistryValue.MultiString("a", "", "b"), RegistryValue.MultiString("a", "", "b"));
        Assert.Equal(RegistryValue.MultiString("a", "", "b").GetHashCode(), RegistryValue.MultiString("a", "", "b").GetHashCode());
        Assert.NotEqual(RegistryValue.MultiString("a", "b"), RegistryValue.MultiString("a", "", "b"));
        Assert.Equal(RegistryValue.Raw(0x20, 7, 8), RegistryValue.Raw(0x20, 7, 8));
        Assert.NotEqual(RegistryValue.Raw(0x20, 7, 8), RegistryValue.Raw(0x21, 7, 8));
    }

    [Fact]
    public void DifferentTypesWithSameData_AreNotEqual()
    {
        Assert.NotEqual<RegistryValue>(RegistryValue.Binary(1), RegistryValue.None(1));
        Assert.NotEqual<RegistryValue>(RegistryValue.String("x"), RegistryValue.ExpandString("x"));
        Assert.NotEqual<RegistryValue>(RegistryValue.DWord(1), RegistryValue.QWord(1));
    }

    [Theory]
    [InlineData(0u)]
    [InlineData(1u)]
    [InlineData(2u)]
    [InlineData(3u)]
    [InlineData(4u)]
    [InlineData(7u)]
    [InlineData(11u)]
    public void Raw_WithTypedCode_Throws(uint code)
    {
        Assert.Throws<ArgumentException>(() => RegistryValue.Raw(code, 1));
    }

    [Fact]
    public void DefaultArrays_AreRejected()
    {
        Assert.Throws<ArgumentException>(() => new RegistryBinaryValue(default));
        Assert.Throws<ArgumentException>(() => new RegistryNoneValue(default));
        Assert.Throws<ArgumentException>(() => new RegistryMultiStringValue(default));
        Assert.Throws<ArgumentException>(() => new RegistryRawValue((RegistryValueType)0x20, default));
    }

    [Fact]
    public void NullStrings_AreRejected()
    {
        Assert.Throws<ArgumentNullException>(() => RegistryValue.String(null!));
        Assert.Throws<ArgumentNullException>(() => RegistryValue.ExpandString(null!));
        Assert.Throws<ArgumentException>(() => new RegistryMultiStringValue(ImmutableArray.Create("a", null!)));
        Assert.Throws<ArgumentNullException>(() => RegistryValue.MultiString((IEnumerable<string>)null!));
        Assert.Null(typeof(RegistryStringValue).GetProperty(nameof(RegistryStringValue.Value))!.SetMethod);
        Assert.Null(typeof(RegistryExpandStringValue).GetProperty(nameof(RegistryExpandStringValue.Value))!.SetMethod);
    }

    [Fact]
    public void ForeignDerivedType_ViaCopyConstructor_IsRejected()
    {
        Assert.Throws<InvalidOperationException>(() => new ForeignValue(RegistryValue.DWord(1)));
    }

    /// <summary>A type from another assembly can reach only the protected copy constructor (R1-1).</summary>
    private sealed record ForeignValue : RegistryValue
    {
        public ForeignValue(RegistryValue original)
            : base(original)
        {
        }

        public override RegistryValueType Type => (RegistryValueType)99;
    }

    [Fact]
    public void Binary_CopiesInput()
    {
        byte[] data = [1, 2];
        var value = RegistryValue.Binary(data);
        data[0] = 9;

        Assert.Equal([1, 2], value.Data);
    }
}
