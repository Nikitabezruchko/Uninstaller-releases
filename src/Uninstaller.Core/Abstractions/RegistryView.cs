namespace Uninstaller.Core.Abstractions;

/// <summary>Explicit registry view. There is no "default" view: value 0 is invalid and rejected by every implementation.</summary>
public enum RegistryView
{
    Registry64 = 1,
    Registry32 = 2,
}
