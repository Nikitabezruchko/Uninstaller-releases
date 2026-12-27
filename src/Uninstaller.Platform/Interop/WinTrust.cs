using System.Runtime.InteropServices;

namespace Uninstaller.Platform.Interop;

internal static unsafe partial class WinTrust
{
    private const uint UiNone = 2;
    private const uint ChoiceFile = 1;
    private const uint CacheOnlyUrlRetrieval = 0x1000;

    private static readonly Guid GenericVerifyV2 = new("00AAC56B-CD44-11d0-8CC2-00C04FC295EE");

    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfo
    {
        public uint Size;
        public char* Path;
        public nint File;
        public Guid* KnownSubject;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Data
    {
        public uint Size;
        public nint PolicyCallbackData;
        public nint SipClientData;
        public uint UiChoice;
        public uint RevocationChecks;
        public uint UnionChoice;
        public FileInfo* File;
        public uint StateAction;
        public nint StateData;
        public nint UrlReference;
        public uint ProviderFlags;
        public uint UiContext;
        public nint SignatureSettings;
    }

    [LibraryImport("wintrust.dll")]
    private static partial int WinVerifyTrust(nint window, Guid* action, Data* data);

    /// <summary>True when the embedded signature verifies against a trusted root; revocation is not fetched from the network.</summary>
    internal static bool IsTrusted(string path)
    {
        fixed (char* text = path)
        {
            var file = new FileInfo { Size = (uint)sizeof(FileInfo), Path = text };
            var data = new Data
            {
                Size = (uint)sizeof(Data),
                UiChoice = UiNone,
                UnionChoice = ChoiceFile,
                File = &file,
                ProviderFlags = CacheOnlyUrlRetrieval,
            };
            var action = GenericVerifyV2;
            return WinVerifyTrust(-1, &action, &data) == 0;
        }
    }
}
