using System.Text;
using System.Text.Json;

namespace HBHDeveloper;

/// <summary>The AI could not be reached or gave no answer: not the ticket's fault.</summary>
public sealed class BackendException(string message) : Exception(message);

/// <summary>Takes one job from the request to main, to a question, or to an answer without a change.</summary>
public sealed class JobRunner(DeveloperConfig config, IHub hub, ICodingBackend backend, IVerifier verifier, Workspace workspace, StateStore store, string guidelines, Log log)
{
    public const string Approve = "Approve and push";
    public const string Reject = "Reject";
    public const string Stop = "Stop, leave it to a person";

    private RepoConfig Repo(Checkout checkout) => config.Repos.First(r => r.Name == checkout.Repo);

    /// <summary>What the desk shows; also read by the heartbeat.</summary>
    public string? Activity { get; private set; }
    private int _percent;
    internal TimeSpan PulseEvery { get; init; } = TimeSpan.FromSeconds(30);

    private async Task StepAsync(Job job, int percent, string text, CancellationToken ct)
    {
        Activity = text;
        _percent = percent;
        log.Info($"[{job.Id}] {text}");
        await hub.ProgressAsync(job.TaskId, percent, text, ct);
    }

    public async Task StartAsync(Job job, CancellationToken ct)
    {
        await StepAsync(job, 2, "Getting the newest code", ct);
        if (await TicketAsync(job, ct) is { } ticket)
            await RespondAsync(job, ticket, [new TicketAction { Action = "start" }], ct);
        await CheckOutAsync(job, ct);
        await WorkAsync(job, null, ct);
    }

    private async Task CheckOutAsync(Job job, CancellationToken ct)
    {
        job.Folder = Path.Combine(config.Root, "work", $"{job.Id}-{Guid.NewGuid().ToString("N")[..4]}");
        job.Checkouts.Clear();
        foreach (var repo in config.Repos)
        {
            job.Checkouts.Add(await workspace.CheckOutAsync(repo, job.Folder, ct));
            store.Save();
        }
        foreach (var checkout in job.Checkouts)
            await verifier.PrepareAsync(Repo(checkout), checkout, ct);
    }

    /// <param name="next">What to tell the AI; null for the first turn.</param>
    private async Task WorkAsync(Job job, string? next, CancellationToken ct)
    {
        job.Stage = Stage.Working;
        store.Save();
        var problem = "";
        for (var round = 0; round <= config.Limits.RepairRounds; round++)
        {
            var ticket = await TicketAsync(job, ct);
            if (job.TicketId is not null && ticket is null)
            {
                await EndAsync(job, "The ticket was closed or moved by somebody else; nothing was pushed.", ct);
                return;
            }
            if (ticket is { Attachments.Count: > 0 })
            {
                await StepAsync(job, 8 + round * 10, "Opening the screenshots", ct);
                await Attachments.FetchAsync(hub, ticket, job.Folder, ct);
            }

            await StepAsync(job, 10 + round * 10, round == 0 && next is null ? "Reading the request and the code" : "Correcting the change", ct);
            var answer = await CodeAsync(job, ticket, next, ct);

            // The reporter wrote while we worked: that belongs into the work, not after it.
            if (await NewsAsync(job, ct) is { } news)
            {
                next = news;
                continue;
            }

            switch (answer.Outcome)
            {
                case "changed":
                    break;
                case "ask_person":
                    await AskAsync(job, Asked.Decision, $"{job.Name}\n\n{answer.Question}\n\nWhat I found: {answer.Summary}", answer.Options, ct);
                    return;
                case "ask_reporter" when ticket is null:
                    await AskAsync(job, Asked.Decision, $"{job.Name}\n\n{answer.ReporterMessage}", [], ct);
                    return;
                case "cannot_solve":
                    await AskAsync(job, Asked.Stuck, $"{job.Name}\n\nI could not solve this: {answer.Summary}\n\nTell me how to go on, or stop.", [Stop], ct);
                    return;
                default:
                    await AnswerWithoutChangeAsync(job, ticket, answer, ct);
                    return;
            }

            var changes = await ChangesAsync(job, ct);
            if (changes.Count == 0)
            {
                next = Prompts.Repair(problem = "You answered `changed`, but no file differs from the original.");
                continue;
            }

            if (await VerifyAsync(job, changes.Select(c => c.Checkout), 60, ct) is { } failure)
            {
                next = Prompts.Repair(problem = failure);
                continue;
            }

            await StepAsync(job, 80, "Having the change reviewed", ct);
            // Read again after building: nothing that appeared since may slip past the review.
            changes = await ChangesAsync(job, ct);
            var review = await ReviewAsync(job, ticket, answer, changes, ct);
            if (review.Verdict == "repair")
            {
                next = Prompts.Repair(problem = "The reviewer found:\n- " + string.Join("\n- ", review.Reasons));
                continue;
            }

            var reasons = changes.SelectMany(c => Guard.Reasons(c, Repo(c.Checkout), config.Limits)).ToList();
            if (answer.ChangeKind is not ("repair" or "upgrade"))
                reasons.Add("changes how something works, as its author says");
            if (review.Verdict != "push")
                reasons.AddRange(review.Reasons.DefaultIfEmpty("the reviewer wants a person to decide"));

            if (reasons.Count == 0)
                await DeliverAsync(job, ct);
            else
                await AskForApprovalAsync(job, answer, changes, reasons, ct);
            return;
        }
        await AskAsync(job, Asked.Stuck, $"{job.Name}\n\nI could not finish this in {config.Limits.RepairRounds + 1} rounds. The last problem:\n{Proc.Tail(problem, 1500)}\n\nTell me how to go on, or stop.", [Stop], ct);
    }

    private async Task<CoderAnswer> CodeAsync(Job job, Ticket? ticket, string? next, CancellationToken ct)
    {
        var full = Prompts.Coder(guidelines, config, job, ticket);
        var prompt = next is null ? full : job.Resume is null ? $"{full}\n\n# Where you are\n\nThe files may already hold your earlier work.\n\n{next}" : next;
        var turn = await PulseAsync(job, t => backend.RunAsync(new BackendRequest(prompt, job.Folder, Prompts.CoderSchema, false, job.Resume), Doing, t), ct);
        if (turn.Json is null && job.Resume is not null)
        {
            // The earlier conversation may be gone after a long wait; the files and the facts are not.
            log.Warn($"[{job.Id}] Starting a new conversation: {turn.Error}");
            prompt = $"{full}\n\n# Where you are\n\nThe files may already hold your earlier work.\n\n{next}";
            turn = await PulseAsync(job, t => backend.RunAsync(new BackendRequest(prompt, job.Folder, Prompts.CoderSchema, false), Doing, t), ct);
        }
        job.Resume = turn.Resume;
        job.Answer = Parse<CoderAnswer>(turn);
        store.Save();
        return job.Answer;
    }

    private void Doing(string step) => Activity = step;

    /// <summary>Shows the current step on the desk while long work runs, and stops the work when the task is cancelled there.</summary>
    private async Task<T> PulseAsync<T>(Job job, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var running = work(stop.Token);
        while (await Task.WhenAny(running, Task.Delay(PulseEvery, ct)) != running)
        {
            try
            {
                await hub.ProgressAsync(job.TaskId, _percent, Activity ?? "Working", ct);
            }
            catch (HttpRequestException ex)
            {
                log.Warn($"Progress not reported: {ex.Message}");
            }
            catch (TaskEndedException)
            {
                stop.Cancel();
                try { await running; } catch (OperationCanceledException) { }
                throw;
            }
        }
        return await running;
    }

    private async Task<ReviewAnswer> ReviewAsync(Job job, Ticket? ticket, CoderAnswer answer, IReadOnlyList<RepoChange> changes, CancellationToken ct)
        => Parse<ReviewAnswer>(await PulseAsync(job, t => backend.RunAsync(new BackendRequest(Prompts.Reviewer(guidelines, job, ticket, answer, Diff(changes)), job.Folder, Prompts.ReviewSchema, true), Doing, t), ct));

    private static T Parse<T>(BackendTurn turn)
    {
        try
        {
            return turn.Json is null ? throw new BackendException(turn.Error ?? "The AI gave no answer.") : JsonSerializer.Deserialize<T>(turn.Json, Json.Options)!;
        }
        catch (JsonException ex)
        {
            throw new BackendException($"The AI's answer could not be read: {ex.Message}");
        }
    }

    private async Task<List<RepoChange>> ChangesAsync(Job job, CancellationToken ct)
    {
        var changes = new List<RepoChange>();
        foreach (var checkout in job.Checkouts)
            if (await workspace.ChangesAsync(checkout, ct) is { Any: true } change)
                changes.Add(change);
        return changes;
    }

    private static string Diff(IEnumerable<RepoChange> changes) => string.Join("\n", changes.Select(c => $"##### {c.Checkout.Repo}\n{c.Diff}"));

    private async Task<string?> VerifyAsync(Job job, IEnumerable<Checkout> checkouts, int percent, CancellationToken ct)
    {
        var tested = new List<string>();
        foreach (var checkout in checkouts.ToList())
        {
            await StepAsync(job, percent, $"Building and testing {checkout.Repo}", ct);
            var verdict = await PulseAsync(job, t => verifier.VerifyAsync(Repo(checkout), checkout, Doing, t), ct);
            log.Info($"[{job.Id}] {checkout.Repo}: {verdict.Summary}");
            if (!verdict.Ok)
                return verdict.Problem;
            tested.Add(verdict.Summary);
        }
        job.Tested = string.Join("; ", tested);
        return null;
    }

    // ---- Asking -------------------------------------------------------------------------------------------

    private async Task AskForApprovalAsync(Job job, CoderAnswer answer, IReadOnlyList<RepoChange> changes, List<string> reasons, CancellationToken ct)
    {
        await hub.AttachAsync(job.TaskId, "change.diff", Diff(changes), ct);
        var text = new StringBuilder();
        text.AppendLine(job.Name).AppendLine();
        text.AppendLine("I have a tested change ready. It needs your decision because it:");
        foreach (var reason in reasons.Distinct().Take(12))
            text.AppendLine($"- {reason}");
        text.AppendLine().AppendLine($"What people will notice: {answer.EffectForUsers}");
        text.AppendLine($"What I did: {answer.Summary}");
        text.AppendLine($"Files: {string.Join(", ", changes.SelectMany(c => c.Files.Select(f => $"{c.Checkout.Repo}/{f.Path}")).Take(20))}");
        text.AppendLine($"Tests: {job.Tested}").AppendLine();
        text.Append("The whole change is attached as change.diff. Approve it, reject it, or write what should be different.");
        await AskAsync(job, Asked.Approval, text.ToString(), [Approve, Reject], ct);
    }

    private async Task AskAsync(Job job, Asked kind, string question, IReadOnlyList<string> options, CancellationToken ct)
    {
        job.QuestionId = await hub.AskAsync(job.TaskId, question, options, ct);
        job.Question = question;
        job.Asked = kind;
        job.Stage = Stage.Waiting;
        store.Save();
        Activity = null;
        log.Info($"[{job.Id}] Waiting for a person ({kind})");
    }

    public async Task GoOnAsync(Job job, string answer, CancellationToken ct)
    {
        answer = answer.Trim();
        var asked = job.Asked;
        log.Info($"[{job.Id}] A person answered");
        if (job.TicketId is not null)
        {
            // A new run, so the days of waiting do not make the old one look stuck.
            await hub.CompleteAsync(job.TaskId, $"Answered: {Proc.Tail(answer, 300)}. The work goes on in a new run.", ct);
            job.TaskId = await hub.StartRunAsync(job.Name, $"Continues after the answer: {Proc.Tail(answer, 300)}", ct);
        }
        job.Stage = Stage.Working;
        job.Asked = Asked.Nothing;
        store.Save();

        if (asked == Asked.Approval && Same(answer, Approve))
        {
            if (await NewsAsync(job, ct) is { } news)
                await WorkAsync(job, news, ct);
            else
                await DeliverAsync(job, ct);
            return;
        }
        if (asked == Asked.Approval && Same(answer, Reject) || asked == Asked.Stuck && Same(answer, Stop))
        {
            if (await TicketAsync(job, ct) is { } ticket)
                await RespondAsync(job, ticket, [new TicketAction { Action = "note", InternalNote = $"HBH Developer: a person decided \"{answer}\". The ticket stays with IT.\n\n{Proc.Tail(job.Question, 2500)}" }], ct);
            await EndAsync(job, $"{answer}: nothing was pushed; the ticket stays with IT.", ct);
            return;
        }
        job.Decisions.Add($"Asked: {Proc.Tail(job.Question, 1500)}\n  Answer: {answer}");
        await WorkAsync(job, $"A responsible person answered your question or your proposed change:\n\n{answer}\n\nThis is binding. Finish the work accordingly and give your complete answer again.", ct);
    }

    private static bool Same(string a, string b) => string.Equals(a.Trim().TrimEnd('.'), b, StringComparison.OrdinalIgnoreCase);

    // ---- Delivering ---------------------------------------------------------------------------------------

    private async Task DeliverAsync(Job job, CancellationToken ct)
    {
        var changed = (await ChangesAsync(job, ct)).Select(c => c.Checkout).ToList();
        var message = $"{FirstLine(job.Answer!.CommitMessage, job.Title)}\n\n{job.Answer.Summary}\n\n{(job.TicketId is { } id ? $"IT ticket {id}. " : "")}By the HBH Developer ({config.Backend.Name}).";
        foreach (var checkout in changed)
            await workspace.CommitAsync(checkout, message, ct);

        for (var attempt = 0; ; attempt++)
        {
            await StepAsync(job, 90, "Putting the change on top of the newest code", ct);
            try
            {
                var moved = new List<Checkout>();
                foreach (var checkout in changed.Where(c => !c.Pushed))
                    if (await workspace.RebaseAsync(Repo(checkout), checkout, ct))
                        moved.Add(checkout);
                foreach (var checkout in moved)
                    await verifier.PrepareAsync(Repo(checkout), checkout, ct);
                if (moved.Count > 0 && await VerifyAsync(job, moved, 92, ct) is { } failure)
                {
                    await WorkAsync(job, Prompts.Repair("The code changed in the meantime and your change no longer works with it:\n" + failure), ct);
                    return;
                }
            }
            catch (GitException ex) when (!changed.Any(c => c.Pushed) && attempt < 3)
            {
                await StartOverAsync(job, ex.Message, ct);
                return;
            }

            await StepAsync(job, 96, "Pushing", ct);
            job.Stage = Stage.Pushing;
            store.Save();
            var all = true;
            foreach (var checkout in changed.Where(c => !c.Pushed))
            {
                all &= await workspace.PushAsync(Repo(checkout), checkout, ct);
                store.Save();
                if (!all)
                    break;
            }
            if (all)
                break;
            if (attempt >= 3)
                throw new GitException("Somebody else kept pushing at the same time.");
        }
        await FinishAsync(job, ct);
    }

    private async Task StartOverAsync(Job job, string why, CancellationToken ct)
    {
        var old = Diff(await ChangesAsync(job, ct));
        await workspace.RemoveAsync(job.Folder, job.Checkouts);
        job.Resume = null;
        await CheckOutAsync(job, ct);
        await WorkAsync(job, $"{why}\nThe folder now holds the newest code without your work. Do the same again for it. Your earlier change was:\n\n{Proc.Tail(old, 60_000)}", ct);
    }

    /// <summary>After the push: tell the reporter, IT and the office. Also run after a restart.</summary>
    public async Task FinishAsync(Job job, CancellationToken ct)
    {
        var commits = string.Join(", ", job.Checkouts.Where(c => c.Pushed).Select(c => $"{c.Repo} {c.CommitSha![..8]}"));
        var note = $"Pushed to main: {commits}.\n{job.Answer!.Summary}\nTests: {job.Tested}{(job.Decisions.Count > 0 ? "\nDecided by a person on the way." : "")}";
        if (await TicketAsync(job, ct) is { } ticket)
        {
            var held = ticket.Key != job.TicketKey
                ? await RespondAsync(job, ticket, [new TicketAction { Action = "note", InternalNote = note + "\nThe reporter wrote again meanwhile, so the ticket stays open." }], ct)
                : await RespondAsync(job, ticket,
                [
                    new TicketAction { Action = "note", InternalNote = note },
                    new TicketAction { Action = "resolve", Resolution = "fixed", Message = Message(job, "Hotovo – úprava bude v nejbližší verzi aplikace. Kdyby něco nebylo v pořádku, otevřete prosím požadavek znovu.") }
                ], ct);
            if (held.Count > 0)
                note += $"\nThe ticket could not be closed: {string.Join(", ", held)}.";
        }
        await EndAsync(job, note, ct);
    }

    private async Task AnswerWithoutChangeAsync(Job job, Ticket? ticket, CoderAnswer answer, CancellationToken ct)
    {
        if (ticket is null)
        {
            await EndAsync(job, $"{answer.Summary}\n{answer.ReporterMessage}".Trim(), ct);
            return;
        }
        var action = answer.Outcome switch
        {
            "ask_reporter" when answer.ReporterMessage.Length > 0 => new TicketAction { Action = "ask", Message = answer.ReporterMessage },
            "answered" when answer.ReporterMessage.Length > 0 => new TicketAction { Action = "resolve", Resolution = "answered", Message = answer.ReporterMessage },
            "it_operations" => new TicketAction { Action = "route", Queue = "itOperations", Message = Message(job, "Děkujeme, požadavek jsme předali kolegům ze správy IT.") },
            "other_team" when answer.OtherTeam.Length > 0 && answer.ReporterMessage.Length > 0 => new TicketAction { Action = "redirect", RedirectTo = answer.OtherTeam, Message = answer.ReporterMessage },
            _ => throw new BackendException($"The AI's answer '{answer.Outcome}' is incomplete.")
        };
        var held = await RespondAsync(job, ticket, [new TicketAction { Action = "note", InternalNote = $"HBH Developer: {answer.Summary}" }, action], ct);
        if (held.Count > 0)
            throw new InvalidOperationException($"HBHApp did not take the answer: {string.Join(", ", held)}");
        await EndAsync(job, $"{action.Action}: {answer.Summary}", ct);
    }

    // ---- Ticket and end -----------------------------------------------------------------------------------

    private async Task<Ticket?> TicketAsync(Job job, CancellationToken ct)
        => job.TicketId is null ? null : (await hub.TicketsAsync(ct)).FirstOrDefault(t => t.Id == job.TicketId);

    /// <summary>What the reporter added since the work began, once.</summary>
    private async Task<string?> NewsAsync(Job job, CancellationToken ct)
    {
        if (await TicketAsync(job, ct) is not { } ticket || ticket.Key == job.TicketKey)
            return null;
        var seen = int.Parse(job.TicketKey!.Split(':')[1]);
        job.TicketKey = ticket.Key;
        store.State.Tries[ticket.Key] = 1;
        store.Save();
        return "The reporter wrote this while you worked. Take it into account and give your complete answer again:\n\n"
            + string.Join("\n\n", ticket.Conversation.Where(m => m.Role == "reporter" && !m.Internal && m.Id > seen).Select(m => m.Text));
    }

    private async Task<IReadOnlyList<string>> RespondAsync(Job job, Ticket ticket, List<TicketAction> actions, CancellationToken ct)
    {
        foreach (var action in actions)
        {
            action.TicketId = ticket.Id;
            action.Revision = ticket.Revision;
        }
        var held = await hub.RespondAsync(actions, ct);
        if (held.Count > 0)
            log.Warn($"[{job.Id}] Ticket {ticket.Id}: {string.Join(", ", held)}");
        return held;
    }

    private async Task EndAsync(Job job, string summary, CancellationToken ct)
    {
        await hub.CompleteAsync(job.TaskId, summary, ct);
        log.Info($"[{job.Id}] Done: {summary}");
        await ForgetAsync(job);
    }

    public async Task ForgetAsync(Job job)
    {
        store.State.Jobs.Remove(job);
        store.Save();
        Activity = null;
        await workspace.RemoveAsync(job.Folder, job.Checkouts);
    }

    public async Task NoteFailureAsync(Job job, string why, CancellationToken ct)
    {
        if (await TicketAsync(job, ct) is { } ticket)
            await RespondAsync(job, ticket, [new TicketAction { Action = "note", InternalNote = $"HBH Developer could not work on this: {Proc.Tail(why, 1500)}" }], ct);
    }

    private static string Message(Job job, string fallback) => string.IsNullOrWhiteSpace(job.Answer?.ReporterMessage) ? fallback : job.Answer.ReporterMessage;

    private static string FirstLine(string text, string fallback)
    {
        var line = text.Split('\n').Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0) ?? fallback;
        return line.Length <= 120 ? line : line[..120];
    }
}
