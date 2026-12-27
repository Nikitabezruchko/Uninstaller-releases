namespace Uninstaller.Contracts;

/// <summary>F-003 FR-10, FR-26, AC-29: ISystemEnvironment behaviour shared by the fake and Platform.</summary>
public abstract class SystemEnvironmentContractTests(Func<IEnvironmentContractWorld> createWorld) : IDisposable
{
    private readonly IEnvironmentContractWorld _world = createWorld();

    public void Dispose()
    {
        _world.Dispose();
        GC.SuppressFinalize(this);
    }

    [Fact]
    public void GetDriveAliasTarget_Alias_SystemDrive_Undefined_BadArguments()
    {
        if (!_world.TryDefineDriveAlias(_world.ExistingFolder, out var alias, out var reason))
        {
            Assert.Skip(reason ?? "No free drive letter.");
            return;
        }

        var env = _world.Environment;

        Assert.Equal(_world.ExistingFolder, env.GetDriveAliasTarget(alias));
        Assert.Equal(_world.ExistingFolder, env.GetDriveAliasTarget(alias.ToLowerInvariant()));
        Assert.Null(env.GetDriveAliasTarget(_world.SystemDriveRoot));
        Assert.Null(env.GetDriveAliasTarget(_world.UndefinedDriveRoot));
        Assert.Throws<ArgumentException>(() => env.GetDriveAliasTarget("C:"));
        Assert.Throws<ArgumentException>(() => env.GetDriveAliasTarget(@"C:\x"));
    }

    [Fact]
    public void UiCultureName_ACultureName_NotAffectedByProcessCulture()
    {
        var env = _world.Environment;
        var original = System.Globalization.CultureInfo.CurrentUICulture;
        string before;
        string after;
        try
        {
            before = env.UiCultureName;
            System.Globalization.CultureInfo.CurrentUICulture = System.Globalization.CultureInfo.GetCultureInfo(
                before.StartsWith("ja", StringComparison.OrdinalIgnoreCase) ? "ko-KR" : "ja-JP");
            after = env.UiCultureName;
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = original;
        }

        Assert.False(string.IsNullOrEmpty(before));
        Assert.Equal(before, System.Globalization.CultureInfo.GetCultureInfo(before).Name, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(before, after);
    }

    [Fact]
    public void Expand_UnknownKept_EdgeCases()
    {
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var defined = "UT_A_" + suffix;
        var empty = "UT_E_" + suffix;
        var undefined = "UT_U_" + suffix;
        _world.SetVariable(defined, "x");
        _world.SetVariable(empty, string.Empty);
        var env = _world.Environment;

        Assert.Equal("x", env.ExpandEnvironmentVariables($"%{defined}%"));
        Assert.Equal("X", env.ExpandEnvironmentVariables($"%{defined.ToLowerInvariant()}%").ToUpperInvariant());
        Assert.Equal($"%{undefined}%", env.ExpandEnvironmentVariables($"%{undefined}%"));
        Assert.Equal("ab", env.ExpandEnvironmentVariables($"a%{empty}%b"));
        Assert.Equal("%%", env.ExpandEnvironmentVariables("%%"));
        Assert.Equal("100%", env.ExpandEnvironmentVariables("100%"));
        Assert.Equal("xB%", env.ExpandEnvironmentVariables($"%{defined}%B%"));
        Assert.Equal($"%{undefined}%x", env.ExpandEnvironmentVariables($"%{undefined}%%{defined}%"));
        Assert.Equal(string.Empty, env.ExpandEnvironmentVariables(string.Empty));
    }
}
