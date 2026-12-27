using System.Text;
using Microsoft.Extensions.Time.Testing;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>
/// A default fake Windows world (system volume C:, fixed NTFS D:) with a real SafetyGuard, settings from NSubstitute and a recording
/// journal; the quarantine store is built on it (S-17: fakes only).
/// </summary>
internal sealed class QuarantineWorld
{
    public const string CRoot = @"C:\$UninstallerQuarantine";
    public const string DRoot = @"D:\$UninstallerQuarantine";
    public const string UserSid = "S-1-5-21-1000-1000-1000-1001";

    public QuarantineWorld()
    {
        Clock = TestClock.Create();
        System = FakeSystem.CreateDefault("u", Clock);
        System.Environment.AddVolume(@"D:\", VolumeKind.Fixed, "NTFS");
        System.FileSystem.AddDirectory(@"D:\");
        Settings = Substitute.For<ISettingsStore>();
        SetQuarantine(CRoot);
        Guard = new SafetyGuard(
            new PathNormalizer(System.Environment, System.FileSystem), System.Environment, System.FileSystem, System.Registry, Settings, [], GuardLog);
    }

    public FakeTimeProvider Clock { get; }

    public FakeSystem System { get; }

    public FakeFileSystem Fs => System.FileSystem;

    public MutationLog Mutations => System.Mutations;

    public ISettingsStore Settings { get; }

    public SafetyGuard Guard { get; }

    public RecordingJournal Journal { get; } = new();

    public ListLogger<SafetyGuard> GuardLog { get; } = new();

    public ListLogger<QuarantineStore> Log { get; } = new();

    public List<IQuarantineReconcileRule> Rules { get; } = [];

    public static QuarantineSessionInfo Info(string name = "Vendor App", bool additional = false, QuarantineMode mode = QuarantineMode.Quarantine) =>
        new(new QuarantineProgram(name, "1.0", "Vendor", "reg:" + name), additional, mode);

    public static QuarantinePlanRequest File(string path, long size = 10) => new(QuarantineItemKind.File, path, QuarantineSlotKind.Files, size);

    public QuarantineStore CreateStore(IFileSystem? files = null) =>
        new(files ?? Fs, System.Registry, System.Environment, Settings, Guard, Journal, Clock, Rules, Log);

    public RegistryPath Key(string path, RegistryView view = RegistryView.Registry64) =>
        new PathNormalizer(System.Environment, Fs).NormalizeRegistryKey(path, view, PathInputKind.Literal).Value!;

    public void SetQuarantine(string current, params string[] previous) =>
        Settings.Current.Returns(new AppSettings { QuarantineFolder = current, PreviousQuarantineFolders = new PathList(previous) });

    /// <summary>An existing root as an earlier run left it: owner Administrators, protected ACL, marker, Hidden|System.</summary>
    public QuarantineWorld WithRoot(string root)
    {
        Fs.AddDirectory(root, FileAttributes.Hidden | FileAttributes.System).SetProtected(root).AddFile(root + @"\" + QuarantineMarker.FileName);
        return this;
    }

    /// <summary>A record folder with a manifest made of the given lines (each followed by "\n" unless <paramref name="cutLast"/>).</summary>
    public string AddRecord(string root, Guid operationId, IEnumerable<string> lines, string? cutLast = null)
    {
        var manifest = $@"{root}\{operationId:D}\manifest.jsonl";
        var text = string.Concat(lines.Select(l => l + "\n")) + (cutLast ?? string.Empty);
        Fs.AddFile(manifest, text);
        return manifest;
    }

    public Guid NewOperationId()
    {
        Clock.Advance(TimeSpan.FromMilliseconds(1));
        return Guid.CreateVersion7(Clock.GetUtcNow());
    }

    public string Header(Guid operationId, int version = ManifestCodec.SchemaVersion, string name = "Vendor App") =>
        ManifestCodec.EncodeHeader(new QuarantineHeader(operationId, Info(name), Clock.GetUtcNow(), version));

    public string Planned(int item, string source, long size = 10, QuarantineItemKind kind = QuarantineItemKind.File, string? slot = "auto") =>
        ManifestCodec.EncodePlanned(
            Clock.GetUtcNow(),
            item,
            new QuarantinePlanRequest(kind, source, null, size),
            "0000000000000001",
            slot == "auto" ? $@"files\{item}" : slot);

    public string Outcome(int item, QuarantineOutcome outcome, string? reason = null) => ManifestCodec.EncodeOutcome(Clock.GetUtcNow(), item, outcome, reason);

    public string[] Lines(string manifest) =>
        Encoding.UTF8.GetString(Fs.ReadAllBytes(manifest)).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>Successful mutations whose target is at or under <paramref name="path"/>.</summary>
    public IReadOnlyList<Mutation> MutationsUnder(string path) =>
        [.. Mutations.All.Where(m => m.Failure is null
            && (m.Target.Equals(path, StringComparison.OrdinalIgnoreCase) || m.Target.StartsWith(path.TrimEnd('\\') + @"\", StringComparison.OrdinalIgnoreCase)))];
}

/// <summary>An <see cref="IJournal"/> that keeps the entries; <see cref="Fail"/> makes every write fail (AccessDenied).</summary>
internal sealed class RecordingJournal : IJournal
{
    private readonly Lock _gate = new();
    private readonly List<JournalEntry> _entries = [];

    public bool Fail { get; set; }

    public JournalActionKind? FailOn { get; set; }

    public IReadOnlyList<JournalEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return [.. _entries];
            }
        }
    }

    public Task<JournalWriteResult> WriteAsync(JournalEntry entry, CancellationToken cancellationToken = default)
    {
        if (Fail || entry.Kind == FailOn)
        {
            return Task.FromResult(new JournalWriteResult(IoErrorKind.AccessDenied));
        }

        lock (_gate)
        {
            _entries.Add(entry);
        }

        return Task.FromResult(JournalWriteResult.Success);
    }

    public Task<JournalReadResult> ReadAsync(DateTimeOffset fromUtc, DateTimeOffset toUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult(JournalReadResult.Empty);
}
