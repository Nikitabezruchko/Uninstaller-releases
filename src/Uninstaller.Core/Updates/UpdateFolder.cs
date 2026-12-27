using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Storage;

namespace Uninstaller.Core.Updates;

/// <summary>
/// "%ProgramData%\Uninstaller\updates" (ADR-016 p.5). The ONLY code of the feature that deletes: its own packages, one level,
/// regular files matching the name pattern, never a link, never recursively (S-03, S-13). A folder that is not ours is neither
/// used nor repaired.
/// </summary>
public sealed partial class UpdateFolder(IFileSystem files, DataDirectory data, ILogger<UpdateFolder> log)
{
    public const string FolderName = "updates";
    private const string AdministratorsSid = "S-1-5-32-544";
    private const string SystemSid = "S-1-5-18";
    private readonly Lock _gate = new();
    private string? _claimed;

    public string Root => data.RootPath + "\\" + FolderName;

    public string FileFor(AppVersion version) => Root + "\\" + $"Uninstaller-setup-{version}.exe";

    /// <summary>Creates the protected folder, or checks an existing one. False — write and start nothing.</summary>
    public bool Prepare()
    {
        try
        {
            if (!data.TryPrepare())
            {
                return false;
            }

            var root = Root;
            if (files.GetEntry(root) is null)
            {
                try
                {
                    files.CreateNewProtectedDirectory(root, grantUsersRead: true);
                    return true;
                }
                catch (SystemIoException e) when (e.Kind == IoErrorKind.AlreadyExists)
                {
                    // created meanwhile: checked below
                }
            }

            return IsTrusted(root);
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogWarning(e, "The updates folder cannot be prepared.");
            return false;
        }
    }

    /// <summary>The package being downloaded or ready in this run: <see cref="Clean"/> leaves it alone, whenever it runs.</summary>
    public void Claim(string path)
    {
        lock (_gate)
        {
            _claimed = path;
        }
    }

    /// <summary>True if the folder holds nothing but <paramref name="path"/>. Throws if it cannot be listed.</summary>
    public bool HoldsOnly(string path) =>
        files.EnumerateDirectory(Root).All(entry => string.Equals(entry.Path, path, StringComparison.OrdinalIgnoreCase));

    /// <summary>Deletes the downloaded packages except <paramref name="keep"/> and the claimed one. Busy ones (a running
    /// installer) stay.</summary>
    public void Clean(string? keep = null)
    {
        try
        {
            if (!data.TryPrepare() || files.GetEntry(Root) is null || !IsTrusted(Root))
            {
                return;
            }

            lock (_gate)
            {
                foreach (var entry in files.EnumerateDirectory(Root))
                {
                    if (!entry.IsDirectory && !entry.IsReparsePoint && PackageName().IsMatch(entry.Name)
                        && !string.Equals(entry.Path, keep, StringComparison.OrdinalIgnoreCase)
                        && !string.Equals(entry.Path, _claimed, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(entry.Path);
                    }
                }
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogInformation(e, "Old update packages cannot be listed.");
        }
    }

    /// <summary>Deletes one own package file; anything else is left alone. Failures are only logged.</summary>
    public void Delete(string path)
    {
        var name = path[(path.LastIndexOf('\\') + 1)..];
        if (PackageName().IsMatch(name) && string.Equals(path, Root + "\\" + name, StringComparison.OrdinalIgnoreCase))
        {
            TryDelete(path);
        }
    }

    private void TryDelete(string path)
    {
        try
        {
            if (files.GetEntry(path) is { IsDirectory: false, IsReparsePoint: false })
            {
                files.DeleteFile(path);
            }
        }
        catch (SystemIoException e)
        {
            log.LogInformation(e, "The update package {Path} stays: {Reason}", path, e.Kind);
        }
    }

    private bool IsTrusted(string root)
    {
        if (files.GetEntry(root) is { IsDirectory: true, IsReparsePoint: false }
            && files.GetEntrySecurity(root) is { OwnerSid: SystemSid or AdministratorsSid, OnlyAdministratorsCanWrite: true })
        {
            return true;
        }

        log.LogError("The folder {Path} is a link, a file or writable by others; updates do not use it.", root);
        return false;
    }

    [GeneratedRegex(@"^Uninstaller-setup-[0-9]+\.[0-9]+\.[0-9]+\.exe\z", RegexOptions.CultureInvariant)]
    private static partial Regex PackageName();
}
