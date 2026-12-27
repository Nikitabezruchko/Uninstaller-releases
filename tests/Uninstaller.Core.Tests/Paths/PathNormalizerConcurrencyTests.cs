using Uninstaller.Core.Paths;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Paths;

/// <summary>F-007 AC-28, NFR-2: parallel normalization gives the sequential results.</summary>
public sealed class PathNormalizerConcurrencyTests
{
    [Fact]
    public async Task ParallelResults_EqualSequential()
    {
        var system = FakeSystem.CreateDefault();
        system.FileSystem.AddShortName(@"C:\Program Files (x86)", "PROGRA~2");
        var normalizer = new PathNormalizer(system.Environment, system.FileSystem);

        string[] Inputs(int thread) =>
        [
            .. Enumerable.Range(0, 10_000).Select(i => (i % 4) switch
            {
                0 => $@"C:\PROGRA~2\App{thread}_{i}\x",
                1 => $@"%APPDATA%\Vendor{thread}\{i}",
                2 => $@"C:\NOEXIST~{i % 9 + 1}\{thread}",
                _ => $@"c:/data/{thread}/./{i}/../x{i}",
            }),
        ];

        var expected = Enumerable.Range(0, 8).Select(t => Inputs(t).Select(s => Describe(normalizer.Normalize(s, PathInputKind.Text))).ToArray()).ToArray();

        var actual = await Task.WhenAll(Enumerable.Range(0, 8).Select(t => Task.Run(
            () => Inputs(t).Select(s => Describe(normalizer.Normalize(s, PathInputKind.Text))).ToArray(),
            TestContext.Current.CancellationToken)));

        for (var t = 0; t < 8; t++)
        {
            Assert.Equal(expected[t], actual[t]);
        }
    }

    private static string Describe(NormalizationResult<NormalizedPath> result) =>
        result.IsSuccess ? result.Value.Value : "!" + result.Reason;
}
