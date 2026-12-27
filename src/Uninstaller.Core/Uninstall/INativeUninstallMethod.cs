using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Uninstall;

public interface INativeUninstallMethod
{
    Task<bool> IsAvailableAsync(InstalledProgram program, CancellationToken ct);
    Task<NativeResult> RunAsync(InstalledProgram program, IProgress<UninstallerProgress>? waiting, CancellationToken ct);
    Task<NativeResult> RecheckAsync(NativeResult previous, CancellationToken ct);
}
