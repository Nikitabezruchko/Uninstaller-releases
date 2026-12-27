namespace Uninstaller.Core.Paths;

/// <summary>Where the string came from (F-007 FR-3, FR-17).</summary>
public enum PathInputKind
{
    /// <summary>Registry values, shortcuts, configs, command lines: outer whitespace and ONE pair of enclosing '"' are removed
    /// (file-system paths); outer whitespace only (registry paths).</summary>
    Text = 1,

    /// <summary>Paths/names obtained from enumeration (FileSystemEntry.Path, IRegistry.GetSubKeyNames): nothing is trimmed.</summary>
    Literal,
}
