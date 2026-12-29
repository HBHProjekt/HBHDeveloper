namespace HBHDeveloper.Tests;

/// <summary>Several jobs, work from the office, a hostile workplace.</summary>
public sealed class WorkFlowTests : FlowTests
{
    [Fact]
    public async Task WhileOneJobWaits_TheNextIsDone()
    {
        _w.Ticket(1);
        _w.Ai.Codes("changed", "removal", Write("a.cs", "a\n")).Says("push");
        await _w.Round();
        _w.Ticket(2);
        _w.Ai.Codes("changed", "repair", Write("b.cs", "b\n")).Says("push");
        await _w.Round();
        Assert.Equal("b\n", _w.Main("b.cs"));
        Assert.Single(_w.Store.State.Jobs);
    }

    [Fact]
    public async Task WorkGivenInTheOffice_IsDoneLikeATicket()
    {
        _w.Hub.Pending.Add(new PendingTask { TaskId = 55 });
        _w.Hub.Claim = new ClaimedTask(55, "Do it", null, new() { ["request"] = System.Text.Json.JsonSerializer.SerializeToElement("Make it better") });
        _w.Ai.Codes("changed", "upgrade", Write("thing.cs", "better\n")).Says("push");
        await _w.Round();
        Assert.Contains("Make it better", _w.Ai.Seen[0].Prompt);
        Assert.Equal("better\n", _w.Main("thing.cs"));
        Assert.Equal(55, Assert.Single(_w.Hub.Completed).Task);
    }

    [Fact]
    public async Task AGitFileRewrittenByTheAi_ChangesNothing()
    {
        _w.Ticket();
        _w.Ai.Codes("changed", "repair", folder =>
        {
            Write("thing.cs", "x\n")(folder);
            var pointer = Path.Combine(folder, ".git");
            File.SetAttributes(pointer, FileAttributes.Normal);
            File.WriteAllText(pointer, "gitdir: C:/elsewhere");
        }).Says("push");
        await _w.Round();
        Assert.Equal("x\n", _w.Main("thing.cs"));
    }
}
