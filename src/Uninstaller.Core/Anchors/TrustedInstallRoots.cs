using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Anchors;

/// <summary>
/// The roots of a program (its InstallLocation of every registration) that clearly belong to it — named after the program, or the
/// folder of its DisplayIcon exe (an approximation of F-027 FR-8; the provider still requires a Full root of the index). Shared by the
/// anchor contributors that read a file in the root BEFORE the uninstall (F-072, F-070). Read-only apart from one GetEntry per location.
/// </summary>
internal sealed class TrustedInstallRoots(IFileSystem fileSystem, PathNormalizer normalizer)
{
    /// <summary>The roots that look trusted; <paramref name="onUntrusted"/> gets the others (for the log).</summary>
    public List<NormalizedPath> Roots(InstalledProgram program, CatalogSnapshot snapshot, Action<NormalizedPath>? onUntrusted = null)
    {
        var data = program.Registrations.IsDefault ? [program.Data] : program.Registrations.Add(program.Data);
        var others = snapshot.Programs.Where(p => p.Id != program.Id).Select(p => p.Data.Publisher).ToArray();
        var name = NameProfile.Create(program.Data.DisplayName, program.Data.Publisher, others);
        var icons = data.Select(d => IconFile(d.DisplayIcon)).Where(p => p is not null).ToList();
        var result = new List<NormalizedPath>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var location in data.Select(d => d.InstallLocation).Where(l => l is not null))
        {
            if (Root(location!.Value) is not { } root || !seen.Add(root.Value))
            {
                continue;
            }

            if (LooksTrusted(name, root, icons!))
            {
                result.Add(root);
            }
            else
            {
                onUntrusted?.Invoke(root);
            }
        }

        return result;
    }

    /// <summary><see cref="Roots"/> plus the folders of the DisplayIcon exe: an entry of electron-builder has no InstallLocation.</summary>
    public List<NormalizedPath> RootsAndIconFolders(InstalledProgram program, CatalogSnapshot snapshot)
    {
        var data = program.Registrations.IsDefault ? [program.Data] : program.Registrations.Add(program.Data);
        var folders = data.Select(d => IconFile(d.DisplayIcon)?.Parent).OfType<NormalizedPath>().Where(f => !f.IsVolumeRoot);
        return [.. Roots(program, snapshot).Concat(folders).Distinct()];
    }

    private static bool LooksTrusted(NameProfile name, NormalizedPath root, List<NormalizedPath?> icons)
    {
        var match = name.Match(root.Name, NameSubject.Directory);
        return match.Kind == NameMatchKind.ExactProgramName
            || (match.Kind == NameMatchKind.Token && match.MatchedTokens.Any(t => name.ProgramTokens.Contains(t, StringComparer.OrdinalIgnoreCase)))
            || icons.Any(icon => icon is { } i && i.Parent is { } folder && folder.Equals(root));
    }

    /// <summary>The exe of DisplayIcon: <c>"C:\x\a.exe",0</c> or <c>C:\x\a.exe,0</c>.</summary>
    private NormalizedPath? IconFile(RegText? icon)
    {
        if (icon is not { } value || string.IsNullOrWhiteSpace(value.Value) || (!value.IsExpandable && value.Value.Contains('%', StringComparison.Ordinal)))
        {
            return null;
        }

        var text = value.Value.Trim();
        if (text.StartsWith('"') && text.IndexOf('"', 1) is > 0 and var close)
        {
            text = text[1..close];
        }
        else if (text.LastIndexOf(',') is > 0 and var comma && int.TryParse(text.AsSpan(comma + 1), out _))
        {
            text = text[..comma];
        }

        var path = normalizer.Normalize(text, PathInputKind.Text);
        return path.IsSuccess ? path.Value : null;
    }

    /// <summary>The same reading of InstallLocation as the anchors (S-19: "%" of a plain string is not expanded); a file means its folder.</summary>
    private NormalizedPath? Root(RegText location)
    {
        if (!location.IsExpandable && location.Value.Contains('%', StringComparison.Ordinal))
        {
            return null;
        }

        var path = normalizer.Normalize(location.Value, PathInputKind.Text);
        if (!path.IsSuccess)
        {
            return null;
        }

        try
        {
            return fileSystem.GetEntry(path.Value.Value) is { IsDirectory: false } ? path.Value.Parent : path.Value;
        }
        catch (SystemIoException)
        {
            return path.Value;
        }
    }
}
