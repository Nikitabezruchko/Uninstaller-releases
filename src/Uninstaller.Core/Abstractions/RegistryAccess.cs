namespace Uninstaller.Core.Abstractions;

/// <summary>Rights asked by <see cref="IRegistry.HasAccess"/> (F-039 FR-4).</summary>
public enum RegistryAccess
{
    /// <summary>DELETE | KEY_ENUMERATE_SUB_KEYS | KEY_QUERY_VALUE — as the tree deleter opens every key.</summary>
    DeleteKey = 1,

    /// <summary>KEY_SET_VALUE — needed to delete a value.</summary>
    WriteValues = 2,
}
