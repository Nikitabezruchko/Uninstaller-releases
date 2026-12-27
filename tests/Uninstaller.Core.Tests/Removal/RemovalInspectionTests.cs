using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Tests.Scanning.Providers;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>The last look at an item right before it is changed (S-14): something happened to it after the search.</summary>
public sealed class RemovalInspectionTests
{
    private readonly RemovalFixture _f = new();

    [Fact]
    public async Task KeyOrValueAlreadyGone_IsAbsent_NothingIsWritten()
    {
        _f.Registry.AddKey(Cu, View, Run); // the key is there, the value is not

        var result = await _f.Execute(_f.Reg(), _f.Reg(Run, "Discord"), _f.Reg(@"Software\Gone", "Discord"));

        Assert.All(result.Items, i => Assert.Equal((RemovalStatus.AlreadyAbsent, null), (i.Status, i.ReasonCode)));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(IoErrorKind.AccessDenied, "AccessDenied")]
    [InlineData(IoErrorKind.Other, "BackupFailed")]
    public async Task KeyOrValueCannotBeRead_IsAFailure_NothingIsWritten(IoErrorKind kind, string reason)
    {
        _f.Registry.AddValue(Cu, View, Run, "Discord", RegistryValue.String(Exe)).AddValue(Cu, View, Key, "a", RegistryValue.DWord(1));
        _f.Registry.InjectFault(FakeRegistryOperation.GetValueBytes, Cu, View, Run, kind);
        _f.Registry.InjectFault(FakeRegistryOperation.GetValueBytes, Cu, View, Key, kind);

        var result = await _f.Execute(_f.Reg(Run, "Discord"), _f.Reg());

        Assert.All(result.Items, i => Assert.Equal((RemovalStatus.Failed, reason), (i.Status, i.ReasonCode)));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Theory]
    [InlineData(App + @"\Game\a.dll", false)] // a file in the folder of the other program
    [InlineData(App, true)] // a folder that would go whole, with that folder inside
    public async Task PathOfAnotherProgramOfTheSameRun_IsNotRemovedForThisOne(string path, bool folder)
    {
        var game = _f.Targets.Additional[0];
        var installed = new IndexedProgram(game.Program, "Game", game, [_f.Normalizer.Normalize(App + @"\Game", PathInputKind.Literal).Value!],
            [], [], [], NameProfile.Create("Game", null, []));
        _f.Fs.AddFile(App + @"\Game\a.dll");
        var finding = folder ? Whole(_f.File(path, true)) : _f.File(path);

        var result = await _f.Executor().ExecuteAsync(new(_f.Targets, [finding]), new(_f.Targets, 1, [], PathTrie.Build([installed]), []), cancellationToken: Ct);

        Assert.Equal((RemovalStatus.Skipped, "S-05"), Assert.Single(result.Items.Select(i => (i.Status, i.ReasonCode))));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task DriveIsNoLongerFixed_IsRefusedEvenWhenTheGuardAllowed()
    {
        _f.World.System.Environment.AddVolume(@"E:\", VolumeKind.Removable);
        _f.Fs.AddFile(@"E:\app\x");
        var guard = Substitute.For<ISafetyGuard>();
        guard.Recheck(Arg.Any<FindingTarget>(), Arg.Any<SafetyContext>()).Returns(c => SafetyVerdict.Allow(c.Arg<FindingTarget>()));

        var result = await _f.Executor(guard).ExecuteAsync(new(_f.Targets, [_f.File(@"E:\app\x")]), _f.Index, cancellationToken: Ct);

        Assert.Equal((RemovalStatus.Skipped, "UnsupportedVolume"), Assert.Single(result.Items.Select(i => (i.Status, i.ReasonCode))));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    [Fact]
    public async Task KeyRemovedInParts_WhoseProofIsNoLongerTrue_IsNotTouched()
    {
        _f.Registry.AddValue(Cu, View, Key, "Path", RegistryValue.String(Exe)).AddKey(Cu, View, Key + @"\Own");
        var evidence = new Evidence(EvidenceKind.ValueReferencesProgramExe, Confidence.High, _f.Targets.Primary.Program, Key,
            [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.ValueName, "Path")], coversContents: true);
        var key = new RegistryKeyTarget(_f.World.Key(@"HKCU\" + Key));
        var finding = Finding.Create(new Candidate(key, FindingGroup.Registry, [evidence]), _f.Targets.Primary, _f.Targets)
            .WithContents(ContentPlan.Create(ContentMode.ElementWise, [], [], true).WithIncluded([new RegistryKeyTarget(_f.World.Key($@"HKCU\{Key}\Own"))]));
        _f.Registry.AddValue(Cu, View, Key, "Path", RegistryValue.String(@"D:\Portable\other.exe"));

        var result = await _f.Execute(finding);

        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), Assert.Single(result.Items.Select(i => (i.Status, i.ReasonCode))));
        Assert.True(_f.World.Mutations.IsEmpty);
    }

    /// <summary>The key was empty when that was checked, but its content is read once more for the copy: what appeared in between stays.</summary>
    [Fact]
    public void EmptyKeyThatGotAValueBeforeItsCopy_IsNotRemoved()
    {
        _f.Registry.AddKey(Cu, View, Key);
        var registry = new RecordingRegistry(_f.Registry);
        var names = 0;
        registry.OnCall = (operation, _) =>
        {
            if (operation == nameof(IRegistry.GetValueNames) && ++names == 2)
            {
                _f.Registry.AddValue(Cu, View, Key, "new", RegistryValue.DWord(1));
            }
        };
        var finding = _f.Find(new RegistryKeyTarget(_f.World.Key(@"HKCU\" + Key))).WithContents(ContentPlan.Create(ContentMode.IfEmpty, [], [], false));
        var content = new RemovalContent(_f.Fs, registry, _f.World.System.Environment, _f.Normalizer, _f.Guard, _f.Index, [finding], _f.Log);

        var inspection = content.Inspect(finding, finding.Target, child: false);

        Assert.Null(inspection.Action);
        Assert.Equal(new RemovalOutcome(RemovalStatus.Skipped, "NotEmpty"), inspection.Refusal);
        Assert.Equal(2, names);
    }
}
