using System.Text.Json;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Packages;

/// <summary>
/// F-091: Scoop. Apps of the user live in "&lt;root&gt;\apps\&lt;app&gt;\current" (a link to the version folder). Its script lies in a folder the
/// user can change, so it is started only WITHOUT administrator rights. The data Scoop keeps on purpose ("persist") is never touched.
/// Apps installed for all users are shown, but not removed: their removal needs that script to run elevated.
/// </summary>
public sealed class ScoopTool(IFileSystem files, ISystemEnvironment environment, ILogger<ScoopTool> log) : IPackageTool
{
    public const string ToolId = "scoop";

    /// <summary>"scoop uninstall scoop" removes Scoop with all its apps.</summary>
    private const string Itself = "scoop";

    /// <summary>The mark of an app installed for all users in the program id.</summary>
    public const string GlobalPrefix = "global.";

    private static readonly string[] Folders = ["apps", "shims", "persist", "buckets", "modules"];

    public string Id => ToolId;

    public InstallerType InstallerType => InstallerType.Scoop;

    public bool IsInstalled() => new[] { Root(), GlobalRoot() }.OfType<string>().Any(HasApps);

    public IReadOnlyList<string> ProtectedRoots() =>
        [.. new[] { Root(), GlobalRoot() }.OfType<string>().SelectMany(root => Folders.Select(f => root + @"\" + f))];

    public IReadOnlyList<InstalledPackage> ReadPackages(CancellationToken ct)
    {
        var result = new List<InstalledPackage>();
        foreach (var (root, global) in new[] { (Root(), false), (GlobalRoot(), true) })
        {
            if (root is null || !HasApps(root))
            {
                continue;
            }

            foreach (var app in files.EnumerateDirectory(root + @"\apps"))
            {
                ct.ThrowIfCancellationRequested();
                if (!app.IsDirectory || app.IsReparsePoint || app.Name.Equals(Itself, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!PackageId.IsValid(app.Name) || (!global && app.Name.StartsWith(GlobalPrefix, StringComparison.OrdinalIgnoreCase)))
                {
                    log.LogInformation("Scoop: {App} is not a plain app name; it is not listed.", app.Name);
                    continue;
                }

                var (version, home) = ReadManifest(app.Path);
                result.Add(new InstalledPackage(global ? GlobalPrefix + app.Name : app.Name, app.Name, version, app.Path, home, Managed: !global));
            }
        }

        return result;
    }

    /// <summary>By the folder the app was shown with: the config may name another root by now.</summary>
    public bool IsPresent(string packageId, string? folder)
    {
        if (folder is null || Path.GetDirectoryName(folder) is not { } apps || files.GetEntry(apps) is not { IsDirectory: true, IsReparsePoint: false })
        {
            throw new SystemIoException(IoErrorKind.NotFound, folder ?? packageId, "The folder of the Scoop apps is not there.");
        }

        return files.GetEntry(folder) is not null;
    }

    public (PackageCommand? Command, NativeReason? Refusal) Prepare(InstalledPackage package, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(package);
        if (!package.Managed)
        {
            return (null, NativeReason.PackageForAllUsers);
        }

        if (!PackageId.IsValid(package.Id) || package.Id.Equals(Itself, StringComparison.OrdinalIgnoreCase))
        {
            return (null, NativeReason.VerificationFailed);
        }

        if (Root() is not { } root || environment.GetKnownFolder(KnownFolder.Windows) is not { } windows)
        {
            return (null, NativeReason.PackageToolNotFound);
        }

        var script = root + @"\apps\scoop\current\bin\scoop.ps1";
        var shell = windows + @"\System32\WindowsPowerShell\v1.0\powershell.exe";
        try
        {
            return files.GetEntry(script) is { IsDirectory: false } && files.GetEntry(shell) is { IsDirectory: false }
                ? (new PackageCommand(shell, $"-NoProfile -ExecutionPolicy Bypass -File \"{script}\" uninstall {package.Id}", Elevated: false), null)
                : (null, NativeReason.PackageToolNotFound);
        }
        catch (SystemIoException e)
        {
            log.LogWarning(e, "Scoop: its script cannot be checked.");
            return (null, NativeReason.CheckError);
        }
    }

    /// <summary>The order of Scoop itself: the SCOOP variable, "root_path" of its config, "scoop" in the profile.</summary>
    private string? Root() => RootOf("SCOOP", "root_path", KnownFolder.UserProfile);

    private string? GlobalRoot() => RootOf("SCOOP_GLOBAL", "global_path", KnownFolder.ProgramData);

    /// <summary>Null — unknown. A value that is set but cannot be used (a network path) is not replaced by the default folder: Scoop itself
    /// would use that value.</summary>
    private string? RootOf(string variable, string setting, KnownFolder byDefault) =>
        (Variable(variable) ?? Configured(setting)) is { } named ? CleanRoot(named)
        : environment.GetKnownFolder(byDefault) is { } folder ? CleanRoot(folder + @"\scoop") : null;

    private string? Variable(string name)
    {
        var text = environment.ExpandEnvironmentVariables($"%{name}%");
        return text == $"%{name}%" || string.IsNullOrWhiteSpace(text) ? null : text;
    }

    /// <summary>A config that is there but cannot be read is an exception: the root would silently become another one.</summary>
    private string? Configured(string name)
    {
        var config = Variable("XDG_CONFIG_HOME")
            ?? (environment.GetKnownFolder(KnownFolder.UserProfile) is { } profile ? profile + @"\.config" : null);
        if (CleanRoot(config) is not { } folder)
        {
            return null;
        }

        var file = folder + @"\scoop\config.json";
        try
        {
            return ReadProperty(file, name);
        }
        catch (JsonException e)
        {
            throw new SystemIoException(IoErrorKind.Other, file, "The config of Scoop cannot be read.", innerException: e);
        }
    }

    private bool HasApps(string root) => files.GetEntry(root + @"\apps") is { IsDirectory: true, IsReparsePoint: false };

    /// <summary>A plain drive path without quotes; anything else is not trusted as a root.</summary>
    private static string? CleanRoot(string? raw)
    {
        var path = raw?.Trim().Replace('/', '\\').TrimEnd('\\');
        return path is { Length: > 2 } && PathSyntax.IsDriveRooted(path + @"\") && !path.Contains('"')
            && path[3..].Split('\\').All(s => PathSyntax.CheckSegment(s) == PathRejectReason.None) ? path : null;
    }

    private (string? Version, string? Home) ReadManifest(string appFolder)
    {
        var manifest = appFolder + @"\current\manifest.json";
        return (ReadJson(manifest, "version"), ReadJson(manifest, "homepage"));
    }

    /// <summary>A string property of a small JSON file; null when the file or the property is missing or unreadable.</summary>
    private string? ReadJson(string path, string property)
    {
        try
        {
            return ReadProperty(path, property);
        }
        catch (Exception e) when (e is SystemIoException or JsonException)
        {
            log.LogInformation(e, "Scoop: {File} cannot be read.", path);
            return null;
        }
    }

    private string? ReadProperty(string path, string property)
    {
        if (files.GetEntry(path) is not { IsDirectory: false, Length: < 4 << 20 })
        {
            return null;
        }

        using var json = JsonDocument.Parse(files.ReadAllBytes(path).AsMemory().TrimStart("\uFEFF"u8.ToArray()),
            new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String && value.GetString() is { Length: > 0 and < 1000 } text ? text : null;
    }
}
