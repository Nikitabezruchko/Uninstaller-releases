using System.Reflection;
using Uninstaller.Core.Programs;

namespace Uninstaller.Core.Tests.Programs;

public sealed class ProgramDataTests
{
    private static readonly HashSet<string> PrimaryOnly =
        [nameof(ProgramData.WindowsInstaller), nameof(ProgramData.NoRemove), nameof(ProgramData.NoModify), nameof(ProgramData.Scope)];

    /// <summary>Guard: a property added to ProgramData must be handled by FillFrom (nobody forgets the merge line).</summary>
    [Fact]
    public void FillFrom_CoversEveryProperty()
    {
        var empty = new ProgramData();
        var full = Full();

        var filled = empty.FillFrom(full);

        foreach (var property in typeof(ProgramData).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.Name != "EqualityContract"))
        {
            var expected = PrimaryOnly.Contains(property.Name) ? property.GetValue(empty) : property.GetValue(full);
            Assert.True(Equals(expected, property.GetValue(filled)), $"FillFrom does not handle {property.Name}.");
        }
    }

    [Fact]
    public void FillFrom_KeepsPrimaryValues_AndItsFlags()
    {
        var primary = new ProgramData { DisplayName = "Main", SystemComponent = true, Scope = InstallScope.Machine };
        var other = new ProgramData { DisplayName = "Other", Publisher = "Pub", NoRemove = true, Scope = InstallScope.CurrentUser };

        var merged = primary.FillFrom(other);

        Assert.Equal("Main", merged.DisplayName);
        Assert.Equal("Pub", merged.Publisher);
        Assert.True(merged.SystemComponent);
        Assert.False(merged.NoRemove);
        Assert.Equal(InstallScope.Machine, merged.Scope);
    }

    [Fact]
    public void FillFrom_SystemComponentIsOrOfAllRecords() // S-15, F-017 FR-9
    {
        var plain = new ProgramData { DisplayName = "A" };
        var system = new ProgramData { SystemComponent = true };

        Assert.True(plain.FillFrom(system).SystemComponent);
        Assert.True(system.FillFrom(plain).SystemComponent);
        Assert.False(plain.FillFrom(plain).SystemComponent);
    }

    [Fact]
    public void FillFrom_KeyTimeDateYieldsToARealInstallDate()
    {
        var keyTime = new ProgramData { InstallDate = new DateOnly(2026, 12, 1), InstallDateFromKeyTime = true };
        var real = new ProgramData { InstallDate = new DateOnly(2020, 1, 1) };

        var merged = keyTime.FillFrom(real);

        Assert.Equal((new DateOnly(2020, 1, 1), false), (merged.InstallDate, merged.InstallDateFromKeyTime));
        Assert.Equal(new DateOnly(2020, 1, 1), real.FillFrom(keyTime).InstallDate);
    }

    private static ProgramData Full()
    {
        object data = new ProgramData();
        foreach (var property in typeof(ProgramData).GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.CanWrite))
        {
            object? value = property.PropertyType switch
            {
                var t when t == typeof(string) => "x",
                var t when t == typeof(RegText?) => new RegText("x", true),
                var t when t == typeof(DateOnly?) => new DateOnly(2024, 1, 1),
                var t when t == typeof(long?) => 1L,
                var t when t == typeof(bool) => true,
                var t when t == typeof(ProgramArchitecture) => ProgramArchitecture.X64,
                var t when t == typeof(InstallScope) => InstallScope.CurrentUser,
                var t when t == typeof(InstallerType) => InstallerType.Store,
                var t when t == typeof(MsiRegistration) => MsiRegistration.Registered,
                var t when t == typeof(PackageHealth) => PackageHealth.Corrupted,
                var t when t == typeof(SizeState) => SizeState.Exact,
                var t when t == typeof(LauncherRole) => LauncherRole.Game,
                var t when t == typeof(DetectedKind) => DetectedKind.Game,
                var t => throw new InvalidOperationException($"Unhandled property type {t} of {property.Name}: extend this test and FillFrom."),
            };
            property.SetValue(data, value);
        }

        return (ProgramData)data;
    }
}
