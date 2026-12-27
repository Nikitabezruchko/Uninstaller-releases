using System.Text;
using Microsoft.Extensions.Logging.Abstractions;
using Uninstaller.Core.Settings;

namespace Uninstaller.Core.Tests.Settings;

/// <summary>P-77: the file-quarantine switch is on unless the file says a valid "false".</summary>
public sealed class QuarantineSwitchSettingsTests
{
    private static readonly AppSettings Defaults = new() { QuarantineFolder = @"C:\$UninstallerQuarantine" };

    private static AppSettings? Read(string json) =>
        SettingsSerializer.Read(Encoding.UTF8.GetBytes(json), Defaults, @"C:\", NullLogger.Instance);

    [Theory]
    [InlineData("{}", true)]
    [InlineData("""{"useFileQuarantine": null}""", true)]
    [InlineData("""{"useFileQuarantine": "false"}""", true)]
    [InlineData("""{"useFileQuarantine": 0}""", true)]
    [InlineData("""{"useFileQuarantine": true}""", true)]
    [InlineData("""{"useFileQuarantine": false}""", false)]
    public void Read_OnUnlessAValidFalse(string json, bool expected) => Assert.Equal(expected, Read(json)!.UseFileQuarantine);

    [Fact]
    public void Write_RoundTripsTheSwitch()
    {
        var written = SettingsSerializer.Write(Defaults with { UseFileQuarantine = false });

        Assert.False(SettingsSerializer.Read(written, Defaults, @"C:\", NullLogger.Instance)!.UseFileQuarantine);
    }
}
