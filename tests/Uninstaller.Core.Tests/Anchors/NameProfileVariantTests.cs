using Uninstaller.Core.Anchors;

namespace Uninstaller.Core.Tests.Anchors;

/// <summary>P-12: the program name without the leading publisher word and <see cref="PublisherCommonness"/>.</summary>
public sealed class NameProfileVariantTests
{
    [Theory]
    [InlineData("Acme Viewer", "Acme Inc.", new string[0], "Viewer", NameMatchKind.ExactProgramName)]
    [InlineData("Acme Viewer", "Acme Inc.", new[] { "Acme, Inc" }, "Viewer", NameMatchKind.ExactProgramName)] // shared: still a variant
    [InlineData("Adobe Acrobat", "Adobe Inc.", new string[0], "Acrobat", NameMatchKind.Token)]                // built-in publisher: no variant
    [InlineData("Acme Tool", "Acme Inc.", new string[0], "Tool", NameMatchKind.None)]                          // a stop word is never a name
    [InlineData("Viewer", "Acme Inc.", new string[0], "Viewer", NameMatchKind.ExactProgramName)]
    public void VariantWithoutThePublisherWord(string program, string publisher, string[] others, string name, NameMatchKind expected)
    {
        var profile = NameProfile.Create(program, publisher, others);

        Assert.Equal(expected, profile.Match(name, NameSubject.Directory).Kind);
    }

    [Theory]
    [InlineData("Acme Inc.", new string[0], PublisherCommonness.NotCommon)]
    [InlineData("Acme Inc.", new[] { "ACME Inc" }, PublisherCommonness.SharedWithInstalledProgram)]
    [InlineData("Adobe Inc.", new string[0], PublisherCommonness.BuiltIn)]
    [InlineData("Data Systems", new string[0], PublisherCommonness.NotDistinctive)]
    public void Commonness(string publisher, string[] others, PublisherCommonness expected)
    {
        var profile = NameProfile.Create("Zorbix", publisher, others);

        Assert.Equal(expected, profile.PublisherCommonness);
        Assert.Equal(expected != PublisherCommonness.NotCommon, profile.IsCommonPublisher);
    }
}
