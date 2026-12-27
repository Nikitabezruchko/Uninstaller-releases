using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Registry;

namespace Uninstaller.Core.Uninstall;

internal sealed record ResolvedUninstallCommand(string Executable, string Arguments);

internal sealed class UninstallCommandParser(IFileSystem files, ISystemEnvironment environment)
{
    private readonly PathNormalizer _normalizer = new(environment, files);

    internal bool IsSameExecutable(string? path, ResolvedUninstallCommand command) =>
        _normalizer.Normalize(path, PathInputKind.Text).Value is { } normalized
        && normalized.Value.Equals(command.Executable, StringComparison.OrdinalIgnoreCase);

    internal NativeReason? Parse(InstalledProgram program, out ResolvedUninstallCommand? command)
    {
        command = null;
        if (program.SourceId != RegistryProgramSource.SourceId || program.Data.InstallerType is InstallerType.Msi or InstallerType.Store
            || program.Data.WindowsInstaller || program.Data.ProductCode is not null)
        {
            return NativeReason.UnsupportedSource;
        }

        var raw = program.Data.UninstallString?.Value;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return NativeReason.MissingCommand;
        }

        try
        {
            // Validate each token before an empty expansion can collapse a directory segment.
            var text = _normalizer.ExpandVariables(raw.Trim())?.TrimEnd();
            if (text is null)
            {
                return NativeReason.UnexpandedPath;
            }

            if (text.Length == 0 || char.IsWhiteSpace(text[0]) || raw.Contains('\0') || text.Contains('\0'))
            {
                return NativeReason.InvalidFormat;
            }

            if (text[0] == '"')
            {
                var end = text.IndexOf('"', 1);
                return end <= 1 ? NativeReason.InvalidFormat
                    : Resolve(text[1..end], text[(end + 1)..].TrimStart(), out command);
            }

            var space = text.IndexOf(' ');
            var first = space < 0 ? text : text[..space];
            if (IsSimple(first) && !first.Contains('.'))
            {
                return Resolve(first, text[first.Length..].TrimStart(), out command);
            }

            // Only explicit .exe boundaries are candidates. Never probe "C:\Program.exe"
            // as a shortcut for "C:\Program Files\...".
            NativeReason? failure = null;
            for (var end = 4; end <= text.Length; end++)
            {
                if ((end == text.Length || text[end] == ' ')
                    && text.AsSpan(end - 4, 4).Equals(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    var reason = Resolve(text[..end], text[end..].TrimStart(), out command);
                    if (reason is null)
                    {
                        return null;
                    }

                    failure ??= reason;
                }
            }

            return failure ?? NativeReason.UnsupportedType;
        }
        catch (SystemIoException)
        {
            return NativeReason.CheckError; // unreadable is not "absent" (F-057)
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return NativeReason.MissingFile;
        }
    }

    private static bool IsSimple(string path) => path.IndexOfAny(['\\', '/', ':']) < 0;

    private NativeReason? Resolve(string path, string arguments, out ResolvedUninstallCommand? command)
    {
        command = null;
        if (path.Contains('"') || string.IsNullOrWhiteSpace(path))
        {
            return NativeReason.InvalidFormat;
        }

        if (IsSimple(path))
        {
            if (!path.Contains('.'))
            {
                path += ".exe";
            }

            if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            {
                return NativeReason.UnsupportedType;
            }

            if (environment.GetKnownFolder(KnownFolder.Windows) is not { } windows || !Path.IsPathFullyQualified(windows))
            {
                return NativeReason.CheckError;
            }

            var system = Path.Combine(windows, "System32", path);
            path = Exists(system) ? system : Path.Combine(windows, path);
        }
        else if (!Path.IsPathFullyQualified(path))
        {
            return NativeReason.RelativePath;
        }

        if (!path.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return NativeReason.UnsupportedType;
        }

        var full = _normalizer.Normalize(path, PathInputKind.Literal).Value;
        if (full is null || !full.Value.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !Exists(full.Value))
        {
            return NativeReason.MissingFile;
        }

        command = new(full.Value, arguments);
        return null;
    }

    private bool Exists(string path) => files.GetEntry(path) is { IsDirectory: false };
}
