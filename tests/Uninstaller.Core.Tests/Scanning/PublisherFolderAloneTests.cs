using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>P-93 item 1: the publisher's folder / key with nothing named after the program inside is shown, not ticked, and only
/// when nobody else can be its owner. Fakes only (S-17).</summary>
public sealed class PublisherFolderAloneTests
{
    private const string Roaming = @"C:\Users\alice\AppData\Roaming\Leppsoft";
    private const string Machine = @"HKLM\SOFTWARE\Leppsoft";
    private const string Id = "soundpad";

    [Fact]
    public async Task UnreadablePublisherFolder_RegistryScanIsPartialAndDoesNotProposeTheKey()
    {
        using var world = new ScanWorld();
        const string key = @"SOFTWARE\Leppsoft";
        world.Anchors.Add(Id, "Soundpad", publisher: "Leppsoft");
        world.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, key + @"\UniteFx");
        var request = await world.RequestAsync(await world.CaptureAsync(Id));
        world.Anchors.Files.AddDirectory(Roaming).DenyAccess(Roaming);

        var result = await world.Scanner(world.RegistryProvider).ScanAsync(request, null, CancellationToken.None);

        Assert.Equal(ScanStatus.Incomplete, result.Status);
        Assert.Equal([FindingGroup.Registry], result.UncheckedGroups);
        Assert.Null(ScanWorld.At(result, Machine));
        Assert.Contains(world.RegistryLog.Entries, e => e.Message.Contains(Roaming, StringComparison.Ordinal)
            && e.Exception is SystemIoException { Kind: IoErrorKind.AccessDenied });
    }

    private static async Task<ScanResult> ScanAsync(ScanWorld w, Action? extra = null)
    {
        w.Anchors.System.FileSystem.AddFile(Roaming + @"\soundlist.spl", [1, 2]);
        w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Leppsoft\UniteFx");
        w.Anchors.Add(Id, "Soundpad", @"D:\Games\Soundpad", publisher: "Leppsoft");
        extra?.Invoke();
        return await w.LeftoversAsync(await w.CaptureAsync(Id));
    }

    [Fact]
    public async Task FolderAndKey_AreOfferedLow_WithTheirContents()
    {
        using var w = new ScanWorld();

        var result = await ScanAsync(w);

        foreach (var target in new[] { Roaming, Machine })
        {
            var finding = ScanWorld.At(result, target);
            Assert.NotNull(finding);
            Assert.Null(finding.SkipReason);
            Assert.Equal(Confidence.Low, finding.Confidence);
            Assert.False(finding.IsSelectedByDefault);
            Assert.Equal(ContentMode.ElementWise, finding.Contents!.Mode);
            Assert.NotEmpty(finding.Contents.Included);
        }
    }

    [Theory]
    [InlineData("samePublisher")]
    [InlineData("relatedPublisher")]
    [InlineData("neighbourNamedInside")]
    [InlineData("rootInside")]
    public async Task AnotherProgramMayOwnIt_NotOffered(string neighbour)
    {
        using var w = new ScanWorld();

        var result = await ScanAsync(w, () =>
        {
            switch (neighbour)
            {
                case "samePublisher":
                    w.Anchors.Add("other", "Resanance", publisher: "Leppsoft");
                    break;
                case "relatedPublisher":
                    w.Anchors.Add("other", "Leppsoft UniteFx Driver", publisher: "Other");
                    break;
                case "neighbourNamedInside":
                    w.Anchors.System.FileSystem.AddFile(Roaming + @"\Resanance\a.dat", [1]);
                    w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Leppsoft\Resanance");
                    w.Anchors.Add("other", "Resanance");
                    break;
                default:
                    w.Anchors.System.FileSystem.AddFile(Roaming + @"\tool\tool.exe", [1]);
                    w.Anchors.Add("other", "Something", Roaming + @"\tool");
                    break;
            }
        });

        foreach (var target in new[] { Roaming, Machine })
        {
            Assert.DoesNotContain(ScanWorld.All(result), f => f.SkipReason is null && ScanWorld.Text(f.Target).Equals(target, StringComparison.OrdinalIgnoreCase));
        }
    }

    // S-10: a child refused as shared must not come back inside the publisher's folder / key.
    [Fact]
    public async Task ChildRefusedAsShared_ThePublisherFolderAndKeyAreNotOffered()
    {
        using var w = new ScanWorld();
        w.Anchors.System.FileSystem.AddFile(Roaming + @"\Logi\data.dat", [1]);
        w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Leppsoft\Logi");
        w.Anchors.Add(Id, "Logi Options", @"D:\Games\LogiOptions", publisher: "Leppsoft");
        w.Anchors.Add("other", "Logitech G HUB", publisher: "Other");

        var result = await w.LeftoversAsync(await w.CaptureAsync(Id));

        Assert.Null(ScanWorld.At(result, Roaming));
        Assert.Null(ScanWorld.At(result, Machine));
    }

    [Fact]
    public async Task ProgramFiles_PublisherFolderIsStillNotOffered()
    {
        using var w = new ScanWorld();
        const string folder = @"C:\Program Files\Leppsoft";

        var result = await ScanAsync(w, () => w.Anchors.System.FileSystem.AddFile(folder + @"\keep.dat", [1]));

        Assert.Null(ScanWorld.At(result, folder));
    }

    [Fact]
    public async Task UnreadableFolder_IsNotOffered()
    {
        using var w = new ScanWorld();

        var result = await ScanAsync(w, () => w.Anchors.System.FileSystem.DenyAccess(Roaming));

        Assert.Null(ScanWorld.At(result, Roaming));
    }

    // S1-2: a neighbour with no publisher is told by the folder it lives in; so is any neighbour installed inside.
    [Theory]
    [InlineData(@"C:\Program Files\Leppsoft\Resanance")]
    [InlineData(@"C:\Users\alice\AppData\Local\Leppsoft\tool")]
    public async Task NeighbourInAFolderOfThePublisher_NeitherFolderNorKey(string location)
    {
        using var w = new ScanWorld();

        var result = await ScanAsync(w, () =>
        {
            w.Anchors.System.FileSystem.AddFile(location + @"\r.exe", [1]);
            w.Anchors.Add("other", "Resanance", location);
        });

        Assert.Null(ScanWorld.At(result, Roaming));
        Assert.Null(ScanWorld.At(result, Machine));
    }

    // A neighbour seen in ONE place of the publisher keeps all of them, wherever it is installed.
    [Theory]
    [InlineData("folder")]
    [InlineData("key")]
    public async Task NeighbourNamedInOnePlaceOnly_NoPlaceOfThePublisherIsOffered(string where)
    {
        using var w = new ScanWorld();
        const string local = @"C:\Users\alice\AppData\Local\Leppsoft";

        var result = await ScanAsync(w, () =>
        {
            w.Anchors.System.FileSystem.AddFile(local + @"\cache.bin", [1]);
            if (where == "folder")
            {
                w.Anchors.System.FileSystem.AddFile(Roaming + @"\Resanance\a.dat", [1]);
            }
            else
            {
                w.Anchors.System.Registry.AddKey(RegistryHive.CurrentUser, RegistryView.Registry64, @"Software\Leppsoft\Resanance");
            }

            w.Anchors.Add("other", "Resanance", @"D:\Games\Resanance");
        });

        foreach (var place in new[] { Roaming, local, Machine, @"HKCU\Software\Leppsoft" })
        {
            Assert.Null(ScanWorld.At(result, place));
        }
    }

    // S1-2 / S-05: another removal target keeps its data in its own findings.
    [Fact]
    public async Task DataOfAnotherTargetInside_NeitherFolderNorKey()
    {
        using var w = new ScanWorld();
        w.Anchors.System.FileSystem.AddFile(Roaming + @"\Resanance\a.dat", [1]);
        w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Leppsoft\Resanance");
        w.Anchors.System.Registry.AddKey(RegistryHive.LocalMachine, RegistryView.Registry64, @"SOFTWARE\Leppsoft\UniteFx");
        w.Anchors.System.FileSystem.AddFile(Roaming + @"\soundlist.spl", [1]);
        w.Anchors.Add(Id, "Soundpad", @"D:\Games\Soundpad", publisher: "Leppsoft");
        w.Anchors.Add("other", "Resanance", @"D:\Games\Resanance", publisher: "Other");

        var result = await w.LeftoversAsync(await w.CaptureAsync(Id, "other"));

        Assert.Null(ScanWorld.At(result, Roaming));
        Assert.Null(ScanWorld.At(result, Machine));
    }

    // S1-1 / S-10: the program's own shared folder inside the publisher's one; a portable neighbour lives there.
    [Fact]
    public async Task SharedRootOfTheTargetInside_NeitherFolderNorKey_TheNeighbourIsNeverIncluded()
    {
        using var w = new ScanWorld();
        const string publisher = @"C:\Users\alice\AppData\Local\Leppsoft";
        const string neighbour = publisher + @"\Stuff\PortableTool";

        var result = await ScanAsync(w, () =>
        {
            w.Anchors.System.FileSystem.AddFile(publisher + @"\Stuff\Soundpad\Soundpad.exe", [1]).AddFile(neighbour + @"\tool.dat", [1]);
            w.Anchors.Add(Id, "Soundpad", publisher + @"\Stuff", publisher + @"\Stuff\Soundpad\Soundpad.exe", publisher: "Leppsoft");
        });

        Assert.Null(ScanWorld.At(result, publisher));
        Assert.Null(ScanWorld.At(result, Machine));
        Assert.DoesNotContain(ScanWorld.All(result).SelectMany(f => f.Contents?.Included.IsDefault == false ? f.Contents.Included : []),
            t => ScanWorld.Text(t).StartsWith(neighbour, StringComparison.OrdinalIgnoreCase));
    }
}
