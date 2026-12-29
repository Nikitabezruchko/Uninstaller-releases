using Uninstaller.Core.Paths;
using Uninstaller.Testing;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Removal;
using Uninstaller.Core.Tests.Quarantine;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Removal;

internal sealed class RestoreFixture
{
    internal const string App = @"C:\Users\u\AppData\Roaming\App";
    internal const string Config = App + @"\cfg.json";
    internal const string Folder = @"C:\Users\u\AppData\Local\App";
    internal const string Key = @"Software\Acme\App";
    internal const RegistryHive Cu = RegistryHive.CurrentUser;
    internal const RegistryView View = RegistryView.Registry64;
    internal static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal QuarantineWorld World { get; } = new();
    internal FakeFileSystem Fs => World.Fs;
    internal FakeRegistry Registry => World.System.Registry;
    internal QuarantineStore Store { get; }
    internal QuarantineSession Session { get; }
    internal Guid Id => Session.OperationId;
    internal static RegistrySnapshotValue Value => new("v", new RegistryValueBytes(0x55, [9, 0, 5]));

    internal RestoreFixture(bool sharedFileRule = false)
    {
        Store = new(World.Fs, Registry, World.System.Environment, World.Settings,
            new Core.Safety.SafetyGuard(new(World.System.Environment, Fs), World.System.Environment, Fs, Registry,
                World.Settings, sharedFileRule
                    ? [new Core.Safety.Rules.ForeignRootRule(), new Core.Safety.Rules.SharedFileRule(Registry,
                        new PathNormalizer(World.System.Environment, Fs), new ListLogger<Core.Safety.Rules.SharedFileRule>())]
                    : [new Core.Safety.Rules.ForeignRootRule()], World.GuardLog),
            World.Journal, World.Clock, [], World.Log);
        Session = Store.OpenSession(QuarantineWorld.Info());
    }

    internal RestoreExecutor Executor(QuarantineStore? store = null, IndexedProgram[]? foreign = null, params IRemovalHandler[] handlers) =>
        new(store ?? Store, [new FileRemovalHandler(), new RegistryRemovalHandler(), .. handlers], World.Journal,
            (targets, _) => Task.FromResult<ForeignInstallIndex?>(new(targets, 1, foreign ?? [], PathTrie.Build(foreign ?? []), [])));

    internal async Task<RestoreSummary> Restore(FileConflictPolicy policy = FileConflictPolicy.Skip, params RestoreId[] selection)
    {
        using var executor = Executor();
        var result = await executor.RestoreAsync(new(Id, selection.Length == 0 ? null : selection, policy), cancellationToken: Ct);
        Assert.Empty(World.Mutations.HardDeletions);
        return result;
    }

    internal QuarantineItemHandle File(string path = Config, QuarantineItemKind kind = QuarantineItemKind.File)
    {
        var handle = Session.Plan(new(kind, path, QuarantineSlotKind.Files, 3)).Item!;
        if (kind == QuarantineItemKind.Directory)
        {
            Fs.AddDirectory(handle.SlotPath!, FileAttributes.Hidden);
        }
        else if (kind == QuarantineItemKind.Link)
        {
            Fs.AddJunction(handle.SlotPath!, @"C:\Windows");
        }
        else
        {
            Fs.AddFile(handle.SlotPath!, "old");
        }

        Assert.Null(Session.Complete(handle, QuarantineOutcome.Moved));
        return handle;
    }

    internal QuarantineItemHandle Reg(string key = Key, string? name = null, RegistrySnapshotKey[]? keys = null,
        bool partial = false, string? sid = null, byte[]? content = null)
    {
        var path = World.Key(@"HKCU\" + key);
        var bytes = content ?? RegFileWriter.Write(new(Cu, key, keys ?? [new("", [Value with { Name = name ?? "v" }])]));
        var handle = Session.Plan(new(name is null ? QuarantineItemKind.RegistryKey : QuarantineItemKind.RegistryValue,
            @"HKCU\" + key, QuarantineSlotKind.Registry, bytes.Length)
        {
            Data = RegistryItemData.Encode(path, sid ?? World.System.Environment.CurrentUserSid),
            ValueName = name,
        }).Item!;
        Fs.AddFile(handle.SlotPath!, bytes);
        Assert.Null(Session.Complete(handle, partial ? QuarantineOutcome.PartiallyDeleted : QuarantineOutcome.Moved));
        return handle;
    }

    internal async Task<QuarantineItem[]> Items() =>
        [.. (await Store.EnumerateAsync(Ct)).Single().Parts.SelectMany(p => p.Items)];
}
