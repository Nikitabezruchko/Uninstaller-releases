using System.IO;
using System.Reflection;
using System.Text.RegularExpressions;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Updates;
using Uninstaller.Platform.Instance;

namespace Uninstaller.App.Tests.Startup;

/// <summary>
/// F-090 (FR-3, FR-6, FR-8, SAFETY S-03, S-12, S-13): the text of installer\Uninstaller.iss. The installer itself is never started
/// by a test (S-17); its behaviour is checked by hand in a sandbox (AC-2 … AC-6).
/// </summary>
public sealed class InstallerScriptTests
{
    private static readonly string[] InstalledFiles =
    [
        "Uninstaller.App.exe", "D3DCompiler_47_cor3.dll", "PenImc_cor3.dll", "PresentationNative_cor3.dll",
        "vcruntime140_cor3.dll", "wpfgfx_cor3.dll", "THIRD-PARTY-NOTICES.txt",
    ];

    private static readonly string RepositoryRoot = typeof(InstallerScriptTests).Assembly
        .GetCustomAttributes<AssemblyMetadataAttribute>().Single(a => a.Key == "Uninstaller.RepositoryRoot").Value!;

    // Without comment lines: they may name what the script must not contain.
    private static readonly string[] Lines = File.ReadAllLines(Path.Combine(RepositoryRoot, "installer", "Uninstaller.iss"))
        .Select(l => l.Trim())
        .Where(l => l.Length > 0 && !l.StartsWith(';') && !l.StartsWith("//", StringComparison.Ordinal))
        .ToArray();

    private static string[] Section(string name) =>
        Lines.SkipWhile(l => l != $"[{name}]").Skip(1).TakeWhile(l => !(l.StartsWith('[') && l.EndsWith(']'))).ToArray();

    [Fact]
    public void IdentityAndMutex_MatchTheApplication()
    {
        Assert.Contains("AppId={" + InstallerIdentity.AppId, Section("Setup"));
        Assert.Contains(Lines, l => l.EndsWith($@"\Uninstall\{InstallerIdentity.UninstallKeyName}';", StringComparison.Ordinal));
        Assert.Contains($"MutexName = '{NamedSingleInstance.MachineMutexName}';", Lines);
    }

    [Fact]
    public void Setup_HasAFixedFolder_AndNeverClosesProcesses()
    {
        var setup = Section("Setup");
        foreach (var line in new[]
        {
            @"DefaultDirName={commonpf64}\Uninstaller", "DisableDirPage=yes", "UsePreviousAppDir=no", "PrivilegesRequired=admin",
            "CloseApplications=no", "RestartApplications=no",
        })
        {
            Assert.Contains(line, setup);
        }

        Assert.DoesNotContain(setup, l => l.StartsWith("AppMutex", StringComparison.OrdinalIgnoreCase)
            || l.StartsWith("PrivilegesRequiredOverridesAllowed", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Uninstall_RemovesOnlyWhatWasInstalled()
    {
        foreach (var section in new[] { "[InstallDelete]", "[UninstallDelete]", "[Registry]", "[Dirs]" })
        {
            Assert.DoesNotContain(section, Lines, StringComparer.OrdinalIgnoreCase);
        }

        var files = Section("Files");
        Assert.NotEmpty(files);
        Assert.All(files, l => Assert.DoesNotContain('*', l));
        Assert.DoesNotContain(Lines, l => l.Contains("{src}", StringComparison.OrdinalIgnoreCase)
            || l.Contains("uninsdelete", StringComparison.OrdinalIgnoreCase)
            || l.Contains("RegDelete", StringComparison.Ordinal) || l.Contains("DelTree", StringComparison.Ordinal)
            || l.Contains("DeleteFile", StringComparison.Ordinal) || l.Contains("TerminateProcess", StringComparison.Ordinal));
        Assert.Contains("Parameters: \"--unregister-shell\"", Assert.Single(Section("UninstallRun")), StringComparison.Ordinal);
    }

    [Fact]
    public void EveryInstalledItem_IsOneOfTheKnownOnes()
    {
        Assert.Equal(InstalledFiles.Select(f => $@"Source: ""{{#PublishDir}}\{f}""; DestDir: ""{{app}}""; Flags: ignoreversion"), Section("Files"));
        Assert.Equal(
            [
                @"Name: ""{autoprograms}\Uninstaller""; Filename: ""{app}\Uninstaller.App.exe""",
                @"Name: ""{autodesktop}\Uninstaller""; Filename: ""{app}\Uninstaller.App.exe""; Tasks: desktopicon",
            ],
            Section("Icons"));
        Assert.Equal(2, Section("Run").Length);
        Assert.All(Section("Run"), l => Assert.StartsWith(@"Filename: ""{app}\Uninstaller.App.exe"";", l, StringComparison.Ordinal));
        Assert.DoesNotContain(Lines, l => l.StartsWith("#include", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Code_ChangesNoFilesOrRegistry_AndRefusesBeforeInstalling()
    {
        var code = string.Join('\n', Section("Code"));
        Assert.DoesNotMatch(@"(?i)\b(Exec\w*|ShellExec\w*|RemoveDir|RenameFile|DelTree|DeleteFile|FileCopy|CopyFile|SaveString\w*|RegWrite\w*|RegDelete\w*|MoveFile\w*|DeleteFileW|RemoveDirectoryW|Save)\b", code);

        var prepare = string.Join('\n', Lines.SkipWhile(l => !l.StartsWith("function PrepareToInstall", StringComparison.Ordinal))
            .TakeWhile(l => !l.StartsWith("procedure CurStepChanged", StringComparison.Ordinal)));
        Assert.Contains(@"ExpandConstant('{commonpf64}\Uninstaller')) <> 0", prepare, StringComparison.Ordinal);
        Assert.Contains("Result := CustomMessage('WrongFolder');", prepare, StringComparison.Ordinal);
        Assert.Contains("Foreign := ForeignFile;", prepare, StringComparison.Ordinal);
        Assert.Contains("Result := FmtMessage(CustomMessage('ForeignFile'), [Foreign]);", prepare, StringComparison.Ordinal);
    }

    // F-081 FR-6: only a silent run asked for it opens the application, after the mutex is released.
    [Fact]
    public void Update_OpensTheApplicationAgain_OnlyWhenAsked()
    {
        var run = Assert.Single(Section("Run"), l => l.Contains("skipifnotsilent", StringComparison.Ordinal));
        Assert.EndsWith("Check: RelaunchRequested; BeforeInstall: ReleaseGate", run, StringComparison.Ordinal);
        Assert.Contains("Result := ExpandConstant('{param:RELAUNCH|0}') = '1';", Lines);
        Assert.Contains("/RELAUNCH=1", UpdateInstaller.Arguments, StringComparison.Ordinal);
        Assert.Contains("/SILENT", UpdateInstaller.Arguments, StringComparison.Ordinal);
    }

    // safety-1 O-1, M-8 R1-2/R1-3: nothing of another owner that would later be deleted is taken over.
    [Fact]
    public void Install_RefusesForeignShortcutsAlways_AndForeignFilesOnTheFirstInstall()
    {
        var check = string.Join('\n', Lines.SkipWhile(l => l != "function ForeignFile: String;")
            .TakeWhile(l => !l.StartsWith("function PrepareToInstall", StringComparison.Ordinal)));

        // The shortcuts come before the "existing installation" exit, the files of {app} after it.
        var exit = check.IndexOf("if RegKeyExists(HKLM64, UninstallKey) then", StringComparison.Ordinal);
        Assert.InRange(check.IndexOf(@"'{commonprograms}\Uninstaller.lnk'", StringComparison.Ordinal), 0, exit);
        Assert.InRange(check.IndexOf(@"'{commondesktop}\Uninstaller.lnk'", StringComparison.Ordinal), 0, exit);
        Assert.Contains("if WizardIsTaskSelected('desktopicon') and IsForeignShortcut(Result) then", check, StringComparison.Ordinal);
        foreach (var file in InstalledFiles)
        {
            Assert.True(check.IndexOf($@"ExpandConstant('{{app}}\{file}')", StringComparison.Ordinal) > exit, file);
        }

        Assert.Contains(@"ExpandConstant('{commonpf64}\Uninstaller\Uninstaller.App.exe')", string.Join('\n', Lines), StringComparison.Ordinal);
    }

    // M-8 R1-4: a file added to the expected publish set and forgotten here would silently stay out of the installer.
    [Fact]
    public void BuildScript_ExpectsExactlyTheInstalledFiles()
    {
        var script = File.ReadAllText(Path.Combine(RepositoryRoot, "installer", "build.ps1"));
        var list = Regex.Match(script, @"\$expected = @\(([^)]*)\)").Groups[1].Value;

        Assert.Equal(InstalledFiles.Order(StringComparer.Ordinal),
            Regex.Matches(list, "'([^']+)'").Select(m => m.Groups[1].Value).Order(StringComparer.Ordinal));
    }
}
