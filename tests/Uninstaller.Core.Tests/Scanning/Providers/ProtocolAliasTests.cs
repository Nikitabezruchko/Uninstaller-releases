using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>BUG-036-05: a URL scheme without a command of its own which only names its versioned ProgID in CurVer (S-17: fakes).</summary>
public sealed class ProtocolAliasTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryHive Lm = RegistryHive.LocalMachine;
    private const RegistryView V64 = RegistryView.Registry64;
    private const string Root = @"C:\Program Files\Viewer";
    private const string Exe = Root + @"\viewer.exe";
    private const string Classes = @"Software\Classes";
    private const string Versioned = "viewer.Url.Viewer.4";

    [Theory]
    [InlineData("own", true)]
    [InlineData("no-url-protocol", false)]
    [InlineData("no-curver", false)]
    [InlineData("missing-target", false)]
    [InlineData("foreign-target", false)]
    [InlineData("extra-subkey", false)]
    [InlineData("extra-value", false)]
    [InlineData("other-scope", false)]
    public async Task Alias_IsOfferedOnlyBesideItsOwnVersionedProgId(string variant, bool offered)
    {
        using var world = new ScanWorld();
        world.Anchors.Files.AddFile(Exe).AddFile(@"C:\Other\other.exe");
        world.Anchors.Add("v", "Viewer", Root, icon: Exe);
        var registry = world.Anchors.System.Registry;
        var command = variant == "foreign-target" ? "\"C:\\Other\\other.exe\" \"%1\"" : $"\"{Exe}\" -u \"%1\"";
        registry.AddValue(Cu, V64, $@"{Classes}\{Versioned}\shell\open\command", string.Empty, RegistryValue.String(command));
        registry.AddValue(Cu, V64, $@"{Classes}\viewer", string.Empty, RegistryValue.String("URL:viewer"));
        if (variant != "no-url-protocol")
        {
            registry.AddValue(Cu, V64, $@"{Classes}\viewer", "URL Protocol", RegistryValue.String(string.Empty));
        }

        if (variant != "no-curver")
        {
            registry.AddValue(Cu, V64, $@"{Classes}\viewer\CurVer", string.Empty,
                RegistryValue.String(variant == "missing-target" ? "viewer.Url.Viewer.3" : Versioned));
        }

        switch (variant)
        {
            case "extra-subkey":
                registry.AddKey(Cu, V64, $@"{Classes}\viewer\shellex");
                break;
            case "extra-value":
                registry.AddValue(Cu, V64, $@"{Classes}\viewer", "Custom", RegistryValue.String("x"));
                break;
            case "other-scope":
                registry.AddKey(Lm, V64, @"SOFTWARE\Classes\viewer");
                break;
        }

        var provider = new AssociationLeftoverProvider(registry, world.Anchors.System.FileSystem, world.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());
        var result = await world.ScanAsync(await world.CaptureAsync("v"), provider);

        var keys = ScanWorld.All(result).Where(f => f.Group == FindingGroup.Associations)
            .Select(f => ((RegistryKeyTarget)f.Target).Key.PhysicalSubKey).ToList();
        Assert.Equal(offered, keys.Contains($@"{Classes}\viewer", StringComparer.OrdinalIgnoreCase));
    }

    [Theory] // R13-2: the NAME of the scheme is checked too, whatever it points at
    [InlineData("other")]
    [InlineData("Quillon")] // another installed program
    public async Task Alias_WithAForeignName_IsNotOffered(string scheme)
    {
        using var world = new ScanWorld();
        world.Anchors.Files.AddFile(Exe);
        world.Anchors.Add("v", "Viewer", Root, icon: Exe);
        world.Anchors.Add("q", "Quillon", @"C:\Program Files\Quillon");
        var registry = world.Anchors.System.Registry;
        registry.AddValue(Cu, V64, $@"{Classes}\{Versioned}\shell\open\command", string.Empty, RegistryValue.String($"\"{Exe}\" \"%1\""));
        registry.AddValue(Cu, V64, $@"{Classes}\{scheme}", "URL Protocol", RegistryValue.String(string.Empty));
        registry.AddValue(Cu, V64, $@"{Classes}\{scheme}\CurVer", string.Empty, RegistryValue.String(Versioned));

        var provider = new AssociationLeftoverProvider(registry, world.Anchors.System.FileSystem, world.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());
        var result = await world.ScanAsync(await world.CaptureAsync("v"), provider);

        Assert.DoesNotContain(ScanWorld.All(result), f => f.Target is RegistryKeyTarget key
            && key.Key.PhysicalSubKey.Equals($@"{Classes}\{scheme}", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ScanWorld.All(result), f => f.Group == FindingGroup.Associations); // the ProgID itself is found
    }
}
