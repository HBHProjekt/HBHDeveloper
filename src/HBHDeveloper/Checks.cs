namespace HBHDeveloper;

/// <summary>Is everything here to start? Changes nothing anywhere.</summary>
public static class Checks
{
    private static readonly string[] Scopes = ["virtualworkforce.agent", "support.read", "support.write"];

    public static async Task<bool> RunAsync(DeveloperConfig config, Log log, bool full = false)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(60));
        var ct = limit.Token;
        var good = true;

        await Check("HBHApp and the API key", async () =>
        {
            if (Secrets.LoadKey(config.Root) is not { } key)
                return "no key yet; run: HBHDeveloper set-key";
            using var hub = new HubClient(config, key, log);
            var missing = Scopes.Except(await hub.PingAsync(ct)).ToList();
            if (missing.Count > 0)
                return $"the key lacks {string.Join(", ", missing)}";
            // Reading both lists proves that the answers are understood, not only that the key is accepted.
            await hub.PendingAsync(ct);
            Console.WriteLine($"        {(await hub.TicketsAsync(ct)).Count} open tickets");
            return null;
        });
        await Check($"AI backend {config.Backend.Name}", () => ICodingBackend.Create(config).ProblemAsync(ct));
        await Check(".NET SDK", async () => (await Proc.RunAsync(Proc.Find("dotnet"), ["--version"], config.Root, ct)) is { Ok: true } ? null : "dotnet does not answer");
        var workspace = new Workspace(config, log);
        foreach (var repo in config.Repos)
        {
            await Check($"{repo.Name}: read and push", async () =>
            {
                await workspace.FetchAsync(repo, ct);
                var push = await workspace.CanPushAsync(repo, ct);
                return push.Ok ? null : Proc.Tail(push.All, 300);
            });
        }
        if (full)
            await Task.WhenAll(config.Repos.Select(repo => Check($"{repo.Name}: builds and passes its tests here", () => BuildAsync(repo))));
        return good;

        async Task<string?> BuildAsync(RepoConfig repo)
        {
            var folder = Path.Combine(config.Root, "work", "check-" + Guid.NewGuid().ToString("N")[..8]);
            var checkout = await workspace.CheckOutAsync(repo, folder, ct);
            try
            {
                var verifier = new Verifier(config, workspace, log);
                await verifier.PrepareAsync(repo, checkout, ct);
                var verdict = await verifier.VerifyAsync(repo, checkout, log.Info, ct);
                log.Info(verdict.Summary);
                // The commands themselves must not change files, or every change would carry that along.
                var touched = (await workspace.ChangesAsync(checkout, ct)).Files.Count;
                return verdict.Problem ?? (touched == 0 ? null : $"building changed {touched} files");
            }
            finally
            {
                await workspace.RemoveAsync(folder, [checkout]);
            }
        }

        async Task Check(string what, Func<Task<string?>> test)
        {
            string? problem;
            try { problem = await test(); }
            catch (Exception ex) { problem = ex.Message; }
            good &= problem is null;
            Console.WriteLine($"{(problem is null ? "OK     " : "MISSING")} {what}{(problem is null ? "" : $" - {problem}")}");
        }
    }
}
