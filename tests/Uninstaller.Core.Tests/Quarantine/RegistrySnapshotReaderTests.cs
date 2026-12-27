using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Quarantine;
using Uninstaller.Core.Tests.Scanning.Providers;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Quarantine;

/// <summary>F-039 FR-2, FR-3: a key is copied exactly or not at all. Anything the copy could not hold refuses the whole key (S-12).</summary>
public sealed class RegistrySnapshotReaderTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView View = RegistryView.Registry64;
    private const string Root = @"Software\Acme";

    private readonly FakeRegistry _registry = new FakeRegistry().AddValue(Cu, View, Root, "a", RegistryValue.DWord(1)).AddValue(Cu, View, Root + @"\Sub", "b", RegistryValue.String("x"));

    private RegistrySnapshotFailure Refused(IRegistry? registry = null)
    {
        var (snapshot, failure) = RegistrySnapshotReader.ReadKey(registry ?? _registry, Cu, Root);
        Assert.Null(snapshot);
        Assert.True(_registry.Log.IsEmpty);
        return failure!;
    }

    /// <summary>A .reg file cannot express these names, so the copy would lose them: a line break and the halves of a symbol of two parts
    /// (given by number, an attribute cannot hold a half).</summary>
    [Theory]
    [InlineData(0x0A)]
    [InlineData(0xD83D)]
    [InlineData(0xDE00)]
    public void NameTheCopyCannotHold_RefusesTheKey(int odd)
    {
        var name = "x" + (char)odd;
        var values = new FakeRegistry().AddValue(Cu, View, Root + @"\Sub", name, RegistryValue.DWord(1));
        var keys = new FakeRegistry().AddKey(Cu, View, $@"{Root}\Sub\{name}");

        foreach (var registry in new[] { values, keys })
        {
            var failure = Refused(registry);
            Assert.Equal((RegistryQuarantineStatus.Failed, RegistryQuarantineError.UnrepresentableName), (failure.Status, failure.Error));
            Assert.StartsWith(@"HKCU\Software\Acme\Sub", failure.ProblemKey, StringComparison.Ordinal);
        }

        Assert.Equal(RegistryQuarantineError.UnrepresentableName, RegistrySnapshotReader.ReadValue(values, Cu, Root + @"\Sub", name).Failure!.Error);
        Assert.Equal(RegistryQuarantineError.UnrepresentableName, RegistrySnapshotReader.ReadKey(keys, Cu, $@"{Root}\Sub\{name}").Failure!.Error);
    }

    [Fact]
    public void WholeSymbolOfTwoHalves_IsCopied()
    {
        _registry.AddValue(Cu, View, Root, "smile \uD83D\uDE00", RegistryValue.DWord(1));

        Assert.Equal(["a", "smile \uD83D\uDE00"], RegistrySnapshotReader.ReadKey(_registry, Cu, Root).Snapshot!.Keys[0].Values.Select(v => v.Name));
    }

    /// <summary>Something disappears between the listing and the reading: the copy would not be what is deleted.</summary>
    [Theory]
    [InlineData(nameof(IRegistry.GetValueBytes), Root)]
    [InlineData(nameof(IRegistry.GetKeyInfo), Root + @"\Sub")]
    public void ContentChangesWhileItIsRead_RefusesTheKey(string operation, string at)
    {
        var world = new FakeRegistry().AddValue(Cu, View, Root, "a", RegistryValue.DWord(1)).AddKey(Cu, View, Root + @"\Sub");
        var registry = new RecordingRegistry(world);
        registry.OnCall = (op, key) =>
        {
            if (op == operation && key == at)
            {
                registry.OnCall = null;
                if (op == nameof(IRegistry.GetValueBytes))
                {
                    world.DeleteValue(Cu, View, Root, "a");
                }
                else
                {
                    world.DeleteKeyTree(Cu, View, Root + @"\Sub");
                }
            }
        };

        var failure = Refused(registry);

        Assert.Equal((RegistryQuarantineStatus.Failed, RegistryQuarantineError.ReadFailed, IoErrorKind.NotFound), (failure.Status, failure.Error, failure.IoError));
        Assert.Equal(@"HKCU\" + at, failure.ProblemKey);
    }

    [Fact]
    public void ClosedSubkeyOrALinkInside_RefusesTheKey_AndNamesTheSubkey()
    {
        _registry.InjectFault(FakeRegistryOperation.GetValueNames, Cu, View, Root + @"\Sub", IoErrorKind.AccessDenied);
        var closed = Refused();
        Assert.Equal((RegistryQuarantineStatus.Failed, IoErrorKind.AccessDenied, @"HKCU\Software\Acme\Sub"), (closed.Status, closed.IoError, closed.ProblemKey));

        _registry.AddLink(Cu, View, Root + @"\Link", @"\REGISTRY\MACHINE\SOFTWARE\Other");
        var link = Refused();
        Assert.Equal((RegistryQuarantineStatus.SkippedRegistryLink, @"HKCU\Software\Acme\Link"), (link.Status, link.ProblemKey));
    }

    [Fact]
    public void RootThatCannotBeDescribed_IsAFailure()
    {
        _registry.InjectFault(FakeRegistryOperation.GetKeyInfo, Cu, View, Root, IoErrorKind.AccessDenied, times: 2);

        Assert.Equal(IoErrorKind.AccessDenied, Refused().IoError);
        Assert.Equal(IoErrorKind.AccessDenied, RegistrySnapshotReader.ReadValue(_registry, Cu, Root, "a").Failure!.IoError);
    }
}
