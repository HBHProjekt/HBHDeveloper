namespace HBHDeveloper;

/// <summary>One repository checked out for one job.</summary>
public sealed class Checkout
{
    public string Repo { get; set; } = "";
    public string Path { get; set; } = "";
    /// <summary>Kept by us: the .git file inside the folder is never trusted after the AI worked there.</summary>
    public string GitDir { get; set; } = "";
    public string BaseSha { get; set; } = "";
    /// <summary>Set once the change is committed.</summary>
    public string? CommitSha { get; set; }
    public bool Pushed { get; set; }
}

public sealed record FileChange(string Status, string Path, string? OldPath);

public sealed record RepoChange(Checkout Checkout, IReadOnlyList<FileChange> Files, string Diff)
{
    public bool Any => Files.Count > 0;
}

public sealed class GitException(string message) : Exception(message);

/// <summary>The developer's own clones and the per-job worktrees. Nobody else's checkout is ever touched.</summary>
public sealed class Workspace(DeveloperConfig config, Log log)
{
    private readonly string _git = Proc.Find("git");
    private string NoHooks => Directory.CreateDirectory(Path.Combine(config.Root, "no-hooks")).FullName;
    private string CloneOf(string repo) => Path.Combine(config.Root, "repos", repo);

    private async Task<ProcResult> GitAsync(string folder, string? gitDir, CancellationToken ct, params string[] args)
    {
        var env = new Dictionary<string, string> { ["GIT_TERMINAL_PROMPT"] = "0", ["GCM_INTERACTIVE"] = "never", ["GIT_EDITOR"] = "true" };
        if (gitDir is not null)
        {
            env["GIT_DIR"] = gitDir;
            env["GIT_WORK_TREE"] = folder;
        }
        string[] fixedArgs = ["-c", $"core.hooksPath={NoHooks}", "-c", "core.longpaths=true", "-c", "core.quotepath=false",
            "-c", $"user.name={config.Commit.AuthorName}", "-c", $"user.email={config.Commit.AuthorEmail}", "-c", "commit.gpgsign=false"];
        return await Proc.RunAsync(_git, fixedArgs.Concat(args), folder, ct, env, timeout: TimeSpan.FromMinutes(15));
    }

    private async Task<string> MustAsync(string folder, string? gitDir, CancellationToken ct, params string[] args)
    {
        var result = await GitAsync(folder, gitDir, ct, args);
        return result.Ok ? result.Output : throw new GitException($"git {args[0]} failed: {Proc.Tail(result.All, 1500)}");
    }

    private Task<string> MustAsync(Checkout c, CancellationToken ct, params string[] args) => MustAsync(c.Path, c.GitDir, ct, args);

    public async Task FetchAsync(RepoConfig repo, CancellationToken ct)
    {
        var clone = CloneOf(repo.Name);
        if (!Directory.Exists(Path.Combine(clone, ".git")))
        {
            Directory.CreateDirectory(Path.GetDirectoryName(clone)!);
            log.Info($"Cloning {repo.Name}");
            await MustAsync(config.Root, null, ct, "clone", "--quiet", repo.Url, clone);
        }
        await MustAsync(clone, null, ct, "fetch", "--quiet", "--prune", "origin");
    }

    public async Task<Checkout> CheckOutAsync(RepoConfig repo, string folder, CancellationToken ct)
    {
        await FetchAsync(repo, ct);
        var clone = CloneOf(repo.Name);
        var path = Path.Combine(folder, repo.Name);
        Directory.CreateDirectory(folder);
        await GitAsync(clone, null, ct, "worktree", "prune");
        await MustAsync(clone, null, ct, "worktree", "add", "--quiet", "--detach", path, $"origin/{repo.Branch}");
        var pointer = (await File.ReadAllTextAsync(Path.Combine(path, ".git"), ct)).Trim();
        var checkout = new Checkout { Repo = repo.Name, Path = path, GitDir = Path.GetFullPath(pointer["gitdir:".Length..].Trim()) };
        checkout.BaseSha = (await MustAsync(checkout, ct, "rev-parse", "HEAD")).Trim();
        return checkout;
    }

    /// <summary>Everything that differs from the base, committed or not.</summary>
    public async Task<RepoChange> ChangesAsync(Checkout checkout, CancellationToken ct)
    {
        await MustAsync(checkout, ct, "add", "-A");
        var names = await MustAsync(checkout, ct, "diff", "--cached", "-M", "--name-status", "-z", checkout.BaseSha);
        var parts = names.Replace("\r", "").Replace("\n", "").Split('\0', StringSplitOptions.RemoveEmptyEntries);
        var files = new List<FileChange>();
        for (var i = 0; i < parts.Length;)
        {
            var status = parts[i][..1];
            if (status is "R" or "C")
            {
                files.Add(new FileChange(status, parts[i + 2], parts[i + 1]));
                i += 3;
            }
            else
            {
                files.Add(new FileChange(status, parts[i + 1], null));
                i += 2;
            }
        }
        var diff = files.Count == 0 ? "" : await MustAsync(checkout, ct, "diff", "--cached", "-M", "--no-ext-diff", "--no-textconv", checkout.BaseSha);
        return new RepoChange(checkout, files, diff);
    }

    public async Task CommitAsync(Checkout checkout, string message, CancellationToken ct)
    {
        await MustAsync(checkout, ct, "add", "-A");
        await MustAsync(checkout, ct, "reset", "--quiet", "--soft", checkout.BaseSha);
        await MustAsync(checkout, ct, "commit", "--quiet", "--no-verify", "-m", message);
        checkout.CommitSha = (await MustAsync(checkout, ct, "rev-parse", "HEAD")).Trim();
    }

    /// <summary>Puts the commit on top of the newest branch. True when the base moved, so it has to be verified again.</summary>
    public async Task<bool> RebaseAsync(RepoConfig repo, Checkout checkout, CancellationToken ct)
    {
        await FetchAsync(repo, ct);
        var tip = (await MustAsync(checkout, ct, "rev-parse", $"origin/{repo.Branch}")).Trim();
        if (tip == checkout.BaseSha)
            return false;
        var rebase = await GitAsync(checkout.Path, checkout.GitDir, ct, "rebase", "--onto", tip, checkout.BaseSha);
        if (!rebase.Ok)
        {
            await GitAsync(checkout.Path, checkout.GitDir, ct, "rebase", "--abort");
            throw new GitException($"The change to {repo.Name} no longer fits the newest code: {Proc.Tail(rebase.All, 800)}");
        }
        checkout.BaseSha = tip;
        checkout.CommitSha = (await MustAsync(checkout, ct, "rev-parse", "HEAD")).Trim();
        return true;
    }

    /// <summary>Never forced. False when somebody pushed in the meantime.</summary>
    public async Task<bool> PushAsync(RepoConfig repo, Checkout checkout, CancellationToken ct)
    {
        var push = await GitAsync(checkout.Path, checkout.GitDir, ct, "push", "origin", $"{checkout.CommitSha}:refs/heads/{repo.Branch}");
        if (push.Ok)
        {
            checkout.Pushed = true;
            return true;
        }
        if (push.All.Contains("[rejected]", StringComparison.Ordinal))
            return false;
        throw new GitException($"Pushing {repo.Name} failed: {Proc.Tail(push.All, 800)}");
    }

    /// <summary>Whether the commit is already part of the remote branch (a restart right after a push).</summary>
    public async Task<bool> IsOnRemoteAsync(RepoConfig repo, string sha, CancellationToken ct)
    {
        await FetchAsync(repo, ct);
        return (await GitAsync(CloneOf(repo.Name), null, ct, "merge-base", "--is-ancestor", sha, $"origin/{repo.Branch}")).Ok;
    }

    public async Task RemoveAsync(string folder, IEnumerable<Checkout> checkouts)
    {
        foreach (var checkout in checkouts)
            await GitAsync(CloneOf(checkout.Repo), null, CancellationToken.None, "worktree", "remove", "--force", checkout.Path);
        try
        {
            if (Directory.Exists(folder))
                Directory.Delete(folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            log.Warn($"Could not remove {folder}: {ex.Message}");
        }
    }

    public Task<ProcResult> CanPushAsync(RepoConfig repo, CancellationToken ct)
        => GitAsync(CloneOf(repo.Name), null, ct, "push", "--dry-run", "origin", $"origin/{repo.Branch}:refs/heads/{repo.Branch}");
}
