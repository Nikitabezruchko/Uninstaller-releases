using System.Runtime.InteropServices;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.Errors;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.Icons;

/// <summary>
/// F-021, ADR-012: reads icons as data. Executables and DLLs are mapped with LOAD_LIBRARY_AS_DATAFILE | AS_IMAGE_RESOURCE (no DllMain,
/// no code runs); .ico files are parsed from their bytes. Neither Process.Start, ShellExecute nor SHGetFileInfo (shell extensions) is used.
/// Pixels come from GDI (CreateIconFromResourceEx → GetDIBits). Thread-safe: every call owns its handles.
/// </summary>
internal sealed class WindowsIconExtractor(IFileSystem fileSystem) : IIconExtractor
{
    private const uint DibRgbColors = 0;
    private const uint IconVersion = 0x00030000;
    private const int MaxImageBytes = 4 * 1024 * 1024;

    public IconData? ExtractFromFile(string path, int resourceIndex, int pixelSize)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        if (pixelSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(pixelSize));
        }

        return path.EndsWith(".ico", StringComparison.OrdinalIgnoreCase)
            ? FromIcoFile(path, pixelSize)
            : FromModule(path, resourceIndex, pixelSize);
    }

    public IconData? ReadImageFile(string path, int pixelSize)
    {
        ArgumentException.ThrowIfNullOrEmpty(path);
        var chosen = LogoVariants.Choose(path, pixelSize, FindSiblings(path));
        if (chosen is null || fileSystem.GetEntry(chosen) is not { Length: <= MaxImageBytes })
        {
            return null; // no such file, or too big to keep in a cache of 2000
        }

        return new IconData(IconFormat.Png, fileSystem.ReadAllBytes(chosen), 0, 0);
    }

    private IReadOnlyList<string> FindSiblings(string path)
    {
        var separator = path.LastIndexOf('\\');
        if (separator <= 0)
        {
            return [];
        }

        try
        {
            return [.. fileSystem.EnumerateDirectory(path[..separator]).Where(e => !e.IsDirectory).Select(e => e.Name)];
        }
        catch (SystemIoException e) when (e.Kind == IoErrorKind.NotFound)
        {
            return [];
        }
    }

    private IconData? FromIcoFile(string path, int pixelSize)
    {
        var bytes = fileSystem.ReadAllBytes(path);
        var entry = IconDirectory.Choose(IconDirectory.ParseIcoFile(bytes), pixelSize);
        if (entry is not { } chosen || chosen.IdOrOffset < 0 || chosen.Bytes <= 0 || chosen.Bytes > MaxImageBytes || (long)chosen.IdOrOffset + chosen.Bytes > bytes.Length)
        {
            return null;
        }

        return ToPixels(bytes.AsSpan(chosen.IdOrOffset, chosen.Bytes), pixelSize, path);
    }

    private static unsafe IconData? FromModule(string path, int resourceIndex, int pixelSize)
    {
        var module = IconNative.LoadLibraryEx(path, IntPtr.Zero, IconNative.LoadLibraryAsDataFile | IconNative.LoadLibraryAsImageResource);
        if (module == IntPtr.Zero)
        {
            var error = Marshal.GetLastPInvokeError();
            throw NativeErrorMapper.Win32Exception(error, path, $"The file cannot be opened for reading resources (error {error}).");
        }

        try
        {
            var group = FindGroup(module, resourceIndex);
            if (group is null)
            {
                return null;
            }

            var entry = IconDirectory.Choose(IconDirectory.ParseGroupResource(group), pixelSize);
            if (entry is not { } chosen || ReadResource(module, new IntPtr(chosen.IdOrOffset), IconNative.RtIcon) is not { } image)
            {
                return null;
            }

            return ToPixels(image, pixelSize, path);
        }
        finally
        {
            IconNative.FreeLibrary(module);
        }
    }

    private static byte[]? FindGroup(IntPtr module, int resourceIndex)
    {
        if (resourceIndex < 0)
        {
            return ReadResource(module, new IntPtr(-resourceIndex), IconNative.RtGroupIcon);
        }

        var names = EnumerateGroupNames(module, resourceIndex + 1);
        if (resourceIndex >= names.Count)
        {
            return null;
        }

        var name = names[resourceIndex];
        return ReadResource(module, name.Id, IconNative.RtGroupIcon, name.Text);
    }

    /// <summary>The first <paramref name="limit"/> group names in enumeration order (the order the shell counts icon indexes in).</summary>
    private static unsafe List<GroupName> EnumerateGroupNames(IntPtr module, int limit)
    {
        var state = new EnumState(limit);
        var handle = GCHandle.Alloc(state);
        try
        {
            IconNative.EnumResourceNames(module, new IntPtr(IconNative.RtGroupIcon), &CollectName, GCHandle.ToIntPtr(handle));
            // A failure is also "no such resources" (ERROR_RESOURCE_TYPE_NOT_FOUND); stopping early reports FALSE as well.
        }
        finally
        {
            handle.Free();
        }

        return state.Names;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(System.Runtime.CompilerServices.CallConvStdcall)])]
    private static int CollectName(IntPtr module, IntPtr type, IntPtr name, IntPtr parameter)
    {
        var state = (EnumState)GCHandle.FromIntPtr(parameter).Target!;
        // MAKEINTRESOURCE: a value below 64K is an id, otherwise a pointer to a string valid during this call only.
        state.Names.Add(name.ToInt64() < 0x10000 ? new GroupName(name, null) : new GroupName(IntPtr.Zero, Marshal.PtrToStringUni(name)));
        return state.Names.Count < state.Limit ? 1 : 0;
    }

    private static unsafe byte[]? ReadResource(IntPtr module, IntPtr id, int type, string? name = null)
    {
        var resource = name is null
            ? IconNative.FindResource(module, id, new IntPtr(type))
            : IconNative.FindResourceByName(module, name, new IntPtr(type));
        if (resource == IntPtr.Zero)
        {
            return null;
        }

        var size = IconNative.SizeofResource(module, resource);
        var loaded = IconNative.LoadResource(module, resource);
        if (size == 0 || size > MaxImageBytes || loaded == IntPtr.Zero)
        {
            return null;
        }

        var data = IconNative.LockResource(loaded);
        return data == IntPtr.Zero ? null : new ReadOnlySpan<byte>((void*)data, (int)size).ToArray();
    }

    /// <summary>Icon image data (a DIB without file header, or a PNG) → top-down BGRA at pixelSize × pixelSize.</summary>
    private static unsafe IconData? ToPixels(ReadOnlySpan<byte> image, int pixelSize, string path)
    {
        IntPtr icon;
        fixed (byte* bits = image)
        {
            icon = IconNative.CreateIconFromResourceEx(bits, (uint)image.Length, true, IconVersion, pixelSize, pixelSize, 0);
        }

        if (icon == IntPtr.Zero)
        {
            throw NativeErrorMapper.Create(IoErrorKind.Other, path, "The icon image is not valid.", Marshal.GetLastPInvokeError());
        }

        IntPtr dc = IntPtr.Zero;
        var info = default(IconNative.IconInfo);
        try
        {
            if (!IconNative.GetIconInfo(icon, out info) || info.Color == IntPtr.Zero)
            {
                return null; // a monochrome icon: not supported, the placeholder is fine
            }

            if (IconNative.GetObject(info.Color, Marshal.SizeOf<IconNative.BitmapInfo>(), out var bitmap) == 0 || bitmap.Width <= 0 || bitmap.Height <= 0)
            {
                return null;
            }

            dc = IconNative.CreateCompatibleDC(IntPtr.Zero);
            var pixels = ReadBits(dc, info.Color, bitmap.Width, bitmap.Height);
            if (pixels is null)
            {
                return null;
            }

            if (!HasAlpha(pixels) && info.Mask != IntPtr.Zero)
            {
                ApplyMask(pixels, ReadBits(dc, info.Mask, bitmap.Width, bitmap.Height));
            }

            return new IconData(IconFormat.Bgra32, pixels, bitmap.Width, bitmap.Height);
        }
        finally
        {
            if (info.Color != IntPtr.Zero)
            {
                IconNative.DeleteObject(info.Color);
            }

            if (info.Mask != IntPtr.Zero)
            {
                IconNative.DeleteObject(info.Mask);
            }

            if (dc != IntPtr.Zero)
            {
                IconNative.DeleteDC(dc);
            }

            IconNative.DestroyIcon(icon);
        }
    }

    private static unsafe byte[]? ReadBits(IntPtr dc, IntPtr bitmap, int width, int height)
    {
        var header = new IconNative.DibHeader
        {
            Size = 40,
            Width = width,
            Height = -height, // top-down
            Planes = 1,
            BitCount = 32,
        };
        var buffer = new byte[checked(width * height * 4)];
        fixed (byte* bits = buffer)
        {
            return IconNative.GetDIBits(dc, bitmap, 0, (uint)height, bits, ref header, DibRgbColors) == height ? buffer : null;
        }
    }

    private static bool HasAlpha(byte[] bgra)
    {
        for (var i = 3; i < bgra.Length; i += 4)
        {
            if (bgra[i] != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>An icon without an alpha channel: its AND mask decides (a set bit = transparent).</summary>
    private static void ApplyMask(byte[] bgra, byte[]? mask)
    {
        for (var i = 0; i < bgra.Length; i += 4)
        {
            var transparent = mask is not null && (mask[i] != 0 || mask[i + 1] != 0 || mask[i + 2] != 0);
            bgra[i + 3] = transparent ? (byte)0 : (byte)255;
        }
    }

    private readonly record struct GroupName(IntPtr Id, string? Text);

    private sealed class EnumState(int limit)
    {
        public int Limit { get; } = limit;

        public List<GroupName> Names { get; } = [];
    }
}
