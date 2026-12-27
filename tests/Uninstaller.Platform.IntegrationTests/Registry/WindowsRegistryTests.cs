using System.Security;
using System.Text;
using Uninstaller.Core.Abstractions;
using Uninstaller.Platform.IntegrationTests.Sandbox;
using Win32Registry = Microsoft.Win32.Registry;
using Win32RegistryHive = Microsoft.Win32.RegistryHive;
using Win32RegistryKey = Microsoft.Win32.RegistryKey;
using Win32RegistryView = Microsoft.Win32.RegistryView;

namespace Uninstaller.Platform.IntegrationTests.Registry;

/// <summary>F-003: registry checks that only make sense against the real OS (writes only inside the S-17 sandbox key).</summary>
public sealed class WindowsRegistryTests : SandboxTestBase
{
    private const string ClassesKey = @"Software\Classes";
    private const RegistryView View64 = RegistryView.Registry64;

    /// <summary>AC-1: bytes written by RegSetValueEx come back through IRegistry and encode to the same bytes.</summary>
    [Fact]
    public void ValuesWrittenByWin32_ReadBackBytewise()
    {
        var key = Sandbox.RegistryRoot;
        (string Name, uint Type, byte[] Data)[] values =
        [
            ("sz", 1, Utf16("text\0")),
            ("sz-inner-nul", 1, Utf16("a\0b\0")),
            ("expand", 2, Utf16(@"%SystemRoot%\x" + "\0")),
            ("binary", 3, [0, 1, 2, 255]),
            ("dword", 4, [0xEF, 0xBE, 0xAD, 0xDE]),
            ("big-endian", 5, [0, 0, 0, 1]),
            ("multi", 7, Utf16("a\0\0b\0\0")),
            ("multi-empty", 7, Utf16("\0")),
            ("qword", 11, [1, 2, 3, 4, 5, 6, 7, 8]),
            ("none", 0, [42]),
            ("custom", 0x20, [9, 8, 7]),
            (string.Empty, 1, Utf16("default\0")),
        ];
        foreach (var (name, type, data) in values)
        {
            RawSetup.SetRawValue(key, name, type, data);
        }

        foreach (var (name, type, data) in values)
        {
            var value = Sandbox.Registry.GetValue(RegistryHive.CurrentUser, View64, key, name);

            Assert.NotNull(value);
            var (encodedType, encoded) = RegistryValueCodec.Encode(value);
            Assert.Equal(type, encodedType);
            Assert.Equal(data, encoded);
        }
    }

    /// <summary>AC-27 (HKCU): HKCU\Software\Classes is a system link to HKU\&lt;SID&gt;_Classes and reads through it.</summary>
    [Fact]
    public void HkcuSoftwareClasses_IsSystemLink_ReadsMatchHkuSidClasses()
    {
        var info = Sandbox.Registry.GetKeyInfo(RegistryHive.CurrentUser, View64, ClassesKey);

        Assert.NotNull(info);
        Assert.Equal(RegistryLinkKind.System, info.Link);
        using var userClasses = Win32Registry.Users.OpenSubKey(Sandbox.Environment.CurrentUserSid + "_Classes");
        Assert.NotNull(userClasses);
        Assert.Equal(
            Sorted(userClasses.GetSubKeyNames()),
            Sorted(Sandbox.Registry.GetSubKeyNames(RegistryHive.CurrentUser, View64, ClassesKey)));
    }

    /// <summary>AC-28 (OS truth): the Core view mapping gives the same keys as the OS WOW64 redirector (KEY_WOW64_32KEY).</summary>
    [Fact]
    public void ViewMapping_MatchesOsWow64Redirector()
    {
        var probes = new List<(RegistryHive Hive, string SubKey)>
        {
            (RegistryHive.LocalMachine, ClassesKey),
            (RegistryHive.CurrentUser, ClassesKey),
            (RegistryHive.LocalMachine, "SOFTWARE"),
            (RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Classes"),
            (RegistryHive.LocalMachine, @"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths"),
            (RegistryHive.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\App Paths"),
        };
        foreach (var name in Sandbox.Registry.GetSubKeyNames(RegistryHive.LocalMachine, View64, @"SOFTWARE\Classes\Wow6432Node"))
        {
            probes.Add((RegistryHive.LocalMachine, ClassesKey + "\\" + name));
            probes.Add((RegistryHive.CurrentUser, ClassesKey + "\\" + name));
        }

        var compared = 0;
        foreach (var (hive, subKey) in probes)
        {
            string[]? osNames;
            try
            {
                using var root = Win32RegistryKey.OpenBaseKey(
                    hive == RegistryHive.LocalMachine ? Win32RegistryHive.LocalMachine : Win32RegistryHive.CurrentUser,
                    Win32RegistryView.Registry32);
                using var key = root.OpenSubKey(subKey);
                osNames = key?.GetSubKeyNames();
            }
            catch (Exception e) when (e is SecurityException or UnauthorizedAccessException)
            {
                continue;
            }

            if (osNames is null)
            {
                Assert.False(Sandbox.Registry.KeyExists(hive, RegistryView.Registry32, subKey), $"{hive}\\{subKey} (32) exists only for IRegistry.");
                continue;
            }

            Assert.Equal(Sorted(osNames), Sorted(Sandbox.Registry.GetSubKeyNames(hive, RegistryView.Registry32, subKey)));
            compared++;
        }

        Assert.True(compared >= 3, "Too few keys could be compared with the OS redirector.");

        // Names alone cannot tell "redirected" from "shared" when both copies have the same children: compare the kernel names
        // of the keys the OS opens for the redirected keys of the table (P-02 review R1-1).
        var redirected = RegistryViewMapping.RedirectedClassesKeys.Count(name => AssertKernelNameMatchesMapping(@"SOFTWARE\Classes\" + name));
        Assert.True(redirected > 0, "No redirected Classes key of the table exists on this machine.");
    }

    /// <summary>True if HKLM\subKey exists in the 32-bit view and the OS opened exactly the physical key of the mapping table.</summary>
    private static bool AssertKernelNameMatchesMapping(string subKey)
    {
        var kernel = RegistryKernelNames.OfHklm32(subKey);
        if (kernel is null)
        {
            return false;
        }

        var expected = @"\REGISTRY\MACHINE\" + RegistryViewMapping.ToPhysical(RegistryHive.LocalMachine, RegistryView.Registry32, subKey);
        Assert.True(
            string.Equals(expected, kernel, StringComparison.OrdinalIgnoreCase),
            $"HKLM\\{subKey} (32): the OS opens '{kernel}', the mapping says '{expected}'.");
        return true;
    }

    /// <summary>
    /// AC-28: a signal for a new Windows version. For every child X of HKLM\SOFTWARE\Classes\Wow6432Node (except system links)
    /// the key the OS opens for "SOFTWARE\Classes\X" in the 32-bit view (its kernel name) is exactly the one the mapping table
    /// gives. A newly redirected Windows key missing from the table fails here (the OS opens "...\WOW6432Node\X", the table does
    /// not); an orphan "Wow6432Node\X" written by a third-party installer by its explicit path passes — the OS does not redirect to
    /// it either (P-02 review R1-1). Read-only.
    /// </summary>
    [Fact]
    public void HklmClassesWow6432Node_EveryChild_32BitViewOpensWhatTheMappingSays()
    {
        const string parent = @"SOFTWARE\Classes\Wow6432Node";
        var children = Sandbox.Registry.GetSubKeyNames(RegistryHive.LocalMachine, View64, parent);

        Assert.NotEmpty(children);
        var compared = 0;
        foreach (var child in children)
        {
            if (Sandbox.Registry.GetKeyInfo(RegistryHive.LocalMachine, View64, parent + "\\" + child)?.Link == RegistryLinkKind.System)
            {
                continue;
            }

            compared += AssertKernelNameMatchesMapping(@"SOFTWARE\Classes\" + child) ? 1 : 0;
        }

        Assert.True(compared > 0, "No child of Classes\\Wow6432Node could be compared with the OS redirector.");
    }

    /// <summary>Edge case: a key the process cannot open is reported (AccessDenied) without hiding its siblings.</summary>
    [Fact]
    public void HklmSecurity_AccessDenied_SiblingsEnumerated()
    {
        // HKLM\SECURITY: only SYSTEM may enumerate it (administrators get READ_CONTROL / WRITE_DAC only), elevated or not.
        Assert.True(Sandbox.Registry.KeyExists(RegistryHive.LocalMachine, View64, "SECURITY"));
        var e = Assert.Throws<SystemIoException>(() => Sandbox.Registry.GetSubKeyNames(RegistryHive.LocalMachine, View64, "SECURITY"));
        Assert.Equal(IoErrorKind.AccessDenied, e.Kind);
        Assert.Contains("SECURITY", Sandbox.Registry.GetSubKeyNames(RegistryHive.LocalMachine, View64, string.Empty), StringComparer.OrdinalIgnoreCase);
    }

    private static string[] Sorted(IEnumerable<string> names) => [.. names.Select(n => n.ToUpperInvariant()).Order(StringComparer.Ordinal)];

    private static byte[] Utf16(string text) => Encoding.Unicode.GetBytes(text);
}
