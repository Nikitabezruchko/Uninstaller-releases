using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Scanning;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-030 FR-5: paths mentioned by a registry value (S-19 — REG_SZ is never expanded).</summary>
public sealed class RegistryValuePathReaderTests
{
    private readonly RegistryValuePathReader _reader;

    public RegistryValuePathReaderTests()
    {
        var system = FakeSystem.CreateDefault("alice");
        _reader = new RegistryValuePathReader(new PathNormalizer(system.Environment, system.FileSystem));
    }

    private string[] Read(RegistryValue? value) => [.. _reader.Read(value).Select(p => p.Value)];

    [Fact]
    public void ExpandString_ExpandedOnce()
    {
        Assert.Equal([@"C:\Program Files\Zorbix\z.exe"], Read(RegistryValue.ExpandString(@"%ProgramFiles%\Zorbix\z.exe")));
    }

    [Fact]
    public void S19_PlainStringWithAVariable_Skipped()
    {
        Assert.Empty(Read(RegistryValue.String(@"%ProgramFiles%\Zorbix")));
    }

    [Fact]
    public void MultiString_EveryLine()
    {
        Assert.Equal(
            [@"C:\Zorbix\a", @"D:\Data\b"],
            Read(RegistryValue.MultiString(@"C:\Zorbix\a", "", @"D:\Data\b")));
    }

    [Fact]
    public void QuotedCommandLine_OnlyTheQuotedPath()
    {
        Assert.Equal([@"C:\Program Files\Zorbix\z.exe"], Read(RegistryValue.String("\"C:\\Program Files\\Zorbix\\z.exe\" --flag C:\\Other\\x.exe")));
    }

    [Fact]
    public void IconIndexAndUnquotedArguments_PathWithoutIndexAndExePrefix()
    {
        Assert.Equal([@"C:\Zorbix\z.exe"], Read(RegistryValue.String(@"C:\Zorbix\z.exe,0")));
        Assert.Contains(@"C:\Program Files\Zorbix\z.exe", Read(RegistryValue.String(@"C:\Program Files\Zorbix\z.exe /uninstall")));
    }

    [Fact]
    public void BinaryDWordRelativeAndNull_Nothing()
    {
        Assert.Empty(Read(RegistryValue.Binary(0x43, 0x3A)));
        Assert.Empty(Read(RegistryValue.DWord(1)));
        Assert.Empty(Read(RegistryValue.String("Zorbix")));
        Assert.Empty(Read(null));
    }
}
