using System.Buffers.Binary;
using Uninstaller.Core.Scanning;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>F-035 FR-2: the .lnk parser on damaged and unusual input (S-17: bytes only). Any doubt gives null, never an exception.</summary>
public sealed class ShortcutFileTests
{
    [Fact] // P-96
    public void AppUserModelId_IsReadFromThePropertyStore_AndOnlyFromAWholeFile()
    {
        var bytes = ShortcutBytes.Build(@"C:\Apps\a.exe", appIds: "app.zorbix.viewer");

        Assert.Equal("app.zorbix.viewer", ShortcutFile.ReadAppUserModelId(bytes));
        Assert.Null(ShortcutFile.ReadAppUserModelId(ShortcutBytes.Build(@"C:\Apps\a.exe")));
        for (var length = 0; length < bytes.Length; length++)
        {
            Assert.Null(ShortcutFile.ReadAppUserModelId(bytes.AsSpan(0, length)));
        }
    }

    [Fact] // P-96: Inno Setup stores the ID as VT_BSTR (length in bytes)
    public void AppUserModelId_BinaryString_IsReadToo()
    {
        var bytes = ShortcutBytes.Build(@"C:\Apps\a.exe", appIds: "app.zorbix.viewer");
        var type = bytes.AsSpan().IndexOf(new byte[] { 5, 0, 0, 0, 0, 0x1F, 0, 0, 0 }) + 5;
        bytes[type] = 0x08;
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(type + 4), (uint)(("app.zorbix.viewer".Length + 1) * 2));

        Assert.Equal("app.zorbix.viewer", ShortcutFile.ReadAppUserModelId(bytes));
    }

    [Theory] // R1-2: a .lnk which is no shortcut is not "a shortcut without an ID"
    [InlineData(0)]
    [InlineData(20)]
    [InlineData(100)]
    public void AppUserModelId_NotAShortcut_IsNotUnderstood(int length)
    {
        Assert.False(ShortcutFile.TryReadAppUserModelId(new byte[length], out _));
    }

    [Fact] // P-96: two different values - the file is not understood
    public void AppUserModelId_TwoDifferentValues_ProveNothing()
    {
        Assert.Null(ShortcutFile.ReadAppUserModelId(ShortcutBytes.Build(@"C:\Apps\a.exe", appIds: ["app.one", "app.two"])));
    }

    private const string Path = @"C:\Program Files\Zorbix\zorbix.exe";

    // Layout of ShortcutBytes: header 76, ID list 2 + 4, LinkInfo from 82.
    private const int Info = 82;

    private static byte[] Patch(Action<byte[]> change)
    {
        var bytes = ShortcutBytes.Build(Path);
        change(bytes);
        return bytes;
    }

    private static void Set(byte[] bytes, int offset, uint value) => BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), value);

    [Fact]
    public void Valid_AnsiAndUnicode_ReadsTheUnicodeCopy()
    {
        Assert.Equal(Path, ShortcutFile.ReadTarget(ShortcutBytes.Build(Path)));
        Assert.Equal(Path, ShortcutFile.ReadTarget(ShortcutBytes.Build(Path, ansiTarget: @"C:\Other\old.exe")));
    }

    [Fact]
    public void Truncated_AtEveryLength_NeverThrows_NeverAnotherPath()
    {
        var bytes = ShortcutBytes.Build(Path);
        for (var length = 0; length < bytes.Length; length++)
        {
            var result = ShortcutFile.ReadTarget(bytes.AsSpan(0, length));
            Assert.True(result is null || result == Path, $"length {length}: '{result}'");
        }
    }

    [Theory]
    [InlineData(0x100u)] // ForceNoLinkInfo: the shell ignores LinkInfo
    [InlineData(0x1000u)] // HasDarwinID: launched through Windows Installer
    public void FlagsThatChangeWhatRuns_NoTarget(uint flag) =>
        Assert.Null(ShortcutFile.ReadTarget(ShortcutBytes.Build(Path, extraFlags: flag)));

    [Fact]
    public void DamagedStructure_NoTarget()
    {
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info, 0xFFFFFF)))); // LinkInfoSize beyond the file
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 4, 0x10)))); // header size < 0x1C
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 4, 0xFFFF)))); // header size > LinkInfoSize
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(76), 0xFFFF)))); // ID list beyond the end
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 8, 0)))); // no local base path (network)
        Assert.Equal(Path, ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 16, 0x10)))); // bad ANSI offset: the valid Unicode copy still decides
        Assert.Equal(Path, ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 16, 0xFFFFF))));
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 28, 0xFFFFF)))); // Unicode base offset beyond the end
        Assert.Null(ShortcutFile.ReadTarget(Patch(b => Set(b, Info + 32, 0)))); // Unicode suffix offset 0
    }

    [Fact]
    public void UnicodeWithoutTerminator_NoTarget()
    {
        var bytes = ShortcutBytes.Build(Path);
        // Cut the file right after the last character of the Unicode base path and fix LinkInfoSize: no terminator remains.
        var size = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(Info));
        var baseOffset = BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(Info + 28));
        var cut = (int)baseOffset + Path.Length * 2;
        var shortened = bytes[..(Info + cut)];
        Set(shortened, Info, (uint)cut);
        Assert.True(size > cut);
        Assert.Null(ShortcutFile.ReadTarget(shortened));
    }
}
