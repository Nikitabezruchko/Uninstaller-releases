using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Paths;

/// <summary>F-007: every refusal is a code (FR-1), never an exception or a root/current folder.</summary>
public sealed class PathNormalizerRejectionTests
{
    private readonly FakeSystem _system = FakeSystem.CreateDefault();

    private PathNormalizer Normalizer => new(_system.Environment, _system.FileSystem);

    public static TheoryData<string?, PathInputKind, PathRejectReason> FileSystemRejections => new()
    {
        // AC-1, FR-2.
        { null, PathInputKind.Text, PathRejectReason.Empty },
        { "", PathInputKind.Text, PathRejectReason.Empty },
        { "   ", PathInputKind.Text, PathRejectReason.Empty },
        { "   ", PathInputKind.Literal, PathRejectReason.Empty },
        { @"\", PathInputKind.Text, PathRejectReason.Empty },
        { "/", PathInputKind.Text, PathRejectReason.Empty },
        { ".", PathInputKind.Text, PathRejectReason.Empty },
        { "..", PathInputKind.Text, PathRejectReason.Empty },

        // AC-2, FR-4.
        { @"%NOT_DEFINED%\App", PathInputKind.Text, PathRejectReason.UnexpandedVariable },
        { @"%ProgramFiles%\%X%", PathInputKind.Text, PathRejectReason.UnexpandedVariable },

        // Edge cases: a '%' pair in a folder name, "%%".
        { @"C:\100%a%", PathInputKind.Literal, PathRejectReason.UnexpandedVariable },
        { @"C:\%%\x", PathInputKind.Literal, PathRejectReason.UnexpandedVariable },

        // AC-5, FR-5.
        { @"App\x", PathInputKind.Text, PathRejectReason.Relative },
        { "C:App", PathInputKind.Text, PathRejectReason.Relative },
        { @"\App", PathInputKind.Text, PathRejectReason.Relative },
        { "C:", PathInputKind.Text, PathRejectReason.Relative },
        { @"\\server", PathInputKind.Text, PathRejectReason.Relative },
        { @"\\server\", PathInputKind.Text, PathRejectReason.Relative },

        // AC-16, FR-6.
        { @"\\.\PhysicalDrive0", PathInputKind.Literal, PathRejectReason.UnsupportedForm },
        { @"\\?\Volume{0b1c2d3e-0000-0000-0000-000000000000}\x", PathInputKind.Literal, PathRejectReason.UnsupportedForm },
        { @"\\?\GLOBALROOT\Device\x", PathInputKind.Literal, PathRejectReason.UnsupportedForm },
        { @"\??\C:\x", PathInputKind.Literal, PathRejectReason.UnsupportedForm },

        // AC-17, FR-10.
        { @"C:\App\x.txt:stream", PathInputKind.Literal, PathRejectReason.AlternateDataStream },
        { @"C:\App\a|b", PathInputKind.Literal, PathRejectReason.InvalidCharacters },
        { "C:\\App\\a\u0001b", PathInputKind.Literal, PathRejectReason.InvalidCharacters },

        // AC-13, AC-14, FR-9 — any form, any kind.
        { @"C:\Windows.", PathInputKind.Text, PathRejectReason.AmbiguousSegment },
        { @"C:\Windows .", PathInputKind.Literal, PathRejectReason.AmbiguousSegment },
        { @"C:\App \x", PathInputKind.Text, PathRejectReason.AmbiguousSegment },
        { @"C:\App \x", PathInputKind.Literal, PathRejectReason.AmbiguousSegment },
        { @"\\?\C:\Windows.\x", PathInputKind.Literal, PathRejectReason.AmbiguousSegment },

        // AC-29, AC-31, FR-3: literal input is never trimmed or unquoted.
        { @"C:\ProgramData\Vendor ", PathInputKind.Literal, PathRejectReason.AmbiguousSegment },
        { "\"C:\\App\\x.exe\"", PathInputKind.Literal, PathRejectReason.InvalidCharacters },

        // AC-10: a quote inside the path after removing the enclosing pair.
        { "C:\\App\\\"x.exe", PathInputKind.Text, PathRejectReason.InvalidCharacters },

        // AC-7, FR-11: an 8.3 name in the missing part.
        { @"C:\NOEXIST~1\App", PathInputKind.Literal, PathRejectReason.UnresolvableShortName },
    };

    [Theory]
    [MemberData(nameof(FileSystemRejections))]
    public void Normalize_Rejects(string? input, PathInputKind kind, PathRejectReason expected)
    {
        var result = Normalizer.Normalize(input, kind);

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.Reason);
        Assert.True(_system.Mutations.IsEmpty);
    }

    /// <summary>AC-3: a variable defined as "" never yields a root or the current folder.</summary>
    [Theory]
    [InlineData("%EMPTY%")]
    [InlineData(@"C:\%EMPTY%")]
    [InlineData(@"%EMPTY%\App")]
    public void Normalize_EmptyVariable_IsRejected(string input)
    {
        _system.Environment.SetVariable("EMPTY", string.Empty);

        var result = Normalizer.Normalize(input, PathInputKind.Text);

        Assert.False(result.IsSuccess);
        Assert.Contains(result.Reason, new[] { PathRejectReason.Empty, PathRejectReason.UnexpandedVariable });
    }

    /// <summary>Edge case: a value containing '%' is not expanded again; the leftover pair is a refusal.</summary>
    [Fact]
    public void Normalize_ValueWithPercent_NotExpandedTwice()
    {
        _system.Environment.SetVariable("NESTED", "%ProgramFiles%");

        var result = Normalizer.Normalize(@"%NESTED%\App", PathInputKind.Text);

        Assert.Equal(PathRejectReason.UnexpandedVariable, result.Reason);
    }

    /// <summary>AC-18: longer than 32 767 — TooLong.</summary>
    [Fact]
    public void Normalize_TooLong_IsRejected()
    {
        var path = @"C:\" + string.Join('\\', Enumerable.Repeat(new string('a', 99), 400));
        path = path[..32_768];

        var result = Normalizer.Normalize(path, PathInputKind.Literal);

        Assert.Equal(PathRejectReason.TooLong, result.Reason);
    }

    /// <summary>Edge case: the file system throws while expanding 8.3 — a code, no exception.</summary>
    [Fact]
    public void Normalize_ShortNameExpansionFails_IsUnresolvable()
    {
        _system.FileSystem.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");
        _system.FileSystem.InjectFault(FakeFileSystemOperation.TryGetLongPath, @"C:\PROGRA~2", IoErrorKind.AccessDenied);

        var result = Normalizer.Normalize(@"C:\PROGRA~2\Steam", PathInputKind.Literal);

        Assert.Equal(PathRejectReason.UnresolvableShortName, result.Reason);
    }

    /// <summary>Edge case: a longer prefix throws while a shorter one is accessible — the shorter one is not used.</summary>
    [Fact]
    public void Normalize_LongerPrefixFails_ShorterIsNotUsed()
    {
        _system.FileSystem.AddDirectory(@"C:\Program Files (x86)\Vendor Suite");
        _system.FileSystem.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");
        _system.FileSystem.AddShortName(@"C:\Program Files (x86)\Vendor Suite", "VENDOR~1");
        _system.FileSystem.InjectFault(FakeFileSystemOperation.TryGetLongPath, @"C:\PROGRA~2\VENDOR~1", IoErrorKind.AccessDenied);

        var result = Normalizer.Normalize(@"C:\PROGRA~2\VENDOR~1\x", PathInputKind.Literal);

        Assert.Equal(PathRejectReason.UnresolvableShortName, result.Reason);
    }

    public static TheoryData<string?, PathRejectReason> RegistryRejections => new()
    {
        // AC-23, FR-15.
        { @"HKCR\.txt", PathRejectReason.UnsupportedForm },
        { @"HKEY_CLASSES_ROOT\Discord", PathRejectReason.UnsupportedForm },
        { @"HKU\S-1-5-21-1\Software", PathRejectReason.UnsupportedForm },
        { @"HKEY_CURRENT_CONFIG\x", PathRejectReason.UnsupportedForm },
        { @"HKXX\x", PathRejectReason.UnsupportedForm },

        // AC-24, FR-17.
        { @"HKLM\SOFTWARE\\Discord", PathRejectReason.Empty },
        { "", PathRejectReason.Empty },
        { "  ", PathRejectReason.Empty },
        { null, PathRejectReason.Empty },
    };

    [Theory]
    [MemberData(nameof(RegistryRejections))]
    public void NormalizeRegistryKey_Rejects(string? input, PathRejectReason expected)
    {
        var result = Normalizer.NormalizeRegistryKey(input, RegistryView.Registry64, PathInputKind.Text);

        Assert.False(result.IsSuccess);
        Assert.Equal(expected, result.Reason);
    }

    /// <summary>AC-27, FR-16: the view is always explicit.</summary>
    [Fact]
    public void NormalizeRegistryKey_WithoutView_IsRejected()
    {
        var byText = Normalizer.NormalizeRegistryKey(@"HKLM\SOFTWARE\Discord", default, PathInputKind.Text);
        var byParts = Normalizer.NormalizeRegistryKey(RegistryHive.LocalMachine, default, @"SOFTWARE\Discord", PathInputKind.Literal);

        Assert.Equal(PathRejectReason.ViewNotSpecified, byText.Reason);
        Assert.Equal(PathRejectReason.ViewNotSpecified, byParts.Reason);
    }
}
