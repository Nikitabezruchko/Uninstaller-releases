using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Programs;

/// <summary>
/// F-017 FR-10: does the program's install location still exist. Read-only; decisions about which paths may be judged at all are
/// the shared <see cref="PathNormalizer"/> (S-19) and <see cref="ProtectedPathSet"/> (S-03) — no second list here.
/// </summary>
public sealed class InstallPathChecker(PathNormalizer normalizer, ISystemEnvironment environment, IFileSystem fileSystem, ILogger<InstallPathChecker> log)
{
    internal PathNormalizer Normalizer { get; } = normalizer;

    internal ISystemEnvironment Environment { get; } = environment;

    internal IFileSystem FileSystem { get; } = fileSystem;

    internal ILogger Log { get; } = log;

    /// <summary>One session per catalog refresh: caches path existence and the protected-path snapshot.</summary>
    public InstallPathSession CreateSession() => new(this);

    /// <summary>One-off check (a fresh session).</summary>
    public InstallPathState Check(ProgramData data) => CreateSession().Check(data);
}

/// <summary>Thread-safe. Lives for one refresh.</summary>
public sealed class InstallPathSession
{
    private readonly InstallPathChecker _checker;
    private readonly ConcurrentDictionary<string, PathVerdict> _cache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Lazy<Context> _context;

    internal InstallPathSession(InstallPathChecker checker)
    {
        _checker = checker;
        _context = new Lazy<Context>(BuildContext, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    private enum PathVerdict
    {
        Exists,
        Missing,
        NotVerified,
    }

    public InstallPathState Check(ProgramData data)
    {
        ArgumentNullException.ThrowIfNull(data);
        var groups = new List<List<string>>();
        if (data.InstallLocation is { } location)
        {
            groups.Add([location.Value]);
        }

        if (data.DisplayIcon is { } icon && UninstallCommand.IconFilePath(icon.Value) is { } iconPath)
        {
            groups.Add([iconPath]);
        }

        if (data.UninstallString is { } uninstall)
        {
            var executables = UninstallCommand.ExecutableCandidates(uninstall.Value);
            if (executables.Count > 0)
            {
                groups.Add(executables);
            }
        }

        var anyNotVerified = false;
        var checkable = 0;
        var anyPresent = false;
        foreach (var group in groups)
        {
            switch (CheckGroup(group))
            {
                case null:
                    break;
                case PathVerdict.NotVerified:
                    anyNotVerified = true;
                    break;
                case PathVerdict.Exists:
                    checkable++;
                    anyPresent = true;
                    break;
                default:
                    checkable++;
                    break;
            }
        }

        if (anyNotVerified)
        {
            return InstallPathState.NotVerified;
        }

        return checkable == 0 ? InstallPathState.NoPaths : anyPresent ? InstallPathState.Present : InstallPathState.Missing;
    }

    /// <summary>Alternatives of one command: any that exists proves the program; null = nothing to judge.</summary>
    private PathVerdict? CheckGroup(List<string> alternatives)
    {
        PathVerdict? worst = null;
        foreach (var raw in alternatives)
        {
            var verdict = CheckPath(raw);
            switch (verdict)
            {
                case PathVerdict.Exists:
                    return PathVerdict.Exists;
                case PathVerdict.NotVerified:
                    worst = PathVerdict.NotVerified;
                    break;
                case PathVerdict.Missing when worst is null:
                    worst = PathVerdict.Missing;
                    break;
            }
        }

        return worst;
    }

    private PathVerdict? CheckPath(string raw)
    {
        var normalized = _checker.Normalizer.Normalize(raw, PathInputKind.Text);
        if (!normalized.IsSuccess)
        {
            return null; // empty, unexpanded %VAR%, relative ("MsiExec.exe"): proves nothing (S-19)
        }

        var path = normalized.Value;
        if (!IsJudgeable(path))
        {
            return null; // exists in every Windows installation: no evidence (S-03)
        }

        return _cache.GetOrAdd(path.Value, _ => Probe(path));
    }

    /// <summary>
    /// False for a path that proves nothing and must not be judged or walked: a volume root, a protected location or its ancestor (S-03),
    /// inside %WINDIR%, or when the protected-path snapshot is unusable (a known folder is unknown). The one place of this decision (F-020 FR-3).
    /// </summary>
    public bool IsJudgeable(NormalizedPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var context = _context.Value;
        return !(context.Unusable || path.IsVolumeRoot || context.Protected.Match(path) is not null
            || (context.Windows is { } windows && path.IsSameOrDescendantOf(windows)));
    }

    private PathVerdict Probe(NormalizedPath path)
    {
        var volume = _checker.Environment.GetVolumeForPath(path.Value);
        if (volume is null || volume.Kind != VolumeKind.Fixed)
        {
            return PathVerdict.NotVerified; // removable, network, unplugged: never touched (NFR-3)
        }

        try
        {
            return _checker.FileSystem.Exists(path.Value) ? PathVerdict.Exists : PathVerdict.Missing;
        }
        catch (SystemIoException e)
        {
            _checker.Log.LogDebug(e, "Existence of {Path} cannot be checked ({Kind}); treated as existing.", path.Value, e.Kind);
            return PathVerdict.Exists;
        }
    }

    private Context BuildContext()
    {
        var protectedSet = ProtectedPathSet.Build(_checker.Environment, _checker.Normalizer);
        if (protectedSet.MissingRequired is { } missing)
        {
            _checker.Log.LogWarning("Protected location {Folder} is unknown: install paths are not judged this time.", missing);
            return new Context(protectedSet, null, Unusable: true);
        }

        var windowsFolder = _checker.Environment.GetKnownFolder(KnownFolder.Windows);
        var windows = windowsFolder is null ? null : _checker.Normalizer.Normalize(windowsFolder, PathInputKind.Literal).Value;
        return new Context(protectedSet, windows, Unusable: windows is null);
    }

    private sealed record Context(ProtectedPathSet Protected, NormalizedPath? Windows, bool Unusable);
}

/// <summary>Executable paths of an uninstall command line (F-017 FR-10).</summary>
internal static class UninstallCommand
{
    /// <summary>"C:\X\app.exe,-101" → "C:\X\app.exe": the part after the last comma is cut only if it is an integer index.</summary>
    public static string? IconFilePath(string value)
    {
        var comma = value.LastIndexOf(',');
        if (comma >= 0 && int.TryParse(value.AsSpan(comma + 1).Trim(), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
        {
            value = value[..comma];
        }

        value = value.Trim();
        return value.Length == 0 ? null : value;
    }

    /// <summary>
    /// Quoted start — the quoted text. Otherwise EVERY prefix that ends with ".exe" at a boundary (end of text or a space): the
    /// path may contain spaces and the command's arguments may contain other ".exe" paths, so the program counts as present if any
    /// prefix exists (design P-07: deliberate deviation from "the longest prefix" — it errs towards "not broken").
    /// </summary>
    public static List<string> ExecutableCandidates(string command)
    {
        var text = command.Trim();
        var result = new List<string>();
        if (text.Length == 0)
        {
            return result;
        }

        if (text[0] == '"')
        {
            var close = text.IndexOf('"', 1);
            var quoted = close > 1 ? text[1..close].Trim() : string.Empty;
            if (quoted.Length > 0)
            {
                result.Add(quoted);
            }

            return result;
        }

        for (var i = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(".exe", i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var end = i + 4;
            if (end == text.Length || text[end] == ' ')
            {
                result.Add(text[..end]);
            }
        }

        return result;
    }
}
