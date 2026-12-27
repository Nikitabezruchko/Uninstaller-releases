using Uninstaller.Core.Abstractions;

namespace Uninstaller.Contracts;

/// <summary>F-003 FR-14, AC-15: IRegistry behaviour shared by the fake and Platform (HKCU sandbox key).</summary>
public abstract class RegistryContractTests(Func<IRegistryContractWorld> createWorld) : IDisposable
{
    private const RegistryHive Hkcu = RegistryHive.CurrentUser;
    private const RegistryView R64 = RegistryView.Registry64;

    private readonly IRegistryContractWorld _world = createWorld();

    private IRegistry Reg => _world.Registry;

    public void Dispose()
    {
        _world.Dispose();
        GC.SuppressFinalize(this);
    }

    public static TheoryData<string> ValueCases { get; } =
        ["None", "String", "ExpandString", "Binary", "DWord", "QWord", "MultiString", "MultiStringEmpty", "MultiStringOneEmpty", "Raw20", "RawBigEndian", "EmptyString"];

    // ---- values (AC-1) ----

    [Theory]
    [MemberData(nameof(ValueCases), MemberType = typeof(RegistryContractTests))]
    public void SetThenGet_AllTypes_RoundTripExactly(string valueCase)
    {
        RegistryValue value = valueCase switch
        {
            "None" => RegistryValue.None(1, 2, 3),
            "String" => RegistryValue.String("text with é"),
            "ExpandString" => RegistryValue.ExpandString(@"%SystemRoot%\x"),
            "Binary" => RegistryValue.Binary(0, 255, 7),
            "DWord" => RegistryValue.DWord(0xDEADBEEF),
            "QWord" => RegistryValue.QWord(0x0123456789ABCDEF),
            "MultiString" => RegistryValue.MultiString("a", "", "b"),
            "MultiStringEmpty" => RegistryValue.MultiString(),
            "MultiStringOneEmpty" => RegistryValue.MultiString(""),
            "Raw20" => RegistryValue.Raw(0x20, 9, 8, 7),
            "RawBigEndian" => RegistryValue.Raw(5, 0, 0, 0, 1),
            "EmptyString" => RegistryValue.String(string.Empty),
            _ => throw new ArgumentOutOfRangeException(nameof(valueCase)),
        };

        Reg.SetValue(Hkcu, R64, _world.Root, "v", value);
        var read = Reg.GetValue(Hkcu, R64, _world.Root, "V");

        Assert.Equal(value, read);
        Assert.Equal(["v"], Reg.GetValueNames(Hkcu, R64, _world.Root));
        if (read is RegistryExpandStringValue expand)
        {
            Assert.Contains("%SystemRoot%", expand.Value, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void DefaultValue_ListedAsEmptyName_DeleteValueRemovesIt()
    {
        Reg.SetValue(Hkcu, R64, _world.Root, string.Empty, RegistryValue.String("d"));
        Reg.SetValue(Hkcu, R64, _world.Root, "Named", RegistryValue.DWord(1));

        var names = Reg.GetValueNames(Hkcu, R64, _world.Root);
        var defaultValue = Reg.GetValue(Hkcu, R64, _world.Root, string.Empty);
        Reg.DeleteValue(Hkcu, R64, _world.Root, string.Empty);

        Assert.Equal(["", "Named"], names.Order(StringComparer.Ordinal));
        Assert.Equal(RegistryValue.String("d"), defaultValue);
        Assert.Null(Reg.GetValue(Hkcu, R64, _world.Root, string.Empty));
        AssertKind(IoErrorKind.NotFound, () => Reg.DeleteValue(Hkcu, R64, _world.Root, "missing"));
    }

    /// <summary>The bulk read is the names plus the values, whatever the implementation does to be faster.</summary>
    [Fact]
    public void GetValues_AreTheWantedNamesWithTheirValues()
    {
        var longName = new string('n', 5000);
        Reg.SetValue(Hkcu, R64, _world.Root, string.Empty, RegistryValue.String("d"));
        Reg.SetValue(Hkcu, R64, _world.Root, "Zed", RegistryValue.ExpandString("%SystemRoot%"));
        Reg.SetValue(Hkcu, R64, _world.Root, "skipped", RegistryValue.DWord(1));
        Reg.SetValue(Hkcu, R64, _world.Root, longName, RegistryValue.Binary([1, 2, 3]));

        var values = Reg.GetValues(Hkcu, R64, _world.Root, name => name != "skipped");

        Assert.Equal(
            [(string.Empty, RegistryValue.String("d")), (longName, RegistryValue.Binary([1, 2, 3])), ("Zed", RegistryValue.ExpandString("%SystemRoot%"))],
            values);
        Assert.Contains(longName, Reg.GetValueNames(Hkcu, R64, _world.Root));
        Assert.Empty(Reg.GetValues(Hkcu, R64, _world.Root, _ => false));
    }

    [Fact]
    public void StoredBytesAndAccess_AreQueriedWithoutChangingTheKey()
    {
        Reg.SetValue(Hkcu, R64, _world.Root, "", RegistryValue.String("a"));
        Reg.SetValue(Hkcu, R64, _world.Root, "raw", RegistryValue.Raw(0x55, 1, 2));
        Assert.Equal(new RegistryValueBytes(1, [97, 0, 0, 0]), Reg.GetValueBytes(Hkcu, R64, _world.Root, ""));
        Assert.Equal(new RegistryValueBytes(0x55, [1, 2]), Reg.GetValueBytes(Hkcu, R64, _world.Root, "raw"));
        Assert.Null(Reg.GetValueBytes(Hkcu, R64, _world.Root, "missing"));
        foreach (var access in new[] { RegistryAccess.DeleteKey, RegistryAccess.WriteValues })
        {
            Assert.True(Reg.HasAccess(Hkcu, R64, _world.Root, access));
            AssertKind(IoErrorKind.NotFound, () => Reg.HasAccess(Hkcu, R64, K("missing"), access));
        }
    }

    // ---- keys ----

    [Fact]
    public void CreateKey_IdempotentCaseInsensitive_StoredCaseEnumerated()
    {
        Reg.CreateKey(Hkcu, R64, K(@"Alpha\Beta"));
        Reg.CreateKey(Hkcu, R64, K(@"ALPHA\beta"));

        Assert.True(Reg.KeyExists(Hkcu, R64, K(@"alpha\BETA")));
        Assert.Equal(["Beta"], Reg.GetSubKeyNames(Hkcu, R64, K("alpha")));
        var info = Reg.GetKeyInfo(Hkcu, R64, K("Alpha"));
        Assert.Equal(RegistryLinkKind.None, info!.Link);
        Assert.Null(info.LinkTarget);
    }

    /// <summary>P-07 (F-016 FR-9): the key's last write time is known for an existing key and never goes back after a write.</summary>
    [Fact]
    public void GetKeyInfo_LastWriteTime_PresentAndNotDecreasing()
    {
        Reg.CreateKey(Hkcu, R64, K("Stamped"));
        var before = Reg.GetKeyInfo(Hkcu, R64, K("Stamped"))!.LastWriteTimeUtc;

        Reg.SetValue(Hkcu, R64, K("Stamped"), "v", RegistryValue.DWord(1));
        var after = Reg.GetKeyInfo(Hkcu, R64, K("Stamped"))!.LastWriteTimeUtc;

        Assert.NotNull(before);
        Assert.NotNull(after);
        Assert.True(after >= before);
    }

    /// <summary>P-01 QA: "creates the key and missing intermediate keys" — at any depth (BUG-003-03: Platform fails from 4).</summary>
    [Fact]
    [Trait("Bug", "BUG-003-03")]
    public void CreateKey_FiveMissingLevels_AllCreated()
    {
        Reg.CreateKey(Hkcu, R64, K(@"Vendor\Product\Settings\Sub\Leaf"));

        Assert.True(Reg.KeyExists(Hkcu, R64, K(@"Vendor\Product\Settings\Sub\Leaf")));
        Assert.Equal(["Leaf"], Reg.GetSubKeyNames(Hkcu, R64, K(@"Vendor\Product\Settings\Sub")));
    }

    [Fact]
    public void MissingKey_PointReadsNull_OthersNotFound()
    {
        var missing = K(@"missing\deeper");

        Assert.False(Reg.KeyExists(Hkcu, R64, missing));
        Assert.Null(Reg.GetKeyInfo(Hkcu, R64, missing));
        Assert.Null(Reg.GetValue(Hkcu, R64, missing, "v"));
        Assert.Null(Reg.GetValue(Hkcu, R64, _world.Root, "missing"));
        AssertKind(IoErrorKind.NotFound, () => Reg.GetSubKeyNames(Hkcu, R64, missing));
        AssertKind(IoErrorKind.NotFound, () => Reg.GetValueNames(Hkcu, R64, missing));
        AssertKind(IoErrorKind.NotFound, () => Reg.GetValues(Hkcu, R64, missing, _ => true));
        AssertKind(IoErrorKind.NotFound, () => Reg.SetValue(Hkcu, R64, missing, "v", RegistryValue.DWord(1)));
        AssertKind(IoErrorKind.NotFound, () => Reg.DeleteValue(Hkcu, R64, missing, "v"));
        AssertKind(IoErrorKind.NotFound, () => Reg.DeleteKeyTree(Hkcu, R64, missing));
    }

    [Fact]
    public void DeleteKeyTree_RemovesKeyWithSubkeysAndValues_SiblingsKept()
    {
        Reg.CreateKey(Hkcu, R64, K(@"App\Sub\Deep"));
        Reg.SetValue(Hkcu, R64, K(@"App\Sub"), "v", RegistryValue.String("x"));
        Reg.CreateKey(Hkcu, R64, K("Sibling"));

        Reg.DeleteKeyTree(Hkcu, R64, K("App"));

        Assert.False(Reg.KeyExists(Hkcu, R64, K("App")));
        Assert.Equal(["Sibling"], Reg.GetSubKeyNames(Hkcu, R64, _world.Root));
    }

    [Fact]
    public void MutatingRootOfHive_ArgumentException()
    {
        Assert.Throws<ArgumentException>(() => Reg.CreateKey(Hkcu, R64, string.Empty));
        Assert.Throws<ArgumentException>(() => Reg.DeleteKeyTree(Hkcu, R64, string.Empty));
        Assert.Throws<ArgumentException>(() => Reg.KeyExists(Hkcu, R64, @"\Software"));
        Assert.Throws<ArgumentOutOfRangeException>(() => Reg.KeyExists(Hkcu, (RegistryView)0, "Software"));
    }

    // ---- foreign links (AC-25, AC-26) ----

    [Fact]
    public void DeleteKeyTree_ForeignLinkInside_LinkGone_TargetIntact()
    {
        PrepareLinkedTree();

        Reg.DeleteKeyTree(Hkcu, R64, K("B"));

        Assert.False(Reg.KeyExists(Hkcu, R64, K("B")));
        AssertTargetIntact();
    }

    [Fact]
    public void DeleteKeyTree_SubKeyIsForeignLink_OnlyLinkDeleted()
    {
        PrepareLinkedTree();

        Reg.DeleteKeyTree(Hkcu, R64, K(@"B\L"));

        Assert.True(Reg.KeyExists(Hkcu, R64, K("B")));
        Assert.False(Reg.KeyExists(Hkcu, R64, K(@"B\L")));
        AssertTargetIntact();
    }

    [Theory]
    [InlineData("KeyExists")]
    [InlineData("GetKeyInfo")]
    [InlineData("GetSubKeyNames")]
    [InlineData("GetValueNames")]
    [InlineData("GetValues")]
    [InlineData("GetValue")]
    [InlineData("GetValueBytes")]
    [InlineData("CreateKey")]
    [InlineData("SetValue")]
    [InlineData("DeleteValue")]
    [InlineData("DeleteKeyTree")]
    public void ForeignLinkInIntermediateSegment_AnyOperation_LinkInPath(string operation)
    {
        PrepareLinkedTree();
        var through = K(@"B\L\S");

        AssertKind(IoErrorKind.LinkInPath, Operation(operation, through));

        AssertTargetIntact();
    }

    [Theory]
    [InlineData("GetSubKeyNames")]
    [InlineData("GetValueNames")]
    [InlineData("GetValues")]
    [InlineData("GetValue")]
    [InlineData("GetValueBytes")]
    [InlineData("CreateKey")]
    [InlineData("SetValue")]
    [InlineData("DeleteValue")]
    public void ForeignLinkAsLastSegment_ContentOperations_WrongEntryType(string operation)
    {
        PrepareLinkedTree();

        AssertKind(IoErrorKind.WrongEntryType, Operation(operation, K(@"B\L")));

        AssertTargetIntact();
    }

    [Fact]
    public void KeyExists_ForeignLink_TrueEvenIfDangling()
    {
        PrepareLinkedTree();

        Assert.True(Reg.KeyExists(Hkcu, R64, K(@"B\L")));
        Reg.DeleteKeyTree(Hkcu, R64, K("A"));

        Assert.True(Reg.KeyExists(Hkcu, R64, K(@"B\L")));
        Assert.Equal(RegistryLinkKind.Foreign, Reg.GetKeyInfo(Hkcu, R64, K(@"B\L"))!.Link);
    }

    [Fact]
    public void GetKeyInfo_ForeignLink_DescribesRawTarget()
    {
        PrepareLinkedTree();

        var info = Reg.GetKeyInfo(Hkcu, R64, K(@"B\L"));

        Assert.Equal(RegistryLinkKind.Foreign, info!.Link);
        Assert.Equal($@"\REGISTRY\USER\{_world.CurrentUserSid}\{K("A")}", info.LinkTarget);
        Assert.Equal(["L"], Reg.GetSubKeyNames(Hkcu, R64, K("B")));
    }

    // ---- helpers ----

    private string K(string relative) => _world.Root + "\\" + relative;

    /// <summary>A (value keep=1, subkey S with value s=2), B with L — a foreign link to A.</summary>
    private void PrepareLinkedTree()
    {
        Reg.CreateKey(Hkcu, R64, K(@"A\S"));
        Reg.SetValue(Hkcu, R64, K("A"), "keep", RegistryValue.DWord(1));
        Reg.SetValue(Hkcu, R64, K(@"A\S"), "s", RegistryValue.DWord(2));
        Reg.CreateKey(Hkcu, R64, K("B"));
        _world.CreateLink(K(@"B\L"), K("A"));
    }

    private void AssertTargetIntact()
    {
        Assert.Equal(RegistryValue.DWord(1), Reg.GetValue(Hkcu, R64, K("A"), "keep"));
        Assert.Equal(["keep"], Reg.GetValueNames(Hkcu, R64, K("A")));
        Assert.Equal(["S"], Reg.GetSubKeyNames(Hkcu, R64, K("A")));
        Assert.Equal(["s"], Reg.GetValueNames(Hkcu, R64, K(@"A\S")));
        Assert.Empty(Reg.GetSubKeyNames(Hkcu, R64, K(@"A\S")));
    }

    private Action Operation(string operation, string subKey) => operation switch
    {
        "KeyExists" => () => Reg.KeyExists(Hkcu, R64, subKey),
        "GetKeyInfo" => () => Reg.GetKeyInfo(Hkcu, R64, subKey),
        "GetSubKeyNames" => () => Reg.GetSubKeyNames(Hkcu, R64, subKey),
        "GetValueNames" => () => Reg.GetValueNames(Hkcu, R64, subKey),
        "GetValues" => () => Reg.GetValues(Hkcu, R64, subKey, _ => true),
        "GetValueBytes" => () => Reg.GetValueBytes(Hkcu, R64, subKey, "keep"),
        "GetValue" => () => Reg.GetValue(Hkcu, R64, subKey, "keep"),
        "CreateKey" => () => Reg.CreateKey(Hkcu, R64, subKey),
        "SetValue" => () => Reg.SetValue(Hkcu, R64, subKey, "evil", RegistryValue.DWord(666)),
        "DeleteValue" => () => Reg.DeleteValue(Hkcu, R64, subKey, "keep"),
        "DeleteKeyTree" => () => Reg.DeleteKeyTree(Hkcu, R64, subKey),
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static void AssertKind(IoErrorKind kind, Action action)
    {
        var error = Assert.Throws<SystemIoException>(action);
        Assert.Equal(kind, error.Kind);
    }
}
