using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Msi;

namespace Uninstaller.Core.Anchors;

/// <summary>Anchors being collected for one program (target or foreign). Deduplicated, discovery order.</summary>
internal sealed class AnchorSet
{
    private readonly HashSet<NormalizedPath> _rootPaths = [];
    private readonly HashSet<NormalizedPath> _executables = [];
    private readonly HashSet<string> _productCodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _packages = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<RegistryPath> _keys = [];

    public List<AnchorRoot> Roots { get; } = [];

    public List<NormalizedPath> Executables { get; } = [];

    /// <summary>Exe of an uninstall command that hands the removal to another program by URI ("steam://uninstall/480"). Collected for
    /// targets and foreign programs alike (BUG-P20-01: a foreign game must not own the folder of its launcher).</summary>
    public HashSet<NormalizedPath> DelegatedExecutables { get; } = [];

    /// <summary>Folders of a target's own uninstaller run without arguments ("...\unins000.exe"): nothing tells it what to remove,
    /// so it serves this program only — unlike a launcher.</summary>
    public HashSet<NormalizedPath> DedicatedUninstallerFolders { get; } = [];

    /// <summary>F-078: roots that are an installation folder (InstallLocation, PackageData, contributor) by ANY registration, even when
    /// the same path was first added as the folder of an exe or of an icon.</summary>
    public HashSet<NormalizedPath> InstallRootPaths { get; } = [];

    /// <summary>F-078: DisplayIcon exe files.</summary>
    public HashSet<NormalizedPath> IconExecutables { get; } = [];

    /// <summary>F-078: the own uninstallers run without arguments.</summary>
    public HashSet<NormalizedPath> BareUninstallers { get; } = [];

    /// <summary>F-078: exe files of a command with arguments or a URI: a host of the removal, not a proof of ownership.</summary>
    public HashSet<NormalizedPath> ArgumentExecutables { get; } = [];

    public List<string> ProductCodes { get; } = [];

    public List<string> PackageFamilyNames { get; } = [];

    public List<RegistryPath> UninstallKeys { get; } = [];

    /// <summary>The first source of a path wins.</summary>
    public void AddRoot(NormalizedPath path, AnchorRootSource source)
    {
        if (source is not AnchorRootSource.ExecutableFolder)
        {
            InstallRootPaths.Add(path);
        }

        if (_rootPaths.Add(path))
        {
            Roots.Add(new AnchorRoot(path, source));
        }
    }

    /// <summary>BUG-P20-01: takes back a folder root and the executables lying directly in it.</summary>
    public void RemoveBorrowedFolder(NormalizedPath folder)
    {
        if (_rootPaths.Remove(folder))
        {
            Roots.RemoveAll(r => r.Path == folder);
        }

        foreach (var exe in Executables.Where(e => e.Parent == folder).ToList())
        {
            _executables.Remove(exe);
            Executables.Remove(exe);
        }
    }

    public void AddExecutable(NormalizedPath path)
    {
        if (_executables.Add(path))
        {
            Executables.Add(path);
        }
    }

    public void AddProductCode(string code)
    {
        if (_productCodes.Add(code))
        {
            ProductCodes.Add(code);
        }
    }

    public void AddPackage(string familyName)
    {
        if (_packages.Add(familyName))
        {
            PackageFamilyNames.Add(familyName);
        }
    }

    public void AddKey(RegistryPath key)
    {
        if (_keys.Add(key))
        {
            UninstallKeys.Add(key);
        }
    }
}

/// <summary>
/// F-027 FR-4..FR-7, FR-11: parses the data of one program into anchors. Sources = every registration + the merged data (patches of
/// MSI/Store live only there). Read-only: only GetEntry of the file system. Every refusal is logged with its reason.
/// </summary>
internal sealed class AnchorExtractor
{
    private readonly PathNormalizer _normalizer;
    private readonly IFileSystem _fileSystem;
    private readonly AnchorPathPolicy _policy;
    private readonly ILogger _log;
    private readonly NormalizedPath? _msiExec64;
    private readonly NormalizedPath? _msiExec32;
    private readonly string? _localAppData;
    private readonly Dictionary<NormalizedPath, FileSystemEntry?> _entries = [];

    public AnchorExtractor(PathNormalizer normalizer, ISystemEnvironment environment, IFileSystem fileSystem, AnchorPathPolicy policy, ILogger log)
    {
        _normalizer = normalizer;
        _fileSystem = fileSystem;
        _policy = policy;
        _log = log;
        if (environment.GetKnownFolder(KnownFolder.Windows) is { } windows)
        {
            _msiExec64 = normalizer.Normalize($@"{windows.TrimEnd('\\')}\System32\msiexec.exe", PathInputKind.Literal).Value;
            _msiExec32 = normalizer.Normalize($@"{windows.TrimEnd('\\')}\SysWOW64\msiexec.exe", PathInputKind.Literal).Value;
        }

        _localAppData = environment.GetKnownFolder(KnownFolder.LocalAppData);
    }

    /// <summary>Everything of the program: roots, exe, ProductCodes, PFN (unless <paramref name="includePackage"/> is false), Uninstall keys.</summary>
    public void Extract(InstalledProgram program, bool isTarget, AnchorSet into, bool includePackage = true)
    {
        foreach (var data in Sources(program))
        {
            ExtractData(program.Id, data, isTarget, into, includePackage);
        }

        foreach (var key in program.LinkedKeys.IsDefault ? [] : program.LinkedKeys)
        {
            var normalized = _normalizer.NormalizeRegistryKey(key, RegistryView.Registry64, PathInputKind.Literal);
            if (normalized.IsSuccess)
            {
                into.AddKey(normalized.Value);
            }
            else
            {
                _log.LogInformation("Anchors: {Program} key '{Key}' is not an anchor (S-19, {Reason}).", program.Id, key, normalized.Reason);
            }
        }
    }

    /// <summary>ProductCodes of every source (data + msiexec commands with a trusted msiexec): FR-9 b and the index.</summary>
    public IReadOnlyCollection<string> ProductCodesOf(InstalledProgram program)
    {
        var set = new AnchorSet();
        foreach (var data in Sources(program))
        {
            AddProductCodes(data, set);
        }

        return set.ProductCodes;
    }

    /// <summary>A raw root path (contributor, Text input) through S-19 and the policy; null with a log entry when refused.</summary>
    public NormalizedPath? AcceptRawRoot(ProgramId program, string? raw, RootKind kind, string field)
    {
        var path = Normalize(program, field, raw, isExpandable: true);
        return path is not null && Accept(program, field, path, kind) ? path : null;
    }

    /// <summary>FR-11, S-13: for a foreign root that is a junction/symbolic link with an absolute target — the normalized target too.
    /// P-11 safety O-2: the same for the nearest ancestor link of a foreign root (C:\Games → D:\Games protects D:\Games\Bar).
    /// Ancestor entries are cached for the whole build (one extractor per build).</summary>
    public void AddLinkTargets(ProgramId program, AnchorSet into)
    {
        foreach (var root in into.Roots.ToArray())
        {
            // The root itself, then its ancestors below the volume root: the nearest link wins.
            for (var depth = root.Path.Segments.Count; depth >= 1; depth--)
            {
                var path = root.Path.Prefix(depth);
                if (!TryGetEntry(path, program, out var entry))
                {
                    break;
                }

                if (entry?.ReparsePoint is not { } link)
                {
                    continue;
                }

                if (link is { Kind: ReparsePointKind.Junction or ReparsePointKind.SymbolicLink, Target: { } target } && PathIsAbsolute(target))
                {
                    var rest = string.Join('\\', root.Path.Segments.Skip(depth));
                    var raw = rest.Length == 0 ? target : $@"{target.TrimEnd('\\')}\{rest}";
                    var resolved = _normalizer.Normalize(raw, PathInputKind.Literal);
                    if (!resolved.IsSuccess)
                    {
                        _log.LogInformation("Anchors: target '{Target}' of link {Link} of {Program} is not a root (S-19, {Reason}).", raw, path, program, resolved.Reason);
                    }
                    else if (Accept(program, "link target", resolved.Value, RootKind.Foreign))
                    {
                        into.AddRoot(resolved.Value, into.InstallRootPaths.Contains(root.Path) ? AnchorRootSource.InstallLocation : root.Source);
                    }
                }

                break;
            }
        }
    }

    private bool TryGetEntry(NormalizedPath path, ProgramId program, out FileSystemEntry? entry)
    {
        lock (_entries)
        {
            if (_entries.TryGetValue(path, out entry))
            {
                return true;
            }
        }

        try
        {
            entry = _fileSystem.GetEntry(path.Value);
        }
        catch (SystemIoException e)
        {
            _log.LogInformation(e, "Anchors: link state of {Path} (foreign root of {Program}) is unknown ({Kind}); only the path is protected.", path, program, e.Kind);
            entry = null;
            return false;
        }

        lock (_entries)
        {
            _entries[path] = entry;
        }

        return true;
    }

    private static bool PathIsAbsolute(string path) =>
        PathSyntax.IsDriveRooted(path) || path.StartsWith(@"\\", StringComparison.Ordinal);

    private static IEnumerable<ProgramData> Sources(InstalledProgram program)
    {
        var registrations = program.Registrations.IsDefault ? [] : program.Registrations;
        foreach (var data in registrations)
        {
            yield return data;
        }

        if (!registrations.Contains(program.Data))
        {
            yield return program.Data;
        }
    }

    private void ExtractData(ProgramId program, ProgramData data, bool isTarget, AnchorSet into, bool includePackage)
    {
        var rootKind = isTarget ? RootKind.Target : RootKind.Foreign;
        var exeKind = isTarget ? RootKind.TargetExecutableFolder : RootKind.Foreign;

        // InstallLocation (FR-4, FR-6).
        if (data.InstallLocation is { } location && Normalize(program, "InstallLocation", location.Value, location.IsExpandable || !isTarget) is { } installPath)
        {
            var root = installPath;
            try
            {
                if (_fileSystem.GetEntry(installPath.Value) is { IsDirectory: false } file && root.Parent is { } parent)
                {
                    _log.LogDebug("Anchors: InstallLocation {Path} of {Program} is a file; its folder is the root (FR-6).", file.Path, program);
                    root = parent;
                }
            }
            catch (SystemIoException e)
            {
                _log.LogInformation(e, "Anchors: InstallLocation {Path} of {Program} cannot be read ({Kind}); kept as a path.", installPath, program, e.Kind);
            }

            if (Accept(program, "InstallLocation", root, rootKind))
            {
                into.AddRoot(root, AnchorRootSource.InstallLocation);
            }
        }

        // DisplayIcon: exe and its folder, only for *.exe (design decision 3).
        if (data.DisplayIcon is { } icon && UninstallCommand.IconFilePath(icon.Value) is { } iconFile)
        {
            if (iconFile.Trim('"', ' ').EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                var iconExe = Normalize(program, "DisplayIcon", iconFile, icon.IsExpandable || !isTarget);
                if (iconExe is not null)
                {
                    into.IconExecutables.Add(iconExe);
                }

                AddExecutable(program, "DisplayIcon", iconExe, exeKind, into);
            }
            else if (!isTarget && Normalize(program, "DisplayIcon", iconFile, isExpandable: true)?.Parent is { } iconFolder
                && Accept(program, "DisplayIcon folder", iconFolder, RootKind.Foreign))
            {
                // P-11 safety O-1: a foreign MSI program often has no InstallLocation and an .ico/.dll icon in its own folder — that
                // folder protects it (more foreign roots = more protection). %WINDIR%/Installer folders are refused by the policy (S-03).
                into.AddRoot(iconFolder, AnchorRootSource.ExecutableFolder);
            }
        }

        // UninstallString / QuietUninstallString (FR-5).
        foreach (var (field, command) in (ReadOnlySpan<(string, RegText?)>)[("UninstallString", data.UninstallString), ("QuietUninstallString", data.QuietUninstallString)])
        {
            if (command is { } text)
            {
                var exe = CommandExecutable(program, field, text, isTarget);
                AddExecutable(program, field, exe, exeKind, into);
                if (exe is not null && UriDelegation.IsMatch(text.Value))
                {
                    into.DelegatedExecutables.Add(exe);
                }

                if (isTarget && exe?.Parent is { } own && IsBareUninstaller(text.Value, exe))
                {
                    into.DedicatedUninstallerFolders.Add(own);
                }

                if (exe is not null)
                {
                    if (IsBareUninstaller(text.Value, exe))
                    {
                        into.BareUninstallers.Add(exe);
                    }
                    else if (!text.Value.Trim().Trim('"').EndsWith("\\" + exe.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        into.ArgumentExecutables.Add(exe);
                    }
                }
            }
        }

        AddProductCodes(data, into);

        // Store package data folder.
        if (includePackage && data.PackageFamilyName is { Length: > 0 } pfn)
        {
            AddPackage(program, pfn, rootKind, into);
        }
    }

    /// <summary>The command only hands the removal over to a launcher ("steam://uninstall/1").</summary>
    internal static bool IsUriDelegation(string command) => UriDelegation.IsMatch(command);

    /// <summary>A custom protocol in a command line; web and file addresses (feedback pages) do not count.</summary>
    private static readonly Regex UriDelegation = new(
        @"(?<![A-Za-z0-9+.\-])(?!(?:https?|file)://)[A-Za-z][A-Za-z0-9+.\-]*://",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static bool IsBareUninstaller(string command, NormalizedPath exe) =>
        exe.Name.StartsWith("unins", StringComparison.OrdinalIgnoreCase)
        && command.Trim().Trim('"').EndsWith("\\" + exe.Name, StringComparison.OrdinalIgnoreCase);

    private void AddExecutable(ProgramId program, string field, NormalizedPath? exe, RootKind kind, AnchorSet into)
    {
        if (exe?.Parent is not { } folder)
        {
            return;
        }

        // An exe inside a refused folder is not an anchor either (FR-7).
        if (Accept(program, field, folder, kind))
        {
            into.AddExecutable(exe);
            into.AddRoot(folder, AnchorRootSource.ExecutableFolder);
        }
    }

    /// <summary>Quoted — the quoted text; otherwise the shortest ".exe" prefix that is an existing file. Nothing — null.</summary>
    private NormalizedPath? CommandExecutable(ProgramId program, string field, RegText command, bool isTarget)
    {
        var text = command.Value.Trim();
        var candidates = UninstallCommand.ExecutableCandidates(text);
        if (text.StartsWith('"'))
        {
            return candidates.Count == 0 ? null : Normalize(program, field, candidates[0], command.IsExpandable || !isTarget);
        }

        foreach (var candidate in candidates)
        {
            var path = Normalize(program, field, candidate, command.IsExpandable || !isTarget, quiet: true);
            if (path is null)
            {
                continue;
            }

            try
            {
                if (_fileSystem.GetEntry(path.Value) is { IsDirectory: false })
                {
                    return path;
                }
            }
            catch (SystemIoException e)
            {
                _log.LogDebug(e, "Anchors: {Field} candidate {Path} of {Program} cannot be read ({Kind}).", field, path, program, e.Kind);
            }
        }

        if (candidates.Count > 0)
        {
            _log.LogInformation("Anchors: no existing executable in {Field} of {Program}: '{Command}' (FR-5).", field, program, text);
        }

        return null;
    }

    private void AddProductCodes(ProgramData data, AnchorSet into)
    {
        if (ParseGuid(data.ProductCode) is { } own)
        {
            into.AddProductCode(own);
        }

        foreach (var command in (ReadOnlySpan<RegText?>)[data.UninstallString, data.QuietUninstallString, data.ModifyPath])
        {
            if (command is { } text && MsiProductCodeRecognizer.RecognizeFromCommand(text.Value, IsTrustedMsiExec) is { } code
                && ParseGuid(code) is { } parsed)
            {
                into.AddProductCode(parsed);
            }
        }
    }

    /// <summary>P-08 safety O-3: a bare "msiexec[.exe]" or %WINDIR%\System32|SysWOW64\msiexec.exe.</summary>
    private bool IsTrustedMsiExec(string executable)
    {
        if (executable.IndexOfAny(['\\', '/', ':']) < 0)
        {
            return true; // the name check is done by the recognizer
        }

        var path = _normalizer.Normalize(executable, PathInputKind.Text);
        return path.IsSuccess && (path.Value.Equals(_msiExec64) || path.Value.Equals(_msiExec32));
    }

    private void AddPackage(ProgramId program, string familyName, RootKind kind, AnchorSet into)
    {
        if (familyName.IndexOfAny(['\\', '/']) >= 0 || familyName is "." or ".." || PathSyntax.CheckSegment(familyName) != PathRejectReason.None)
        {
            _log.LogInformation("Anchors: package family name '{Pfn}' of {Program} is not a path segment (S-19).", familyName, program);
            return;
        }

        into.AddPackage(familyName);
        if (_localAppData is null)
        {
            _log.LogWarning("Anchors: LocalAppData is unknown; no package data root for {Program}.", program);
            return;
        }

        var packageRoot = _normalizer.Normalize($@"{_localAppData.TrimEnd('\\')}\Packages\{familyName}", PathInputKind.Literal);
        if (packageRoot.IsSuccess && Accept(program, "PackageFamilyName", packageRoot.Value, kind))
        {
            into.AddRoot(packageRoot.Value, AnchorRootSource.PackageData);
        }
    }

    /// <summary>S-19: for TARGETS a REG_SZ with "%" is never expanded (design decision 3); REG_EXPAND_SZ — and every value of a FOREIGN
    /// program (more foreign roots = more protection, safety S1-2) — is expanded once by the normalizer; unexpanded stays a refusal.</summary>
    private NormalizedPath? Normalize(ProgramId program, string field, string? raw, bool isExpandable, bool quiet = false)
    {
        if (!isExpandable && raw is not null && raw.Contains('%', StringComparison.Ordinal))
        {
            _log.LogInformation("Anchors: {Program} {Field} '{Value}' is not an anchor (S-19, {Reason}).", program, field, raw, PathRejectReason.UnexpandedVariable);
            return null;
        }

        var result = _normalizer.Normalize(raw, PathInputKind.Text);
        if (result.IsSuccess)
        {
            return result.Value;
        }

        if (!quiet)
        {
            _log.LogInformation("Anchors: {Program} {Field} '{Value}' is not an anchor (S-19, {Reason}).", program, field, raw, result.Reason);
        }

        return null;
    }

    private bool Accept(ProgramId program, string field, NormalizedPath path, RootKind kind)
    {
        if (_policy.Check(path, kind) is not { } reason)
        {
            return true;
        }

        _log.LogInformation("Anchors: {Program} {Field} {Path} is not a root ({Reason}).", program, field, path, reason);
        return false;
    }

    private static string? ParseGuid(string? value) =>
        value is not null && Guid.TryParse(value.Trim(), out var guid) ? guid.ToString("B").ToUpperInvariant() : null;
}
