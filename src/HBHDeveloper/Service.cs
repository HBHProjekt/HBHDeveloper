namespace HBHDeveloper;

/// <summary>The working day: heartbeat, answers of people, work given in the office, tickets. One job at a time.</summary>
public sealed class Service(DeveloperConfig config, IHub hub, ICodingBackend backend, JobRunner runner, Workspace workspace, StateStore store, Log log, Func<DateTime>? clock = null)
{
    private readonly Func<DateTime> _now = clock ?? (() => DateTime.Now);
    private DateTime _notBefore;
    private int _brokenInARow;
    private string? _lastProblem;

    private string PauseFile => Path.Combine(config.Root, "PAUSE");

    public async Task RunAsync(CancellationToken ct)
    {
        store.Load();
        using var heart = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Task? beating = null;
        var registered = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    if (!registered)
                    {
                        await hub.RegisterAsync(ct);
                        log.Info("Registered with HBHApp");
                        beating = BeatAsync(heart.Token);
                        await RecoverAsync(ct);
                        registered = true;
                    }
                    await RoundAsync(ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    log.Error("The round broke off; trying again in a minute", ex);
                    await Task.Delay(TimeSpan.FromMinutes(1), ct);
                }
                await Task.Delay(TimeSpan.FromSeconds(config.Hub.PollSeconds), ct);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        finally
        {
            heart.Cancel();
            if (beating is not null)
                await beating;
            await hub.ShutdownAsync();
        }
    }

    private async Task BeatAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try { await hub.HeartbeatAsync(runner.Activity, ct); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { log.Warn($"Heartbeat failed: {ex.Message}"); }
            catch (OperationCanceledException) { return; }
            try { await Task.Delay(TimeSpan.FromSeconds(45), ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    /// <summary>What a restart interrupted.</summary>
    internal async Task RecoverAsync(CancellationToken ct)
    {
        foreach (var job in store.State.Jobs.Where(j => j.Stage != Stage.Waiting).ToList())
        {
            var committed = job.Checkouts.Where(c => c.CommitSha is not null).ToList();
            if (job.Stage == Stage.Pushing && committed.Count > 0)
            {
                foreach (var checkout in committed)
                    checkout.Pushed = await workspace.IsOnRemoteAsync(config.Repos.First(r => r.Name == checkout.Repo), checkout.CommitSha!, ct);
                if (committed.All(c => c.Pushed))
                {
                    await runner.FinishAsync(job, ct);
                    continue;
                }
                if (committed.Any(c => c.Pushed))
                {
                    await FailAsync(job, $"A restart came between two pushes. Pushed: {string.Join(", ", committed.Where(c => c.Pushed).Select(c => c.Repo))}; missing: {string.Join(", ", committed.Where(c => !c.Pushed).Select(c => c.Repo))}. A person has to look at it.", retry: false, ct);
                    continue;
                }
            }
            await FailAsync(job, "The developer was restarted during this work.", retry: true, ct);
        }
    }

    internal async Task RoundAsync(CancellationToken ct)
    {
        foreach (var job in store.State.Jobs.Where(j => j.Stage == Stage.Waiting).ToList())
        {
            if ((await hub.AnswersAsync(job.TaskId, ct)).FirstOrDefault(a => a.MessageId == job.QuestionId) is { } answer)
            {
                await GuardedAsync(job, token => runner.GoOnAsync(job, answer.Response, token), ct);
                return;
            }
            try
            {
                await hub.ProgressAsync(job.TaskId, 85, "Waiting for a person's decision", ct);
            }
            catch (TaskEndedException ex)
            {
                await CancelledAsync(job, ex, ct);
            }
        }

        if (File.Exists(PauseFile) || _now() < _notBefore)
            return;
        var today = _now().ToString("yyyy-MM-dd");
        if (store.State.Day != today)
        {
            store.State.Day = today;
            store.State.JobsToday = 0;
        }

        var next = await NextAsync(ct);
        if (next is null)
            return;
        store.State.JobsToday++;
        store.State.Jobs.Add(next);
        store.Save();
        await GuardedAsync(next, token => runner.StartAsync(next, token), ct);
    }

    private async Task<Job?> NextAsync(CancellationToken ct)
    {
        var given = await hub.PendingAsync(ct);
        var tickets = await hub.TicketsAsync(ct);
        var ticket = config.Hub.PickUpTickets && store.State.JobsToday < config.Limits.JobsPerDay ? tickets.FirstOrDefault(IsOurs) : null;
        if (given.Count == 0 && ticket is null)
            return null;

        // Asked only when there is work, so a signed-out AI fails no ticket.
        if (await backend.ProblemAsync(ct) is { } problem)
        {
            if (problem != _lastProblem)
                log.Error(_lastProblem = problem);
            _notBefore = _now().AddMinutes(10);
            return null;
        }
        _lastProblem = null;

        if (given.Count > 0)
        {
            if (await hub.ClaimAsync(given[0].TaskId, ct) is not { } task)
                return null;
            var request = Input(task, "request");
            var job = new Job { TaskId = task.TaskId, Title = task.Title, Request = $"{task.Description}\n\n{request}".Trim() };
            if (int.TryParse(Input(task, "ticketId"), out var id) && id > 0)
            {
                if (tickets.FirstOrDefault(t => t.Id == id) is not { } wanted || store.State.Jobs.Any(j => j.TicketId == id))
                {
                    await hub.FailAsync(task.TaskId, $"Ticket {id} is not open in the triage or development queue, or I already work on it.", ct);
                    return null;
                }
                job.TicketId = wanted.Id;
                job.TicketKey = wanted.Key;
                store.State.Tries[wanted.Key] = 1;
                store.State.Retry.Remove(wanted.Key);
            }
            return job;
        }

        store.State.Tries[ticket!.Key] = store.State.Tries.GetValueOrDefault(ticket.Key) + 1;
        store.State.Retry.Remove(ticket.Key);
        store.Save();
        var started = new Job { TicketId = ticket.Id, TicketKey = ticket.Key, Title = ticket.Title };
        started.TaskId = await hub.StartRunAsync(started.Name, $"IT ticket {ticket.Id}: {ticket.Url}", ct);
        return started;
    }

    private static string? Input(ClaimedTask task, string name)
        => task.Input is not null && task.Input.TryGetValue(name, out var value) ? value.ToString() : null;

    /// <summary>
    /// Untouched tickets that wait for IT, and own tries that broke. Never a ticket about this agent:
    /// HBHApp writes one when we fail, and working on that could go round for ever.
    /// </summary>
    internal bool IsOurs(Ticket ticket)
        => !ticket.Tags.Contains(config.Hub.AgentCode, StringComparer.OrdinalIgnoreCase)
           && store.State.Jobs.All(j => j.TicketId != ticket.Id)
           && (store.State.Retry.Contains(ticket.Key) || ticket.NeedsAction && !store.State.Tries.ContainsKey(ticket.Key));

    private async Task GuardedAsync(Job job, Func<CancellationToken, Task> work, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(config.Limits.JobTimeoutMinutes));
        try
        {
            await work(limit.Token);
            _brokenInARow = 0;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;  // Shutting down: RecoverAsync picks it up.
        }
        catch (TaskEndedException ex) when (job.Stage != Stage.Pushing)
        {
            await CancelledAsync(job, ex, ct);
        }
        catch (Exception ex)
        {
            log.Error($"[{job.Id}] {job.Name} broke off", ex);
            if (job.Checkouts.Any(c => c.Pushed))
            {
                await FailAsync(job, $"Something was already pushed ({string.Join(", ", job.Checkouts.Where(c => c.Pushed).Select(c => $"{c.Repo} {c.CommitSha![..8]}"))}), but the rest failed: {ex.Message}", retry: false, ct);
                return;
            }
            var why = ex is OperationCanceledException ? $"It took longer than {config.Limits.JobTimeoutMinutes} minutes." : ex.Message;
            await FailAsync(job, why, retry: true, ct, extraTries: ex is BackendException ? 3 : 0);
            _brokenInARow++;
            _notBefore = _now().AddMinutes(ex is BackendException ? 60 : _brokenInARow >= 3 ? 180 : 5);
        }
    }

    private async Task CancelledAsync(Job job, TaskEndedException ex, CancellationToken ct)
    {
        log.Info($"[{job.Id}] {ex.Message}");
        try { await runner.NoteFailureAsync(job, "a person cancelled the task in the Virtual Office; the ticket stays with IT.", ct); }
        finally { await runner.ForgetAsync(job); }
    }

    private async Task FailAsync(Job job, string why, bool retry, CancellationToken ct, int extraTries = 0)
    {
        var again = retry && job.TicketKey is not null && store.State.Tries.GetValueOrDefault(job.TicketKey) < config.Limits.AttemptsPerTicket + extraTries;
        if (again)
            store.State.Retry.Add(job.TicketKey!);
        try
        {
            await hub.FailAsync(job.TaskId, why, ct);
            if (!again)
                await runner.NoteFailureAsync(job, why, ct);
        }
        finally
        {
            await runner.ForgetAsync(job);
        }
    }
}
