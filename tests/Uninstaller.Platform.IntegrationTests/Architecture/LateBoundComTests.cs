using System.Reflection;
using System.Runtime.CompilerServices;
using Uninstaller.Platform.FileSystem;

namespace Uninstaller.Platform.IntegrationTests.Architecture;

/// <summary>
/// The Task Scheduler and the firewall are read late bound (<c>dynamic</c>). A COM object in a <c>dynamic</c> argument makes the runtime
/// bind the called method anew for EVERY object (about 0.5 ms): a pass over 200 tasks or 600 rules lost most of its time there.
/// </summary>
public sealed class LateBoundComTests
{
    /// <summary>A call of our own static method with a dynamic argument compiles into a call site whose first argument is the type.</summary>
    [Fact]
    public void ComObjects_ArePassedToMethodsAsObject()
    {
        var sites = typeof(WindowsFileSystem).Assembly.GetTypes()
            .SelectMany(t => t.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(f => f.FieldType.IsGenericType && f.FieldType.GetGenericTypeDefinition() == typeof(CallSite<>))
            .Select(f => (Owner: f.DeclaringType!.DeclaringType!.Name, Signature: f.FieldType.GetGenericArguments()[0].GetGenericArguments()))
            .ToList();

        Assert.NotEmpty(sites);
        Assert.Empty(sites.Where(s => s.Signature.Length > 1 && s.Signature[1] == typeof(Type))
            .Select(s => $"{s.Owner}: a static method is called with a dynamic argument ({s.Signature.Length - 2} arguments); cast it to object"));
    }
}
