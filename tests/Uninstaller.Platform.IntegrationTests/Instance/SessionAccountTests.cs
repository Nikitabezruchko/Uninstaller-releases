using System.Security.Principal;
using Uninstaller.Platform.Instance;
using Uninstaller.Platform.Interop;

namespace Uninstaller.Platform.IntegrationTests.Instance;

public sealed class SessionAccountTests
{
    [Theory]
    [InlineData("WORK", SessionAccountMatch.Same)]
    [InlineData("OTHER", SessionAccountMatch.Different)]
    public void ComparesSidsInTheProcessSession(string domain, SessionAccountMatch expected)
    {
        var processSid = new SecurityIdentifier("S-1-5-21-1-2-3-1000");
        var otherSid = new SecurityIdentifier("S-1-5-21-4-5-6-1000");
        var match = SessionAccount.Compare(() => (processSid, 7),
            (session, info) => info == WtsApi32.InfoClass.UserName ? "Alex" : session == 7 ? domain : "OTHER",
            account => account.Value == @"WORK\Alex" ? processSid : otherSid);

        Assert.Equal(expected, match);
    }

    [Fact]
    public void AccessDenied_DoesNotImplyAnotherUser()
    {
        var sid = new SecurityIdentifier("S-1-5-21-1-2-3-1000");
        var match = SessionAccount.Compare(() => (sid, 7),
            (_, _) => throw new UnauthorizedAccessException(), _ => sid);

        Assert.Equal(SessionAccountMatch.Unknown, match);
    }
}
