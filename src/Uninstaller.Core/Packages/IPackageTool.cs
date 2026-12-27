using Uninstaller.Core.Programs;
using Uninstaller.Core.Uninstall;

namespace Uninstaller.Core.Packages;

/// <summary>One installed package of a package manager as it is on the disk.</summary>
/// <param name="Id">The package id, checked by <see cref="PackageId"/>: it becomes an argument of a command.</param>
/// <param name="Folder">The folder of the package; null — unknown.</param>
/// <param name="Managed">False — shown, but its removal is refused (a Scoop app installed for all users).</param>
public sealed record InstalledPackage(string Id, string DisplayName, string? Version, string? Folder, string? HomePage, bool Managed = true);

/// <summary>The verified command that removes a package. <paramref name="Elevated"/>: false — only without administrator rights.</summary>
public sealed record PackageCommand(string Executable, string Arguments, bool Elevated);

/// <summary>
/// F-091: a package manager (Scoop, Chocolatey) — reads its folders and names the command that removes a package. Nothing is started or
/// changed here. Only the manager removes its packages: the application never deletes the folder of a package instead of it.
/// </summary>
public interface IPackageTool
{
    /// <summary>"scoop" | "chocolatey": the source id, the prefix of the program id and the id of the holder of its folders.</summary>
    string Id { get; }

    InstallerType InstallerType { get; }

    /// <summary>"Cannot tell" is an exception.</summary>
    bool IsInstalled();

    /// <summary>Folders with the packages, settings and data of the manager, whether they exist or not: foreign for every program (S-05).</summary>
    IReadOnlyList<string> ProtectedRoots();

    /// <summary>The packages to show. An unreadable folder is an exception: the source is marked as failed.</summary>
    IReadOnlyList<InstalledPackage> ReadPackages(CancellationToken ct);

    /// <summary>Whether the package is still there. <paramref name="folder"/> is the one it was shown with. Absence needs a proof: the folder
    /// of all packages must be there now. "Cannot tell" (a disconnected drive, an unreadable folder) is an exception.</summary>
    bool IsPresent(string packageId, string? folder);

    /// <summary>The command, or why there is none. The same answer is used for the confirmation and right before the start.</summary>
    (PackageCommand? Command, NativeReason? Refusal) Prepare(InstalledPackage package, CancellationToken ct);
}

/// <summary>Package ids become arguments of a command: only plain names pass.</summary>
public static class PackageId
{
    /// <summary>[A-Za-z0-9_.-], 1…100 characters, the first is a letter or a digit (an option never starts so).</summary>
    public static bool IsValid(string? id) =>
        id is { Length: >= 1 and <= 100 } && char.IsAsciiLetterOrDigit(id[0]) && id[^1] != '.'
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '.' or '-');
}
