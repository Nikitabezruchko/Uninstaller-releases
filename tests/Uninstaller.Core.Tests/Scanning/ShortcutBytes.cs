using System.Text;

namespace Uninstaller.Core.Tests.Scanning;

/// <summary>Builds the bytes of a .lnk (MS-SHLLINK) for fakes (S-17): a header, an optional ID list and a LinkInfo block with the local path.</summary>
internal static class ShortcutBytes
{
    private static readonly byte[] Clsid = [0x01, 0x14, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0xC0, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x46];

    /// <param name="target">Stored local path; null — a shortcut without LinkInfo (target unknown).</param>
    /// <param name="trailing">Text appended after the structure (stands for icon, arguments, name): must never matter.</param>
    /// <param name="appIds">System.AppUserModel.ID values of a property store block (MS-PROPSTORE), one storage each.</param>
    public static byte[] Build(string? target, string trailing = "", bool unicodeOnly = false, uint extraFlags = 0, string? ansiTarget = null,
        params string[] appIds)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        writer.Write(0x4C);
        writer.Write(Clsid);
        writer.Write((target is null ? 1u : 3u) | extraFlags); // HasLinkTargetIDList | HasLinkInfo
        writer.Write(new byte[0x4C - 24]);
        writer.Write((ushort)4);
        writer.Write(new byte[4]); // an ID list the parser must skip

        if (target is not null)
        {
            var ansi = unicodeOnly ? [] : Encoding.ASCII.GetBytes(ansiTarget ?? target);
            var wide = Encoding.Unicode.GetBytes(target);
            const int header = 0x24;
            var ansiOffset = header;
            var ansiSuffix = ansiOffset + ansi.Length + 1;
            var wideOffset = ansiSuffix + 1;
            var wideSuffix = wideOffset + wide.Length + 2;
            var size = wideSuffix + 2;
            writer.Write(size);
            writer.Write(header);
            writer.Write(1u); // VolumeIDAndLocalBasePath
            writer.Write(0); // VolumeIDOffset (not read)
            writer.Write(unicodeOnly ? 0 : ansiOffset);
            writer.Write(0); // CommonNetworkRelativeLinkOffset
            writer.Write(ansiSuffix);
            writer.Write(wideOffset);
            writer.Write(wideSuffix);
            writer.Write(ansi);
            writer.Write((byte)0);
            writer.Write((byte)0);
            writer.Write(wide);
            writer.Write((ushort)0);
            writer.Write((ushort)0);
        }

        if (appIds.Length > 0)
        {
            var storages = appIds.Select(Storage).ToList();
            writer.Write(8 + storages.Sum(s => s.Length) + 4);
            writer.Write(0xA0000009);
            storages.ForEach(writer.Write);
            writer.Write(0); // end of the store
            writer.Write(0); // terminal block
        }

        writer.Write(Encoding.Unicode.GetBytes(trailing));
        return stream.ToArray();
    }

    private static byte[] Storage(string appId)
    {
        var text = Encoding.Unicode.GetBytes(appId + "\0");
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        var value = 17 + text.Length;
        writer.Write(24 + value + 4);
        writer.Write(0x53505331);
        writer.Write(new Guid("9F4C2855-9F79-4B39-A8D0-E1D42DE1D5F3").ToByteArray());
        writer.Write(value);
        writer.Write(5u);
        writer.Write((byte)0);
        writer.Write((ushort)0x1F);
        writer.Write((ushort)0);
        writer.Write(text.Length / 2);
        writer.Write(text);
        writer.Write(0);
        return stream.ToArray();
    }
}
