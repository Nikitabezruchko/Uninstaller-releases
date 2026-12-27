using Uninstaller.Core.Abstractions;
using Uninstaller.Core.Paths;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Testing.Paths;

/// <summary>
/// Normalized paths for tests (F-009+): normalization on an empty fake world, so no '%' and no 8.3 segments are expected.
/// Throws <see cref="ArgumentException"/> if the input is refused — a test typo, not a test subject.
/// </summary>
public static class TestPaths
{
    private static readonly PathNormalizer Normalizer = new(new FakeSystemEnvironment(), new FakeFileSystem());

    /// <summary>TestPaths.File(@"C:\x"), Literal input.</summary>
    public static NormalizedPath File(string path)
    {
        var result = Normalizer.Normalize(path, PathInputKind.Literal);
        return result.IsSuccess ? result.Value : throw new ArgumentException($"'{path}' is not normalizable: {result.Reason}.", nameof(path));
    }

    /// <summary>TestPaths.Key(@"HKLM\SOFTWARE\X", RegistryView.Registry64), Literal input.</summary>
    public static RegistryPath Key(string keyPath, RegistryView view = RegistryView.Registry64)
    {
        var result = Normalizer.NormalizeRegistryKey(keyPath, view, PathInputKind.Literal);
        return result.IsSuccess ? result.Value : throw new ArgumentException($"'{keyPath}' is not normalizable: {result.Reason}.", nameof(keyPath));
    }
}
