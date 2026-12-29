using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Uninstall;

/// <summary>F-057 FR-15..FR-18 (S-06, P-110): own files and the shortcut named like another program. Fakes only (S-17).</summary>
public sealed partial class WorkflowWorldTests
{
    private const string FfmpegDir = @"C:\Tools\FFmpeg";
    private const string EdgeLink = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Microsoft Edge.lnk";
    private const string OldDll = EdgeDir + @"\129.0.1\ffmpeg.dll";
    private const string NewDll = EdgeDir + @"\130.0.1\ffmpeg.dll";

    private void AddFfmpegProgram()
    {
        _w.AddProgram("FFmpeg", "FFmpeg", FfmpegDir, $"\"{FfmpegDir}\\uninstall.exe\"");
        _w.Fs.AddFile(FfmpegDir + @"\uninstall.exe").AddFile(FfmpegDir + @"\bin\ffmpeg.exe");
    }

    private void AddEdgeWithItsOwnDll()
    {
        AddEdgeWorld();
        AddFfmpegProgram();
        _w.Fs.AddFile(OldDll).AddFile(NewDll);
        AddShortcut(EdgeLink, EdgeDir + @"\msedge.exe");
    }

    private async Task<UninstallSession> StartForcedAsync(string name)
    {
        await _w.Catalog.LoadAsync(Ct);
        var snapshot = _w.Catalog.Current;
        var program = snapshot.Programs.Single(p => p.DisplayName == name && p.SourceId == RegistryProgramSource.SourceId);
        return _w.Workflow.TryStart(new UninstallRequest(program, snapshot, _w.Interaction, _w.Events, Forced: true))
            ?? throw new InvalidOperationException("busy");
    }

    private static Finding Row(PhaseOneResult result, string ending) =>
        Assert.Single(Listed(result), f => Describe(f).EndsWith(ending, StringComparison.OrdinalIgnoreCase));

    private void MakeTheUninstallerGone()
    {
        foreach (var gone in new[] { EdgeSetup, EdgeDir + @"\msedge.exe", EdgeDir + @"\130.0.1\msedge.dll" })
        {
            _w.Fs.DeleteFile(gone);
        }
    }

    private static async Task<UninstallSummary> RemoveAllSelectableAsync(UninstallSession session, PhaseOneResult result) =>
        (await session.ExecuteAsync(result.Scan!.Shown.Where(id => Listed(result)[id.Value].IsSelectable).ToHashSet(), Ct)).Summary!;

    [Fact]
    public async Task AC14_Refused_TheFolderGoesWhole_AlthoughAProgramIsNamedLikeAFileInIt()
    {
        AddEdgeWithItsOwnDll();

        var (session, result) = await _w.RunAsync("Microsoft Edge");

        Assert.False(_w.Fs.Exists(EdgeDir));
        Assert.True(_w.Fs.Exists(EdgeLink)); // only offered
        Assert.True(EdgeKeyExists());
        Assert.True(Record(result)!.IsSelectable);
        Assert.True(Record(result)!.IsSelectedByDefault);
        Assert.True(Row(result, "Microsoft Edge.lnk").IsSelectable);

        var summary = (await session.ExecuteAsync(result.Scan!.DefaultSelection, Ct)).Summary!;

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.False(EdgeKeyExists());
        Assert.False(_w.Fs.Exists(EdgeLink));
        Assert.True(summary.Refusal!.FilesRemoved);
        Assert.Empty(_w.Q.MutationsUnder(FfmpegDir));
        AssertEdgeNeighboursUntouched();
    }

    [Fact]
    public async Task AC15_UninstallerGone_TheLeftoversAreOffered_AndNothingGoesByItself()
    {
        AddEdgeWithItsOwnDll();
        MakeTheUninstallerGone();
        var session = await StartForcedAsync("Microsoft Edge");

        var result = await session.RunUntilScanAsync(Ct);

        Assert.True(_w.Fs.Exists(OldDll));
        Assert.True(_w.Fs.Exists(NewDll));
        Assert.True(EdgeKeyExists());
        Assert.True(_w.Fs.Exists(EdgeLink));
        var folder = Row(result, @"Edge\Application");
        Assert.True(folder.IsSelectable);
        Assert.Empty(folder.Contents!.Excluded);
        Assert.True(Record(result)!.IsSelectable);
        Assert.True(Row(result, "Microsoft Edge.lnk").IsSelectable);

        var summary = await RemoveAllSelectableAsync(session, result);

        Assert.Equal(WorkflowEnd.Completed, summary.End);
        Assert.Null(summary.Refusal);
        Assert.False(_w.Fs.Exists(EdgeDir));
        Assert.False(EdgeKeyExists());
        Assert.False(_w.Fs.Exists(EdgeLink));
        Assert.Empty(_w.Q.MutationsUnder(FfmpegDir));
        AssertEdgeNeighboursUntouched();
        await AssertEdgeServicesAndTaskUntouched();
    }

    /// <summary>O-2: the exceptions need an uninstaller which is really not there; one that is only unusable for us is not.</summary>
    [Theory]
    [InlineData(null, true)]
    [InlineData("\"" + EdgeDir + "\\remove.bat\"", false)]
    [InlineData(@"Installer\setup.exe --uninstall", false)]
    [InlineData(@"""%NoSuchVariable%\setup.exe"" --uninstall", false)]
    public async Task FR17_TheExceptionsActOnlyWithoutACommandOrItsFile(string? command, bool exempt)
    {
        AddEdgeWithItsOwnDll();
        MakeTheUninstallerGone();
        _w.Fs.AddFile(EdgeDir + @"\remove.bat");
        if (command is null)
        {
            _w.Registry.DeleteValue(RegistryHive.LocalMachine, RegistryView.Registry64, EdgeKey, "UninstallString");
        }
        else
        {
            _w.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, EdgeKey, "UninstallString", RegistryValue.String(command));
        }

        var session = await StartForcedAsync("Microsoft Edge");

        var result = await session.RunUntilScanAsync(Ct);

        Assert.NotNull(result.Scan); // the forced removal itself goes on either way
        Assert.Equal(exempt, Record(result)!.IsSelectable);
    }

    [Fact]
    public async Task FR17_TheUninstallerCameBackAfterTheList_NothingIsRemoved()
    {
        AddEdgeWithItsOwnDll();
        MakeTheUninstallerGone();
        var session = await StartForcedAsync("Microsoft Edge");
        var result = await session.RunUntilScanAsync(Ct);
        _w.Fs.AddFile(EdgeSetup);

        var summary = await RemoveAllSelectableAsync(session, result);

        Assert.Equal("Forced.Stale", summary.Code);
        Assert.True(_w.Fs.Exists(NewDll));
        Assert.True(EdgeKeyExists());
    }

    [Fact]
    public async Task FR17_WithAnUninstallerStillThere_ForcedRemovalHasNoExceptions()
    {
        AddEdgeWithItsOwnDll();
        var session = await StartForcedAsync("Microsoft Edge");

        var result = await session.RunUntilScanAsync(Ct);

        Assert.False(Record(result)!.IsSelectable);
        Assert.DoesNotContain(Listed(result), f => f.IsSelectable && Describe(f).EndsWith("Microsoft Edge.lnk", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AC16_AFolderNamedLikeAnotherProgram_StaysWithItsContents()
    {
        AddEdgeWithItsOwnDll();
        var inner = EdgeDir + @"\130.0.1\FFmpeg";
        _w.Fs.AddFile(inner + @"\ffmpeg.dll").AddFile(inner + @"\data.bin");

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        await RemoveAllSelectableAsync(session, result);

        Assert.True(_w.Fs.Exists(inner + @"\ffmpeg.dll"));
        Assert.True(_w.Fs.Exists(inner + @"\data.bin"));
        Assert.False(_w.Fs.Exists(OldDll));
        Assert.False(_w.Fs.Exists(NewDll));
    }

    private void AddForeignInTheFolder(string what)
    {
        if (what == "root")
        {
            _w.AddProgram("FFmpeg plugin", "Contoso Codec", EdgeDir + @"\codec", $"\"{EdgeDir}\\codec\\unins.exe\"");
            _w.Fs.AddFile(EdgeDir + @"\codec\unins.exe");
        }
        else
        {
            UninstallKeyBuilder.Machine64(_w.Registry, "Helper").Program("Contoso Helper", "\"C:\\Tools\\h\\unins.exe\"")
                .Text("InstallLocation", @"C:\Tools\h").Text("DisplayIcon", EdgeDir + @"\helper.exe");
            _w.Fs.AddFile(@"C:\Tools\h\unins.exe").AddFile(EdgeDir + @"\helper.exe");
        }
    }

    [Theory]
    [InlineData("root")]
    [InlineData("exe")]
    public async Task AC16_AForeignRootOrExeInTheFolder_TheNameStillClaimsTheFile(string what)
    {
        AddEdgeWithItsOwnDll();
        AddForeignInTheFolder(what);
        var snapshot = await LoadAsync();
        var program = snapshot.Programs.Single(p => p.DisplayName == "Microsoft Edge" && p.SourceId == RegistryProgramSource.SourceId);
        var targets = (await _w.Anchors.CaptureTargetsAsync(snapshot, program.Id, [], Ct)).WithUnusableUninstaller(EdgeDir);
        var resolver = new OwnershipResolver(await _w.Anchors.BuildIndexAsync(snapshot, targets, Ct), []);
        var dll = new FileSystemTarget(_w.Normalizer.Normalize(NewDll, PathInputKind.Literal).Value!, false);

        var claim = Assert.Single(resolver.FindConflicts(dll, Confidence.High, []), c => c.DisplayName == "FFmpeg");

        Assert.Equal(EvidenceKind.ExactProgramName, Assert.Single(claim.Evidence).Kind);
    }

    [Fact]
    public async Task AC16_AForeignRootInTheFolder_TheNamedFilesStayAfterARefusal()
    {
        AddEdgeWithItsOwnDll();
        AddForeignInTheFolder("root");

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        await RemoveAllSelectableAsync(session, result);

        Assert.True(_w.Fs.Exists(OldDll));
        Assert.True(_w.Fs.Exists(NewDll));
    }

    /// <summary>The exe of another program makes the folder its root too: the uninstaller no longer speaks for the program alone
    /// (FR-5), so the question is asked.</summary>
    [Fact]
    public async Task AC16_AForeignExeRightInTheFolder_AfterARefusalTheQuestionIsAsked()
    {
        AddEdgeWithItsOwnDll();
        AddForeignInTheFolder("exe");

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        await _w.Interaction.Received(1).AskAsync(Arg.Any<UninstallQuestion<UninstallerResultAnswer>>(), Arg.Any<CancellationToken>());
        Assert.Null(result.Scan);
        Assert.Empty(_w.Q.MutationsUnder(EdgeDir));
    }

    [Fact]
    public async Task AC16_ASharedLibrary_Stays()
    {
        AddEdgeWithItsOwnDll();
        _w.Registry.AddValue(RegistryHive.LocalMachine, RegistryView.Registry64, SharedFileData.SharedDllsKey, NewDll, RegistryValue.DWord(2));

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        await RemoveAllSelectableAsync(session, result);

        Assert.True(_w.Fs.Exists(NewDll));
        Assert.False(_w.Fs.Exists(OldDll));
    }

    [Theory]
    [InlineData("FFmpeg.lnk")]
    [InlineData("Microsoft Edge Update.lnk")]
    public async Task AC16_AShortcutNamedLikeAnotherProgram_Stays(string name)
    {
        AddEdgeWithItsOwnDll();
        var link = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\" + name;
        AddShortcut(link, EdgeDir + @"\msedge.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        Assert.False(Row(result, name).IsSelectable);
        await RemoveAllSelectableAsync(session, result);

        Assert.True(_w.Fs.Exists(link));
        Assert.False(_w.Fs.Exists(EdgeLink));
    }

    [Fact]
    public async Task AC16_AShortcutToAnExeOutsideTheFolder_IsNotTheProgramsOwn()
    {
        AddEdgeWithItsOwnDll();
        AddShortcut(EdgeLink, EdgeCoreDir + @"\130.0.1\msedge.exe");

        var (session, result) = await _w.RunAsync("Microsoft Edge");
        await RemoveAllSelectableAsync(session, result);

        Assert.True(_w.Fs.Exists(EdgeLink));
    }

    /// <summary>The cause of P-110 and the ordinary way, which is unchanged: a file and a shortcut are claimed by the exact name of
    /// another program.</summary>
    [Fact]
    public async Task AC16_WithoutARefusal_TheNameStillClaimsTheFileAndTheShortcut()
    {
        AddEdgeWithItsOwnDll();
        var snapshot = await LoadAsync();
        var program = snapshot.Programs.Single(p => p.DisplayName == "Microsoft Edge" && p.SourceId == RegistryProgramSource.SourceId);
        var targets = await _w.Anchors.CaptureTargetsAsync(snapshot, program.Id, [], Ct);
        var exe = _w.Normalizer.Normalize(EdgeDir + @"\msedge.exe", PathInputKind.Literal).Value!;

        foreach (var (marked, expected) in new[] { (targets, 1), (targets.WithUnusableUninstaller(EdgeDir), 0) })
        {
            var resolver = new OwnershipResolver(await _w.Anchors.BuildIndexAsync(snapshot, marked, Ct), []);
            var dll = new FileSystemTarget(_w.Normalizer.Normalize(NewDll, PathInputKind.Literal).Value!, false);
            var link = new FileSystemTarget(_w.Normalizer.Normalize(EdgeLink, PathInputKind.Literal).Value!, false);

            foreach (var (conflicts, name) in new[]
            {
                (resolver.FindConflicts(dll, Confidence.High, []), "FFmpeg"),
                (resolver.FindConflicts(link, Confidence.High, [exe]), "Microsoft Edge"),
            })
            {
                Assert.Equal(expected, conflicts.Length);
                Assert.All(conflicts, c => Assert.Equal((name, EvidenceKind.ExactProgramName), (c.DisplayName, Assert.Single(c.Evidence).Kind)));
            }
        }
    }

    private async Task<CatalogSnapshot> LoadAsync()
    {
        await _w.Catalog.LoadAsync(Ct);
        return _w.Catalog.Current;
    }

    [Fact]
    public async Task FR18_AfterTheRemovalWithoutASelection_TheSizeIsWhatIsLeft()
    {
        AddEdgeWorld();
        _w.Fs.AddFile(EdgeDir + @"\msedge.exe", new string('x', 7)).AddFile(EdgeDir + @"\130.0.1\msedge.dll", new string('x', 1000));
        _w.Fs.MarkBusy(EdgeDir + @"\msedge.exe");

        var (_, result) = await _w.RunAsync("Microsoft Edge");

        Assert.Equal(7, Row(result, @"Edge\Application").SizeBytes);
    }

    /// <summary>S1-1 and O-1 of the safety review: a stale record of a program which lives on in the same folder through an MSI record
    /// that names no folder.</summary>
    [Theory]
    [InlineData(@"C:\Program Files\Zephyr", false)]
    [InlineData(@"C:\Program Files\Zephyr\bin", false)]
    [InlineData(@"C:\Program Files\Zephyr\Application", false)]
    [InlineData(@"C:\Program Files\ZphApp", false)]
    [InlineData(@"C:\Program Files\Zephyr", true)]
    [InlineData(@"C:\Program Files\Zephyr\bin", true)]
    [InlineData(@"C:\Program Files\Zephyr\Application", true)]
    [InlineData(@"C:\Program Files\ZphApp", true)]
    public async Task S06_ALivingNamesakeWithoutAKnownFolder_KeepsItsExeAndShortcut(string folder, bool refused)
    {
        const string link = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Zephyr.lnk";
        const string product = "{11111111-2222-3333-4444-555555555555}";
        _w.AddProgram("ZephyrOld", "Zephyr", folder, $"\"{folder}\\unins000.exe\"");
        UninstallKeyBuilder.Machine64(_w.Registry, product).Program("Zephyr", "MsiExec.exe /X" + product).Number("WindowsInstaller", 1);
        _w.Fs.AddFile(folder + @"\Zephyr.exe").AddFile(folder + @"\lib.dll");
        AddShortcut(link, folder + @"\Zephyr.exe");
        if (refused)
        {
            _w.Fs.AddFile(folder + @"\unins000.exe");
            _w.Runner.OnRun = (_, _) => unchecked((int)0xC0000005);
        }

        var snapshot = await LoadAsync();
        var old = snapshot.Programs.Single(p => p.DisplayName == "Zephyr" && p.Data.InstallLocation is not null);
        var session = _w.Workflow.TryStart(new UninstallRequest(old, snapshot, _w.Interaction, _w.Events, Forced: !refused))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.DoesNotContain(Listed(result), f => f.IsSelectable
            && f.Target is FileSystemTarget file && (file.Path.Value == link || file.Path.Name == "Zephyr.exe"));
        await RemoveAllSelectableAsync(session, result);
        Assert.True(_w.Fs.Exists(link));
        Assert.True(_w.Fs.Exists(folder + @"\Zephyr.exe"));
    }

    /// <summary>S1-1 alone: the living namesake has a known folder of its own, so only the name of the folder of the stale record
    /// speaks for it. The last row shows that the exceptions still act.</summary>
    [Theory]
    [InlineData(@"C:\Program Files\Zephyr", false)]
    [InlineData(@"C:\Program Files\Zephyr\bin", false)]
    [InlineData(@"C:\Program Files\Zephyr\Application", false)]
    [InlineData(@"C:\Program Files\ZphApp", true)]
    public async Task S06_AFolderNamedExactlyAfterAnotherProgram_StopsTheExceptions(string folder, bool exempt)
    {
        const string link = @"C:\ProgramData\Microsoft\Windows\Start Menu\Programs\Zephyr.lnk";
        _w.AddProgram("ZephyrOld", "Zephyr", folder, $"\"{folder}\\unins000.exe\"");
        _w.AddProgram("ZephyrNew", "Zephyr", @"C:\Tools\Zephyr", "\"C:\\Tools\\Zephyr\\unins.exe\"");
        _w.Fs.AddFile(@"C:\Tools\Zephyr\unins.exe").AddFile(folder + @"\Zephyr.exe");
        AddShortcut(link, folder + @"\Zephyr.exe");
        var snapshot = await LoadAsync();
        var old = snapshot.Programs.Single(p => p.Id.Value.EndsWith("ZephyrOld", StringComparison.OrdinalIgnoreCase));
        var session = _w.Workflow.TryStart(new UninstallRequest(old, snapshot, _w.Interaction, _w.Events, Forced: true))!;

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(exempt, Listed(result).Any(f => f.IsSelectable && f.Target is FileSystemTarget file && file.Path.Value == link));
    }

    /// <summary>S1-1 for programs of another name: only the exact name of a folder above counts, not a word of it.</summary>
    [Theory]
    [InlineData("Edge", false)]
    [InlineData("Edge Tools", true)]
    public async Task S06_AFolderAboveNamedExactlyAfterAnotherProgram_StopsTheExceptions(string other, bool exempt)
    {
        AddEdgeWithItsOwnDll();
        _w.AddProgram("Other", other, @"C:\Tools\Other", "\"C:\\Tools\\Other\\unins.exe\"");
        _w.Fs.AddFile(@"C:\Tools\Other\unins.exe");
        MakeTheUninstallerGone();
        var session = await StartForcedAsync("Microsoft Edge");

        var result = await session.RunUntilScanAsync(Ct);

        Assert.Equal(exempt, Listed(result).Any(f => f.IsSelectable && Describe(f).EndsWith("Microsoft Edge.lnk", StringComparison.OrdinalIgnoreCase)));
    }
}
