using System.Text.Json;

namespace HBHDeveloper;

public enum Stage { Working, Waiting, Pushing }
public enum Asked { Nothing, Decision, Approval, Stuck }

/// <summary>One piece of work, kept on disk so a restart or a question that waits for days loses nothing.</summary>
public sealed class Job
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..8];
    public int? TicketId { get; set; }
    public string? TicketKey { get; set; }
    public string Title { get; set; } = "";
    public string Request { get; set; } = "";
    public int TaskId { get; set; }
    public Stage Stage { get; set; }
    public string Folder { get; set; } = "";
    public List<Checkout> Checkouts { get; set; } = [];
    /// <summary>The conversation of the AI that writes the change.</summary>
    public string? Resume { get; set; }
    public CoderAnswer? Answer { get; set; }
    public string Tested { get; set; } = "";
    public Asked Asked { get; set; }
    public int QuestionId { get; set; }
    public string Question { get; set; } = "";
    public List<string> Decisions { get; set; } = [];

    public string Name => TicketId is { } id ? $"Ticket {id}: {Title}" : Title;
}

public sealed class State
{
    public List<Job> Jobs { get; set; } = [];
    /// <summary>Ticket key → tries. A key changes when the reporter writes again.</summary>
    public Dictionary<string, int> Tries { get; set; } = [];
    public HashSet<string> Retry { get; set; } = [];
    public string Day { get; set; } = "";
    public int JobsToday { get; set; }
}

public sealed class StateStore(string root)
{
    private readonly string _file = Path.Combine(root, "state.json");
    public State State { get; private set; } = new();

    public void Load()
    {
        if (File.Exists(_file))
            State = JsonSerializer.Deserialize<State>(File.ReadAllText(_file), Json.Options) ?? new State();
    }

    public void Save()
    {
        Directory.CreateDirectory(root);
        File.WriteAllText(_file + ".new", JsonSerializer.Serialize(State, Json.Options));
        File.Move(_file + ".new", _file, overwrite: true);
    }
}
