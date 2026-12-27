using Uninstaller.Core.Safety;

namespace Uninstaller.Core.Tests.Safety;

/// <summary>S-03, S-04: shared stores of Windows and of all programs which the guard must refuse whatever the evidence says.</summary>
public sealed class SharedStoreProtectionTests
{
    [Theory]
    [InlineData(@"C:\Users\bob\AppData")]
    [InlineData(@"C:\Users\bob\AppData\Local")]
    [InlineData(@"C:\Users\bob\AppData\Roaming")]
    [InlineData(@"C:\Users\bob\AppData\LocalLow")]
    [InlineData(@"C:\Users\bob\AppData\Local\Temp")]
    [InlineData(@"C:\Users\bob\AppData\Local\Programs")]
    [InlineData(@"C:\Users\bob\AppData\Local\Packages")]
    [InlineData(@"C:\Users\bob\AppData\Local\Microsoft")]
    [InlineData(@"C:\Users\bob\AppData\Roaming\Microsoft")]
    [InlineData(@"C:\Users\bob\AppData\Roaming\Microsoft\Windows\Start Menu\Programs")]
    [InlineData(@"C:\Users\bob\Documents")]
    [InlineData(@"C:\Users\bob\Documents\My Games")]
    [InlineData(@"C:\Users\bob\Desktop")]
    [InlineData(@"C:\Users\bob\Downloads")]
    [InlineData(@"C:\Users\bob\Saved Games")]
    [InlineData(@"C:\Users\bob\Pictures")]
    [InlineData(@"C:\Users\bob\OneDrive")]
    [InlineData(@"C:\Program Files\dotnet")]
    [InlineData(@"C:\Program Files\dotnet\shared")]
    [InlineData(@"C:\Program Files\Common Files\System")]
    [InlineData(@"C:\Program Files\Common Files\System\ado")]
    [InlineData(@"C:\Program Files\Common Files\Services")]
    [InlineData(@"C:\Program Files\Windows Mail")]
    [InlineData(@"C:\Program Files\Windows Media Player")]
    [InlineData(@"C:\Program Files\Windows Photo Viewer")]
    [InlineData(@"C:\Program Files\Windows Security")]
    [InlineData(@"C:\Program Files\Windows Sidebar")]
    [InlineData(@"C:\Program Files\Reference Assemblies")]
    [InlineData(@"C:\Program Files\MSBuild")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\EdgeWebView")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\EdgeWebView\Application")]
    [InlineData(@"C:\ProgramData\Microsoft\Crypto")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows Defender")]
    [InlineData(@"C:\ProgramData\Microsoft\Windows\WER")]
    [InlineData(@"C:\ProgramData\Packages")]
    [InlineData(@"C:\ProgramData\ssh")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Crypto")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Protect")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\Credentials")]
    [InlineData(@"C:\Users\u\AppData\Roaming\Microsoft\SystemCertificates")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\Windows")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\Windows\Explorer")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\Credentials")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\Vault")]
    [InlineData(@"C:\Users\u\.config")]
    [InlineData(@"C:\Users\bob\.config")]
    public void SharedFolder_Rejected(string path)
    {
        using var world = new GuardWorld();

        var verdict = world.Evaluate(world.File(path, isDirectory: true));

        Assert.Equal((false, SafetyRuleId.S03), (verdict.IsAllowed, verdict.Rule));
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\ODBC")]
    [InlineData(@"HKLM\SOFTWARE\ODBC\ODBCINST.INI")]
    [InlineData(@"HKLM\SOFTWARE\ODBC\ODBCINST.INI\ODBC Drivers")]
    [InlineData(@"HKCU\Software\ODBC\ODBC.INI")]
    [InlineData(@"HKLM\SOFTWARE\WOW6432Node\ODBC")]
    [InlineData(@"HKLM\SOFTWARE\Clients")]
    [InlineData(@"HKLM\SOFTWARE\Clients\StartMenuInternet")]
    [InlineData(@"HKLM\SOFTWARE\RegisteredApplications")]
    [InlineData(@"HKLM\SOFTWARE\Khronos")]
    [InlineData(@"HKLM\SOFTWARE\Khronos\Vulkan")]
    [InlineData(@"HKLM\SOFTWARE\Khronos\OpenCL\Vendors")]
    [InlineData(@"HKLM\SOFTWARE\OpenSSH")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Cryptography")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\.NETFramework")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Ole")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\Windows Defender")]
    [InlineData(@"HKLM\SOFTWARE\Microsoft\SystemCertificates")]
    public void SharedKey_Rejected(string key)
    {
        using var world = new GuardWorld();

        var verdict = world.Evaluate(world.Key(key));

        Assert.Equal((false, SafetyRuleId.S04), (verdict.IsAllowed, verdict.Rule));
    }

    [Theory]
    [InlineData(@"C:\Users\bob\AppData\Local\Programs\Zorbix")]
    [InlineData(@"C:\Users\bob\AppData\Roaming\Zorbix")]
    [InlineData(@"C:\Users\bob\Documents\Zorbix")]
    [InlineData(@"C:\Program Files\Common Files\Zorbix")]
    [InlineData(@"C:\ProgramData\Microsoft\Zorbix")]
    [InlineData(@"C:\Users\u\AppData\Local\Microsoft\Teams")]
    [InlineData(@"C:\Program Files (x86)\Microsoft\Zorbix")]
    [InlineData(@"C:\Users\u\.config\zorbix")]
    public void FolderOfAProgramInsideThem_StillAllowed(string path)
    {
        using var world = new GuardWorld();

        Assert.True(world.Evaluate(world.File(path, isDirectory: true)).IsAllowed);
    }

    [Theory]
    [InlineData(@"HKLM\SOFTWARE\Clients\StartMenuInternet\Zorbix")]
    [InlineData(@"HKLM\SOFTWARE\ODBC\ODBCINST.INI\Zorbix Driver")]
    [InlineData(@"HKCU\Software\Microsoft\Zorbix")]
    public void KeyOfAProgramInsideThem_StillAllowed(string key)
    {
        using var world = new GuardWorld();

        Assert.True(world.Evaluate(world.Key(key)).IsAllowed);
    }
}
