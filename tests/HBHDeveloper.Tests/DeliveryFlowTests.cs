namespace HBHDeveloper.Tests;

/// <summary>Other people push too.</summary>
public sealed class DeliveryFlowTests : FlowTests
{
    [Fact]
    public async Task ADecision_IsAskedBeforeAnythingIsWritten()
    {
        _w.Ticket();
        _w.Ai.Codes("ask_person", "none", question: "Which one?");
        await _w.Round();
        Assert.Equal(["A", "B"], Assert.Single(_w.Hub.Questions).Options);
        _w.Hub.AnswerLast("A");
        _w.Ai.Codes("changed", "upgrade", Write("thing.cs", "A\n")).Says("push");
        await _w.Round();
        Assert.Equal("A\n", _w.Main("thing.cs"));
    }

    [Fact]
    public async Task ChangesOfOthers_AreKept_AndTheResultIsTestedAgain()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "behaviour_change", Write("mine.cs", "mine\n")).Says("push");
        await _w.Round();
        _w.Push("theirs.cs", "theirs\n");
        _w.Hub.AnswerLast(JobRunner.Approve);
        await _w.Round();

        Assert.Equal(("mine\n", "theirs\n", 3), (_w.Main("mine.cs"), _w.Main("theirs.cs"), _w.Commits));
        Assert.Equal(2, _w.Tests.Runs);
    }

    [Fact]
    public async Task AConflict_IsDoneAgainOnTheNewestCode_NotForced()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "behaviour_change", Write("thing.cs", "mine\n")).Says("push");
        await _w.Round();
        _w.Push("thing.cs", "theirs\n");
        _w.Hub.AnswerLast(JobRunner.Approve);
        _w.Ai.Codes("changed", "repair", Write("thing.cs", "theirs\nmine\n")).Says("push");
        await _w.Round();
        Assert.Equal("theirs\nmine\n", _w.Main("thing.cs"));
        Assert.Equal(3, _w.Commits);
    }
}
