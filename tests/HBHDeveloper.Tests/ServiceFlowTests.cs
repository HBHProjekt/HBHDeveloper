namespace HBHDeveloper.Tests;

/// <summary>Cancelling, restarts, limits.</summary>
public sealed class ServiceFlowTests : FlowTests
{
    [Fact]
    public async Task CancelledInTheOffice_TheAiIsStopped_AndNothingIsPushed()
    {
        _w.Ticket();
        _w.Ai.Coder.Enqueue(async (_, ct) => { _w.Hub.Cancelled.Add(101); await Task.Delay(Timeout.Infinite, ct); return ""; });
        await _w.Round().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(1, _w.Commits);
        Assert.Empty(_w.Store.State.Jobs);
        await _w.Round();
        Assert.Single(_w.Ai.Seen);
    }

    [Fact]
    public async Task ARestartRightAfterThePush_ClosesTheTicket_AndDoesNotPushTwice()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "behaviour_change", Write("thing.cs", "x\n")).Says("push");
        await _w.Round();
        var workspace = new Workspace(_w.Config, new Log(_w.Config.Root));
        var job = _w.Store.State.Jobs.Single();
        await workspace.CommitAsync(job.Checkouts[0], "Repair the thing", CancellationToken.None);
        await workspace.PushAsync(_w.Config.Repos[0], job.Checkouts[0], CancellationToken.None);
        job.Checkouts[0].Pushed = false;
        job.Stage = Stage.Pushing;
        _w.Store.Save();

        _w.Restart();
        await _w.Service.RecoverAsync(CancellationToken.None);
        Assert.Equal(2, _w.Commits);
        Assert.Contains(_w.Hub.Actions, a => a.Action == "resolve");
        Assert.Empty(_w.Hub.Failed);
    }

    [Fact]
    public async Task WhenTheAiIsAway_TheTicketIsTriedAgainLater()
    {
        _w.Ticket();
        await _w.Round();
        Assert.Contains("AI is away", Assert.Single(_w.Hub.Failed).Error);
        _w.Ai.Codes("changed", "repair", Write("thing.cs", "x\n")).Says("push");
        await _w.Round();
        Assert.Equal(1, _w.Commits);
        _w.Now = _w.Now.AddMinutes(61);
        await _w.Round();
        Assert.Equal(2, _w.Commits);
    }

    [Fact]
    public async Task NothingIsStarted_ForItsOwnFailures_WhenPaused_OrOverTheDailyLimit()
    {
        _w.Ticket(1, "virtual-workforce", "hbh-developer");
        await _w.Round();
        _w.Ticket(2);
        Directory.CreateDirectory(_w.Config.Root);
        var pause = Path.Combine(_w.Config.Root, "PAUSE");
        File.WriteAllText(pause, "");
        await _w.Round();
        File.Delete(pause);
        _w.Ai.Problem = "signed out";
        await _w.Round();
        _w.Ai.Problem = null;
        _w.Now = _w.Now.AddHours(1);
        _w.Config.Limits.JobsPerDay = 0;
        await _w.Round();
        Assert.Empty(_w.Ai.Seen);
        Assert.Empty(_w.Hub.Failed);
    }
}
