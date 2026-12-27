using System.Globalization;
using Microsoft.Extensions.Logging;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Journal;

namespace Uninstaller.Core.WindowsComponents;

public sealed record WindowsComponent(string Name, string Title, bool Enabled);

public enum ComponentSwitchStatus
{
    Done,
    DoneAfterReboot,

    /// <summary>Nothing was started: not a component of the list, or its state is unknown or already the wanted one.</summary>
    Refused,
    JournalUnavailable,
    Failed,
}

public sealed record ComponentSwitchResult(ComponentSwitchStatus Status, int? Code = null);

/// <summary>
/// F-092: turns optional parts of Windows off and on with the system dism.exe. Only the components listed here: each is optional, has no
/// parts of its own that would be lost, and can be turned on again (the files stay: "/Remove" is never used). They are not programs: they
/// are not in the catalog and no leftovers are searched (S-15).
/// </summary>
public sealed class WindowsComponentSwitch(IWindowsFeatures features, IProcessRunner runner, IFileSystem files, ISystemEnvironment environment,
    IJournal journal, ILogger<WindowsComponentSwitch> log)
{
    private const int RebootRequired = 3010;

    /// <summary>What Windows itself or ordinary programs need (.NET, WCF, printing, search, Defender) is deliberately not here.</summary>
    public static IReadOnlySet<string> Allowed { get; } = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "WindowsMediaPlayer",
        "Internet-Explorer-Optional-amd64",
        "WorkFolders-Client",
        "Printing-PrintToPDFServices-Features",
        "Printing-XPSServices-Features",
        "Printing-Foundation-InternetPrinting-Client",
        "Printing-Foundation-LPDPrintService",
        "Printing-Foundation-LPRPortMonitor",
        "FaxServicesClientPackage",
        "TelnetClient",
        "TFTP",
        "SimpleTCP",
        "DirectPlay",
        "MicrosoftWindowsPowerShellV2",
        "Microsoft-Windows-Subsystem-Linux",
        "VirtualMachinePlatform",
        "HypervisorPlatform",
        "Containers-DisposableClientVM",
        "Recall",
    };

    /// <summary>Old and unsafe: they can be turned off, but not on.</summary>
    private static readonly HashSet<string> OnlyOff = new(StringComparer.OrdinalIgnoreCase) { "MicrosoftWindowsPowerShellV2", "SimpleTCP" };

    private readonly SemaphoreSlim _one = new(1, 1);

    /// <summary>The components of the list this Windows has, by title. A failed read is an exception.</summary>
    public async Task<IReadOnlyList<WindowsComponent>> ListAsync(CancellationToken ct) =>
    [
        .. (await features.GetFeaturesAsync(ct).ConfigureAwait(false))
            .Where(f => f.Enabled is not null && Allowed.Contains(f.Name) && (f.Enabled == true || !OnlyOff.Contains(f.Name)))
            .Select(f => new WindowsComponent(f.Name, string.IsNullOrWhiteSpace(f.Caption) ? f.Name : f.Caption.Trim(), f.Enabled!.Value))
            .OrderBy(c => c.Title, StringComparer.CurrentCultureIgnoreCase),
    ];

    /// <summary>Waits for dism.exe to end: a half-made change is never left on purpose, so there is no cancellation.</summary>
    public async Task<ComponentSwitchResult> SwitchAsync(string name, bool enable)
    {
        ArgumentNullException.ThrowIfNull(name);
        await _one.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => RunAsync(name, enable)).ConfigureAwait(false);
        }
        finally
        {
            _one.Release();
        }
    }

    private async Task<ComponentSwitchResult> RunAsync(string name, bool enable)
    {
        WindowsComponent? component;
        string dism;
        try
        {
            component = await FindAsync(name).ConfigureAwait(false);
            dism = (environment.GetKnownFolder(KnownFolder.Windows) ?? string.Empty) + @"\System32\dism.exe";
            if (component is null || component.Enabled == enable || (enable && OnlyOff.Contains(component.Name)) || files.GetEntry(dism) is not { IsDirectory: false })
            {
                return new(ComponentSwitchStatus.Refused);
            }
        }
        catch (Exception e) when (e is SystemIoException or ArgumentException)
        {
            log.LogError(e, "Windows component {Name}: its state cannot be read; nothing is changed.", name);
            return new(ComponentSwitchStatus.Refused);
        }

        // The name comes from the list above, never from outside.
        var arguments = enable
            ? $"/English /Online /Enable-Feature /FeatureName:{component.Name} /All /NoRestart /Quiet"
            : $"/English /Online /Disable-Feature /FeatureName:{component.Name} /NoRestart /Quiet";
        var id = Guid.NewGuid();
        if (!await WriteAsync(id, component, JournalActionKind.UninstallerStarted, JournalResult.Ok, dism, ("arguments", arguments)).ConfigureAwait(false))
        {
            return new(ComponentSwitchStatus.JournalUnavailable);
        }

        ComponentSwitchResult result;
        try
        {
            var process = await runner.RunAsync(dism, arguments, null, CancellationToken.None).ConfigureAwait(false);
            result = process switch
            {
                { State: ProcessRunState.Completed, ExitCode: RebootRequired } => new(ComponentSwitchStatus.DoneAfterReboot, RebootRequired),
                { State: ProcessRunState.Completed, ExitCode: 0 } when (await FindAsync(name).ConfigureAwait(false))?.Enabled == enable => new(ComponentSwitchStatus.Done, 0),
                _ => new(ComponentSwitchStatus.Failed, process.ExitCode ?? process.SystemError),
            };
        }
        catch (Exception e)
        {
            log.LogError(e, "Windows component {Name}: the change failed.", name);
            result = new(ComponentSwitchStatus.Failed);
        }

        await WriteAsync(id, component, JournalActionKind.UninstallerFinished,
            result.Status == ComponentSwitchStatus.Failed ? JournalResult.Error : JournalResult.Ok, dism,
            ("outcome", result.Status.ToString()), ("exitCode", result.Code?.ToString(CultureInfo.InvariantCulture) ?? string.Empty)).ConfigureAwait(false);
        return result;
    }

    private async Task<WindowsComponent?> FindAsync(string name) =>
        (await features.GetFeaturesAsync(CancellationToken.None).ConfigureAwait(false))
            .Where(f => f.Enabled is not null && Allowed.Contains(f.Name) && f.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
            .Select(f => new WindowsComponent(f.Name, string.IsNullOrWhiteSpace(f.Caption) ? f.Name : f.Caption.Trim(), f.Enabled!.Value)).FirstOrDefault();

    private async Task<bool> WriteAsync(Guid id, WindowsComponent component, JournalActionKind kind, JournalResult status, string dism,
        params (string Key, string Value)[] data)
    {
        try
        {
            var write = await journal.WriteAsync(new JournalEntry(kind, status)
            {
                OperationId = id,
                Program = new JournalProgram(component.Title, null, null),
                Target = new(JournalTargetType.FileSystem, dism),
                Data = data.Append(("source", "windows-component")).Append(("feature", component.Name)).ToDictionary(d => d.Item1, d => d.Item2),
            }, CancellationToken.None).ConfigureAwait(false);
            return write.Succeeded;
        }
        catch (Exception e)
        {
            log.LogError(e, "Cannot journal the change of a Windows component.");
            return false;
        }
    }
}
