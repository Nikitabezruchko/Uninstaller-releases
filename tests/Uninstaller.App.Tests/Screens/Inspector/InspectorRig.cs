using NSubstitute;
using Uninstaller.App.Dialogs;
using Uninstaller.App.Localization;
using Uninstaller.App.Screens.Inspector;
using Uninstaller.App.Screens.Programs;
using Uninstaller.App.Services;
using Uninstaller.App.Tests.Ui;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Icons;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Core.Uninstall;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.App.Tests.Screens.Inspector;

/// <summary>The inspector on fakes: shell launcher, registry, file system, dialogs (S-17: nothing is opened for real).</summary>
internal sealed class InspectorRig : IDisposable
{
    public InspectorRig(LocalizationService l, IRemoveActionHandler? remove = null)
    {
        L = l;
        System = FakeSystem.CreateDefault("u");
        Shell = new FakeShellLauncher();
        Dialogs = Substitute.For<IDialogService>();
        Ui = new ManualDispatcher();
        Selection = new ProgramSelection();
        Log = new ListLogger<InspectorViewModel>();
        var probe = new InstallFolderProbe(new PathNormalizer(System.Environment, System.FileSystem), System.Environment, System.FileSystem, new ListLogger<InstallFolderProbe>());
        var icons = new ProgramIconService(
            new IconSourceResolver(new PathNormalizer(System.Environment, System.FileSystem), System.Environment, System.FileSystem),
            new FakeIconExtractor(), new ListLogger<ProgramIconService>(), parallelism: 1);
        Vm = new InspectorViewModel(
            Selection, probe, Shell, Dialogs, icons, new IconImageFactory(), Ui, l, Log,
            remove is null ? [] : [remove], Installer);
    }

    public LocalizationService L { get; }
    public IInstallerInspector Installer { get; } = Substitute.For<IInstallerInspector>();

    public FakeSystem System { get; }

    public FakeShellLauncher Shell { get; }

    public IDialogService Dialogs { get; }

    public ManualDispatcher Ui { get; }

    public ProgramSelection Selection { get; }

    public ListLogger<InspectorViewModel> Log { get; }

    public InspectorViewModel Vm { get; }

    public void Dispose() => Vm.Dispose();

    /// <summary>Selects the program, waits for the background folder check and applies its result on the "UI thread".</summary>
    public async Task SelectAsync(InstalledProgram? program)
    {
        Selection.Set(program);
        await Vm.WhenIdleAsync();
        Ui.RunAll();
    }

    public async Task WaitAsync(Func<bool> condition)
    {
        var watch = global::System.Diagnostics.Stopwatch.StartNew();
        while (!condition())
        {
            Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), "Timed out waiting for the condition.");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    public static InstalledProgram Program(string id, Func<ProgramData, ProgramData>? data = null, ProgramTraits traits = ProgramTraits.None, string[]? keys = null)
    {
        var d = data?.Invoke(new ProgramData { DisplayName = id, KeyName = id }) ?? new ProgramData { DisplayName = id, KeyName = id };
        return new InstalledProgram(new ProgramId(id), d.DisplayName ?? id, "registry", d, [.. keys ?? [id]], traits, InstallPathState.NoPaths);
    }
}
