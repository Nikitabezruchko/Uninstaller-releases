using System.Reflection;
using Uninstaller.Core.Findings;
using static Uninstaller.Core.Tests.Findings.FindingFixtures;

namespace Uninstaller.Core.Tests.Findings;

/// <summary>F-009 AC-22, NFR-1: no mutating API on the model.</summary>
public sealed class ImmutabilityTests
{
    [Theory]
    [InlineData(typeof(Finding))]
    [InlineData(typeof(Candidate))]
    [InlineData(typeof(Evidence))]
    [InlineData(typeof(SkipReason))]
    [InlineData(typeof(ConflictingProgram))]
    [InlineData(typeof(RemovalTargets))]
    [InlineData(typeof(RemovalTarget))]
    public void NoPublicSetters(Type type)
    {
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            Assert.True(property.SetMethod is null || !property.SetMethod.IsPublic, $"{type.Name}.{property.Name} is settable.");
        }

        Assert.All(type.GetFields(BindingFlags.Public | BindingFlags.Instance), f => Assert.True(f.IsInitOnly, f.Name));
    }

    [Fact]
    public void Finding_HasNoPublicConstructor_AndReadOnlyCollections()
    {
        Assert.Empty(typeof(Finding).GetConstructors(BindingFlags.Public | BindingFlags.Instance));
        Assert.Empty(typeof(RemovalTarget).GetConstructors(BindingFlags.Public | BindingFlags.Instance));

        var targets = Targets();
        var child = Create(targets, targets.Primary, FindingGroup.Files, Confidence.High, target: File(@"C:\x\a.txt"));
        var finding = Finding.Create(Candidate(FindingGroup.Files, Anchor(A)), targets.Primary, targets, children: [child]);

        AssertReadOnly(finding.Evidence);
        AssertReadOnly(finding.Children);
        AssertReadOnly(targets.All);
        AssertReadOnly(targets.Additional);
        AssertReadOnly(OwnedBy(B, "Steam").Programs);
        Assert.Throws<NotSupportedException>(() => ((IDictionary<string, string>)finding.Evidence[0].Data)["x"] = "y");
    }

    private static void AssertReadOnly<T>(IReadOnlyList<T> list)
    {
        Assert.True(((ICollection<T>)list).IsReadOnly);
        Assert.IsNotType<List<T>>(list);
        Assert.IsNotType<T[]>(list);
    }
}
