using System.Text;
using Uninstaller.Core.Storage;
using Uninstaller.Testing.Fakes;

namespace Uninstaller.Core.Tests.Storage;

/// <summary>The JSONL helpers shared by the journal and the quarantine manifest (ADR-005, F-038 NFR-5).</summary>
public sealed class JsonLinesTests
{
    [Fact]
    public void Split_NumbersAllLines_SkipsBlank_MarksUnterminatedLast()
    {
        var lines = JsonLines.Split(Encoding.UTF8.GetBytes("{\"a\":1}\r\n\n  \n{\"b\":2}\n{\"c\""));

        Assert.Equal([1, 4, 5], lines.Select(l => l.Number));
        Assert.Equal([true, true, false], lines.Select(l => l.IsTerminated));
        Assert.Equal("{\"c\"", Encoding.UTF8.GetString(lines[2].Bytes.Span));
    }

    [Theory]
    [InlineData("{\"t\":\"Mov", true)]
    [InlineData("{\"t\":\"Moved\",\"i\":", true)]
    [InlineData("{", true)]
    [InlineData("{\"t\":\"Moved\"}", false)]
    [InlineData("\0\0\0", false)]
    [InlineData("garbage", false)]
    [InlineData("{\"t\" 1", false)]
    public void IsCutShort_OnlyForABegunUnclosedObject(string line, bool expected) =>
        Assert.Equal(expected, JsonLines.IsCutShort(Encoding.UTF8.GetBytes(line)));

    [Fact]
    public void TerminateLastLine_AddsNewlineOnlyWhenCut_MissingFileStaysMissing()
    {
        var fs = new FakeFileSystem().AddFile(@"C:\d\cut.jsonl", "{\"a\"").AddFile(@"C:\d\ok.jsonl", "{}\n");

        JsonLines.TerminateLastLine(fs, @"C:\d\cut.jsonl");
        JsonLines.TerminateLastLine(fs, @"C:\d\ok.jsonl");
        JsonLines.TerminateLastLine(fs, @"C:\d\missing.jsonl");

        Assert.Equal("{\"a\"\n", Encoding.UTF8.GetString(fs.ReadAllBytes(@"C:\d\cut.jsonl")));
        Assert.Equal("{}\n", Encoding.UTF8.GetString(fs.ReadAllBytes(@"C:\d\ok.jsonl")));
        Assert.False(fs.Exists(@"C:\d\missing.jsonl"));
    }

    [Fact]
    public void Surrogates_CleanReplacesUnpaired_DetectionFindsThem()
    {
        Assert.Equal("a\uFFFDb😀", JsonLines.Clean("a\uD800b😀"));
        Assert.True(JsonLines.HasUnpairedSurrogate("x\uDC00"));
        Assert.False(JsonLines.HasUnpairedSurrogate("x😀"));
    }
}
