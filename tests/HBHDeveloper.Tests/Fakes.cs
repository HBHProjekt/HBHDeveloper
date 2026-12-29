namespace HBHDeveloper.Tests;

internal sealed class FakeHub : IHub
{
    private int _task = 100, _question = 500;
    public List<Ticket> Open { get; } = [];
    public List<(int Task, string Summary)> Completed { get; } = [];
    public List<(int Task, string Error)> Failed { get; } = [];
    public List<(int Task, int Id, string Text, IReadOnlyList<string> Options)> Questions { get; } = [];
    public Dictionary<int, List<Answer>> Given { get; } = [];
    public List<TicketAction> Actions { get; } = [];
    public Dictionary<string, string> Attached { get; } = [];
    public HashSet<int> Cancelled { get; } = [];
    public List<PendingTask> Pending { get; } = [];
    public ClaimedTask? Claim { get; set; }

    public void AnswerLast(string text) => Given[Questions[^1].Task] = [new Answer(Questions[^1].Id, text)];

    public Task RegisterAsync(CancellationToken ct) => Task.CompletedTask;
    public Task HeartbeatAsync(string? activity, CancellationToken ct) => Task.CompletedTask;
    public Task ShutdownAsync() => Task.CompletedTask;
    public Task<IReadOnlyList<PendingTask>> PendingAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<PendingTask>>(Pending.ToList());
    public Task<ClaimedTask?> ClaimAsync(int taskId, CancellationToken ct) { Pending.RemoveAll(p => p.TaskId == taskId); return Task.FromResult(Claim); }
    public Task<int> StartRunAsync(string title, string description, CancellationToken ct) => Task.FromResult(++_task);
    public Task ProgressAsync(int taskId, int percent, string step, CancellationToken ct) => Cancelled.Contains(taskId) ? throw new TaskEndedException("Cancelled") : Task.CompletedTask;
    public Task CompleteAsync(int taskId, string summary, CancellationToken ct) { Completed.Add((taskId, summary)); return Task.CompletedTask; }
    public Task FailAsync(int taskId, string error, CancellationToken ct) { Failed.Add((taskId, error)); return Task.CompletedTask; }
    public Task<int> AskAsync(int taskId, string question, IReadOnlyList<string> options, CancellationToken ct) { Questions.Add((taskId, ++_question, question, options)); return Task.FromResult(_question); }
    public Task<IReadOnlyList<Answer>> AnswersAsync(int taskId, CancellationToken ct) => Task.FromResult<IReadOnlyList<Answer>>(Given.GetValueOrDefault(taskId) ?? []);
    public Task AttachAsync(int taskId, string name, string text, CancellationToken ct) { Attached[name] = text; return Task.CompletedTask; }
    public Dictionary<int, byte[]> Files { get; } = [];
    public Task<byte[]?> AttachmentAsync(int id, int maxBytes, CancellationToken ct) => Task.FromResult(Files.GetValueOrDefault(id));
    public Task<IReadOnlyList<Ticket>> TicketsAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<Ticket>>(Open.ToList());
    public Task<IReadOnlyList<string>> RespondAsync(IReadOnlyList<TicketAction> actions, CancellationToken ct)
    {
        Actions.AddRange(actions);
        foreach (var action in actions)
        {
            var ticket = Open.First(t => t.Id == action.TicketId);
            if (action.Action == "start") ticket.Attention = "inProgress";
            if (action.Action is "resolve" or "route" or "redirect") Open.Remove(ticket);
        }
        return Task.FromResult<IReadOnlyList<string>>([]);
    }
}

/// <summary>Plays the AI: each coder turn runs the next script on the files.</summary>
internal sealed class FakeBackend : ICodingBackend
{
    public Queue<Func<BackendRequest, CancellationToken, Task<string>>> Coder { get; } = [];
    public Queue<string> Reviews { get; } = [];
    public List<BackendRequest> Seen { get; } = [];
    public string? Problem { get; set; }

    public FakeBackend Codes(string outcome, string kind, Action<string>? edit = null, string message = "Hotovo.", string question = "")
    {
        Coder.Enqueue((r, _) =>
        {
            edit?.Invoke(Path.Combine(r.Folder, "App"));
            return Task.FromResult($$"""{"outcome":"{{outcome}}","changeKind":"{{kind}}","summary":"cause and fix","effectForUsers":"it works","reporterMessage":"{{message}}","commitMessage":"Repair the thing","question":"{{question}}","options":["A","B"],"otherTeam":""}""");
        });
        return this;
    }

    public FakeBackend Says(string verdict, string reason = "because") { Reviews.Enqueue($$"""{"verdict":"{{verdict}}","reasons":["{{reason}}"]}"""); return this; }

    public async Task<BackendTurn> RunAsync(BackendRequest request, Action<string> doing, CancellationToken ct)
    {
        Seen.Add(request);
        if (request.ReadOnly)
            return new BackendTurn(Reviews.Dequeue(), "review", null);
        return Coder.TryDequeue(out var next) ? new BackendTurn(await next(request, ct), "coder", null) : new BackendTurn(null, null, "AI is away");
    }

    public Task<string?> ProblemAsync(CancellationToken ct) => Task.FromResult(Problem);
}

internal sealed class FakeVerifier : IVerifier
{
    public Queue<string?> Problems { get; } = [];
    public int Runs { get; private set; }
    public Task PrepareAsync(RepoConfig repo, Checkout checkout, CancellationToken ct) => Task.CompletedTask;
    public Task<Verdict> VerifyAsync(RepoConfig repo, Checkout checkout, Action<string> doing, CancellationToken ct)
    {
        Runs++;
        var problem = Problems.TryDequeue(out var p) ? p : null;
        return Task.FromResult(new Verdict(problem, problem ?? "all passed"));
    }
}

/// <summary>A real remote and real clones in a temporary folder; everything else is played.</summary>
internal sealed class World : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "hbhdev-" + Guid.NewGuid().ToString("N")[..8]);
    public FakeHub Hub { get; } = new();
    public FakeBackend Ai { get; } = new();
    public FakeVerifier Tests { get; } = new();
    public DeveloperConfig Config { get; }
    public StateStore Store { get; private set; } = null!;
    public Service Service { get; private set; } = null!;
    public DateTime Now { get; set; } = new(2027, 1, 4, 9, 0, 0);
    private string Remote => Path.Combine(Root, "remote.git");
    private string Colleague => Path.Combine(Root, "colleague");

    public World()
    {
        Directory.CreateDirectory(Root);
        Git(Root, "init", "-q", "--bare", "-b", "main", Remote);
        Git(Root, "clone", "-q", Remote, Colleague);
        Git(Colleague, "checkout", "-q", "-B", "main");
        Push("thing.cs", "one\ntwo\nthree\n");
        Config = new DeveloperConfig
        {
            WorkRoot = Path.Combine(Root, "work root"),
            Repos = [new RepoConfig { Name = "App", Url = Remote, Protected = [new ProtectedPath { Path = "rules/**", Why = "steers an agent" }] }]
        };
        Restart();
    }

    public void Restart()
    {
        var log = new Log(Config.Root);
        Store = new StateStore(Config.Root);
        Store.Load();
        var workspace = new Workspace(Config, log);
        var runner = new JobRunner(Config, Hub, Ai, Tests, workspace, Store, "GUIDELINES", log) { PulseEvery = TimeSpan.FromMilliseconds(50) };
        Service = new Service(Config, Hub, Ai, runner, workspace, Store, log, () => Now);
    }

    public Ticket Ticket(int id = 7, params string[] tags)
    {
        var ticket = new Ticket { Id = id, Attention = "new", Title = "It is broken", Description = "Fix it", Tags = [.. tags], Revision = "r1" };
        Hub.Open.Add(ticket);
        return ticket;
    }

    public Task Round() => Service.RoundAsync(CancellationToken.None);

    public void Push(string file, string text)
    {
        Git(Colleague, "pull", "-q", "--ff-only", "origin", "main");
        var path = Path.Combine(Colleague, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
        Git(Colleague, "add", "-A");
        Git(Colleague, "-c", "user.name=c", "-c", "user.email=c@c.invalid", "commit", "-q", "-m", "colleague");
        Git(Colleague, "push", "-q", "origin", "HEAD:main");
    }

    public string Main(string file) => Git(Remote, "show", $"main:{file}").Replace("\r", "");
    public string MainFiles => Git(Remote, "ls-tree", "-r", "--name-only", "main");
    public int Commits => int.Parse(Git(Remote, "rev-list", "--count", "main").Trim());
    public string LastMessage => Git(Remote, "log", "-1", "--format=%an|%B", "main");

    private static string Git(string folder, params string[] args)
    {
        var result = Proc.RunAsync(Proc.Find("git"), new[] { "-c", "core.autocrlf=false" }.Concat(args), folder, CancellationToken.None).GetAwaiter().GetResult();
        return result.Ok || args.Contains("pull") ? result.Output : throw new InvalidOperationException(result.All);
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal);
        Directory.Delete(Root, true);
    }
}
