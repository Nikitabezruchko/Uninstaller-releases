using System.Xml;
using System.Xml.Linq;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Launchers;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Packages;

/// <summary>
/// F-091: Chocolatey. A package is a folder "lib\&lt;id&gt;" with "&lt;id&gt;.nuspec". A package whose program has a live Uninstall entry (Chocolatey
/// records those keys itself) is already in the list and is not shown twice; names are never compared. choco.exe runs elevated, so it is
/// started only if everything it executes can be changed by administrators alone.
/// </summary>
public sealed class ChocolateyTool(IFileSystem files, IRegistry registry, ISystemEnvironment environment, ILogger<ChocolateyTool> log) : IPackageTool
{
    public const string ToolId = "chocolatey";
    private const int MaxCheckedEntries = 20_000;
    private const string UninstallMark = @"\CurrentVersion\Uninstall\";

    /// <summary>"chocolatey" is the manager itself, "all" is a word of its command line that means every package.</summary>
    private static readonly HashSet<string> Reserved = new(StringComparer.OrdinalIgnoreCase) { "chocolatey", "all" };

    /// <summary>"git" only depends on "git.install" or "git.portable": the pair is one program for the user.</summary>
    private static readonly string[] PartSuffixes = [".install", ".portable", ".app", ".commandline", ".tool"];

    private static readonly HashSet<string> TrustedOwners = new(StringComparer.OrdinalIgnoreCase)
    {
        "S-1-5-18", "S-1-5-32-544", "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464",
    };

    private sealed record Spec(string Id, string Title, string? Version, string? Home, string Folder, HashSet<string> Dependencies);

    public string Id => ToolId;

    public InstallerType InstallerType => InstallerType.Chocolatey;

    public bool IsInstalled() => InstalledRoot() is not null;

    public IReadOnlyList<string> ProtectedRoots() => environment.GetKnownFolder(KnownFolder.ProgramData) is null ? [] : [Root()];

    public IReadOnlyList<InstalledPackage> ReadPackages(CancellationToken ct)
    {
        if (InstalledRoot() is not { } root)
        {
            return [];
        }

        var specs = ReadSpecs(root, ct);
        var live = specs.Values.Where(s => HasLiveEntry(root, s.Id, ct)).Select(s => s.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var result = new List<InstalledPackage>();
        foreach (var spec in specs.Values)
        {
            // A package another one needs cannot be removed before it; the part of a pair goes with its pair.
            var needed = specs.Values.Any(other => other != spec && other.Dependencies.Contains(spec.Id));
            if (needed || IsHelper(spec.Id) || live.Contains(spec.Id) || PartOf(spec, specs) is { } part && live.Contains(part.Id))
            {
                continue;
            }

            result.Add(new InstalledPackage(spec.Id, spec.Title, spec.Version, (PartOf(spec, specs) ?? spec).Folder, spec.Home));
        }

        return result;
    }

    /// <summary>Of a pair ("git" + "git.install") the folder shown is the one of the part: the pair is gone when both are.</summary>
    public bool IsPresent(string packageId, string? folder)
    {
        var lib = Lib(Root());
        if (files.GetEntry(lib) is not { IsDirectory: true, IsReparsePoint: false })
        {
            throw new SystemIoException(IoErrorKind.NotFound, lib, "The folder of the Chocolatey packages is not there.");
        }

        return files.GetEntry(lib + @"\" + packageId) is not null || (folder is not null && files.GetEntry(folder) is not null);
    }

    public (PackageCommand? Command, NativeReason? Refusal) Prepare(InstalledPackage package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!PackageId.IsValid(package.Id) || Reserved.Contains(package.Id))
        {
            return (null, NativeReason.VerificationFailed);
        }

        try
        {
            if (InstalledRoot() is not { } root)
            {
                return (null, NativeReason.PackageToolNotFound);
            }

            // A variable of the user must not send choco.exe to another folder.
            var configured = environment.ExpandEnvironmentVariables("%ChocolateyInstall%");
            if (configured != "%ChocolateyInstall%" && !configured.Trim().TrimEnd('\\').Equals(root, StringComparison.OrdinalIgnoreCase))
            {
                return (null, NativeReason.PackageToolUnsafe);
            }

            var specs = ReadSpecs(root, ct);
            if (!specs.TryGetValue(package.Id, out var spec))
            {
                return (null, NativeReason.VerificationFailed);
            }

            var part = PartOf(spec, specs);
            // ".chocolatey" too: the automatic uninstaller of choco runs the command stored there.
            var folders = new List<string>
            {
                root + @"\helpers", root + @"\extensions", root + @"\hooks", root + @"\config", root + @"\tools", root + @"\.chocolatey", spec.Folder,
            };
            if (part is not null)
            {
                folders.Add(part.Folder);
            }

            if (!IsTrusted(root, ct, folders))
            {
                return (null, NativeReason.PackageToolUnsafe);
            }

            var ids = part is null ? spec.Id : $"{spec.Id} {part.Id}";
            return (new PackageCommand(root + @"\choco.exe", $"uninstall {ids} -y --no-progress", Elevated: true), null);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Chocolatey: its folder cannot be checked.");
            return (null, NativeReason.CheckError);
        }
    }

    /// <summary>Only the default folder: any other one is not known to be closed for ordinary users.</summary>
    private string Root() => (environment.GetKnownFolder(KnownFolder.ProgramData) ?? throw new SystemIoException(IoErrorKind.Other, "ProgramData is unknown.")) + @"\chocolatey";

    private static string Lib(string root) => root + @"\lib";

    private string? InstalledRoot()
    {
        if (environment.GetKnownFolder(KnownFolder.ProgramData) is null)
        {
            return null;
        }

        var root = Root();
        return files.GetEntry(root) is { IsDirectory: true, IsReparsePoint: false } && files.GetEntry(root + @"\choco.exe") is { IsDirectory: false, IsReparsePoint: false }
            && files.GetEntry(Lib(root)) is { IsDirectory: true, IsReparsePoint: false } ? root : null;
    }

    private static bool IsHelper(string id) =>
        Reserved.Contains(id) || id.StartsWith("chocolatey-", StringComparison.OrdinalIgnoreCase) || id.StartsWith("KB", StringComparison.Ordinal)
        || id.EndsWith(".extension", StringComparison.OrdinalIgnoreCase) || id.EndsWith(".template", StringComparison.OrdinalIgnoreCase)
        || id.EndsWith(".hook", StringComparison.OrdinalIgnoreCase);

    /// <summary>The only installed "id.install" / "id.portable"… that <paramref name="spec"/> needs and nobody else does.</summary>
    private static Spec? PartOf(Spec spec, Dictionary<string, Spec> specs)
    {
        var parts = PartSuffixes.Select(s => spec.Id + s).Where(spec.Dependencies.Contains).Select(id => specs.GetValueOrDefault(id)).OfType<Spec>()
            .Where(p => !specs.Values.Any(other => other != spec && other.Dependencies.Contains(p.Id))).ToList();
        return parts.Count == 1 ? parts[0] : null;
    }

    private Dictionary<string, Spec> ReadSpecs(string root, CancellationToken ct)
    {
        var result = new Dictionary<string, Spec>(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in files.EnumerateDirectory(Lib(root)))
        {
            ct.ThrowIfCancellationRequested();
            if (!folder.IsDirectory || folder.IsReparsePoint || !PackageId.IsValid(folder.Name))
            {
                continue;
            }

            if (ReadXml($@"{folder.Path}\{folder.Name}.nuspec") is not { } xml)
            {
                continue;
            }

            string? Text(string name) =>
                xml.Descendants().FirstOrDefault(e => e.Name.LocalName == name && e.Parent?.Name.LocalName == "metadata")?.Value.Trim() is { Length: > 0 and < 1000 } text ? text : null;
            if (!string.Equals(Text("id"), folder.Name, StringComparison.OrdinalIgnoreCase))
            {
                log.LogInformation("Chocolatey: the package in {Folder} has another id; it is not listed.", folder.Path);
                continue;
            }

            var dependencies = xml.Descendants().Where(e => e.Name.LocalName == "dependency").Select(e => e.Attribute("id")?.Value).OfType<string>();
            result[folder.Name] = new Spec(folder.Name, Text("title") ?? folder.Name, Text("version"), Text("projectUrl"), folder.Path,
                dependencies.ToHashSet(StringComparer.OrdinalIgnoreCase));
        }

        return result;
    }

    /// <summary>".chocolatey\&lt;id&gt;.&lt;version&gt;\.registry" lists the Uninstall keys the installer of the package created.</summary>
    private bool HasLiveEntry(string root, string id, CancellationToken ct)
    {
        var info = root + @"\.chocolatey";
        if (files.GetEntry(info) is not { IsDirectory: true, IsReparsePoint: false })
        {
            return false;
        }

        foreach (var folder in files.EnumerateDirectory(info))
        {
            ct.ThrowIfCancellationRequested();
            if (!folder.IsDirectory || folder.IsReparsePoint || folder.Name.Length <= id.Length + 1 || !char.IsAsciiDigit(folder.Name[id.Length + 1])
                || !folder.Name.StartsWith(id + ".", StringComparison.OrdinalIgnoreCase) || ReadXml(folder.Path + @"\.registry") is not { } snapshot)
            {
                continue;
            }

            foreach (var path in snapshot.Descendants().Where(e => e.Name.LocalName == "KeyPath").Select(e => e.Value.Trim()))
            {
                var mark = path.IndexOf(UninstallMark, StringComparison.OrdinalIgnoreCase);
                var name = mark < 0 ? string.Empty : path[(mark + UninstallMark.Length)..];
                if (name.Length > 0 && !name.Contains('\\') && ProviderReads.FindUninstallKey(registry, name) is not null)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private XDocument? ReadXml(string path)
    {
        try
        {
            if (files.GetEntry(path) is not { IsDirectory: false, IsReparsePoint: false, Length: < 16 << 20 })
            {
                return null;
            }

            using var stream = new MemoryStream(files.ReadAllBytes(path));
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            return XDocument.Load(reader);
        }
        catch (Exception e) when (e is XmlException or SystemIoException { Kind: IoErrorKind.NotFound })
        {
            log.LogInformation(e, "Chocolatey: {File} cannot be read.", path);
            return null;
        }
    }

    /// <summary>Everything choco.exe runs or reads its orders from: only administrators can change it, and there are no links. Unknown = not trusted.</summary>
    private bool IsTrusted(string root, CancellationToken ct, IEnumerable<string> folders)
    {
        if (!IsClosed(root) || !IsClosed(Lib(root))
            || files.EnumerateDirectory(root).Any(f => !f.IsDirectory && (f.IsReparsePoint || !IsClosed(f.Path))))
        {
            return false;
        }

        var left = MaxCheckedEntries;
        foreach (var folder in folders)
        {
            if (files.GetEntry(folder) is not { } entry)
            {
                continue; // the root is closed: nobody else can create it
            }

            if (!entry.IsDirectory || entry.IsReparsePoint || !IsClosed(folder))
            {
                return false;
            }

            foreach (var item in files.EnumerateRecursive(folder))
            {
                ct.ThrowIfCancellationRequested();
                if (--left < 0 || item.ContentError is not null || item.IsReparsePoint || !IsClosed(item.Path))
                {
                    log.LogWarning("Chocolatey: {Path} can be changed by others or cannot be checked; choco.exe is not started.", item.Path);
                    return false;
                }
            }
        }

        return true;
    }

    private bool IsClosed(string path) =>
        files.GetEntrySecurity(path) is { OnlyTrustedCanChange: true } security && TrustedOwners.Contains(security.OwnerSid);
}
