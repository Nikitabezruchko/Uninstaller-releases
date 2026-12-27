using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;

namespace Uninstaller.Platform.IntegrationTests.Qa;

/// <summary>
/// P-01 QA (F-003): exploratory checks of the real registry beyond the contract set — Unicode and unusual names, sizes,
/// deep/wide trees, concurrency. Everything happens under HKCU\Software\UninstallerTests\&lt;guid&gt; (S-17).
/// </summary>
public sealed class QaRegistryExploratoryTests : SandboxTestBase
{
    private const RegistryHive Hkcu = RegistryHive.CurrentUser;
    private const RegistryView V64 = RegistryView.Registry64;
    private const RegistryView V32 = RegistryView.Registry32;

    private IRegistry Reg => Sandbox.Registry;

    private string K(string relative) => Sandbox.RegistryRoot + "\\" + relative;

    /// <summary>Unicode key and value names round-trip; lookups are case-insensitive (non-ASCII too); stored case enumerated.</summary>
    [Fact]
    public void UnicodeNames_RoundTrip_CaseInsensitiveLookup()
    {
        const string key = "Ключ Ünïcødé 😀";
        const string value = "Значение Ω";

        Reg.CreateKey(Hkcu, V64, K(key));
        Reg.SetValue(Hkcu, V64, K(key), value, RegistryValue.String("данные 😀"));

        Assert.Equal([key], Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot));
        Assert.Equal([value], Reg.GetValueNames(Hkcu, V64, K(key)));
        Assert.True(Reg.KeyExists(Hkcu, V64, K("КЛЮЧ üNÏCØDÉ 😀")));
        Assert.Equal(RegistryValue.String("данные 😀"), Reg.GetValue(Hkcu, V64, K("ключ ünïcødé 😀"), "ЗНАЧЕНИЕ ω"));
    }

    /// <summary>Registry names may contain '/', and value names may contain '\'; trailing spaces are significant.</summary>
    [Fact]
    public void UnusualNames_SlashInKey_BackslashInValueName_TrailingSpace()
    {
        Reg.CreateKey(Hkcu, V64, K("a/b"));
        Reg.CreateKey(Hkcu, V64, K("t "));
        Reg.CreateKey(Hkcu, V64, K("t"));
        Reg.SetValue(Hkcu, V64, K("a/b"), @"C:\Program Files\x.exe", RegistryValue.DWord(1));

        Assert.Equal(["a/b", "t", "t "], Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot).Order(StringComparer.Ordinal));
        Assert.Equal(RegistryValue.DWord(1), Reg.GetValue(Hkcu, V64, K("a/b"), @"C:\Program Files\x.exe"));
        Assert.False(Reg.KeyExists(Hkcu, V64, K("a")));

        Reg.DeleteKeyTree(Hkcu, V64, K("t "));
        Assert.True(Reg.KeyExists(Hkcu, V64, K("t")));
    }

    /// <summary>HKCU outside Software\Classes is the same physical key in both views (RegistryViewMapping).</summary>
    [Fact]
    public void Hkcu_OutsideClasses_ViewsAreOneKey()
    {
        Reg.CreateKey(Hkcu, V32, K("x"));
        Reg.SetValue(Hkcu, V32, K("x"), "v", RegistryValue.QWord(ulong.MaxValue));

        Assert.Equal(RegistryValue.QWord(ulong.MaxValue), Reg.GetValue(Hkcu, V64, K("x"), "v"));
        Reg.DeleteKeyTree(Hkcu, V64, K("x"));
        Assert.False(Reg.KeyExists(Hkcu, V32, K("x")));
    }

    /// <summary>Large data: 2 MB binary and a 200 000-character string (ERROR_MORE_DATA growth loop).</summary>
    [Fact]
    public void LargeValues_RoundTrip()
    {
        var bytes = new byte[2 * 1024 * 1024];
        new Random(3).NextBytes(bytes);
        var text = new string('ж', 200_000);
        Reg.CreateKey(Hkcu, V64, K("big"));

        Reg.SetValue(Hkcu, V64, K("big"), "bin", RegistryValue.Binary(bytes));
        Reg.SetValue(Hkcu, V64, K("big"), "str", RegistryValue.ExpandString(text));

        Assert.Equal(RegistryValue.Binary(bytes), Reg.GetValue(Hkcu, V64, K("big"), "bin"));
        Assert.Equal(RegistryValue.ExpandString(text), Reg.GetValue(Hkcu, V64, K("big"), "str"));
    }

    /// <summary>Limits of Windows: value name up to 16 383 characters and key name up to 255 work.</summary>
    [Fact]
    public void NameLimits_MaxValueNameAndMaxKeyName_Work()
    {
        var keyName = new string('k', 255);
        var valueName = new string('v', 16_383);

        Reg.CreateKey(Hkcu, V64, K(keyName));
        Reg.SetValue(Hkcu, V64, K(keyName), valueName, RegistryValue.DWord(7));

        Assert.Equal([keyName], Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot));
        Assert.Equal([valueName], Reg.GetValueNames(Hkcu, V64, K(keyName)));
        Assert.Equal(RegistryValue.DWord(7), Reg.GetValue(Hkcu, V64, K(keyName), valueName));
    }

    /// <summary>Over the limits: the error is a SystemIoException (the contract never leaks other exception types) and nothing is created.</summary>
    [Fact]
    public void NameLimits_Exceeded_SystemIoException_NothingCreated()
    {
        var tooLongKey = new string('k', 1000);
        var tooLongValue = new string('v', 20_000);
        Reg.CreateKey(Hkcu, V64, K("ok"));

        var keyError = Record.Exception(() => Reg.CreateKey(Hkcu, V64, K(tooLongKey)));
        var valueError = Record.Exception(() => Reg.SetValue(Hkcu, V64, K("ok"), tooLongValue, RegistryValue.DWord(1)));

        Assert.IsType<SystemIoException>(keyError);
        Assert.IsType<SystemIoException>(valueError);
        Assert.Equal(["ok"], Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot));
        Assert.Empty(Reg.GetValueNames(Hkcu, V64, K("ok")));
    }

    /// <summary>FR-1 / IRegistry.CreateKey: "creates the key and missing intermediate keys" — at any depth. Four or more
    /// missing levels (e.g. restoring Vendor\Product\Settings\Sub after its removal) must work as with one.</summary>
    [Theory]
    [Trait("Bug", "BUG-003-03")]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(10)]
    public void CreateKey_ManyMissingLevels_AllCreated(int levels)
    {
        var path = K(string.Join('\\', Enumerable.Range(1, levels).Select(i => $"L{i}")));

        var e = Record.Exception(() => Reg.CreateKey(Hkcu, V64, path));

        Assert.True(e is null, $"CreateKey of {levels} missing levels failed: {e?.Message}");
        Assert.True(Reg.KeyExists(Hkcu, V64, path));
    }

    /// <summary>DeleteKeyTree of a deep (100 levels) and wide (500 subkeys with values) tree removes everything, siblings stay.</summary>
    [Fact]
    public void DeleteKeyTree_DeepAndWide_AllGone_SiblingKept()
    {
        // One missing level per call (independent of BUG-003-03).
        var deep = "tree";
        for (var i = 0; i < 100; i++)
        {
            deep += $@"\d{i}";
            Reg.CreateKey(Hkcu, V64, K(deep));
        }

        for (var i = 0; i < 500; i++)
        {
            Reg.CreateKey(Hkcu, V64, K($@"tree\w{i}"));
            Reg.SetValue(Hkcu, V64, K($@"tree\w{i}"), "v", RegistryValue.DWord((uint)i));
        }

        Reg.CreateKey(Hkcu, V64, K("sibling"));

        Reg.DeleteKeyTree(Hkcu, V64, K("tree"));

        Assert.False(Reg.KeyExists(Hkcu, V64, K("tree")));
        Assert.Equal(["sibling"], Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot));
    }

    /// <summary>IRegistry is documented thread-safe: parallel create/write/read/delete on one instance (cached HKCU root).</summary>
    [Fact]
    public void ParallelOperations_OneInstance_Consistent()
    {
        Parallel.For(0, 16, new ParallelOptions { MaxDegreeOfParallelism = 8 }, t =>
        {
            for (var i = 0; i < 50; i++)
            {
                var key = K($@"p{t}\k{i}");
                Reg.CreateKey(Hkcu, V64, key);
                Reg.SetValue(Hkcu, V64, key, "v", RegistryValue.String($"{t}:{i}"));
                Assert.Equal(RegistryValue.String($"{t}:{i}"), Reg.GetValue(Hkcu, V64, key, "v"));
            }

            Reg.DeleteKeyTree(Hkcu, V64, K($"p{t}"));
        });

        Assert.Empty(Reg.GetSubKeyNames(Hkcu, V64, Sandbox.RegistryRoot));
    }

    /// <summary>Value names are case-insensitive: writing "NAME" over "name" replaces the value, the stored case is kept.</summary>
    [Fact]
    public void ValueNames_CaseInsensitive_OverwriteKeepsOneValue()
    {
        Reg.CreateKey(Hkcu, V64, K("c"));
        Reg.SetValue(Hkcu, V64, K("c"), "name", RegistryValue.DWord(1));
        Reg.SetValue(Hkcu, V64, K("c"), "NAME", RegistryValue.String("2"));

        Assert.Single(Reg.GetValueNames(Hkcu, V64, K("c")));
        Assert.Equal(RegistryValue.String("2"), Reg.GetValue(Hkcu, V64, K("c"), "Name"));
        Reg.DeleteValue(Hkcu, V64, K("c"), "nAmE");
        Assert.Empty(Reg.GetValueNames(Hkcu, V64, K("c")));
    }

    /// <summary>DeleteValue/SetValue on a missing value/key — NotFound; the empty value name is the default value.</summary>
    [Fact]
    public void MissingValueOrKey_NotFound()
    {
        Reg.CreateKey(Hkcu, V64, K("m"));

        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => Reg.DeleteValue(Hkcu, V64, K("m"), "nope")).Kind);
        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => Reg.DeleteValue(Hkcu, V64, K("m"), string.Empty)).Kind);
        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => Reg.SetValue(Hkcu, V64, K(@"m\missing"), "v", RegistryValue.DWord(1))).Kind);
        Assert.Equal(IoErrorKind.NotFound, Assert.Throws<SystemIoException>(() => Reg.DeleteKeyTree(Hkcu, V64, K("missing"))).Kind);
        Assert.False(Reg.KeyExists(Hkcu, V64, K(@"m\missing")));
    }
}
