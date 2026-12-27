using Uninstaller.App.Diagnostics;
using Uninstaller.Testing;

namespace Uninstaller.App.Tests.Diagnostics;

/// <summary>F-086 FR-13: one dialog at a time; more than 5 errors in 10 s — no dialogs for a minute.</summary>
public sealed class ErrorDialogGateTests
{
    [Fact]
    public void WhileADialogIsOpen_NoSecondOne()
    {
        var gate = new ErrorDialogGate(TestClock.Create());

        Assert.True(gate.TryEnter());
        Assert.False(gate.TryEnter());
        gate.Exit();
        Assert.True(gate.TryEnter());
    }

    [Fact]
    public void SixErrorsInTenSeconds_SwitchDialogsOffForAMinute()
    {
        var clock = TestClock.Create();
        var gate = new ErrorDialogGate(clock);
        for (var i = 0; i < 5; i++)
        {
            Assert.True(gate.TryEnter()); // five quickly closed dialogs are allowed
            gate.Exit();
            clock.Advance(TimeSpan.FromSeconds(1));
        }

        Assert.False(gate.TryEnter()); // the sixth error: pause
        clock.Advance(TimeSpan.FromSeconds(30));
        Assert.False(gate.TryEnter());
        clock.Advance(TimeSpan.FromSeconds(31));
        Assert.True(gate.TryEnter()); // the minute is over
    }

    [Fact]
    public void SlowErrors_NeverTriggerThePause()
    {
        var clock = TestClock.Create();
        var gate = new ErrorDialogGate(clock);

        for (var i = 0; i < 20; i++)
        {
            Assert.True(gate.TryEnter());
            gate.Exit();
            clock.Advance(TimeSpan.FromSeconds(5));
        }
    }
}
