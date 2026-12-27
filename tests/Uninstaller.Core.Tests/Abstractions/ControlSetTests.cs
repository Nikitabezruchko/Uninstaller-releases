using Uninstaller.Core.Abstractions;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Abstractions;

/// <summary>P-86: "SYSTEM\CurrentControlSet" is a link, and links are never followed (ADR-009).</summary>
public sealed class ControlSetTests
{
    private const RegistryHive Hklm = RegistryHive.LocalMachine;
    private const RegistryView R64 = RegistryView.Registry64;

    [Fact]
    public void Path_IsBelowTheSetInUse_AndCanBeRead_UnlikeTheLink()
    {
        var registry = new FakeRegistry().AddControlSet(3).AddKey(Hklm, R64, @"SYSTEM\ControlSet003\Services\X");

        Assert.Equal(@"SYSTEM\ControlSet003\Services\X", ControlSet.Path(registry, @"Services\X"));
        Assert.True(registry.KeyExists(Hklm, R64, ControlSet.Path(registry, @"Services\X")));
        Assert.Equal(IoErrorKind.LinkInPath, Assert.Throws<SystemIoException>(() => registry.KeyExists(Hklm, R64, @"SYSTEM\CurrentControlSet\Services\X")).Kind);
    }

    public static TheoryData<string, FakeRegistry> NotKnown => new()
    {
        { "no number", new FakeRegistry().AddLink(Hklm, R64, @"SYSTEM\CurrentControlSet", @"\REGISTRY\MACHINE\SYSTEM\ControlSet001") },
        { "no link", new FakeRegistry().AddValue(Hklm, R64, @"SYSTEM\Select", "Current", RegistryValue.DWord(1)) },
        { "the number is zero", new FakeRegistry().AddControlSet(0) },
        { "the link names another set", new FakeRegistry().AddControlSet(1).AddValue(Hklm, R64, @"SYSTEM\Select", "Current", RegistryValue.DWord(2)) },
    };

    [Theory]
    [MemberData(nameof(NotKnown))]
    public void Path_SetInUseIsNotCertain_IsAnError(string why, FakeRegistry registry)
    {
        Assert.NotEmpty(why);
        Assert.Throws<SystemIoException>(() => ControlSet.Path(registry, "Services"));
    }

    /// <summary>
    /// A path through the link works in a fake registry and never on a real Windows, so the mistake is silent: firewall rules and services
    /// were never removed. The queue of delayed renames (F-053) keeps it on purpose until it is checked with a real reboot (P-83).
    /// </summary>
    [Fact]
    public void NobodyElseReadsThroughTheLink()
    {
        var named = Directory.EnumerateFiles(RepositoryLayout.Combine("src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains(@"\obj\", StringComparison.Ordinal) && !p.Contains(@"\bin\", StringComparison.Ordinal))
            .Where(p => File.ReadLines(p).Any(l => l.Contains("CurrentControlSet", StringComparison.OrdinalIgnoreCase)))
            .Select(Path.GetFileName).Order(StringComparer.Ordinal);

        Assert.Equal(["ControlSet.cs", "PendingRenameQueue.cs"], named);
    }
}
