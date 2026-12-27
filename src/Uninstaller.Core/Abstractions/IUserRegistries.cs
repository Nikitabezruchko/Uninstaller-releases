namespace Uninstaller.Core.Abstractions;

/// <summary>The registries of other users of this computer. Used for READING only.</summary>
public interface IUserRegistries
{
    /// <summary>A registry whose HKCU is the hive of <paramref name="sid"/>; null — the hive is not loaded (the user is signed out).</summary>
    IRegistry? Open(string sid);
}
