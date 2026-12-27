using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;

namespace Uninstaller.Core.Tests.Quarantine;

public sealed class RegFileTests
{
    [Fact]
    public void UnusualNamesAndMalformedData_AreLossless()
    {
        RegistrySnapshotValue[] values =
        [
            new("[]=\"\\😀 ", new(1, [97, 0, 0, 0, 98, 0])),
            new("line", new(1, [.. Encoding.Unicode.GetBytes("\"\\\r\n😀\0")])),
            new("escaped", new(1, [.. Encoding.Unicode.GetBytes("\"\\😀\0")])),
            new("short", new(4, [1, 2, 3])),
            new("large", new(3, [.. new byte[1024 * 1024]])),
            .. new uint[] { 0, 1, 2, 3, 4, 7, 11, 0x55 }.Select(t => new RegistrySnapshotValue($"empty{t}", new(t, []))),
        ];
        var snapshot = new RegistrySnapshot(RegistryHive.LocalMachine, @"SOFTWARE\[App] ", [new("", values)]);
        var bytes = RegFileWriter.Write(snapshot);
        var text = Encoding.Unicode.GetString(bytes);
        Assert.Contains("hex(1):61,00,00,00,62,00", text, StringComparison.Ordinal);
        Assert.Contains("hex(4):01,02,03", text, StringComparison.Ordinal);
        Assert.True(snapshot.ContentEquals(RegFileReader.TryRead(bytes, out var error)!), error);
    }

    [Theory]
    [InlineData("[-HKEY_CURRENT_USER\\Test]")]
    [InlineData("[HKEY_CURRENT_USER\\Other]")]
    [InlineData("@=-")]
    [InlineData("\"x\0y\"=hex:01")]
    [InlineData("@=hex:0g")]
    [InlineData("@=hex:00\r\n@=hex:01")]
    public void UnexpectedSyntaxOrScope_IsRejected(string line)
    {
        var file = Encoding.Unicode.GetBytes("\uFEFFWindows Registry Editor Version 5.00\r\n\r\n[HKEY_CURRENT_USER\\Test]\r\n" + line + "\r\n\r\n");
        Assert.Null(RegFileReader.TryRead(file, out _));
    }
}
