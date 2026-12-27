using System.Reflection;
using Uninstaller.Core.Abstractions;

namespace Uninstaller.Core.Tests.Architecture;

/// <summary>AC-4 (as far as reflection can tell) and NFR-1: contract shape of the system primitives.</summary>
[Trait("Category", "Architecture")]
public sealed class SystemContractShapeTests
{
    public static TheoryData<Type> Contracts => [typeof(IRegistry), typeof(IFileSystem), typeof(ISystemEnvironment)];

    [Fact]
    public void EveryRegistryMethod_TakesHiveAndView()
    {
        foreach (var method in typeof(IRegistry).GetMethods())
        {
            var types = method.GetParameters().Select(p => p.ParameterType).ToList();
            Assert.True(types.Contains(typeof(RegistryHive)), $"{method.Name} has no RegistryHive parameter.");
            Assert.True(types.Contains(typeof(RegistryView)), $"{method.Name} has no RegistryView parameter.");
        }
    }

    [Fact]
    public void RegistryHive_HasOnlyRealHives()
    {
        Assert.Equal(["LocalMachine", "CurrentUser"], Enum.GetNames<RegistryHive>());
        Assert.DoesNotContain(0, Enum.GetValues<RegistryHive>().Select(v => (int)v));
    }

    [Fact]
    public void RegistryView_HasNoDefault()
    {
        Assert.Equal(["Registry64", "Registry32"], Enum.GetNames<RegistryView>());
        Assert.DoesNotContain(0, Enum.GetValues<RegistryView>().Select(v => (int)v));
    }

    [Theory]
    [MemberData(nameof(Contracts))]
    public void Primitives_AreSynchronous(Type contract)
    {
        foreach (var method in contract.GetMethods())
        {
            var returnType = method.ReturnType;
            var isAsync = typeof(Task).IsAssignableFrom(returnType)
                || returnType == typeof(ValueTask)
                || (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
                || (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(IAsyncEnumerable<>));
            Assert.False(isAsync, $"{contract.Name}.{method.Name} must be synchronous (ADR-002 p.1).");
        }
    }

    [Fact]
    public void FileSystem_HasNoRecursiveDeleteOrCopy()
    {
        var names = typeof(IFileSystem).GetMethods().Select(m => m.Name).ToList();

        Assert.DoesNotContain(names, n => n.Contains("Copy", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(names, n => n.Contains("Delete", StringComparison.Ordinal) && n.Contains("Tree", StringComparison.Ordinal));
        Assert.DoesNotContain(names, n => n.Contains("Recursive", StringComparison.Ordinal) && n.StartsWith("Delete", StringComparison.Ordinal));
        Assert.All(typeof(IFileSystem).GetMethods().Where(m => m.Name.StartsWith("Delete", StringComparison.Ordinal)),
            m => Assert.Equal([typeof(string)], m.GetParameters().Select(p => p.ParameterType)));
    }

    [Fact]
    public void MutationLog_HasNoDeletionsMember()
    {
        // ИС-2: "nothing removed" must include quarantine (Removals); the old quarantine-blind API must not come back.
        var members = typeof(Uninstaller.Testing.Fakes.MutationLog).GetMembers().Select(m => m.Name)
            .Concat(typeof(Uninstaller.Testing.Fakes.Mutation).GetMembers().Select(m => m.Name));

        Assert.DoesNotContain(members, n => n is "Deletions" or "IsDeletion");
    }

    [Fact]
    public void RegistryValueHierarchy_IsClosed()
    {
        var derived = typeof(RegistryValue).Assembly.GetTypes().Where(t => t.BaseType == typeof(RegistryValue)).ToList();

        Assert.All(derived, t => Assert.True(t.IsSealed, $"{t.Name} must be sealed."));
        Assert.Equal(8, derived.Count);
        Assert.DoesNotContain(
            typeof(RegistryValue).GetConstructors(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic),
            c => c.IsPublic || (c.IsFamily && c.GetParameters().Length == 0));
    }
}
