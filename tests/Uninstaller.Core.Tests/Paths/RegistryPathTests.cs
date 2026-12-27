using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Testing.Fakes;
using Uninstaller.Testing.Paths;

namespace Uninstaller.Core.Tests.Paths;

/// <summary>F-007 FR-15 – FR-19: registry key paths, canonical form = physical key (ADR-010 p.2).</summary>
public sealed class RegistryPathTests
{
    private readonly PathNormalizer _normalizer = new(new FakeSystemEnvironment(), new FakeFileSystem());

    private RegistryPath Key(string path, RegistryView view, PathInputKind kind = PathInputKind.Text)
    {
        var result = _normalizer.NormalizeRegistryKey(path, view, kind);
        Assert.True(result.IsSuccess, $"'{path}' was rejected: {result.Reason}");
        return result.Value;
    }

    /// <summary>AC-22.</summary>
    [Fact]
    public void HiveAliasesCaseAndTrailingSeparator_AreCanonical()
    {
        var a = Key(@"HKEY_LOCAL_MACHINE\Software\Discord\", RegistryView.Registry64);
        var b = Key(@"hklm\SOFTWARE\discord", RegistryView.Registry64);

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, Key(@"HKLM\SOFTWARE\Discord", RegistryView.Registry32));
        Assert.Equal(RegistryHive.LocalMachine, a.Hive);
    }

    /// <summary>AC-25: '/' is part of a key name.</summary>
    [Fact]
    public void Slash_IsPartOfName()
    {
        var key = Key(@"HKCU\Software\AC/DC Player", RegistryView.Registry64);

        Assert.Equal("AC/DC Player", key.Name);
        Assert.Equal(Key(@"HKCU\Software", RegistryView.Registry64), key.Parent);
    }

    /// <summary>AC-26, FR-19: both spellings of a 32-bit key are one key, ancestry included.</summary>
    [Fact]
    public void Wow64Spellings_AreOneKey()
    {
        var view32 = Key(@"HKLM\SOFTWARE\Valve", RegistryView.Registry32);
        var view64 = Key(@"HKLM\SOFTWARE\WOW6432Node\Valve", RegistryView.Registry64);

        Assert.Equal(view32, view64);
        Assert.True(Key(@"HKLM\SOFTWARE\WOW6432Node", RegistryView.Registry64).IsAncestorOf(Key(@"HKLM\SOFTWARE\Valve\Steam", RegistryView.Registry32)));
        Assert.True(Key(@"HKLM\SOFTWARE\Valve\Steam", RegistryView.Registry32).IsDescendantOf(view64));
        Assert.Equal(@"SOFTWARE\WOW6432Node\Valve", view32.PhysicalSubKey);
        Assert.Equal(@"HKLM\SOFTWARE\Valve [32]", view32.ToString());
    }

    /// <summary>AC-30: an enumerated name keeps its trailing space (a different key).</summary>
    [Fact]
    public void Literal_TrailingSpace_IsSignificant()
    {
        var literal = _normalizer.NormalizeRegistryKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Vendor ", PathInputKind.Literal);

        Assert.True(literal.IsSuccess);
        Assert.Equal("Vendor ", literal.Value.Name);
        Assert.NotEqual(Key(@"HKLM\SOFTWARE\Vendor", RegistryView.Registry64), literal.Value);
    }

    [Fact]
    public void HiveRoot_IsAccepted_AndHasNoParent()
    {
        var root = Key("HKCU", RegistryView.Registry64);

        Assert.True(root.IsHiveRoot);
        Assert.Null(root.Parent);
        Assert.Equal("HKCU", root.Name);
        Assert.True(root.IsAncestorOf(Key(@"HKCU\Software", RegistryView.Registry64)));
        Assert.False(root.IsAncestorOf(Key(@"HKLM\SOFTWARE", RegistryView.Registry64)));
    }

    [Fact]
    public void Ancestry_IsOnSegmentBoundary()
    {
        Assert.False(Key(@"HKCU\Software\Steam", RegistryView.Registry64).IsAncestorOf(Key(@"HKCU\Software\SteamLibrary\x", RegistryView.Registry64)));
        Assert.True(TestPaths.Key(@"HKCU\Software\Steam").IsAncestorOf(TestPaths.Key(@"HKCU\SOFTWARE\steam\x")));
    }
}
