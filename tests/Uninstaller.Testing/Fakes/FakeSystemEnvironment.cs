using System.Text;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Testing.Fakes;

/// <summary>In-memory <see cref="ISystemEnvironment"/> (FR-19): variables, known folders, volumes, process user SID.</summary>
public sealed class FakeSystemEnvironment : ISystemEnvironment
{
    /// <summary>SID of the process user unless set otherwise; also the default of <see cref="FakeRegistry"/>.</summary>
    public const string DefaultCurrentUserSid = "S-1-5-21-1000-1000-1000-1001";

    private readonly Lock _gate = new();
    private readonly Dictionary<string, string> _variables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<KnownFolder, string> _knownFolders = [];
    private readonly List<VolumeInfo> _volumes = [];
    private readonly Dictionary<string, string> _driveAliases = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _driveAliasFaults = new(StringComparer.OrdinalIgnoreCase);
    private string _currentUserSid;
    private string _uiCultureName = "en-US";

    public FakeSystemEnvironment(string currentUserSid = DefaultCurrentUserSid)
    {
        _currentUserSid = ValidateSid(currentUserSid);
    }

    public string CurrentUserSid
    {
        get
        {
            lock (_gate)
            {
                return _currentUserSid;
            }
        }
    }

    /// <summary>Windows UI language; "en-US" unless set by <see cref="SetUiCulture"/>.</summary>
    public string UiCultureName
    {
        get
        {
            lock (_gate)
            {
                return _uiCultureName;
            }
        }
    }

    // ---- setup ----

    public FakeSystemEnvironment SetUiCulture(string cultureName)
    {
        ArgumentException.ThrowIfNullOrEmpty(cultureName);
        lock (_gate)
        {
            _uiCultureName = cultureName;
        }

        return this;
    }

    public FakeSystemEnvironment SetVariable(string name, string value)
    {
        ValidateVariableName(name);
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            _variables[name] = value;
        }

        return this;
    }

    public FakeSystemEnvironment RemoveVariable(string name)
    {
        ValidateVariableName(name);
        lock (_gate)
        {
            _variables.Remove(name);
        }

        return this;
    }

    /// <summary>null = "cannot be determined" (GetKnownFolder returns null).</summary>
    public FakeSystemEnvironment SetKnownFolder(KnownFolder folder, string? path)
    {
        ValidateFolder(folder);
        lock (_gate)
        {
            if (path is null)
            {
                _knownFolders.Remove(folder);
            }
            else
            {
                _knownFolders[folder] = FakePath.ParseSetup(path).ToString();
            }
        }

        return this;
    }

    /// <summary>rootPath: "C:\", "\\server\share\" or a mount folder "C:\Mnt\Vol" (stored with a trailing '\').</summary>
    public FakeSystemEnvironment AddVolume(string rootPath, VolumeKind kind, string? fileSystem = "NTFS", bool isSystem = false, bool isReadOnly = false)
    {
        var parsed = FakePath.ParseSetup(rootPath, nameof(rootPath));

        // A volume mounted into a folder has the folder (with a trailing '\') as its root, as GetVolumePathName (F-003 FR-27).
        var root = parsed.IsRoot ? parsed.Root : parsed + "\\";
        if (!Enum.IsDefined(kind))
        {
            throw new ArgumentOutOfRangeException(nameof(kind), kind, "Undefined volume kind.");
        }

        lock (_gate)
        {
            _volumes.RemoveAll(v => v.RootPath.Equals(root, StringComparison.OrdinalIgnoreCase));
            _volumes.Add(new VolumeInfo(root, kind, fileSystem, isSystem, isReadOnly));
        }

        return this;
    }

    /// <summary>Makes driveRoot ("X:\") an alias (subst) of target, an absolute path (stored without trailing '\').</summary>
    public FakeSystemEnvironment AddDriveAlias(string driveRoot, string target)
    {
        var root = ValidateDriveRoot(driveRoot);
        var parsedTarget = FakePath.ParseSetup(target, nameof(target));
        lock (_gate)
        {
            _driveAliases[root] = parsedTarget.IsRoot ? parsedTarget.Root.TrimEnd('\\') : parsedTarget.ToString();
        }

        return this;
    }

    /// <summary>From now on GetDriveAliasTarget(driveRoot) throws SystemIoException(Other) — "cannot tell" (F-008 AC-46).</summary>
    public FakeSystemEnvironment InjectDriveAliasFault(string driveRoot)
    {
        var root = ValidateDriveRoot(driveRoot);
        lock (_gate)
        {
            _driveAliasFaults.Add(root);
        }

        return this;
    }

    public FakeSystemEnvironment SetCurrentUserSid(string sid)
    {
        var valid = ValidateSid(sid);
        lock (_gate)
        {
            _currentUserSid = valid;
        }

        return this;
    }

    // ---- ISystemEnvironment ----

    public string ExpandEnvironmentVariables(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        lock (_gate)
        {
            var result = new StringBuilder(value.Length);
            var i = 0;
            while (i < value.Length)
            {
                var open = value.IndexOf('%', i);
                if (open < 0)
                {
                    result.Append(value, i, value.Length - i);
                    break;
                }

                result.Append(value, i, open - i);
                var close = value.IndexOf('%', open + 1);
                if (close < 0)
                {
                    // Lone '%' without a pair: copied as is.
                    result.Append(value, open, value.Length - open);
                    break;
                }

                if (close == open + 1)
                {
                    // "%%": the first '%' is copied, the second may open a pair.
                    result.Append('%');
                    i = open + 1;
                    continue;
                }

                var name = value[(open + 1)..close];
                if (_variables.TryGetValue(name, out var expanded))
                {
                    result.Append(expanded);
                }
                else
                {
                    // Undefined: kept literally so S-19 can detect it; scanning continues after the closing '%'.
                    result.Append(value, open, close - open + 1);
                }

                i = close + 1;
            }

            return result.ToString();
        }
    }

    public string? GetKnownFolder(KnownFolder folder)
    {
        ValidateFolder(folder);
        lock (_gate)
        {
            return _knownFolders.GetValueOrDefault(folder);
        }
    }

    public IReadOnlyList<VolumeInfo> GetVolumes()
    {
        lock (_gate)
        {
            return [.. _volumes];
        }
    }

    public VolumeInfo? GetVolumeForPath(string path)
    {
        ArgumentNullException.ThrowIfNull(path);
        var candidate = path.EndsWith('\\') ? path : path + "\\";
        lock (_gate)
        {
            return _volumes
                .Where(v => candidate.StartsWith(v.RootPath, StringComparison.OrdinalIgnoreCase))
                .MaxBy(v => v.RootPath.Length);
        }
    }

    private readonly HashSet<string> _sharedLetters = new(StringComparer.OrdinalIgnoreCase);

    public void AddVolumeLetter(string existing, string additional)
    {
        lock (_gate)
        {
            var volume = _volumes.Single(v => v.RootPath.Equals(existing, StringComparison.OrdinalIgnoreCase));
            var root = ValidateDriveRoot(additional);
            _volumes.Add(volume with { RootPath = root });
            _sharedLetters.Add(volume.RootPath);
            _sharedLetters.Add(root);
        }
    }

    public bool IsUniqueVolumeLetter(string driveRoot)
    {
        lock (_gate)
        {
            return !_sharedLetters.Contains(ValidateDriveRoot(driveRoot))
                && _volumes.Any(v => v.RootPath.Equals(driveRoot, StringComparison.OrdinalIgnoreCase));
        }
    }

    public string? GetDriveAliasTarget(string driveRoot)
    {
        var root = ValidateDriveRoot(driveRoot);
        lock (_gate)
        {
            if (_driveAliasFaults.Contains(root))
            {
                throw new SystemIoException(IoErrorKind.Other, root, "Injected fault: cannot tell whether the drive is an alias.");
            }

            return _driveAliases.GetValueOrDefault(root);
        }
    }

    private static string ValidateDriveRoot(string driveRoot)
    {
        ArgumentNullException.ThrowIfNull(driveRoot);
        return driveRoot.Length == 3 && char.IsAsciiLetter(driveRoot[0]) && driveRoot[1] == ':' && driveRoot[2] == '\\'
            ? char.ToUpperInvariant(driveRoot[0]) + @":\"
            : throw new ArgumentException($"Not a drive root of the form \"X:\\\": '{driveRoot}'.", nameof(driveRoot));
    }

    private static void ValidateVariableName(string name)
    {
        ArgumentException.ThrowIfNullOrEmpty(name);
        if (name.Contains('%', StringComparison.Ordinal) || name.Contains('=', StringComparison.Ordinal))
        {
            throw new ArgumentException($"Invalid variable name '{name}'.", nameof(name));
        }
    }

    private static void ValidateFolder(KnownFolder folder)
    {
        if (!Enum.IsDefined(folder))
        {
            throw new ArgumentOutOfRangeException(nameof(folder), folder, "Undefined known folder.");
        }
    }

    private static string ValidateSid(string sid)
    {
        ArgumentException.ThrowIfNullOrEmpty(sid);
        return sid.StartsWith("S-1-", StringComparison.Ordinal)
            ? sid
            : throw new ArgumentException($"Not a SID: '{sid}'.", nameof(sid));
    }
}
