using System.Text.Json;
using System.Text.Json.Serialization;

namespace HBHDeveloper;

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        WriteIndented = true,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };
}

public sealed class DeveloperConfig
{
    public HubConfig Hub { get; set; } = new();
    /// <summary>Clones, worktrees, state and logs. Empty = %USERPROFILE%\HBHDeveloper.</summary>
    public string WorkRoot { get; set; } = "";
    public BackendConfig Backend { get; set; } = new();
    public LimitsConfig Limits { get; set; } = new();
    public CommitConfig Commit { get; set; } = new();
    public List<RepoConfig> Repos { get; set; } = [];

    [JsonIgnore] public string Root => WorkRoot.Length > 0
        ? Path.GetFullPath(Environment.ExpandEnvironmentVariables(WorkRoot))
        : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "HBHDeveloper");

    /// <summary>developer.json beside the program, then developer.local.json in the work root for this PC's own values.</summary>
    public static DeveloperConfig Load(string folder)
    {
        var config = Read(Path.Combine(folder, "developer.json"));
        var local = Path.Combine(config.Root, "developer.local.json");
        if (!File.Exists(local))
            return config;
        var merged = Merge(File.ReadAllText(Path.Combine(folder, "developer.json")), File.ReadAllText(local));
        return JsonSerializer.Deserialize<DeveloperConfig>(merged, Json.Options)!;
    }

    private static DeveloperConfig Read(string path)
        => JsonSerializer.Deserialize<DeveloperConfig>(File.ReadAllText(path), Json.Options) ?? throw new InvalidOperationException($"{path} is empty.");

    /// <summary>Objects are merged, everything else (lists too) is replaced.</summary>
    internal static string Merge(string baseJson, string overJson)
    {
        var docOptions = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
        var target = System.Text.Json.Nodes.JsonNode.Parse(baseJson, documentOptions: docOptions)!.AsObject();
        Into(target, System.Text.Json.Nodes.JsonNode.Parse(overJson, documentOptions: docOptions)!.AsObject());
        return target.ToJsonString();

        static void Into(System.Text.Json.Nodes.JsonObject to, System.Text.Json.Nodes.JsonObject from)
        {
            foreach (var (key, value) in from)
            {
                if (value is System.Text.Json.Nodes.JsonObject child && to[key] is System.Text.Json.Nodes.JsonObject existing)
                    Into(existing, child);
                else
                    to[key] = value?.DeepClone();
            }
        }
    }
}

public sealed class HubConfig
{
    public string BaseUrl { get; set; } = "";
    public string AgentCode { get; set; } = "hbh-developer";
    public string Name { get; set; } = "HBH Developer";
    public string Department { get; set; } = "Support";
    public int PollSeconds { get; set; } = 30;
    /// <summary>False: only work a person gives in the office, no tickets picked up.</summary>
    public bool PickUpTickets { get; set; } = true;
}

public sealed class BackendConfig
{
    public string Name { get; set; } = "claude-code";
    /// <summary>Empty = the backend's own default.</summary>
    public string Model { get; set; } = "";
    /// <summary>Empty = found automatically.</summary>
    public string Executable { get; set; } = "";
    public int TurnTimeoutMinutes { get; set; } = 40;
}

public sealed class LimitsConfig
{
    public int JobsPerDay { get; set; } = 10;
    public int RepairRounds { get; set; } = 4;
    public int JobTimeoutMinutes { get; set; } = 110;
    /// <summary>Tries at one ticket when the run itself breaks (network, restart).</summary>
    public int AttemptsPerTicket { get; set; } = 2;
    public int AutoMaxFiles { get; set; } = 25;
    public int AutoMaxLines { get; set; } = 800;
}

public sealed class CommitConfig
{
    public string AuthorName { get; set; } = "HBH Developer";
    public string AuthorEmail { get; set; } = "hbh-developer@hbh.invalid";
}

public sealed class RepoConfig
{
    public string Name { get; set; } = "";
    public string Url { get; set; } = "";
    public string Branch { get; set; } = "main";
    public string About { get; set; } = "";
    /// <summary>Runs on the untouched code, the only command that is given the package token.</summary>
    public List<string> Restore { get; set; } = [];
    /// <summary>Run after a change, in order; the last one is the tests.</summary>
    public List<List<string>> Verify { get; set; } = [];
    /// <summary>Environment for restore: name → name of the user's environment variable, or "=literal".</summary>
    public Dictionary<string, string> RestoreEnvironment { get; set; } = [];
    public Dictionary<string, string> Environment { get; set; } = [];
    public List<ProtectedPath> Protected { get; set; } = [];
}

public sealed class ProtectedPath
{
    public string Path { get; set; } = "";
    public string Why { get; set; } = "";
    /// <summary>True: only lines taken away need a person; adding is fine.</summary>
    public bool OnlyRemovals { get; set; }
}
