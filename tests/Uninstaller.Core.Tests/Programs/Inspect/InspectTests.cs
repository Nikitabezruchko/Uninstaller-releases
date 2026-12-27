using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Programs;
using Uninstaller.Core.Programs.Inspect;
using Uninstaller.Testing;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Programs.Inspect;

/// <summary>F-025 AC-8…AC-12: what may be opened (S-19). Pure rules plus the folder probe on the fake file system.</summary>
public sealed class InspectTests
{
    [Fact]
    public void PublisherUrl_TakesTheFirstNonEmpty_AC9_AC10()
    {
        Assert.Equal("https://discord.com/", PublisherUrl.From(new ProgramData { UrlInfoAbout = "https://discord.com" })!.AbsoluteUri);
        Assert.Equal("https://www.example.com/", PublisherUrl.From(new ProgramData { UrlInfoAbout = " ", HelpLink = "www.example.com" })!.AbsoluteUri);
        Assert.Equal("http://a.org/x?y=1", PublisherUrl.From(new ProgramData { UrlUpdateInfo = "http://a.org/x?y=1" })!.AbsoluteUri);
    }

    [Theory]
    [InlineData(@"C:\Windows\System32\cmd.exe")]
    [InlineData("file:///C:/x.exe")]
    [InlineData("javascript:alert(1)")]
    [InlineData("ms-settings:")]
    [InlineData(@"\\srv\share\x.exe")]
    [InlineData("calc")]
    [InlineData("https://exa mple.com")]
    [InlineData("https://user@example.com")]
    [InlineData("user@example.com")]
    [InlineData("ftp://example.com/x")]
    public void PublisherUrl_RefusesAnythingButWebAddresses_AC11(string value)
    {
        Assert.Null(PublisherUrl.From(new ProgramData { UrlInfoAbout = value }));
    }

    [Fact]
    public void PublisherUrl_InvalidFirstValue_DoesNotFallThroughToTheNext()
    {
        Assert.Null(PublisherUrl.From(new ProgramData { UrlInfoAbout = @"C:\x.exe", HelpLink = "https://good.example.com" }));
        Assert.Null(PublisherUrl.Validate("https://example.com/" + new string('a', 2100)));
    }

    private readonly FakeSystem _system = FakeSystem.CreateDefault("u");

    private InstallFolderProbe Probe(IFileSystem? fs = null) =>
        new(new PathNormalizer(_system.Environment, fs ?? _system.FileSystem), _system.Environment, fs ?? _system.FileSystem, new ListLogger<InstallFolderProbe>());

    private static ProgramData At(string? location) => new() { InstallLocation = location is null ? null : new RegText(location, false) };

    [Fact]
    public void Probe_ExistingFolder_IsAvailable_AC7()
    {
        _system.FileSystem.AddDirectory(@"C:\Apps\Foo");

        var result = Probe().Probe(At(@"C:\Apps\Foo"));

        Assert.Equal(FolderAvailability.Available, result.State);
        Assert.Equal(@"C:\Apps\Foo", result.Path);
    }

    [Fact]
    public void Probe_FileMissingFolderAndNoValue_AreNotOpenable_AC8()
    {
        _system.FileSystem.AddDirectory(@"C:\Apps\Foo").AddFile(@"C:\Apps\Foo\foo.exe");

        Assert.Equal(FolderAvailability.NotFound, Probe().Probe(At(@"C:\Apps\Foo\foo.exe")).State);
        Assert.Equal(FolderAvailability.NotFound, Probe().Probe(At(@"C:\Apps\Missing")).State);
        Assert.Equal(FolderAvailability.NotSpecified, Probe().Probe(At(null)).State);
    }

    [Fact]
    public void Probe_NetworkVolumeAndUnknownVariable_NeverTouchTheFileSystem()
    {
        _system.Environment.AddVolume(@"\\srv\share\", VolumeKind.Network);
        var recording = new RecordingFileSystem(_system.FileSystem);
        var probe = Probe(recording);

        var network = probe.Probe(At(@"\\srv\share\Apps"));
        var variable = probe.Probe(At(@"%UNKNOWN_VAR_X%\Apps"));

        Assert.Equal(FolderAvailability.NotFound, network.State);
        Assert.Equal(FolderAvailability.NotSpecified, variable.State);
        Assert.DoesNotContain(recording.Calls, c => c.Operation == nameof(IFileSystem.GetEntry));
    }
}
