using Uninstaller.Core.Findings;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Safety;
using Uninstaller.Core.Safety.Rules;
using Uninstaller.Core.Scanning;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Core.Tests.Anchors;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>
/// F-028 test world: an <see cref="AnchorWorld"/> (fakes, S-17) + a LeftoverScanner with the real guard (S-05 included) unless a
/// substitute is given. Disposing asserts that nothing was changed (FR-14).
/// </summary>
internal sealed class ScanWorld : IDisposable
{
    public AnchorWorld Anchors { get; } = new();

    public ListLogger<LeftoverScanner> Log { get; } = new();

    public ScanOptions Options { get; set; } = new(4);

    public ISafetyGuard? GuardOverride { get; set; }

    public TimeProvider Time { get; set; } = TimeProvider.System;

    public ListLogger<FolderConsolidator> ContentLog { get; } = new();

    /// <summary>The guard of the scan: S-05 and S-09 (F-029) as in the composition root.</summary>
    public SafetyGuard Guard => new(
        Anchors.Normalizer, Anchors.System.Environment, Anchors.System.FileSystem, Anchors.System.Registry, Anchors.Settings,
        [new ForeignRootRule(), new SharedFileRule(Anchors.System.Registry, Anchors.Normalizer, new ListLogger<SharedFileRule>())], Anchors.GuardLog);

    public FolderConsolidator Consolidator => new(
        Anchors.System.FileSystem, Anchors.System.Registry, Anchors.System.Environment, Anchors.Normalizer, new RegistryValuePathReader(Anchors.Normalizer), ContentLog);

    public LeftoverScanner Scanner(params IFindingProvider[] providers) =>
        new(providers, GuardOverride ?? Guard, Anchors.Settings, Consolidator, Options, Time, Log);

    public Task<RemovalTargets> CaptureAsync(string primary, params string[] additional) => Anchors.CaptureAsync(primary, additional);

    public async Task<ScanRequest> RequestAsync(RemovalTargets targets, bool withIndex = true) =>
        new(targets, withIndex ? await Anchors.IndexAsync(targets) : null, Anchors.Snapshot());

    public async Task<ScanResult> ScanAsync(RemovalTargets targets, params IFindingProvider[] providers) =>
        await Scanner(providers).ScanAsync(await RequestAsync(targets), null, TestContext.Current.CancellationToken);

    /// <summary>A candidate with anchor evidence (cap High) of <paramref name="program"/>.</summary>
    public Candidate File(string path, string program, Confidence confidence = Confidence.High, FindingGroup group = FindingGroup.Files, bool isDirectory = false) =>
        new(new FileSystemTarget(Anchors.Path(path), isDirectory), group, [Evidence(program, confidence, path)]);

    public static Evidence Evidence(string program, Confidence confidence, string source = "anchor") =>
        new(EvidenceKind.PathInsideInstallRoot, confidence, new ProgramId(program), source, [new(EvidenceDataKeys.Root, source)]);


    public ListLogger<FileLeftoverProvider> FileLog { get; } = new();

    public ListLogger<RegistryLeftoverProvider> RegistryLog { get; } = new();

    /// <summary>F-029 provider on the fakes of the world.</summary>
    public FileLeftoverProvider FileProvider => new(Anchors.System.Environment, Anchors.System.FileSystem, Anchors.System.Registry, Anchors.Normalizer, FileLog);

    /// <summary>F-030 provider on the fakes of the world.</summary>
    public RegistryLeftoverProvider RegistryProvider => new(Anchors.System.Registry, Anchors.System.FileSystem, Anchors.System.Environment, Anchors.Normalizer, new RegistryValuePathReader(Anchors.Normalizer), RegistryLog);

    /// <summary>A scan with the real file and registry providers.</summary>
    public Task<ScanResult> LeftoversAsync(RemovalTargets targets) => ScanAsync(targets, FileProvider, RegistryProvider);

    /// <summary>Every finding of the result, nested ones included.</summary>
    public static IReadOnlyList<Finding> All(ScanResult result)
    {
        var list = new List<Finding>();
        var stack = new Stack<Finding>(result.Findings);
        while (stack.TryPop(out var finding))
        {
            list.Add(finding);
            foreach (var child in finding.Children)
            {
                stack.Push(child);
            }
        }

        return list;
    }

    /// <summary>The finding with this path / physical key text ("HKCU\Software\Foo"), or null.</summary>
    public static Finding? At(ScanResult result, string target) =>
        All(result).FirstOrDefault(f => string.Equals(FindingAssembler.Describe(f.Target), target, StringComparison.OrdinalIgnoreCase));

    public static string Text(FindingTarget target) => FindingAssembler.Describe(target);

    public void Dispose() => Anchors.Dispose();
}

/// <summary>A provider of the test container only (AC-4): fixed candidates or a custom body; records calls.</summary>
internal sealed class TestProvider(string id, Func<ScanContext, CancellationToken, Task<IReadOnlyList<Candidate>>> scan, params FindingGroup[] groups) : IFindingProvider
{
    private int _calls;

    public TestProvider(string id, params Candidate[] candidates)
        : this(id, (_, _) => Task.FromResult<IReadOnlyList<Candidate>>(candidates), FindingGroup.Files)
    {
    }

    public string Id => id;

    public IReadOnlyList<FindingGroup> Groups => groups;

    public int Calls => Volatile.Read(ref _calls);

    public Task<IReadOnlyList<Candidate>> ScanAsync(ScanContext context, CancellationToken ct)
    {
        Interlocked.Increment(ref _calls);
        return scan(context, ct);
    }
}

/// <summary>Synchronous progress recorder with timestamps (Progress&lt;T&gt; would post and reorder).</summary>
internal sealed class ProgressLog : IProgress<ScanProgress>
{
    private readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
    private readonly Lock _gate = new();
    private readonly List<(TimeSpan At, ScanProgress Report)> _reports = [];

    public IReadOnlyList<(TimeSpan At, ScanProgress Report)> Reports
    {
        get
        {
            lock (_gate)
            {
                return [.. _reports];
            }
        }
    }

    public void Report(ScanProgress value)
    {
        lock (_gate)
        {
            _reports.Add((_clock.Elapsed, value));
        }
    }
}
