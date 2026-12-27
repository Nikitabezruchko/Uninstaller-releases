using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Architecture;

[Trait("Category", "Architecture")]
public sealed class AppManifestTests
{
    private static readonly XNamespace AsmV3 = "urn:schemas-microsoft-com:asm.v3";
    private static readonly XNamespace Compatibility = "urn:schemas-microsoft-com:compatibility.v1";
    private static readonly XNamespace WindowsSettings2016 = "http://schemas.microsoft.com/SMI/2016/WindowsSettings";

    private const string Windows10And11Id = "{8e0f7a12-bfb3-4fe8-b9a5-48fd50a15a9a}";

    [Fact]
    public void Manifest_RequiresAdministrator()
    {
        var level = Assert.Single(LoadManifest().Descendants(AsmV3 + "requestedExecutionLevel"));

        Assert.Equal("requireAdministrator", (string?)level.Attribute("level"));
        Assert.Equal("false", (string?)level.Attribute("uiAccess"));
    }

    [Fact]
    public void Manifest_IsLongPathAware()
    {
        var element = Assert.Single(LoadManifest().Descendants(WindowsSettings2016 + "longPathAware"));

        Assert.Equal("true", element.Value.Trim(), ignoreCase: true);
    }

    [Fact]
    public void Manifest_IsPerMonitorV2()
    {
        var element = Assert.Single(LoadManifest().Descendants(WindowsSettings2016 + "dpiAwareness"));

        Assert.Equal("PerMonitorV2", element.Value.Split(',')[0].Trim());
    }

    [Fact]
    public void Manifest_SupportsWindows10And11()
    {
        var ids = LoadManifest().Descendants(Compatibility + "supportedOS")
            .Select(e => (string?)e.Attribute("Id"));

        Assert.Contains(Windows10And11Id, ids, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void AppProject_EmbedsManifest()
    {
        var project = XDocument.Load(RepositoryLayout.Combine("src/Uninstaller.App/Uninstaller.App.csproj"));

        var manifest = Assert.Single(project.Descendants(), e => e.Name.LocalName == "ApplicationManifest");

        Assert.Equal("app.manifest", manifest.Value.Trim());
    }

    private static XDocument LoadManifest() =>
        XDocument.Load(RepositoryLayout.Combine("src/Uninstaller.App/app.manifest"));
}
