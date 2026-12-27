using Uninstaller.Core.Findings;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Removal;

public interface IRemovalHandler
{
    bool CanHandle(FindingTarget target);
    Task<RemovalOutcome> RemoveAsync(RemovalAction action, QuarantineSession session);
}
