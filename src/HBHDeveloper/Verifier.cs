using System.Text.Json;
using System.Xml.Linq;

namespace HBHDeveloper;

/// <param name="Problem">Null when the change is fine; else what the AI needs to repair it.</param>
public sealed record Verdict(string? Problem, string Summary)
{
    public bool Ok => Problem is null;
}

public interface IVerifier
{
    Task PrepareAsync(RepoConfig repo, Checkout checkout, CancellationToken ct);
    Task<Verdict> VerifyAsync(RepoConfig repo, Checkout checkout, Action<string> doing, CancellationToken ct);
}

/// <summary>Builds and tests a change on this PC. The word of the AI that it works is never taken for it.</summary>
public sealed class Verifier(DeveloperConfig config, Workspace workspace, Log log) : IVerifier
{
    private static readonly TimeSpan CommandLimit = TimeSpan.FromMinutes(40);

    /// <summary>Restores packages on the untouched code: the only moment a package token is in the environment.</summary>
    public async Task PrepareAsync(RepoConfig repo, Checkout checkout, CancellationToken ct)
    {
        if (repo.Restore.Count == 0)
            return;
        var env = Environment(repo);
        foreach (var (name, source) in repo.RestoreEnvironment)
        {
            var value = source.StartsWith('=') ? source[1..] : System.Environment.GetEnvironmentVariable(source) ?? System.Environment.GetEnvironmentVariable(source, EnvironmentVariableTarget.User);
            if (!string.IsNullOrEmpty(value))
                env[name] = value;
        }
        var restore = await RunAsync(repo.Restore, checkout, env, ct);
        if (!restore.Ok)
            throw new InvalidOperationException($"The packages of {repo.Name} could not be restored: {Proc.Tail(restore.All, 1500)}");
    }

    public async Task<Verdict> VerifyAsync(RepoConfig repo, Checkout checkout, Action<string> doing, CancellationToken ct)
    {
        var results = Path.Combine(config.Root, "results", Guid.NewGuid().ToString("N"));
        try
        {
            var changed = (await workspace.ChangesAsync(checkout, ct)).Files.Where(f => f.Status != "D").Select(f => f.Path).ToList();
            foreach (var template in repo.Verify)
            {
                if (Fill(template, results, changed) is not { } command)
                    continue;
                var isTest = command.Contains("test");
                doing(isTest ? $"Testing {repo.Name}" : command.Contains("build") ? $"Building {repo.Name}" : $"Checking {repo.Name}");
                var run = await RunAsync(command, checkout, Environment(repo), ct);
                if (!isTest)
                {
                    if (!run.Ok)
                        return new Verdict($"`{string.Join(' ', command)}` failed in {repo.Name}:\n{Errors(run.All)}", "failed");
                    continue;
                }

                var (total, failed) = ReadResults(results);
                if (run.Ok && total > 0)
                    return new Verdict(null, $"{repo.Name}: {total} tests passed");
                if (total == 0)
                    return new Verdict($"The tests of {repo.Name} did not run:\n{Errors(run.All)}", "no tests ran");
                if (failed.Count == 0)
                    return new Verdict($"The test run of {repo.Name} broke off:\n{Errors(run.All)}", "tests broke off");
                doing($"Comparing with the untouched {repo.Name}");
                var before = await BaselineAsync(repo, checkout.BaseSha, ct);
                var ours = failed.Where(f => !before.Contains(f.Key)).ToList();
                if (ours.Count == 0)
                    return new Verdict(null, $"{repo.Name}: {total - failed.Count} tests passed, {failed.Count} failed that also fail without this change");
                return new Verdict($"{ours.Count} tests of {repo.Name} fail because of the change:\n" + string.Join("\n\n", ours.Take(15).Select(f => $"{f.Key}\n{Proc.Tail(f.Value, 1500)}")), "tests failed");
            }
            return new Verdict($"{repo.Name} has no test command in developer.json.", "no tests");
        }
        catch (TimeoutException ex)
        {
            return new Verdict($"{repo.Name}: {ex.Message}", "timed out");
        }
        finally
        {
            try { if (Directory.Exists(results)) Directory.Delete(results, true); } catch (IOException) { }
        }
    }

    /// <summary>Tests that fail on this PC without the change (for this exact commit), remembered.</summary>
    private async Task<HashSet<string>> BaselineAsync(RepoConfig repo, string sha, CancellationToken ct)
    {
        var folder = Directory.CreateDirectory(Path.Combine(config.Root, "baseline")).FullName;
        var file = Path.Combine(folder, $"{repo.Name}-{sha}.json");
        if (File.Exists(file))
            return JsonSerializer.Deserialize<HashSet<string>>(await File.ReadAllTextAsync(file, ct))!;

        log.Info($"Testing the untouched {repo.Name} {sha[..8]} for comparison");
        var place = Path.Combine(config.Root, "work", "base-" + Guid.NewGuid().ToString("N")[..8]);
        var results = Path.Combine(config.Root, "results", Guid.NewGuid().ToString("N"));
        var checkout = await workspace.CheckOutAsync(repo, place, ct);
        try
        {
            if (checkout.BaseSha != sha)
                return [];  // main moved: the change is put on top of it and tested again before any push.
            await PrepareAsync(repo, checkout, ct);
            foreach (var template in repo.Verify)
                if (Fill(template, results, []) is { } command)
                    await RunAsync(command, checkout, Environment(repo), ct);
            var (total, failed) = ReadResults(results);
            if (total == 0)
                return [];
            var names = failed.Keys.ToHashSet();
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(names), ct);
            return names;
        }
        finally
        {
            await workspace.RemoveAsync(place, [checkout]);
            try { if (Directory.Exists(results)) Directory.Delete(results, true); } catch (IOException) { }
        }
    }

    private static Dictionary<string, string> Environment(RepoConfig repo) => new(repo.Environment)
    {
        ["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1", ["DOTNET_NOLOGO"] = "1", ["DOTNET_CLI_UI_LANGUAGE"] = "en",
        ["MSBUILDDISABLENODEREUSE"] = "1", ["UseSharedCompilation"] = "false"
    };

    private static Task<ProcResult> RunAsync(List<string> command, Checkout checkout, Dictionary<string, string> env, CancellationToken ct)
        => Proc.RunAsync(Proc.Find(command[0]), command.Skip(1), checkout.Path, ct, env, timeout: CommandLimit);

    /// <summary>Puts in the results folder and the changed files; null for a command about changed files when there are none.</summary>
    internal static List<string>? Fill(List<string> template, string results, IReadOnlyList<string> changed)
        => template.Contains("{changed}") && changed.Count == 0 ? null
            : template.SelectMany(a => a == "{changed}" ? changed : [a.Replace("{results}", results)]).ToList();

    internal static (int Total, Dictionary<string, string> Failed) ReadResults(string folder)
    {
        var total = 0;
        var failed = new Dictionary<string, string>();
        if (!Directory.Exists(folder))
            return (0, failed);
        foreach (var file in Directory.EnumerateFiles(folder, "*.trx", SearchOption.AllDirectories))
        {
            foreach (var result in XDocument.Load(file).Descendants().Where(e => e.Name.LocalName == "UnitTestResult"))
            {
                total++;
                if ((string?)result.Attribute("outcome") == "Failed")
                    failed[(string?)result.Attribute("testName") ?? "?"] = string.Join("\n", result.Descendants().Where(e => e.Name.LocalName is "Message" or "StackTrace").Select(e => e.Value));
            }
        }
        return (total, failed);
    }

    private static string Errors(string output)
    {
        var errors = output.Split('\n').Select(l => l.Trim()).Where(l => l.Contains("error", StringComparison.OrdinalIgnoreCase)).Distinct().Take(40).ToList();
        return errors.Count > 0 ? Proc.Tail(string.Join('\n', errors), 6000) : Proc.Tail(output, 3000);
    }
}
