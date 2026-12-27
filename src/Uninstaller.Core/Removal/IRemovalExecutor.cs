using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Removal;

public interface IRemovalExecutor
{
    Task<RemovalSummary> ExecuteAsync(RemovalPlan plan, ForeignInstallIndex? index,
        IProgress<RemovalProgress>? progress = null, CancellationToken cancellationToken = default);
}
