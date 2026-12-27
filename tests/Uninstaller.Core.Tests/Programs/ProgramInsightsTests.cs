using System.Text;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs;

public sealed class ProgramInsightsTests
{
    private const string Key = @"Software\Microsoft\Windows\CurrentVersion\Explorer\UserAssist\{CEBFF5CD-ACE2-4F4F-9178-9926F41749EA}\Count";
    private static readonly DateTimeOffset Opened = new(2026, 5, 1, 12, 0, 0, TimeSpan.Zero);

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");
    private readonly IFileSignatureReader _signatures = Substitute.For<IFileSignatureReader>();

    private ProgramInsight Read(ProgramData data) => new ProgramInsights(_system.Registry, _system.FileSystem, _system.Environment,
        new PathNormalizer(_system.Environment, _system.FileSystem), _signatures, new ListLogger<ProgramInsights>()).Read(data);

    private void Started(string rot13Name, DateTimeOffset when)
    {
        var bytes = new byte[72];
        BitConverter.GetBytes(when.UtcDateTime.ToFileTimeUtc()).CopyTo(bytes, 60);
        _system.Registry.AddValueBytes(RegistryHive.CurrentUser, RegistryView.Registry64, Key, rot13Name, 3, bytes);
    }

    [Fact]
    public void OwnExecutable_SignerAndLastStartAreRead_KnownFolderGuidExpanded()
    {
        var folder = $@"{_system.Environment.GetKnownFolder(KnownFolder.ProgramFiles)}\Zorbix";
        _system.FileSystem.AddFile($@"{folder}\zorbix.exe").AddFile($@"{folder}\unins000.exe");
        _signatures.SignerOf($@"{folder}\zorbix.exe").Returns("Zorbix Ltd");
        // ROT13 of "{6D809377-...}\Zorbix\zorbix.exe"
        Started(@"{6Q809377-6NS0-444O-8957-N3773S02200R}\Mbeovk\mbeovk.rkr", Opened);

        var insight = Read(new ProgramData { InstallLocation = new RegText(folder, false) });

        Assert.Equal(new ProgramInsight(true, "Zorbix Ltd", Opened), insight);
    }

    [Fact]
    public void SharedFolder_IsNotDatedByItsNeighbours()
    {
        var shared = _system.Environment.GetKnownFolder(KnownFolder.ProgramFiles)!;
        Started(@"{6Q809377-6NS0-444O-8957-N3773S02200R}\Mbeovk\mbeovk.rkr", Opened);

        Assert.Equal(new ProgramInsight(false, null, null), Read(new ProgramData { InstallLocation = new RegText(shared, false) }));
    }

    [Fact]
    public void SteamGame_LastPlayedComesFromItsManifest()
    {
        const string library = @"C:\SteamLib\steamapps";
        _system.FileSystem.AddDirectory($@"{library}\common\Zorbix")
            .AddFile($@"{library}\appmanifest_42.acf", Encoding.UTF8.GetBytes($"\"AppState\"\n{{\n\t\"LastPlayed\"\t\t\"{Opened.ToUnixTimeSeconds()}\"\n}}"));

        var insight = Read(new ProgramData { KeyName = "Steam App 42", InstallLocation = new RegText($@"{library}\common\Zorbix", false) });

        Assert.Equal(Opened, insight.LastUsedUtc);
    }
}
