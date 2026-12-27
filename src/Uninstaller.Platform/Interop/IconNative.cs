using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

/// <summary>Imports for reading icons from files as DATA (F-021 FR-3): resources of a file mapped as an image resource, GDI for pixels. No code of the file runs.</summary>
internal static unsafe partial class IconNative
{
    /// <summary>The DLL's code is not run and no DllMain is called; only resources can be read.</summary>
    public const uint LoadLibraryAsDataFile = 0x2;

    public const uint LoadLibraryAsImageResource = 0x20;

    public const int RtIcon = 3;

    public const int RtGroupIcon = 14;

    [LibraryImport("kernel32.dll", EntryPoint = "LoadLibraryExW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr LoadLibraryEx(string fileName, IntPtr file, uint flags);

    [LibraryImport("kernel32.dll", EntryPoint = "FreeLibrary", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool FreeLibrary(IntPtr module);

    [LibraryImport("kernel32.dll", EntryPoint = "FindResourceW", SetLastError = true)]
    public static partial IntPtr FindResource(IntPtr module, IntPtr name, IntPtr type);

    [LibraryImport("kernel32.dll", EntryPoint = "FindResourceW", SetLastError = true, StringMarshalling = StringMarshalling.Utf16)]
    public static partial IntPtr FindResourceByName(IntPtr module, string name, IntPtr type);

    [LibraryImport("kernel32.dll", EntryPoint = "LoadResource", SetLastError = true)]
    public static partial IntPtr LoadResource(IntPtr module, IntPtr resource);

    [LibraryImport("kernel32.dll", EntryPoint = "LockResource")]
    public static partial IntPtr LockResource(IntPtr resourceData);

    [LibraryImport("kernel32.dll", EntryPoint = "SizeofResource", SetLastError = true)]
    public static partial uint SizeofResource(IntPtr module, IntPtr resource);

    [LibraryImport("kernel32.dll", EntryPoint = "EnumResourceNamesW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool EnumResourceNames(IntPtr module, IntPtr type, delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, IntPtr, int> callback, IntPtr parameter);

    [LibraryImport("user32.dll", EntryPoint = "CreateIconFromResourceEx", SetLastError = true)]
    public static partial IntPtr CreateIconFromResourceEx(byte* bits, uint size, [MarshalAs(UnmanagedType.Bool)] bool icon, uint version, int width, int height, uint flags);

    [LibraryImport("user32.dll", EntryPoint = "GetIconInfo", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool GetIconInfo(IntPtr icon, out IconInfo info);

    [LibraryImport("user32.dll", EntryPoint = "DestroyIcon")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DestroyIcon(IntPtr icon);

    [LibraryImport("gdi32.dll", EntryPoint = "GetObjectW")]
    public static partial int GetObject(IntPtr gdiObject, int size, out BitmapInfo bitmap);

    [LibraryImport("gdi32.dll", EntryPoint = "CreateCompatibleDC")]
    public static partial IntPtr CreateCompatibleDC(IntPtr dc);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteDC")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteDC(IntPtr dc);

    [LibraryImport("gdi32.dll", EntryPoint = "DeleteObject")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool DeleteObject(IntPtr gdiObject);

    [LibraryImport("gdi32.dll", EntryPoint = "GetDIBits")]
    public static partial int GetDIBits(IntPtr dc, IntPtr bitmap, uint startScan, uint scanLines, byte* bits, ref DibHeader info, uint usage);

    [StructLayout(LayoutKind.Sequential)]
    public struct IconInfo
    {
        public int IsIcon;
        public uint HotspotX;
        public uint HotspotY;
        public IntPtr Mask;
        public IntPtr Color;
    }

    /// <summary>BITMAP.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct BitmapInfo
    {
        public int Type;
        public int Width;
        public int Height;
        public int WidthBytes;
        public ushort Planes;
        public ushort BitsPixel;
        public IntPtr Bits;
    }

    /// <summary>BITMAPINFOHEADER plus room for the color table GDI may touch.</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct DibHeader
    {
        public uint Size;
        public int Width;
        public int Height;
        public ushort Planes;
        public ushort BitCount;
        public uint Compression;
        public uint SizeImage;
        public int XPelsPerMeter;
        public int YPelsPerMeter;
        public uint ClrUsed;
        public uint ClrImportant;
        public uint Color0;
    }
}
