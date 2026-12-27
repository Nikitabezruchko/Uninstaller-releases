using System.Runtime.CompilerServices;
using System.Security.Principal;
using Xunit.v3;

namespace Uninstaller.Platform.IntegrationTests.Sandbox;

/// <summary>Base for tests that need the S-17 sandbox: a new sandbox per test, disposed (and checked) after it.</summary>
public abstract class SandboxTestBase : IDisposable
{
    protected TestSandbox Sandbox { get; } = new();

    public void Dispose()
    {
        Sandbox.Dispose();
        GC.SuppressFinalize(this);
    }
}

/// <summary>FR-13: the Sandbox category runs only with UNINSTALLER_SANDBOX=1 (Windows Sandbox / VM).</summary>
public static class SandboxEnvironment
{
    public static bool IsEnabled => System.Environment.GetEnvironmentVariable("UNINSTALLER_SANDBOX") == "1";

    public static bool IsElevated { get; } = ReadElevated();

    public static void RequireElevation()
    {
        if (!IsElevated)
        {
            Assert.Skip("Requires elevation (run the tests as administrator).");
        }
    }

    private static bool ReadElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
    }
}

/// <summary>[Fact] that is skipped unless UNINSTALLER_SANDBOX=1 and carries Category=Sandbox (FR-13, AC-14).</summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class SandboxFactAttribute : FactAttribute, ITraitAttribute
{
    public SandboxFactAttribute([CallerFilePath] string? sourceFilePath = null, [CallerLineNumber] int sourceLineNumber = -1)
        : base(sourceFilePath, sourceLineNumber)
    {
        Skip = "Category=Sandbox: runs only in Windows Sandbox / a VM with UNINSTALLER_SANDBOX=1.";
        SkipUnless = nameof(SandboxEnvironment.IsEnabled);
        SkipType = typeof(SandboxEnvironment);
    }

    public IReadOnlyCollection<KeyValuePair<string, string>> GetTraits() => [new("Category", "Sandbox")];
}
