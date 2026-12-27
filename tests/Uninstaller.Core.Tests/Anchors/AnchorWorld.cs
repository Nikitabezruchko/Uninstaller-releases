using System.Collections.Immutable;
using NSubstitute;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Settings;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>
/// F-027 test world (S-17): FakeSystem.CreateDefault("alice"), a catalog snapshot built from <see cref="Add"/>, an AnchorService and
/// a SafetyGuard with <see cref="ForeignRootRule"/>. Disposing asserts that nothing was changed (NFR-3).
/// </summary>
internal sealed class AnchorWorld : IDisposable
{
    public const string Local = @"C:\Users\alice\AppData\Local";

    private readonly List<InstalledProgram> _programs = [];

    public AnchorWorld()
    {
        System = FakeSystem.CreateDefault("alice");
        System.Environment.AddVolume(@"D:\", VolumeKind.Fixed);
        Settings = Substitute.For<ISettingsStore>();
        Settings.Current.Returns(new AppSettings { QuarantineFolder = @"C:\$UninstallerQuarantine" });
        Normalizer = new PathNormalizer(System.Environment, System.FileSystem);
    }

    public FakeSystem System { get; }

    public FakeFileSystem Files => System.FileSystem;

    public ISettingsStore Settings { get; }

    public PathNormalizer Normalizer { get; }

    public FakePackageManager Packages { get; } = new();

    public List<IAnchorContributor> Contributors { get; } = [];

    public ListLogger<AnchorService> Log { get; } = new();

    public ListLogger<SafetyGuard> GuardLog { get; } = new();

    public long Version { get; set; } = 1;

    public AnchorService Service => new(Normalizer, System.Environment, System.FileSystem, System.Registry, Packages, Settings, Contributors, Log);

    public SafetyGuard Guard => new(Normalizer, System.Environment, System.FileSystem, System.Registry, Settings, [new ForeignRootRule()], GuardLog);

    public static RegText Text(string value, bool expandable = false) => new(value, expandable);

    /// <summary>A program of the catalog; data fields via <paramref name="configure"/>.</summary>
    public InstalledProgram Add(
        string id,
        string? name,
        string? location = null,
        string? icon = null,
        string? uninstall = null,
        string? publisher = null,
        Func<ProgramData, ProgramData>? configure = null,
        ProgramTraits traits = ProgramTraits.None,
        string[]? keys = null)
    {
        var data = new ProgramData
        {
            DisplayName = name,
            Publisher = publisher,
            InstallLocation = location is null ? null : Text(location),
            DisplayIcon = icon is null ? null : Text(icon),
            UninstallString = uninstall is null ? null : Text(uninstall),
            KeyName = id,
        };
        data = configure?.Invoke(data) ?? data;
        var program = new InstalledProgram(new ProgramId(id), name ?? id, "registry", data, keys is null ? [] : [.. keys], traits, InstallPathState.Present);
        Replace(program);
        return program;
    }

    /// <summary>Adds or replaces (same id) a ready program.</summary>
    public void Replace(InstalledProgram program)
    {
        _programs.RemoveAll(p => p.Id == program.Id);
        _programs.Add(program);
    }

    public void Remove(string id) => _programs.RemoveAll(p => p.Id.Value == id);

    public CatalogSnapshot Snapshot() =>
        new(Version, [.. _programs.OrderBy(p => p.Id.Value, StringComparer.Ordinal)], ImmutableDictionary<string, SourceStatus>.Empty);

    public Task<RemovalTargets> CaptureAsync(string primary, params string[] additional) =>
        Service.CaptureTargetsAsync(Snapshot(), new ProgramId(primary), [.. additional.Select(a => new ProgramId(a))], TestContext.Current.CancellationToken);

    public Task<ForeignInstallIndex> IndexAsync(RemovalTargets targets) =>
        Service.BuildIndexAsync(Snapshot(), targets, TestContext.Current.CancellationToken);

    public NormalizedPath Path(string path)
    {
        var result = Normalizer.Normalize(path, PathInputKind.Literal);
        Assert.True(result.IsSuccess, $"'{path}': {result.Reason}");
        return result.Value;
    }

    public FileSystemTarget File(string path) => new(Path(path), IsDirectory: false);

    public FileSystemTarget Folder(string path) => new(Path(path), IsDirectory: true);

    public static IReadOnlyList<string> Roots(RemovalTarget target) => [.. target.Anchors.Roots.Select(r => r.Path.Value)];

    public static IReadOnlyList<string> Ids(IEnumerable<IndexedProgram> programs) => [.. programs.Select(p => p.Id.Value)];

    public void Dispose() => Assert.True(System.Mutations.IsEmpty, "Anchors, the index and the guard must never change anything.");
}
