using System.Text.Json;

namespace HBHDeveloper;

/// <param name="ReadOnly">The reviewer may look, not touch.</param>
/// <param name="Resume">What an earlier turn returned, to go on with the same conversation.</param>
public sealed record BackendRequest(string Prompt, string Folder, string Schema, bool ReadOnly, string? Resume = null);

/// <param name="Json">The answer in the requested schema; null when the turn failed.</param>
public sealed record BackendTurn(string? Json, string? Resume, string? Error);

/// <summary>
/// The AI that writes and reviews code. To change provider: implement this, add it to <see cref="Create"/>
/// and name it in developer.json. A backend only reads and edits files in the folder it is given; building,
/// testing, git and HBHApp stay with the service, whatever the provider.
/// </summary>
public interface ICodingBackend
{
    Task<BackendTurn> RunAsync(BackendRequest request, Action<string> doing, CancellationToken ct);

    /// <summary>Null when ready to work, else what is missing.</summary>
    Task<string?> ProblemAsync(CancellationToken ct);

    static ICodingBackend Create(DeveloperConfig config) => config.Backend.Name switch
    {
        "claude-code" => new ClaudeCodeBackend(config.Backend, config.Root),
        var other => throw new InvalidOperationException($"Unknown backend '{other}' in developer.json.")
    };
}

/// <summary>Claude Code without a window, with file tools only: no shell, no web, nothing outside the folder.</summary>
public sealed class ClaudeCodeBackend(BackendConfig config, string root) : ICodingBackend
{
    internal static List<string> Arguments(BackendRequest request, BackendConfig config)
    {
        var args = new List<string>
        {
            "-p", "--output-format", "stream-json", "--verbose", "--json-schema", request.Schema,
            "--restricted", "--strict-mcp-config", "--no-chrome", "--permission-prompts", "none",
            "--tools", request.ReadOnly ? "Read,Glob,Grep" : "Read,Edit,Write,Glob,Grep",
            "--permission-mode", request.ReadOnly ? "dontAsk" : "acceptEdits"
        };
        if (request.ReadOnly)
            args.AddRange(["--allowed-tools", "Read,Glob,Grep"]);
        if (config.Model.Length > 0)
            args.AddRange(["--model", config.Model]);
        if (request.Resume is not null)
            args.AddRange(["--resume", request.Resume]);
        return args;
    }

    public async Task<BackendTurn> RunAsync(BackendRequest request, Action<string> doing, CancellationToken ct)
    {
        BackendTurn? answer = null;
        string? session = request.Resume;
        ProcResult result;
        try
        {
            result = await Proc.RunAsync(Executable(), Arguments(request, config), request.Folder, ct, input: request.Prompt,
                timeout: TimeSpan.FromMinutes(config.TurnTimeoutMinutes), onLine: line =>
                {
                    var (turn, id, step) = Read(line);
                    session = id ?? session;
                    answer = turn ?? answer;
                    if (step is not null)
                        doing(step);
                });
        }
        catch (TimeoutException ex)
        {
            return new BackendTurn(null, session, ex.Message);
        }
        return answer is null
            ? new BackendTurn(null, session, $"Claude Code ended without an answer (exit {result.ExitCode}): {Proc.Tail(result.Error, 600)}")
            : answer with { Resume = session };
    }

    /// <summary>One line of the stream: the final answer, the session, or what it is doing now.</summary>
    internal static (BackendTurn? Turn, string? Session, string? Step) Read(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var session = root.TryGetProperty("session_id", out var s) ? s.GetString() : null;
            switch (root.TryGetProperty("type", out var type) ? type.GetString() : null)
            {
                case "result":
                    var text = root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.String ? r.GetString() : null;
                    if (root.TryGetProperty("is_error", out var bad) && bad.ValueKind == JsonValueKind.True)
                        return (new BackendTurn(null, session, text ?? "Claude Code reported an error."), session, null);
                    if (root.TryGetProperty("structured_output", out var structured) && structured.ValueKind == JsonValueKind.Object)
                        return (new BackendTurn(structured.GetRawText(), session, null), session, null);
                    return (new BackendTurn(null, session, $"Claude Code gave no structured answer: {Proc.Tail(text ?? "", 400)}"), session, null);
                case "assistant" when root.TryGetProperty("message", out var message) && message.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.Array:
                    foreach (var block in content.EnumerateArray())
                        if (block.TryGetProperty("type", out var kind) && kind.GetString() == "tool_use")
                            return (null, session, Step(block));
                    break;
            }
            return (null, session, null);
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static string? Step(JsonElement tool)
    {
        var name = tool.GetProperty("name").GetString();
        var file = tool.TryGetProperty("input", out var input) && input.ValueKind == JsonValueKind.Object && input.TryGetProperty("file_path", out var path) ? Path.GetFileName(path.GetString()) : null;
        return name switch
        {
            "Read" => $"Reading {file}",
            "Edit" or "Write" => $"Changing {file}",
            "Glob" or "Grep" => "Searching the code",
            _ => null
        };
    }

    /// <summary>The configured program, an installed Claude Code, or the newest one the desktop app brought along.</summary>
    private string Executable()
    {
        if (config.Executable.Length > 0)
            return Environment.ExpandEnvironmentVariables(config.Executable);
        var installed = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "bin", "claude.exe");
        if (File.Exists(installed))
            return installed;
        var bundled = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Claude-Data");
        return Directory.Exists(bundled)
            ? Directory.EnumerateFiles(bundled, "claude.exe", SearchOption.AllDirectories).OrderByDescending(File.GetLastWriteTimeUtc).FirstOrDefault() ?? "claude"
            : "claude";
    }

    public async Task<string?> ProblemAsync(CancellationToken ct)
    {
        try
        {
            var status = await Proc.RunAsync(Executable(), ["auth", "status"], root, ct, timeout: TimeSpan.FromMinutes(1));
            return status.Ok ? null : $"Claude Code is not signed in. Run: & \"{Executable()}\" auth login";
        }
        catch (System.ComponentModel.Win32Exception)
        {
            return "Claude Code was not found; set backend.executable in developer.local.json.";
        }
    }
}
