using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Findings;
using Uninstaller.Core.Scanning.Providers;
using Uninstaller.Testing;

namespace Uninstaller.Core.Tests.Scanning.Providers;

/// <summary>P-93 item 3: the program's own entries of the "open with" lists are findings of their own. Fakes only (S-17).</summary>
public sealed class OpenWithListTests
{
    private const RegistryHive Cu = RegistryHive.CurrentUser;
    private const RegistryView V64 = RegistryView.Registry64;
    private const string Classes = @"Software\Classes";
    private const string FileExts = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts";
    private const string App = @"C:\Program Files\Zorbix";
    private const string Exe = App + @"\zorbix.exe";
    private const string ProgId = "Zorbix.List";

    [Fact]
    public async Task OwnEntriesOfBothLists_AreOffered_ForeignOnesAndUserChoiceAreNot()
    {
        using var w = new ScanWorld();
        w.Anchors.Add("z", "Zorbix", App);
        w.Anchors.Files.AddFile(Exe);
        w.Anchors.System.Registry
            .AddValue(Cu, V64, $@"{Classes}\{ProgId}\shell\open\command", string.Empty, RegistryValue.String($"\"{Exe}\" \"%1\""))
            .AddValue(Cu, V64, $@"{Classes}\.zl\OpenWithProgids", ProgId, RegistryValue.String(string.Empty))
            .AddValue(Cu, V64, $@"{Classes}\.zl\OpenWithProgids", "Other.List", RegistryValue.String(string.Empty))
            .AddValue(Cu, V64, $@"{FileExts}\.zl\OpenWithProgids", ProgId, RegistryValue.None())
            .AddValue(Cu, V64, $@"{FileExts}\.zl\UserChoice", "ProgId", RegistryValue.String(ProgId));
        var targets = await w.CaptureAsync("z");
        var provider = new AssociationLeftoverProvider(w.Anchors.System.Registry, w.Anchors.Files, w.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());

        var values = ScanWorld.All(await w.ScanAsync(targets, provider)).Select(f => (Finding: f, Value: f.Target as RegistryValueTarget))
            .Where(f => f.Value is not null).ToList();

        Assert.Equal([$@"{Classes}\.zl\OpenWithProgids", $@"{FileExts}\.zl\OpenWithProgids"],
            values.Select(v => v.Value!.Key.PhysicalSubKey).Order(StringComparer.OrdinalIgnoreCase));
        Assert.All(values, v =>
        {
            Assert.Equal(ProgId, v.Value!.ValueName);
            Assert.Null(v.Finding.SkipReason);
            Assert.True(v.Finding.IsSelectedByDefault);
        });
    }

    // R1-3: one list that cannot be read does not end the search of the others.
    [Fact]
    public async Task UnreadableList_TheOthersAreStillFound()
    {
        using var w = new ScanWorld();
        w.Anchors.Add("z", "Zorbix", App);
        w.Anchors.Files.AddFile(Exe);
        w.Anchors.System.Registry
            .AddValue(Cu, V64, $@"{Classes}\{ProgId}\shell\open\command", string.Empty, RegistryValue.String($"\"{Exe}\" \"%1\""))
            .AddValue(Cu, V64, $@"{Classes}\.aa\OpenWithProgids", ProgId, RegistryValue.String(string.Empty))
            .AddValue(Cu, V64, $@"{Classes}\.zz\OpenWithProgids", ProgId, RegistryValue.String(string.Empty));
        var targets = await w.CaptureAsync("z");
        var provider = new AssociationLeftoverProvider(UnreadableValues.Over(w.Anchors.System.Registry, $@"{Classes}\.aa\OpenWithProgids"), w.Anchors.Files, w.Anchors.Normalizer,
            new ListLogger<AssociationLeftoverProvider>());

        var values = ScanWorld.All(await w.ScanAsync(targets, provider)).Select(f => f.Target).OfType<RegistryValueTarget>().ToList();

        Assert.Equal($@"{Classes}\.zz\OpenWithProgids", Assert.Single(values).Key.PhysicalSubKey);
    }
}

/// <summary>A registry where the value names of ONE key cannot be listed, although the key itself opens.</summary>
public class UnreadableValues : System.Reflection.DispatchProxy
{
    private IRegistry _inner = null!;
    private string _key = string.Empty;

    public static IRegistry Over(IRegistry inner, string key)
    {
        var proxy = Create<IRegistry, UnreadableValues>();
        ((UnreadableValues)proxy)._inner = inner;
        ((UnreadableValues)proxy)._key = key;
        return proxy;
    }

    protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod!.Name == nameof(IRegistry.GetValueNames) && _key.Equals((string)args![2]!, StringComparison.OrdinalIgnoreCase))
        {
            throw new SystemIoException(IoErrorKind.AccessDenied, _key, "denied");
        }

        try
        {
            return targetMethod.Invoke(_inner, args);
        }
        catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
            throw;
        }
    }
}
