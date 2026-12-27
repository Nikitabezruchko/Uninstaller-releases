using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Anchors;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Paths;
using Uninstaller.Core.Removal;
using Uninstaller.Testing.Fakes;
using static Uninstaller.Core.Tests.Removal.RemovalFixture;

namespace Uninstaller.Core.Tests.Removal;

/// <summary>BUG-036-05: the alias key and its versioned ProgID are both removed in either order; a changed alias stays.</summary>
public sealed class ProtocolAliasRemovalTests
{
    private const string Classes = @"Software\Classes";
    private const string Alias = "discord";
    private const string Versioned = "Discord.Url.4";

    private readonly RemovalFixture _f = new();

    public ProtocolAliasRemovalTests()
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\{Versioned}\shell\open\command", string.Empty, RegistryValue.String($"\"{Exe}\" \"%1\""))
            .AddValue(Cu, View, $@"{Classes}\{Alias}", "URL Protocol", RegistryValue.String(string.Empty))
            .AddValue(Cu, View, $@"{Classes}\{Alias}\CurVer", string.Empty, RegistryValue.String(Versioned));
    }

    private Finding Key(string name, string? current) => Whole(Finding.Create(
        new Candidate(new RegistryKeyTarget(_f.World.Key($@"HKCU\{Classes}\{name}")), FindingGroup.Associations,
        [
            new(EvidenceKind.AssociationHandler, Confidence.High, _f.Targets.Primary.Program, name,
                [new(EvidenceDataKeys.Exe, Exe), new(EvidenceDataKeys.Binding, EvidenceDataKeys.BindingCommand),
                    .. current is null ? [] : new KeyValuePair<string, string>[] { new(EvidenceDataKeys.ProgId, current) }],
                coversContents: true),
        ]),
        _f.Targets.Primary, _f.Targets));

    private Task<RemovalSummary> Run(params Finding[] items)
    {
        var root = new AnchorRoot(_f.Normalizer.Normalize(App, PathInputKind.Literal).Value!, AnchorRootSource.InstallLocation);
        var index = new ForeignInstallIndex(_f.Targets, 1, [], PathTrie.Build([]), new() { [_f.Targets.Primary] = [(root, RootTrust.Full)] });
        return _f.Executor().ExecuteAsync(new(_f.Targets, [.. items]), index, cancellationToken: Ct);
    }

    private bool Exists(string name) => _f.Registry.KeyExists(Cu, View, $@"{Classes}\{name}");

    [Fact] // R13-2: the name of the scheme is checked again before the removal
    public async Task AliasWithAForeignName_Stays()
    {
        _f.Registry.AddValue(Cu, View, $@"{Classes}\other", "URL Protocol", RegistryValue.String(string.Empty))
            .AddValue(Cu, View, $@"{Classes}\other\CurVer", string.Empty, RegistryValue.String(Versioned));

        var summary = await Run(Key("other", Versioned));

        Assert.Equal(RemovalStatus.Skipped, Assert.Single(summary.Items).Status);
        Assert.True(Exists("other"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AliasAndVersionedProgId_BothGo_InAnyOrder(bool aliasFirst)
    {
        var alias = Key(Alias, Versioned);
        var tree = Key(Versioned, null);

        var summary = await Run(aliasFirst ? [alias, tree] : [tree, alias]);

        Assert.All(summary.Items, i => Assert.Equal(RemovalStatus.Quarantined, i.Status));
        Assert.False(Exists(Alias));
        Assert.False(Exists(Versioned));
    }

    [Theory]
    [InlineData("retargeted")]
    [InlineData("own-command")]
    [InlineData("foreign-versioned")]
    [InlineData("other-scope")] // R13-2
    [InlineData("progid-content")]
    [InlineData("progid-verb")]
    public async Task ChangedAfterTheSearch_TheAliasStays(string change)
    {
        var alias = Key(Alias, Versioned);
        switch (change)
        {
            case "other-scope":
                _f.Registry.AddKey(Core.Abstractions.RegistryHive.LocalMachine, View, $@"SOFTWARE\Classes\{Alias}");
                break;
            case "progid-content":
                _f.Registry.AddKey(Cu, View, $@"{Classes}\{Versioned}\shellex");
                break;
            case "progid-verb":
                _f.Registry.AddValue(Cu, View, $@"{Classes}\{Versioned}\shell\print\command", string.Empty,
                    RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
                break;
            case "retargeted":
                _f.Registry.SetValue(Cu, View, $@"{Classes}\{Alias}\CurVer", string.Empty, RegistryValue.String("Discord.Url.5"));
                break;
            case "own-command":
                _f.Registry.AddValue(Cu, View, $@"{Classes}\{Alias}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\""));
                break;
            default:
                _f.Registry.SetValue(Cu, View, $@"{Classes}\{Versioned}\shell\open\command", string.Empty, RegistryValue.String("\"C:\\Other\\o.exe\" \"%1\""));
                break;
        }

        var summary = await Run(alias);

        var item = Assert.Single(summary.Items);
        Assert.Equal((RemovalStatus.Skipped, "ObjectChanged"), (item.Status, item.ReasonCode));
        Assert.True(Exists(Alias));
    }
}
