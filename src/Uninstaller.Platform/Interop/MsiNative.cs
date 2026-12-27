using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>msi.dll imports. Only the read-only product query: no MsiInstall*/MsiConfigure*/MsiRemove* (F-018 NFR-2).</summary>
internal static unsafe partial class MsiNative
{
    private const string Dll = "msi.dll";

    public const int ErrorSuccess = 0;
    public const int ErrorMoreData = 234;
    public const int ErrorNoMoreItems = 259;
    public const int ErrorUnknownProduct = 1605;
    public const int ErrorUnknownProperty = 1608;
    public const int ErrorInstallAlreadyRunning = 1618;

    public const int ContextUserManaged = 1;
    public const int ContextUserUnmanaged = 2;
    public const int ContextMachine = 4;
    public const int ContextAll = 7;
    public const string EveryUserSid = "S-1-1-0";

    [LibraryImport(Dll, EntryPoint = "MsiEnumProductsExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MsiEnumProductsEx(
        string productCode, string? userSid, int context, int index, char* installedCode, int* installedContext, char* sid, int* sidLength);

    [LibraryImport(Dll, EntryPoint = "MsiGetProductInfoExW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MsiGetProductInfoEx(
        string productCode, string? userSid, int context, string property, char* value, ref int valueLength);
}
