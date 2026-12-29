namespace HBHDeveloper.Tests;

/// <summary>Push alone, or ask a person.</summary>
public sealed class DecisionFlowTests : FlowTests
{
    [Fact]
    public async Task ARepair_GoesToMain_AndClosesTheTicket_WithoutAPerson()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "repair", Write("thing.cs", "one\nTWO\nthree\n")).Says("push");
        await _w.Round();

        Assert.Equal("one\nTWO\nthree\n", _w.Main("thing.cs"));
        Assert.StartsWith("HBH Developer|Repair the thing", _w.LastMessage);
        Assert.Contains("IT ticket 7", _w.LastMessage);
        Assert.Equal(["start", "note", "resolve"], _w.Hub.Actions.Select(a => a.Action));
        Assert.Empty(_w.Hub.Questions);
        Assert.Single(_w.Hub.Completed);
        Assert.Empty(_w.Store.State.Jobs);
        Assert.Empty(Directory.GetDirectories(Path.Combine(_w.Config.Root, "work")));
    }

    [Theory]
    [InlineData("behaviour_change", "push", "thing.cs")]  // the author says so
    [InlineData("repair", "ask", "thing.cs")]             // the reviewer doubts
    [InlineData("repair", "push", "rules/agent.yaml")]    // both are happy, the fixed rules are not
    public async Task WhatChangesHowThingsWork_WaitsForAPerson_AndIsPushedOnceApproved(string kind, string verdict, string file)
    {
        _w.Ticket();
        _w.Ai.Codes("changed", kind, Write(file, "new\n")).Says(verdict);
        await _w.Round();

        Assert.Equal(1, _w.Commits);
        Assert.Equal([JobRunner.Approve, JobRunner.Reject], Assert.Single(_w.Hub.Questions).Options);
        Assert.Contains("new", _w.Hub.Attached["change.diff"]);
        await _w.Round();
        Assert.Equal(1, _w.Commits);

        _w.Restart();  // the wait outlives a restart
        await _w.Service.RecoverAsync(CancellationToken.None);
        _w.Hub.AnswerLast(JobRunner.Approve);
        await _w.Round();
        Assert.Equal("new\n", _w.Main(file));
        Assert.Contains(_w.Hub.Actions, a => a.Action == "resolve");
    }

    [Fact]
    public async Task ARejectedChange_IsNeverPushed()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "removal", folder => File.Delete(Path.Combine(folder, "thing.cs"))).Says("push");
        await _w.Round();
        Assert.Contains("removes the file thing.cs", _w.Hub.Questions[0].Text);
        _w.Hub.AnswerLast("reject.");
        await _w.Round();

        Assert.Equal(1, _w.Commits);
        Assert.DoesNotContain(_w.Hub.Actions, a => a.Action == "resolve");
        Assert.Empty(_w.Store.State.Jobs);
        await _w.Round();
        Assert.Single(_w.Hub.Questions);  // and it does not start again
    }

    [Fact]
    public async Task AnAnswerInOwnWords_IsWorkedIn_AndTheNewChangeIsJudgedAgain()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "behaviour_change", Write("thing.cs", "a\n")).Says("ask");
        await _w.Round();
        _w.Hub.AnswerLast("Only for managers please");
        _w.Ai.Codes("changed", "behaviour_change", Write("thing.cs", "b\n")).Says("push");
        await _w.Round();

        Assert.Equal(1, _w.Commits);
        Assert.Equal(2, _w.Hub.Questions.Count);
        Assert.Contains("Only for managers please", _w.Ai.Seen[^1].Prompt);
    }
}
