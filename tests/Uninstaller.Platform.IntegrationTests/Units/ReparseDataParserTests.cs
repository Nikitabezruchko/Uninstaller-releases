using System.Buffers.Binary;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests.Units;

/// <summary>F-003 FR-5: REPARSE_DATA_BUFFER parsing (data only; the target is never followed).</summary>
public sealed class ReparseDataParserTests
{
    [Fact]
    public void Junction_TargetWithoutNtPrefix()
    {
        var info = ReparseDataParser.Parse(MountPoint(@"\??\C:\Target\Dir", @"C:\Target\Dir"));

        Assert.Equal(new ReparsePointInfo(ReparsePointKind.Junction, ReparsePointInfo.MountPointTag, @"C:\Target\Dir"), info);
    }

    [Fact]
    public void VolumeMountPoint_VolumeGuidPathWithWin32Prefix()
    {
        var info = ReparseDataParser.Parse(MountPoint(@"\??\Volume{01234567-89ab-cdef-0123-456789abcdef}\", string.Empty));

        Assert.Equal(ReparsePointKind.MountPoint, info.Kind);
        Assert.Equal(@"\\?\Volume{01234567-89ab-cdef-0123-456789abcdef}\", info.Target);
    }

    [Fact]
    public void Symlink_Absolute_And_Unc_And_Relative()
    {
        Assert.Equal(
            new ReparsePointInfo(ReparsePointKind.SymbolicLink, ReparsePointInfo.SymbolicLinkTag, @"D:\x\y.txt"),
            ReparseDataParser.Parse(Symlink(@"\??\D:\x\y.txt", relative: false)));
        Assert.Equal(@"\\srv\share\f", ReparseDataParser.Parse(Symlink(@"\??\UNC\srv\share\f", relative: false)).Target);
        Assert.Equal(@"..\sibling\f.txt", ReparseDataParser.Parse(Symlink(@"..\sibling\f.txt", relative: true)).Target);
    }

    [Fact]
    public void UnknownTag_Other_TargetNull()
    {
        var data = new byte[16];
        BinaryPrimitives.WriteUInt32LittleEndian(data, 0x8000_0017);

        Assert.Equal(new ReparsePointInfo(ReparsePointKind.Other, 0x8000_0017, null), ReparseDataParser.Parse(data));
    }

    [Fact]
    public void Truncated_KindByTag_TargetNull()
    {
        var data = MountPoint(@"\??\C:\T", @"C:\T")[..18];

        Assert.Equal(new ReparsePointInfo(ReparsePointKind.Junction, ReparsePointInfo.MountPointTag, null), ReparseDataParser.Parse(data));
        Assert.Equal(ReparsePointKind.Other, ReparseDataParser.Parse([1, 2]).Kind);
    }

    private static byte[] MountPoint(string substitute, string print) => Build(ReparsePointInfo.MountPointTag, substitute, print, flags: null);

    private static byte[] Symlink(string substitute, bool relative) =>
        Build(ReparsePointInfo.SymbolicLinkTag, substitute, substitute, flags: relative ? 1u : 0u);

    /// <summary>Tag, DataLength, Reserved, SubstituteName/PrintName offset+length, [Flags], PathBuffer.</summary>
    private static byte[] Build(uint tag, string substitute, string print, uint? flags)
    {
        var sub = Encoding.Unicode.GetBytes(substitute);
        var prn = Encoding.Unicode.GetBytes(print);
        var header = flags is null ? 16 : 20;
        var data = new byte[header + sub.Length + 2 + prn.Length + 2];
        BinaryPrimitives.WriteUInt32LittleEndian(data, tag);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(4), (ushort)(data.Length - 8));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(8), 0);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(10), (ushort)sub.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(12), (ushort)(sub.Length + 2));
        BinaryPrimitives.WriteUInt16LittleEndian(data.AsSpan(14), (ushort)prn.Length);
        if (flags is { } f)
        {
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(16), f);
        }

        sub.CopyTo(data, header);
        prn.CopyTo(data, header + sub.Length + 2);
        return data;
    }
}
