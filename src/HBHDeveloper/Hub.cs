using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace HBHDeveloper;

// The parts of HBHApp's documents the developer uses: Models/Api/SupportHandoffDtos.cs and VirtualWorkforceApiModels.cs there.
public sealed class Ticket
{
    public int Id { get; set; }
    public string Revision { get; set; } = "";
    public string Url { get; set; } = "";
    public string Attention { get; set; } = "";
    public string Title { get; set; } = "";
    public string Description { get; set; } = "";
    public string Type { get; set; } = "";
    public string Priority { get; set; } = "";
    public string Queue { get; set; } = "";
    public string? Category { get; set; }
    public List<string> Tags { get; set; } = [];
    public List<TicketMessage> Conversation { get; set; } = [];
    public List<TicketAttachment> Attachments { get; set; } = [];

    /// <summary>The newest thing the reporter said; our own notes and replies do not change it.</summary>
    public int LastReporterMessageId => Conversation.Where(m => m is { Role: "reporter", Internal: false }).Select(m => m.Id).DefaultIfEmpty(0).Max();
    public string Key => $"{Id}:{LastReporterMessageId}";
    public bool NeedsAction => Attention is "new" or "reporterReplied";
}

public sealed class TicketMessage
{
    public int Id { get; set; }
    public DateTime At { get; set; }
    public string Role { get; set; } = "";
    public bool Internal { get; set; }
    public string Text { get; set; } = "";
}

public sealed class TicketAttachment
{
    public int Id { get; set; }
    public string FileName { get; set; } = "";
    public string ContentType { get; set; } = "";
    /// <summary>Where the AI finds it, once fetched.</summary>
    [System.Text.Json.Serialization.JsonIgnore] public string? LocalPath { get; set; }
}

public sealed class TicketExport { public List<Ticket> Tickets { get; set; } = []; }

public sealed class TicketAction
{
    public int TicketId { get; set; }
    public string Action { get; set; } = "";
    public string? Revision { get; set; }
    public string? Message { get; set; }
    public string? InternalNote { get; set; }
    public string? Queue { get; set; }
    public string? Resolution { get; set; }
    public string? RedirectTo { get; set; }
}

public sealed class TicketReport { public string? FileError { get; set; } public List<TicketActionResult> Results { get; set; } = []; }
public sealed class TicketActionResult { public string Action { get; set; } = ""; public string Result { get; set; } = ""; public bool Ok { get; set; } }

public sealed class PendingTask { public int TaskId { get; set; } public string Title { get; set; } = ""; }
public sealed record ClaimedTask(int TaskId, string Title, string? Description, Dictionary<string, JsonElement>? Input);
public sealed record Answer(int MessageId, string Response);

/// <summary>The task is over in HBHApp (usually cancelled by a person): stop working on it.</summary>
public sealed class TaskEndedException(string status) : Exception($"The task was ended in HBHApp ({status}).");

public interface IHub
{
    Task RegisterAsync(CancellationToken ct);
    Task HeartbeatAsync(string? activity, CancellationToken ct);
    Task ShutdownAsync();
    Task<IReadOnlyList<PendingTask>> PendingAsync(CancellationToken ct);
    Task<ClaimedTask?> ClaimAsync(int taskId, CancellationToken ct);
    Task<int> StartRunAsync(string title, string description, CancellationToken ct);
    /// <summary>Throws <see cref="TaskEndedException"/> when the task is over.</summary>
    Task ProgressAsync(int taskId, int percent, string step, CancellationToken ct);
    Task CompleteAsync(int taskId, string summary, CancellationToken ct);
    Task FailAsync(int taskId, string error, CancellationToken ct);
    Task<int> AskAsync(int taskId, string question, IReadOnlyList<string> options, CancellationToken ct);
    Task<IReadOnlyList<Answer>> AnswersAsync(int taskId, CancellationToken ct);
    Task AttachAsync(int taskId, string name, string text, CancellationToken ct);
    Task<IReadOnlyList<Ticket>> TicketsAsync(CancellationToken ct);
    /// <summary>Null when it is gone or larger than <paramref name="maxBytes"/>.</summary>
    Task<byte[]?> AttachmentAsync(int id, int maxBytes, CancellationToken ct);
    /// <summary>Checked first, then applied. Returns what was held back, empty when all went through.</summary>
    Task<IReadOnlyList<string>> RespondAsync(IReadOnlyList<TicketAction> actions, CancellationToken ct);
}

public sealed class HubClient : IHub, IDisposable
{
    private readonly HttpClient _http;
    private readonly HubConfig _hub;
    private readonly BackendConfig _backend;
    private readonly Log _log;
    private readonly string _instance;

    public HubClient(DeveloperConfig config, string key, Log log, HttpMessageHandler? handler = null)
    {
        _hub = config.Hub;
        _backend = config.Backend;
        _log = log;
        _instance = $"{_hub.AgentCode}@{Environment.MachineName}".ToLowerInvariant();
        _http = new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect = false }) { BaseAddress = new Uri(_hub.BaseUrl.TrimEnd('/') + "/"), Timeout = TimeSpan.FromSeconds(60) };
        _http.DefaultRequestHeaders.Add("X-Api-Key", key);
    }

    private const string Vw = "api/virtualworkforce/";

    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string path, object? body, CancellationToken ct, int tries = 3)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                using var request = new HttpRequestMessage(method, path);
                if (body is not null)
                    request.Content = new StringContent(JsonSerializer.Serialize(body, Json.Options), Encoding.UTF8, "application/json");
                var response = await _http.SendAsync(request, ct);
                if ((int)response.StatusCode < 500 && response.StatusCode != HttpStatusCode.TooManyRequests || attempt >= tries)
                    return response;
                response.Dispose();
            }
            catch (Exception ex) when (attempt < tries && !ct.IsCancellationRequested && (ex is HttpRequestException or TaskCanceledException))
            {
                _log.Warn($"HBHApp did not answer {path}: {ex.Message}");
            }
            await Task.Delay(TimeSpan.FromSeconds(5 * attempt), ct);
        }
    }

    private async Task<JsonElement> CallAsync(HttpMethod method, string path, object? body, CancellationToken ct, int tries = 3)
    {
        using var response = await SendAsync(method, path, body, ct, tries);
        var text = await response.Content.ReadAsStringAsync(ct);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException($"{path} answered {(int)response.StatusCode}: {Proc.Tail(text, 300)}", null, response.StatusCode);
        try
        {
            using var doc = JsonDocument.Parse(text);
            return doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            throw new HttpRequestException($"{path} did not answer with JSON.", null, response.StatusCode);
        }
    }

    // HBHApp writes most names as "TaskId" and some as "taskId".
    private static JsonElement? Find(JsonElement e, string name)
    {
        foreach (var property in e.EnumerateObject())
            if (property.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        return null;
    }

    private static JsonElement Field(JsonElement e, string name) => Find(e, name) ?? throw new HttpRequestException($"HBHApp answered without \"{name}\".");
    private static string? Text(JsonElement e, string name) => Find(e, name) is { ValueKind: JsonValueKind.String } v ? v.GetString() : null;
    private static bool True(JsonElement e, string name) => Find(e, name) is { ValueKind: JsonValueKind.True };

    public async Task<IReadOnlyList<string>> PingAsync(CancellationToken ct)
        => Field(await CallAsync(HttpMethod.Get, Vw + "ping", null, ct, 1), "scopes").EnumerateArray().Select(s => s.GetString()!).ToList();

    public async Task RegisterAsync(CancellationToken ct)
    {
        var answer = await CallAsync(HttpMethod.Post, Vw + "agents/register", new
        {
            code = _hub.AgentCode,
            name = _hub.Name,
            instanceId = _instance,
            instanceName = Environment.MachineName,
            description = "Works the IT tickets of HBHApp and the Virtual Workforce: repairs and small upgrades go straight to main, anything that changes how things work waits for a person.",
            agentType = "Continuous",
            roleCodes = new[] { _hub.AgentCode },
            hostName = Environment.MachineName,
            processId = Environment.ProcessId,
            version = typeof(HubClient).Assembly.GetName().Version?.ToString(3),
            metadata = new Dictionary<string, object> { ["department"] = _hub.Department, ["runtime"] = "hbh-developer", ["vendor"] = _backend.Name, ["model"] = _backend.Model.Length > 0 ? _backend.Model : "default" },
            inputSchema = new object[]
            {
                new { name = "request", type = "text", required = false, label = "What to do", description = "A repair or an upgrade of HBHApp or the Virtual Workforce, in your own words.", placeholder = "e.g. The attendance export misses the last day of the month" },
                new { name = "ticketId", type = "number", required = false, label = "IT ticket", description = "Or the number of an open IT ticket to work on now." }
            }
        }, ct);
        if (!True(answer, "success"))
            throw new HttpRequestException($"HBHApp refused the registration: {Text(answer, "error")}");
    }

    public async Task HeartbeatAsync(string? activity, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Post, Vw + "agents/heartbeat",
            new { agentCode = _hub.AgentCode, instanceId = _instance, operationalState = activity is null ? "Idle" : "Working", currentActivity = activity }, ct, 1);
        if (response.StatusCode == HttpStatusCode.NotFound)
            await RegisterAsync(ct);
        else
            response.EnsureSuccessStatusCode();
    }

    public async Task ShutdownAsync()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        try { await CallAsync(HttpMethod.Post, Vw + "agents/shutdown", new { agentCode = _hub.AgentCode, instanceId = _instance }, limit.Token, 1); }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
    }

    public async Task<IReadOnlyList<PendingTask>> PendingAsync(CancellationToken ct)
        => (await CallAsync(HttpMethod.Get, Vw + "tasks/pending/" + _hub.AgentCode, null, ct)).Deserialize<List<PendingTask>>(Json.Options)!;

    public async Task<ClaimedTask?> ClaimAsync(int taskId, CancellationToken ct)
    {
        // An instance that still holds a task waiting for a person may not claim another one; without
        // the instance the agent as a whole takes it.
        foreach (var instance in new[] { _instance, null })
        {
            using var response = await SendAsync(HttpMethod.Post, Vw + "tasks/claim", new { agentCode = _hub.AgentCode, instanceId = instance, taskId }, ct, 1);
            var text = await response.Content.ReadAsStringAsync(ct);
            if (response.IsSuccessStatusCode)
                return JsonSerializer.Deserialize<ClaimedTask>(text, Json.Options);
            if (!text.Contains("already working", StringComparison.OrdinalIgnoreCase))
            {
                _log.Warn($"Task {taskId} could not be taken: {Proc.Tail(text, 300)}");
                return null;
            }
        }
        return null;
    }

    public async Task<int> StartRunAsync(string title, string description, CancellationToken ct)
    {
        var answer = await CallAsync(HttpMethod.Post, Vw + "runs/start", new
        {
            agentCode = _hub.AgentCode, instanceId = _instance, roleCode = _hub.AgentCode, processName = title, description, mode = "ticket", runId = Guid.NewGuid().ToString()
        }, ct, 1);
        return True(answer, "success") ? Field(answer, "taskId").GetInt32() : throw new HttpRequestException($"HBHApp refused the run: {Text(answer, "error")}");
    }

    private async Task<string> UpdateAsync(string path, object body, CancellationToken ct, int tries = 3)
    {
        var answer = await CallAsync(HttpMethod.Post, Vw + path, body, ct, tries);
        return Text(answer, "status") is "superseded" or "rejected" ? Text(answer, "taskStatus") ?? "ended" : "";
    }

    public async Task ProgressAsync(int taskId, int percent, string step, CancellationToken ct)
    {
        if (await UpdateAsync("tasks/progress", new { agentCode = _hub.AgentCode, instanceId = _instance, taskId, progressPercent = percent, currentStep = step }, ct) is { Length: > 0 } ended)
            throw new TaskEndedException(ended);
    }

    public Task CompleteAsync(int taskId, string summary, CancellationToken ct)
        => UpdateAsync("tasks/complete", new { agentCode = _hub.AgentCode, instanceId = _instance, taskId, resultSummary = summary }, ct, 6);

    public Task FailAsync(int taskId, string error, CancellationToken ct)
        => UpdateAsync("tasks/fail", new { agentCode = _hub.AgentCode, instanceId = _instance, taskId, errorMessage = error, canRetry = false }, ct, 6);

    public async Task<int> AskAsync(int taskId, string question, IReadOnlyList<string> options, CancellationToken ct)
    {
        JsonElement answer;
        try
        {
            answer = await CallAsync(HttpMethod.Post, Vw + "messages/ask", new { agentCode = _hub.AgentCode, instanceId = _instance, taskId, question, options, requiresResponse = true }, ct);
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            throw new TaskEndedException("over");
        }
        return Field(answer, "messageId").GetInt32();
    }

    public async Task<IReadOnlyList<Answer>> AnswersAsync(int taskId, CancellationToken ct)
        => Field(await CallAsync(HttpMethod.Get, Vw + $"tasks/{taskId}/answers", null, ct), "answers").Deserialize<List<Answer>>(Json.Options)!;

    public async Task AttachAsync(int taskId, string name, string text, CancellationToken ct)
        => await CallAsync(HttpMethod.Post, Vw + "tasks/artifacts", new
        {
            agentCode = _hub.AgentCode, instanceId = _instance, taskId, replaceByName = true,
            artifact = new { name, artifactType = "Report", mimeType = "text/plain", contentText = text.Length > 400_000 ? text[..400_000] + "\n… (cut)" : text }
        }, ct);

    public async Task<IReadOnlyList<Ticket>> TicketsAsync(CancellationToken ct)
        => (await CallAsync(HttpMethod.Get, "api/support/handoff", null, ct)).Deserialize<TicketExport>(Json.Options)!.Tickets;

    public async Task<byte[]?> AttachmentAsync(int id, int maxBytes, CancellationToken ct)
    {
        using var response = await SendAsync(HttpMethod.Get, $"api/support/attachments/{id}", null, ct);
        if (response.StatusCode == HttpStatusCode.NotFound || response.Content.Headers.ContentLength > maxBytes)
            return null;
        response.EnsureSuccessStatusCode();
        var content = await response.Content.ReadAsByteArrayAsync(ct);
        return content.Length <= maxBytes ? content : null;
    }

    public async Task<IReadOnlyList<string>> RespondAsync(IReadOnlyList<TicketAction> actions, CancellationToken ct)
    {
        var body = new { schema = "hbh-support-response/v1", agent = _hub.AgentCode, actions };
        var check = (await CallAsync(HttpMethod.Post, "api/support/responses?dryRun=true", body, ct)).Deserialize<TicketReport>(Json.Options)!;
        if (Held(check) is { Count: > 0 } held)
            return held;
        // Sent once: a repeated reply would reach the reporter twice.
        return Held((await CallAsync(HttpMethod.Post, "api/support/responses?dryRun=false", body, ct, 1)).Deserialize<TicketReport>(Json.Options)!);

        static List<string> Held(TicketReport report) => report.FileError is { } error ? [error] : report.Results.Where(r => !r.Ok).Select(r => $"{r.Action}: {r.Result}").ToList();
    }

    public void Dispose() => _http.Dispose();
}
