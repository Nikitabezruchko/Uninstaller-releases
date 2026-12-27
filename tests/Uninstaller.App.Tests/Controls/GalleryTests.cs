using System.Xml.Linq;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Controls;

/// <summary>F-012 AC-18: the component gallery exists in Debug builds only.</summary>
public sealed class GalleryTests
{
    private const string GalleryType = "Uninstaller.App.Gallery.ComponentGalleryWindow";

    [Fact]
    public void Project_ExcludesGalleryOutsideDebug()
    {
        var project = XDocument.Load(RepositoryLayout.Combine("src/Uninstaller.App/Uninstaller.App.csproj"));

        var removed = project.Descendants("ItemGroup")
            .Where(g => (string?)g.Attribute("Condition") == "'$(Configuration)' != 'Debug'")
            .Elements()
            .Where(e => (string?)e.Attribute("Remove") == @"Gallery\**")
            .Select(e => e.Name.LocalName);

        Assert.Equal(["Compile", "Page"], removed);
    }

#if DEBUG
    [Fact]
    public void DebugBuild_HasGalleryType() =>
        Assert.NotNull(typeof(CompositionRoot).Assembly.GetType(GalleryType));
#else
    [Fact]
    public void ReleaseBuild_HasNoGalleryType() =>
        Assert.Null(typeof(CompositionRoot).Assembly.GetType(GalleryType));
#endif
}
