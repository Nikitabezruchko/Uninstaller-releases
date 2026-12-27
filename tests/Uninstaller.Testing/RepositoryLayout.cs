using System.Reflection;

namespace Uninstaller.Testing;

/// <summary>Repository paths for architecture tests. Root comes from AssemblyMetadata set in tests/Directory.Build.props.</summary>
public static class RepositoryLayout
{
    public const string RootMetadataKey = "Uninstaller.RepositoryRoot";

    public static string Root { get; } = ReadRoot();

    public static string SolutionFile => Combine("Uninstaller.slnx");

    /// <summary>Combines a repository-relative path ("src/Uninstaller.Core/Uninstaller.Core.csproj") with the root.</summary>
    public static string Combine(string relativePath)
    {
        ArgumentNullException.ThrowIfNull(relativePath);
        return Path.GetFullPath(Path.Combine(Root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
    }

    private static string ReadRoot() =>
        typeof(RepositoryLayout).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .SingleOrDefault(a => a.Key == RootMetadataKey)?.Value
        ?? throw new InvalidOperationException($"Assembly metadata '{RootMetadataKey}' is missing.");
}
