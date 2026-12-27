using Uninstaller.Core.Abstractions;

namespace Uninstaller.Platform.Registry;

/// <summary>F-093: HKU\&lt;SID&gt; of another signed-in user through the same link-safe walker. A hive is never loaded by us.</summary>
internal sealed class WindowsUserRegistries : IUserRegistries
{
    public IRegistry? Open(string sid)
    {
        ArgumentException.ThrowIfNullOrEmpty(sid);
        var registry = new WindowsRegistry(sid);
        try
        {
            _ = registry.KeyExists(RegistryHive.CurrentUser, RegistryView.Registry64, "Software");
            return registry;
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return null;
        }
    }
}
