namespace HBHDeveloper.Tests;

/// <summary>Back to the author, to the reporter, or answered without a change.</summary>
public sealed class RoundsFlowTests : FlowTests
{
    [Fact]
    public async Task FailingTests_AndTheReviewer_SendItBackToTheAuthor()
    {
        _w.Ticket();
        _w.Tests.Problems.Enqueue("Test X fails");
        _w.Ai.Codes("changed", "repair", Write("thing.cs", "1\n")).Codes("changed", "repair", Write("thing.cs", "2\n")).Codes("changed", "repair", Write("thing.cs", "3\n"))
            .Says("repair", "forgot the label").Says("push");
        await _w.Round();
        Assert.Equal("3\n", _w.Main("thing.cs"));
        Assert.Contains(_w.Ai.Seen, r => r.Prompt.Contains("Test X fails"));
        Assert.Contains(_w.Ai.Seen, r => r.Prompt.Contains("forgot the label"));
    }

    [Fact]
    public async Task NeverFinished_AsksAPerson_AndPushesNothing()
    {
        _w.Ticket();
        for (var i = 0; i <= _w.Config.Limits.RepairRounds; i++)
        {
            _w.Tests.Problems.Enqueue("still red");
            _w.Ai.Codes("changed", "repair", Write("thing.cs", $"{i}\n"));
        }
        await _w.Round();
        Assert.Contains("still red", Assert.Single(_w.Hub.Questions).Text);
        Assert.Equal(1, _w.Commits);
    }

    [Fact]
    public async Task WhatTheReporterAddsMeanwhile_IsTakenIn()
    {
        var ticket = _w.Ticket();
        _w.Ai.Codes("changed", "repair", folder =>
        {
            Write("thing.cs", "1\n")(folder);
            ticket.Conversation.Add(new TicketMessage { Id = 9, Role = "reporter", Text = "also the header" });
        }).Codes("changed", "repair", Write("thing.cs", "2\n")).Says("push");
        await _w.Round();
        Assert.Contains("also the header", _w.Ai.Seen[1].Prompt);
        Assert.Equal("2\n", _w.Main("thing.cs"));
    }

    [Theory]
    [InlineData("ask_reporter", "ask")]
    [InlineData("answered", "resolve")]
    [InlineData("it_operations", "route")]
    public async Task WithoutAChange_TheTicketIsAnswered(string outcome, string action)
    {
        _w.Ticket();
        _w.Ai.Codes(outcome, "none");
        await _w.Round();
        Assert.Equal(["start", "note", action], _w.Hub.Actions.Select(a => a.Action));
        Assert.Equal(1, _w.Commits);
    }
}
