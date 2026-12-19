using HandySteno.Client;
using HandySteno.Overlay;
using Xunit;

namespace HandySteno.Tests;

public sealed class ExitAndHidingTests
{
    [Fact]
    public void ExitAsksOnlyWhenWorkIsUnfinished()
    {
        Assert.NotEmpty(ExitPlan.Pending(Phase.Saving, false, null));
        Assert.NotEmpty(ExitPlan.Pending(Phase.SaveFailed, false, null));
        Assert.NotEmpty(ExitPlan.Pending(Phase.Done, files: true, null));
        Assert.NotEmpty(ExitPlan.Pending(Phase.Done, false, "finishing"));
        Assert.Empty(ExitPlan.Pending(Phase.Done, false, "done"));
        Assert.Empty(ExitPlan.Pending(Phase.Idle, false, null));
    }

    [Fact]
    public void TheQuestionNamesEveryUnfinishedWork()
    {
        var pending = ExitPlan.Pending(Phase.Saving, files: true, "retrying");
        Assert.Equal(new[] { "сохраняется звонок", "расшифровываются файлы", "дописывается протокол" }, pending);
        Assert.Contains("доделать в фоне", ExitPlan.Question(pending));
    }

    [Fact]
    public void HiddenWindowsComeBackAsTheyWere()
    {
        var hidden = new ShownWindows(Call: false, Records: true, Video: true);
        Assert.Equal(hidden, WindowsHiding.Return(hidden, busy: false));
    }

    [Fact]
    public void AGoingCallAlwaysComesBack()
    {
        var back = WindowsHiding.Return(new ShownWindows(false, true, false), busy: true);
        Assert.True(back.Call && back.Records);
    }

    [Fact]
    public void WithNothingToReturnTheRecordsOpen()
    {
        Assert.Equal(new ShownWindows(false, true, false), WindowsHiding.Return(default, busy: false));
        Assert.Equal(new ShownWindows(false, true, true), WindowsHiding.Return(new(false, false, true), busy: false));
    }

    [Fact]
    public void ASecondLaunchRaisesWhatIsOnTheScreen()
    {
        var now = new ShownWindows(false, true, false);
        Assert.Equal(now, WindowsHiding.Raise(now, new(true, false, true), busy: false));
        Assert.True(WindowsHiding.Raise(now, default, busy: true).Call);
    }

    [Fact]
    public void ASecondLaunchBringsBackHiddenWindows()
    {
        var hidden = new ShownWindows(true, false, false);
        Assert.Equal(hidden, WindowsHiding.Raise(default, hidden, busy: false));
        Assert.Equal(new ShownWindows(false, true, false), WindowsHiding.Raise(default, default, busy: false));
    }
}
