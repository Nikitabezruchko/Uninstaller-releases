using System.Text.Json;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Quarantine;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Quarantine.QuarantineWorld;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-038 FR-1–FR-6: supported volumes, the root of each volume, creating and opening it (S-03, S-12, S-13, S-19).</summary>
public sealed class QuarantineRootTests
{
    private const string Marker = QuarantineLayout.MarkerFileName;

    [Fact]
    public void FirstItemOnC_RootCreatedProtectedHiddenSystem_Marker_HeaderFirst_AC1()
    {
        var world = new QuarantineWorld();
        var session = world.CreateStore().OpenSession(Info());

        var result = session.Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.NotNull(result.Item);
        var security = world.Fs.GetSecurity(CRoot)!;
        Assert.True(security.InheritanceDisabled);
        Assert.Equal("Administrators", security.Owner);
        Assert.Equal(
            [new FakeAccessRule("SYSTEM", FakeAccessRights.FullControl), new FakeAccessRule("Administrators", FakeAccessRights.FullControl)],
            security.Rules);
        var attributes = world.Fs.GetEntry(CRoot)!.Attributes;
        Assert.True(attributes.HasFlag(FileAttributes.Hidden) && attributes.HasFlag(FileAttributes.System));
        Assert.True(world.Fs.Exists($@"{CRoot}\{Marker}"));
        Assert.Equal(MutationKind.CreateNewProtectedDirectory, world.Mutations.All[0].Kind);

        var manifest = $@"{CRoot}\{session.OperationId:D}\manifest.jsonl";
        Assert.Equal(manifest, result.Item.ManifestPath);
        using var header = JsonDocument.Parse(world.Lines(manifest)[0]);
        var root = header.RootElement;
        Assert.Equal("Header", root.GetProperty("t").GetString());
        Assert.Equal(1, root.GetProperty("v").GetInt32());
        Assert.Equal(session.OperationId.ToString("D"), root.GetProperty("op").GetString());
        Assert.Equal("2026-01-15T12:00:00.000Z", root.GetProperty("ts").GetString());
        Assert.Equal("Vendor App", root.GetProperty("program").GetProperty("name").GetString());
        Assert.Equal("Quarantine", root.GetProperty("mode").GetString());
        Assert.False(root.GetProperty("additional").GetBoolean());
    }

    [Fact]
    public void SettingsFolderOnC_DefaultRootOnD_SameOperation_NoDefaultOnC_AC3()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(@"C:\Data\Q");
        world.SetQuarantine(@"C:\Data\Q", CRoot);
        var session = world.CreateStore().OpenSession(Info());

        var onC = session.Plan(File(@"C:\Users\u\AppData\Local\Vendor\a.txt")).Item!;
        var onD = session.Plan(File(@"D:\Games\Vendor\b.txt")).Item!;

        Assert.Equal($@"C:\Data\Q\{session.OperationId:D}\manifest.jsonl", onC.ManifestPath);
        Assert.Equal($@"{DRoot}\{session.OperationId:D}\manifest.jsonl", onD.ManifestPath);
        Assert.False(world.Fs.Exists(CRoot));
        Assert.True(world.Fs.Exists($@"C:\Data\Q\{Marker}"));
        Assert.Equal(onC.OperationId, onD.OperationId);
    }

    public static TheoryData<string> UnsupportedPaths => [@"E:\Vendor\a.txt", @"F:\Vendor\a.txt", @"Z:\Vendor\a.txt", @"\\srv\share\Vendor\a.txt", @"G:\a.txt", @"H:\a.txt", @"Q:\a.txt"];

    [Theory]
    [MemberData(nameof(UnsupportedPaths))]
    public void UnsupportedVolume_Refused_NothingWritten_AC4(string path)
    {
        var world = new QuarantineWorld();
        world.System.Environment
            .AddVolume(@"E:\", VolumeKind.Removable, "NTFS")
            .AddVolume(@"F:\", VolumeKind.Fixed, "FAT32")
            .AddVolume(@"Z:\", VolumeKind.Network, "NTFS")
            .AddVolume(@"\\srv\share\", VolumeKind.Network, "NTFS")
            .AddVolume(@"G:\", VolumeKind.Fixed, "NTFS", isReadOnly: true)
            .AddVolume(@"H:\", VolumeKind.Fixed, "NTFS")
            .AddDriveAlias(@"H:\", @"C:\Windows");
        var session = world.CreateStore().OpenSession(Info());

        var result = session.Plan(File(path));

        Assert.Null(result.Item);
        Assert.Equal(QuarantineFailureKind.VolumeNotSupported, result.Failure!.Kind);
        Assert.True(world.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(@"C:\Windows\Q")]
    [InlineData(@"C:\Windows")]
    [InlineData(@"C:\Users\u")]
    [InlineData(@"C:\ProgramData\Uninstaller")]
    [InlineData(@"C:\ProgramData\Microsoft")]
    [InlineData(@"C:\")]
    public void SettingsFolderProtected_DefaultUsed_NothingChangedThere_S03Logged_AC5_AC33(string folder)
    {
        var world = new QuarantineWorld();
        world.SetQuarantine(folder);
        var session = world.CreateStore().OpenSession(Info());

        var result = session.Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.StartsWith(CRoot + @"\", result.Item!.ManifestPath, StringComparison.Ordinal);
        Assert.All(world.Mutations.All, m => Assert.StartsWith(CRoot, m.Target, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains(folder, StringComparison.Ordinal) && w.Message.Contains("S-03", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(@"C:\Docs")]
    [InlineData(@"C:\Program Files\Steam")]
    public void SettingsFolderWithForeignData_NoMarker_DefaultUsed_NotChanged_AC6_AC34(string folder)
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(folder + @"\user.dat", "data");
        world.SetQuarantine(folder);
        var session = world.CreateStore().OpenSession(Info());

        var result = session.Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.StartsWith(CRoot + @"\", result.Item!.ManifestPath, StringComparison.Ordinal);
        Assert.Empty(world.MutationsUnder(folder));
        Assert.Null(world.Fs.GetSecurity(folder));
        Assert.False(world.Fs.Exists($@"{folder}\{Marker}"));
        Assert.NotEmpty(world.Log.Warnings);
    }

    /// <summary>FR-2: the folder of the settings is used only when it is plainly a folder that may be taken; it is never "repaired".</summary>
    [Theory]
    [InlineData("file")]
    [InlineData("link")]
    [InlineData("unreadable")]
    public void SettingsFolderIsNotAPlainFolder_DefaultUsed_NothingChangedThere(string kind)
    {
        const string folder = @"C:\Data\Q";
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(@"C:\Data");
        _ = kind switch
        {
            "file" => world.Fs.AddFile(folder, "user"),
            "link" => world.Fs.AddDirectory(@"D:\Elsewhere").AddJunction(folder, @"D:\Elsewhere"),
            _ => world.Fs.AddDirectory(folder).DenyAccess(folder),
        };
        world.SetQuarantine(folder);

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.StartsWith(CRoot + @"\", result.Item!.ManifestPath, StringComparison.Ordinal);
        Assert.All(world.Mutations.All, m => Assert.StartsWith(CRoot, m.Target, StringComparison.OrdinalIgnoreCase));
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains(folder, StringComparison.Ordinal));
    }

    [Fact]
    public void SettingsFolderInAMissingFolder_BothAreCreated_OnlyTheRootIsProtected()
    {
        var world = new QuarantineWorld();
        world.SetQuarantine(@"C:\Data\Q");

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.StartsWith(@"C:\Data\Q\", result.Item!.ManifestPath, StringComparison.Ordinal);
        Assert.Equal((MutationKind.CreateDirectory, @"C:\Data"), (world.Mutations.All[0].Kind, world.Mutations.All[0].Target));
        Assert.True(world.Fs.GetSecurity(@"C:\Data\Q")!.InheritanceDisabled);
        Assert.Null(world.Fs.GetSecurity(@"C:\Data"));
    }

    [Fact]
    public async Task SettingsNotLoaded_DefaultRootUsed_AndListed()
    {
        var world = new QuarantineWorld();
        world.Settings.Current.Returns(_ => throw new InvalidOperationException("The settings are not loaded."));
        var store = world.CreateStore();

        var result = store.OpenSession(Info()).Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.StartsWith(CRoot + @"\", result.Item!.ManifestPath, StringComparison.Ordinal);
        Assert.Single(await store.EnumerateAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task RootIsJunctionToWindows_Unavailable_WindowsUntouched_NotReadWhenListing_AC7()
    {
        var world = new QuarantineWorld();
        world.Fs.AddJunction(DRoot, @"C:\Windows");
        var op = world.NewOperationId();
        world.AddRecord(@"C:\Windows", op, [world.Header(op), world.Planned(1, @"C:\x.txt")]);
        var recording = new RecordingFileSystem(world.Fs);
        var store = world.CreateStore(recording);

        var result = store.OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));
        var records = await store.EnumerateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.Equal(DRoot, result.Failure.Path);
        Assert.True(world.Mutations.All.All(m => m.Failure is not null || !m.Target.StartsWith(@"C:\Windows", StringComparison.OrdinalIgnoreCase)));
        Assert.Empty(world.MutationsUnder(DRoot));
        Assert.Empty(records);
        Assert.False(recording.Touched(@"C:\Windows"));
        Assert.False(recording.Touched(DRoot + @"\"));
    }

    [Fact]
    public void RootIsFile_Unavailable_FileUntouched_AC8()
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(DRoot, "keep");

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.True(world.Mutations.IsEmpty);
        Assert.Equal("keep", System.Text.Encoding.UTF8.GetString(world.Fs.ReadAllBytes(DRoot)));
    }

    [Fact]
    public async Task WeakAcl_TwoRecords_AclFixed_BothUntrusted_AlsoAfterRestart_NewOneNot_Journal_AC9_AC32()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot).AddFile($@"{DRoot}\{Marker}");
        var first = world.NewOperationId();
        var second = world.NewOperationId();
        world.AddRecord(DRoot, first, [world.Header(first), world.Planned(1, @"D:\a.txt"), world.Outcome(1, QuarantineOutcome.Moved)]);
        world.AddRecord(DRoot, second, [world.Header(second), world.Planned(1, @"D:\b.txt"), world.Outcome(1, QuarantineOutcome.Moved)]);
        world.Fs.AddFile($@"{DRoot}\{first:D}\files\1", "a");

        var session = world.CreateStore().OpenSession(Info());
        var result = session.Plan(File(@"D:\Games\c.txt"));
        var records = await world.CreateStore().EnumerateAsync(TestContext.Current.CancellationToken);

        Assert.NotNull(result.Item);
        Assert.True(world.Fs.GetSecurity(DRoot)!.InheritanceDisabled);
        Assert.True(records.Single(r => r.OperationId == first).Flags.HasFlag(QuarantineRecordFlags.Untrusted));
        Assert.True(records.Single(r => r.OperationId == second).Flags.HasFlag(QuarantineRecordFlags.Untrusted));
        Assert.False(records.Single(r => r.OperationId == session.OperationId).Flags.HasFlag(QuarantineRecordFlags.Untrusted));
        var secured = Assert.Single(world.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineRootSecured);
        Assert.Equal(DRoot, secured.Target!.Path);
        Assert.Equal("2", secured.Data["untrustedRecords"]);
        Assert.Contains(world.Log.Warnings, w => w.Message.Contains(DRoot, StringComparison.Ordinal) && w.Message.Contains('2', StringComparison.Ordinal));
    }

    [Fact]
    public void WeakAcl_JournalFails_Unavailable_AclNotChanged_O2()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot);
        world.Journal.Fail = true;

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.Equal(0, world.Fs.CallCount(FakeFileSystemOperation.CreateProtectedDirectory));
        Assert.Null(world.Fs.GetSecurity(DRoot));
    }

    /// <summary>FR-12: nothing may be added to a record of a newer version, so it cannot be marked untrusted — the folder stays as it is.</summary>
    [Fact]
    public void WeakAcl_RecordOfANewerVersion_Unavailable_NothingChanged()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(CRoot, FileAttributes.Hidden | FileAttributes.System);
        var op = world.NewOperationId();
        world.AddRecord(CRoot, op, [world.Header(op, version: 2)]);

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"C:\Users\u\AppData\Roaming\Vendor\a.txt"));

        Assert.Null(result.Item);
        Assert.True(world.Mutations.IsEmpty);
        Assert.Empty(world.Journal.Entries);
    }

    [Fact]
    public void MarkerRemoved_HiddenCleared_Restored_AC10()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot, FileAttributes.System).SetProtected(DRoot);

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.NotNull(result.Item);
        Assert.True(world.Fs.Exists($@"{DRoot}\{Marker}"));
        var attributes = world.Fs.GetEntry(DRoot)!.Attributes;
        Assert.True(attributes.HasFlag(FileAttributes.Hidden) && attributes.HasFlag(FileAttributes.System));
        Assert.Equal(0, world.Fs.CallCount(FakeFileSystemOperation.CreateProtectedDirectory));
    }

    [Fact]
    public void ForeignOwner_Unavailable_NothingChanged_ReasonLogged_AC29()
    {
        var world = new QuarantineWorld();
        var op = world.NewOperationId();
        var manifest = world.AddRecord(DRoot, op, [world.Header(op)]);
        world.Fs.SetOwner(DRoot, UserSid);

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(new QuarantineFailure(QuarantineFailureKind.QuarantineUnavailable, DRoot), result.Failure);
        Assert.True(world.Mutations.IsEmpty);
        Assert.False(world.Fs.Exists($@"{DRoot}\{Marker}"));
        Assert.Single(world.Lines(manifest));
        Assert.Contains(world.Log.Errors, e => e.Message.Contains("owner is not Administrators/SYSTEM", StringComparison.Ordinal));
    }

    [Fact]
    public void RootPlantedRightBeforeCreation_NotTakenOver_AC30()
    {
        var world = new QuarantineWorld();
        world.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.CreateNewProtectedDirectory && path == DRoot && !world.Fs.Exists(DRoot))
            {
                world.Fs.AddDirectory(DRoot).SetOwner(DRoot, UserSid);
            }
        };

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.Equal(
            [(MutationKind.CreateNewProtectedDirectory, (IoErrorKind?)IoErrorKind.AlreadyExists)],
            world.Mutations.All.Select(m => (m.Kind, m.Failure)));
        Assert.Null(world.Fs.GetSecurity(DRoot));
        Assert.False(world.Fs.Exists($@"{DRoot}\{Marker}"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WeakAcl_HardLinkOrJunctionInside_Unavailable_AclNotChanged_AC31(bool hardLink)
    {
        var world = new QuarantineWorld();
        var op = world.NewOperationId();
        world.AddRecord(DRoot, op, [world.Header(op), world.Planned(1, @"D:\Games\Vendor\save.dat")]);
        if (hardLink)
        {
            world.Fs.AddFile(@"D:\Games\Vendor\save.dat", "save").AddFile($@"{DRoot}\{op:D}\files\1", "save");
            world.Fs.ShareIdentity($@"{DRoot}\{op:D}\files\1", @"D:\Games\Vendor\save.dat");
        }
        else
        {
            world.Fs.AddJunction($@"{DRoot}\{op:D}\files\1", @"C:\Windows");
        }

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.Equal(0, world.Fs.CallCount(FakeFileSystemOperation.CreateProtectedDirectory));
        Assert.True(world.Mutations.IsEmpty);
        Assert.Null(world.Fs.GetSecurity(DRoot));
        Assert.Null(world.Fs.GetSecurity(@"C:\Windows"));
    }

    [Fact]
    public void UnavailableRoot_CachedForTheSession_RetriedByTheNextSession()
    {
        var world = new QuarantineWorld();
        world.Fs.AddFile(DRoot, "x");
        var store = world.CreateStore();
        var session = store.OpenSession(Info());

        session.Plan(File(@"D:\Games\a.txt"));
        session.Plan(File(@"D:\Games\b.txt"));
        var afterSession = world.Fs.CallCount(FakeFileSystemOperation.GetEntry);
        store.OpenSession(Info()).Plan(File(@"D:\Games\c.txt"));

        Assert.Equal(1, afterSession);
        Assert.Equal(2, world.Fs.CallCount(FakeFileSystemOperation.GetEntry));
    }

    [Fact]
    public void WeakAcl_RecordOwnedByAnotherUser_Unavailable_NothingChanged_S1_2()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot).AddFile($@"{DRoot}\{Marker}");
        var op = world.NewOperationId();
        var manifest = world.AddRecord(DRoot, op, [world.Header(op), world.Planned(1, @"C:\Windows\System32\x.dll")]);
        world.Fs.AddFile($@"{DRoot}\{op:D}\files\1", "dll").SetOwner(manifest, UserSid);

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.True(world.Mutations.IsEmpty);
        Assert.Null(world.Fs.GetSecurity(DRoot));
        Assert.Equal(2, world.Lines(manifest).Length);
        Assert.Contains(world.Log.Errors, e => e.Message.Contains("owned by another user", StringComparison.Ordinal));
    }

    [Fact]
    public async Task WeakAcl_EntryStaysWritableAfterFix_Unavailable_AlsoAfterRestart_NotReconciled_S1_2()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot).AddFile($@"{DRoot}\{Marker}");
        var op = world.NewOperationId();
        var manifest = world.AddRecord(DRoot, op, [world.Header(op), world.Planned(1, @"D:\Games\a.txt")]);
        world.Fs.GrantUsersWrite(manifest);

        var first = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\b.txt"));
        var restarted = world.CreateStore();
        var second = restarted.OpenSession(Info()).Plan(File(@"D:\Games\c.txt"));
        var report = await restarted.ReconcileAsync();

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, first.Failure!.Kind);
        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, second.Failure!.Kind);
        Assert.True(world.Fs.GetSecurity(DRoot)!.InheritanceDisabled);
        Assert.NotEmpty(world.Fs.ReadAllBytes($@"{DRoot}\{Marker}"));
        Assert.Equal(0, report.Checked);
        Assert.Contains(world.Log.Errors, e => e.Message.Contains("stays writable by non-administrators", StringComparison.Ordinal));
        Assert.Contains(world.Journal.Entries, e => e.Kind == JournalActionKind.QuarantineRootSecured && e.Result == JournalResult.Error);
    }

    [Fact]
    public async Task WeakAcl_Pass2CannotMark_Unavailable_SecuredAgainAtNextOpen_RecordUntrusted_R1_2()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot).AddFile($@"{DRoot}\{Marker}");
        var op = world.NewOperationId();
        string[] original = [world.Header(op), world.Planned(1, @"D:\Games\a.txt"), world.Outcome(1, QuarantineOutcome.Moved)];
        var manifest = world.AddRecord(DRoot, op, original);
        world.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.CreateProtectedDirectory && path == DRoot)
            {
                // Between pass 1 and the fix the mark is stripped, and the manifest is kept busy for the second pass.
                world.Fs.AddFile(manifest, string.Concat(original.Select(l => l + "\n")));
                world.Fs.InjectFault(FakeFileSystemOperation.AppendLine, manifest, IoErrorKind.Busy);
            }
        };

        var first = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\b.txt"));
        world.Fs.OnOperation = null;
        var restarted = world.CreateStore();
        var second = restarted.OpenSession(Info()).Plan(File(@"D:\Games\c.txt"));
        var records = await restarted.EnumerateAsync(TestContext.Current.CancellationToken);

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, first.Failure!.Kind);
        Assert.NotNull(second.Item);
        Assert.True(records.Single(r => r.OperationId == op).Flags.HasFlag(QuarantineRecordFlags.Untrusted));
        Assert.Empty(world.Fs.ReadAllBytes($@"{DRoot}\{Marker}"));
        Assert.Equal(
            [JournalResult.Ok, JournalResult.Error, JournalResult.Ok],
            world.Journal.Entries.Where(e => e.Kind == JournalActionKind.QuarantineRootSecured).Select(e => e.Result));
    }

    [Fact]
    public void WeakAcl_RecordPlantedByUserDuringFix_Unavailable_S1_2()
    {
        var world = new QuarantineWorld();
        world.Fs.AddDirectory(DRoot).AddFile($@"{DRoot}\{Marker}");
        var planted = world.NewOperationId();
        world.Fs.OnOperation = (operation, path) =>
        {
            if (operation == FakeFileSystemOperation.CreateProtectedDirectory && path == DRoot && !world.Fs.Exists($@"{DRoot}\{planted:D}"))
            {
                var manifest = world.AddRecord(DRoot, planted, [world.Header(planted), world.Planned(1, @"C:\Windows\System32\x.dll")]);
                world.Fs.SetOwner(manifest, UserSid).SetOwner($@"{DRoot}\{planted:D}", UserSid);
            }
        };

        var result = world.CreateStore().OpenSession(Info()).Plan(File(@"D:\Games\a.txt"));

        Assert.Equal(QuarantineFailureKind.QuarantineUnavailable, result.Failure!.Kind);
        Assert.NotEmpty(world.Fs.ReadAllBytes($@"{DRoot}\{Marker}"));
    }
}
