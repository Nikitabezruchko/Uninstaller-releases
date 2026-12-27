using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.LostPrograms;

/// <summary>What shows that a folder is used. <paramref name="Mentions"/>: texts with paths. <paramref name="UnknownProcesses"/>: names (without
/// ".exe") of running processes whose file cannot be told. <paramref name="Names"/>: names and publishers of the programs of other users.
/// <paramref name="AllUsersKnown"/>: false — someone who is signed out may have a program for which only their registry has an entry.</summary>
internal sealed record Usage(IReadOnlyList<string> Mentions, IReadOnlySet<string> UnknownProcesses, IReadOnlyList<string> Names, bool AllUsersKnown)
{
    /// <summary>The folder or anything in it is named: "…\Foo\x", "…\Foo" at the end of a text or of an argument, but not "…\Foobar".
    /// A space may go on with the name ("…\Foo Bar"): one folder too many is excluded then, never one too few.</summary>
    public bool Contains(string folder) => Mentions.Any(m => IsNamed(m, folder));

    private static bool IsNamed(string text, string folder)
    {
        for (var i = text.IndexOf(folder, StringComparison.OrdinalIgnoreCase); i >= 0; i = text.IndexOf(folder, i + 1, StringComparison.OrdinalIgnoreCase))
        {
            var rest = text.AsSpan(i + folder.Length);
            if (rest.IsEmpty || rest[0] is '\\' or '"' or '\'' or ';' or ',' or '|' or ' ' or '\0')
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// F-093 FR-3: collects everything that shows a program is alive although Windows has no entry of it. Read-only. What cannot be read about
/// processes, services and tasks is an exception, not silence.
/// </summary>
internal sealed partial class UsageTraces(PathNormalizer normalizer, IFileSystem files, ISystemEnvironment environment, IRegistry registry, IUserRegistries users,
    IServiceManager services, ITaskScheduler tasks, IProcessManager processes, ILogger log)
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    private const string Classes = @"SOFTWARE\Classes";
    private const string Profiles = @"SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList";

    private static readonly string[] RunKeys = [@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", @"SOFTWARE\Microsoft\Windows\CurrentVersion\RunOnce",
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\Explorer\Run"];

    /// <summary>Big parts of Classes without commands of files.</summary>
    private static readonly HashSet<string> NotFileTypes = new(StringComparer.OrdinalIgnoreCase) { "CLSID", "Interface", "TypeLib", "AppID", "Installer", "WOW6432Node", "Local Settings" };

    /// <summary>Their subkeys are file types too: Applications\foo.exe\shell, Directory\Background\shell.</summary>
    private static readonly HashSet<string> Nested = new(StringComparer.OrdinalIgnoreCase) { "Applications", "Directory", "Drive", "SystemFileAssociations" };

    private readonly RegistryValuePathReader _paths = new(normalizer);

    public async Task<Usage> CollectAsync(IReadOnlyList<string> roots, CancellationToken ct)
    {
        var mentions = new List<string>(); // any text with the folder counts
        var pointers = new List<string>(); // a command that starts a missing file of the folder is dead: a failed removal leaves them
        var running = await processes.ListPathsAsync(ct).ConfigureAwait(false);
        mentions.AddRange(running.Paths);
        await AddServicesAsync(mentions, ct).ConfigureAwait(false);
        foreach (var task in await tasks.GetTasksAsync(ct).ConfigureAwait(false))
        {
            if (task is { Definition: null, Error: { } error })
            {
                throw new SystemIoException(error, task.Path, "What this task runs cannot be told.");
            }

            mentions.AddRange((task.Definition?.Actions ?? []).SelectMany(a => new[] { a.Path, a.Arguments, a.WorkingDirectory }).OfType<string>());
        }

        // The application itself is not in the catalog (F-090).
        mentions.AddRange(new[] { "InstallLocation", "UninstallString" }
            .Select(v => Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, Uninstall + @"\" + InstallerIdentity.UninstallKeyName, v)).OfType<string>().Select(v => v + @"\"));

        var (others, allKnown) = OtherUsers();
        List<(IRegistry Registry, RegistryHive Hive, RegistryView View)> hives =
        [
            (registry, RegistryHive.LocalMachine, RegistryView.Registry64), (registry, RegistryHive.LocalMachine, RegistryView.Registry32),
            (registry, RegistryHive.CurrentUser, RegistryView.Registry64), (registry, RegistryHive.CurrentUser, RegistryView.Registry32),
            .. others.Select(o => (o.Registry, RegistryHive.CurrentUser, RegistryView.Registry64)),
            .. others.Select(o => (o.Registry, RegistryHive.CurrentUser, RegistryView.Registry32)),
        ];
        foreach (var (reg, hive, view) in hives)
        {
            ct.ThrowIfCancellationRequested();
            foreach (var key in RunKeys)
            {
                mentions.AddRange(ValueNames(reg, hive, view, key).Select(n => Text(reg, hive, view, key, n)).OfType<string>());
            }

            AddPathVariable(reg, hive, view, mentions);
            const string appPaths = @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths";
            pointers.AddRange(SubKeys(reg, hive, view, appPaths).Select(k => Text(reg, hive, view, $@"{appPaths}\{k}", string.Empty)).OfType<string>());
            AddClasses(reg, hive, view, pointers, ct);
        }

        var names = new List<string>();
        foreach (var (reg, _) in others)
        {
            foreach (var view in new[] { RegistryView.Registry64, RegistryView.Registry32 })
            {
                foreach (var key in SubKeys(reg, RegistryHive.CurrentUser, view, Uninstall).Select(k => $@"{Uninstall}\{k}"))
                {
                    string? Value(string name) => Text(reg, RegistryHive.CurrentUser, view, key, name);
                    names.AddRange(new[] { Value("DisplayName"), Value("Publisher") }.OfType<string>());
                    mentions.AddRange(new[] { Value("InstallLocation"), Value("DisplayIcon"), Value("UninstallString") }.OfType<string>().Select(v => v + @"\"));
                }
            }
        }

        foreach (var shortcut in Shortcuts(others.Select(o => o.Profile)))
        {
            ct.ThrowIfCancellationRequested();
            var bytes = files.ReadAllBytes(shortcut);
            var target = ShortcutFile.ReadTarget(bytes);
            if (target is not null && Forms(target).All(t => IsDead(t, roots)))
            {
                continue;
            }

            if (target is not null)
            {
                mentions.Add(target);
            }

            // Arguments, the working folder and whatever else names the folder.
            mentions.AddRange(ShortcutFile.ReadStrings(bytes));
            mentions.AddRange([Encoding.Latin1.GetString(bytes), Encoding.Unicode.GetString(bytes), Encoding.Unicode.GetString(bytes.AsSpan(Math.Min(1, bytes.Length)))]);
        }

        var texts = mentions.SelectMany(Forms).ToList();
        texts.AddRange(pointers.Distinct(StringComparer.OrdinalIgnoreCase).Select(Forms)
            .Where(f => f.Any(p => p.Contains('~') || roots.Any(r => p.Contains(r + @"\", StringComparison.OrdinalIgnoreCase))) && !f.All(p => IsDead(p, roots)))
            .SelectMany(f => f));
        texts.AddRange(texts.Where(m => m.Contains('~')).SelectMany(Paths).ToList()); // "PROGRA~1"
        return new Usage(texts, running.Unreadable.ToHashSet(StringComparer.OrdinalIgnoreCase), names, allKnown);
    }

    /// <summary>One form of a text with paths: variables expanded, "file:///C:/a%20b" and "C:/a" as "C:\a".</summary>
    private string Plain(string text)
    {
        text = environment.ExpandEnvironmentVariables(text);
        if (text.Contains("file:", StringComparison.OrdinalIgnoreCase))
        {
            text = Uri.UnescapeDataString(text).Replace("file:///", string.Empty, StringComparison.OrdinalIgnoreCase);
        }

        text = text.Replace('/', '\\');
        while (text.Contains(@"\\", StringComparison.Ordinal))
        {
            text = text.Replace(@"\\", @"\", StringComparison.Ordinal);
        }

        return ShortPath().Replace(text, m => Long(m.Value));
    }

    /// <summary>The text as it is and, when it has "\..", also without these steps. Both count: a step inside a relative argument must not change
    /// the program of an unquoted command. The number of passes is limited, because a damaged shortcut may hold thousands of steps.</summary>
    private string[] Forms(string text)
    {
        const int maxPasses = 64;
        var plain = Plain(text);
        var reduced = plain;
        for (var i = 0; i < maxPasses; i++)
        {
            var next = ParentStep().Replace(reduced, string.Empty);
            if (next == reduced)
            {
                break;
            }

            reduced = next;
        }

        return reduced == plain ? [plain] : [plain, reduced];
    }

    /// <summary>"C:\PROGRA~1\Foo" with the long names; the text around it, "%1" included, stays. What does not exist keeps its short name.</summary>
    private string Long(string path)
    {
        var result = path;
        for (var i = 0; (i = result.IndexOf('~', i)) >= 0;)
        {
            var end = result.IndexOf('\\', i);
            var prefix = end < 0 ? result : result[..end];
            string? full;
            try
            {
                full = files.TryGetLongPath(prefix)?.TrimEnd('\\');
            }
            catch (Exception e) when (e is SystemIoException or ArgumentException)
            {
                full = null;
            }

            if (full is null)
            {
                return result;
            }

            result = full + result[prefix.Length..];
            i = full.Length;
            if (i >= result.Length)
            {
                break;
            }
        }

        return result;
    }

    /// <summary>From the drive to the last short name.</summary>
    [GeneratedRegex(@"[A-Za-z]:\\(?:[^\\:*?""<>|]+\\)*[^\\\s:*?""<>|,;]*~[0-9]+[^\\\s:*?""<>|,;]*", RegexOptions.CultureInvariant)]
    private static partial Regex ShortPath();

    /// <summary>"\Common Files\.." and "\.".</summary>
    [GeneratedRegex(@"\\(?!\.\.?\\)[^\\:*?""<>|]+\\\.\.(?=[\\""\s]|$)|\\\.(?=\\)", RegexOptions.CultureInvariant)]
    private static partial Regex ParentStep();

    /// <summary>The command starts a file of a searched folder, and there is no such file. An unquoted command is read like Windows reads it: every
    /// part up to a space may be the file. Everything else, a program elsewhere with the folder in its arguments included, is alive.</summary>
    private bool IsDead(string command, IReadOnlyList<string> roots)
    {
        command = command.Trim();
        var quoted = command.StartsWith('"');
        var end = command.IndexOf('"', quoted ? 1 : 0);
        var program = quoted ? end < 0 ? string.Empty : command[1..end] : end < 0 ? command : command[..end];
        if (program.Contains('~') || !roots.Any(r => program.StartsWith(r + @"\", StringComparison.OrdinalIgnoreCase)))
        {
            return false;
        }

        var ends = quoted ? [] : Enumerable.Range(0, program.Length).Where(i => program[i] == ' ');
        return !ends.Append(program.Length).Select(i => program[..i].TrimEnd()).Where(p => p.Length > 0).Any(p => IsFile(p) || IsFile(p + ".exe") || IsFile(p + ".dll"));
    }

    private async Task AddServicesAsync(List<string> mentions, CancellationToken ct)
    {
        var root = ControlSet.Path(registry, @"Services\");
        var names = (await services.GetServicesAsync(ct).ConfigureAwait(false)).Select(s => s.Name).ToList();
        foreach (var service in await services.GetConfigurationsAsync(names, ct).ConfigureAwait(false))
        {
            if (service is { Configuration: null, Error: null })
            {
                continue; // removed meanwhile
            }

            // A protected service hides its configuration, but not its key. An exception here ends the search.
            var image = service.Configuration?.BinaryPath ?? Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, root + service.Name, "ImagePath");
            if (image is not null)
            {
                mentions.Add(image);
            }

            try
            {
                mentions.AddRange(new[] { root + service.Name + @"\Parameters", root + service.Name }
                    .Select(k => Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, k, "ServiceDll")).OfType<string>());
                // A service that runs another program (NSSM).
                mentions.AddRange(new[] { "Application", "AppDirectory", "AppParameters" }
                    .Select(v => Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, root + service.Name + @"\Parameters", v)).OfType<string>());
            }
            catch (SystemIoException e) when (e.Kind == IoErrorKind.AccessDenied
                && (image?.Contains("svchost", StringComparison.OrdinalIgnoreCase) == false || IsNamedByWindows(root + service.Name)))
            {
                log.LogInformation(e, "The parameters of the service {Name} are closed; it runs its own file or belongs to Windows.", service.Name);
            }
        }
    }

    /// <summary>"@%SystemRoot%\system32\lmhsvc.dll,-101": the name comes from a file of Windows. Some of its services close their parameters.</summary>
    private bool IsNamedByWindows(string key) =>
        Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, key, "DisplayName")?.StartsWith(@"@%SystemRoot%\system32\", StringComparison.OrdinalIgnoreCase) == true;

    private (List<(IRegistry Registry, string Profile)> Loaded, bool AllKnown) OtherUsers()
    {
        var result = new List<(IRegistry, string)>();
        var allKnown = true;
        foreach (var sid in registry.GetSubKeyNames(RegistryHive.LocalMachine, RegistryView.Registry64, Profiles))
        {
            if (!(sid.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase) || sid.StartsWith("S-1-12-1-", StringComparison.OrdinalIgnoreCase))
                || sid.Equals(environment.CurrentUserSid, StringComparison.OrdinalIgnoreCase)
                || Text(registry, RegistryHive.LocalMachine, RegistryView.Registry64, $@"{Profiles}\{sid}", "ProfileImagePath") is not { } profile)
            {
                continue;
            }

            profile = environment.ExpandEnvironmentVariables(profile);
            if (files.GetEntry(profile) is null)
            {
                continue; // a record of a deleted account
            }

            if (users.Open(sid) is { } other)
            {
                result.Add((other, profile));
            }
            else
            {
                allKnown = false;
            }
        }

        return (result, allKnown);
    }

    private void AddPathVariable(IRegistry reg, RegistryHive hive, RegistryView view, List<string> mentions)
    {
        if (view == RegistryView.Registry64)
        {
            var key = hive == RegistryHive.LocalMachine ? ControlSet.Path(registry, @"Control\Session Manager\Environment") : "Environment";
            mentions.AddRange((Text(reg, hive, view, key, "Path") ?? string.Empty).Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(p => p.Trim('"').TrimEnd('\\') + @"\"));
        }
    }

    /// <summary>COM servers (an extension of Explorer runs inside Explorer) and the commands of file types and links. A single key that cannot
    /// be read is skipped: these are thousands of keys of everyone, and each is only an additional sign.</summary>
    private void AddClasses(IRegistry reg, RegistryHive hive, RegistryView view, List<string> pointers, CancellationToken ct)
    {
        void Try(Action read)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                read();
            }
            catch (SystemIoException)
            {
            }
        }

        void Add(string key, string value)
        {
            if (Text(reg, hive, view, key, value) is { } text)
            {
                pointers.Add(text);
            }
        }

        // A verb may be a menu with verbs of its own.
        void AddVerbs(string type, int depth)
        {
            foreach (var verb in SubKeys(reg, hive, view, type + @"\shell").Select(v => $@"{type}\shell\{v}"))
            {
                Try(() => Add(verb + @"\command", string.Empty));
                if (depth > 0)
                {
                    Try(() => AddVerbs(verb, depth - 1));
                }
            }
        }

        foreach (var clsid in SubKeys(reg, hive, view, Classes + @"\CLSID").Select(c => $@"{Classes}\CLSID\{c}"))
        {
            Try(() => Add(clsid + @"\LocalServer32", string.Empty));
            Try(() =>
            {
                var server = clsid + @"\InprocServer32";
                if (Text(reg, hive, view, server, string.Empty) is not { } library)
                {
                    return;
                }

                pointers.Add(library);
                if (library.Contains("mscoree", StringComparison.OrdinalIgnoreCase))
                {
                    // .NET: the file itself is in CodeBase, also below the number of a version.
                    Add(server, "CodeBase");
                    foreach (var version in SubKeys(reg, hive, view, server))
                    {
                        Try(() => Add($@"{server}\{version}", "CodeBase"));
                    }
                }
            });
        }

        foreach (var name in SubKeys(reg, hive, view, Classes).Where(t => !NotFileTypes.Contains(t)))
        {
            var type = $@"{Classes}\{name}";
            Try(() => AddVerbs(type, 2));
            if (Nested.Contains(name))
            {
                Try(() =>
                {
                    foreach (var inner in SubKeys(reg, hive, view, type))
                    {
                        Try(() => AddVerbs($@"{type}\{inner}", 2));
                    }
                });
            }
        }
    }

    private IEnumerable<string> Shortcuts(IEnumerable<string> otherProfiles)
    {
        const string startMenu = @"\Microsoft\Windows\Start Menu", quickLaunch = @"\Microsoft\Internet Explorer\Quick Launch"; // the task bar is inside
        var roaming = environment.GetKnownFolder(KnownFolder.RoamingAppData);
        List<string?> deep = [environment.GetKnownFolder(KnownFolder.StartMenu), environment.GetKnownFolder(KnownFolder.CommonStartMenu),
            environment.GetKnownFolder(KnownFolder.Startup), environment.GetKnownFolder(KnownFolder.CommonStartup), roaming is null ? null : roaming + quickLaunch];
        List<string?> flat = [environment.GetKnownFolder(KnownFolder.Desktop), environment.GetKnownFolder(KnownFolder.PublicDesktop)];
        foreach (var profile in otherProfiles)
        {
            deep.AddRange([profile + @"\AppData\Roaming" + startMenu, profile + @"\AppData\Roaming" + quickLaunch]);
            flat.Add(profile + @"\Desktop");
        }

        bool Exists(string? folder) => folder is not null && files.GetEntry(folder) is { IsDirectory: true, IsReparsePoint: false };
        return deep.Where(Exists).SelectMany(f => files.EnumerateRecursive(f!)).Concat(flat.Where(Exists).SelectMany(f => files.EnumerateDirectory(f!)))
            .Where(e => e is { IsDirectory: false, IsReparsePoint: false, Length: <= ShortcutFile.MaxLength } && e.Name.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.Path).Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private IEnumerable<string> Paths(string text) => _paths.Read(new RegistryStringValue(text)).Select(p => p.Value);

    private bool IsFile(string path)
    {
        try
        {
            return files.GetEntry(path) is { IsDirectory: false };
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            return true; // not proven dead
        }
    }

    private static IReadOnlyList<string> SubKeys(IRegistry reg, RegistryHive hive, RegistryView view, string key) =>
        reg.KeyExists(hive, view, key) ? reg.GetSubKeyNames(hive, view, key) : [];

    private static IReadOnlyList<string> ValueNames(IRegistry reg, RegistryHive hive, RegistryView view, string key) =>
        reg.KeyExists(hive, view, key) ? reg.GetValueNames(hive, view, key) : [];

    private static string? Text(IRegistry reg, RegistryHive hive, RegistryView view, string key, string name) => reg.GetValue(hive, view, key, name) switch
    {
        RegistryStringValue s => s.Value,
        RegistryExpandStringValue e => e.Value,
        _ => null,
    };
}
