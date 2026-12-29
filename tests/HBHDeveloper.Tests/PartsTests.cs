using System.Net;
using System.Text;
using System.Text.Json;

namespace HBHDeveloper.Tests;

public sealed class PartsTests
{
    private static readonly RepoConfig App = Shipped().Repos[0];
    private static readonly RepoConfig Vw = Shipped().Repos[1];

    private static DeveloperConfig Shipped() => JsonSerializer.Deserialize<DeveloperConfig>(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "developer.json")), Json.Options)!;

    private static IReadOnlyList<string> Judge(RepoConfig repo, string path, string hunk, string status = "M")
        => Guard.Reasons(new RepoChange(new Checkout(), [new FileChange(status, path, null)], $"diff --git a/{path} b/{path}\n--- a/{path}\n+++ b/{path}\n@@ -1 +1 @@\n{hunk}"), repo, new LimitsConfig());

    [Theory]
    [InlineData("Services/Attendance/Export.cs", "-  var x = 1;\n+  var x = 2;")]
    [InlineData("Resources/Areas/Hr/Index.cs.resx", "+<value>Text</value>")]
    [InlineData("Controllers/A.cs", "+    [HttpGet(\"new\")]\n+    [Authorize(Policy = \"Perm:x\")]")]
    [InlineData("Controllers/A.cs", "-    [HttpGet(\"same\")]\n+        [HttpGet(\"same\")]")]
    [InlineData("Models/Api/Dto.cs", "+    public int? New { get; set; }")]
    [InlineData("HBHApp.Tests/A.cs", "+    [Fact]\n+    Assert.True(x);")]
    public void OrdinaryRepairs_NeedNobody(string path, string hunk) => Assert.Empty(Judge(App, path, hunk));

    [Theory]
    [InlineData("Migrations/2027_x.cs", "+x")]
    [InlineData("Data/AppDbContext.cs", "+x")]
    [InlineData("HBHApp.Tests/HBHApp.Tests.csproj", "+x")]
    [InlineData("HBHApp.csproj", "+x")]
    [InlineData(".github/workflows/ci.yml", "+x")]
    [InlineData("Services/VirtualWorkforceScopes.cs", "+x")]
    [InlineData("Services/Support/IssueHandoffService.cs", "+x")]
    [InlineData("Models/Api/Dto.cs", "-    public int Old { get; set; }")]
    [InlineData("Controllers/A.cs", "-    [HttpGet(\"old\")]\n+    [HttpGet(\"new\")]")]
    [InlineData("Controllers/A.cs", "-    [Authorize(Policy = \"Perm:x\")]")]
    [InlineData("Controllers/A.cs", "+    [AllowAnonymous]")]
    [InlineData("HBHApp.Tests/A.cs", "-    Assert.Equal(1, x);\n+    Assert.Equal(2, x);")]
    [InlineData("HBHApp.Tests/A.cs", "+    [Fact(Skip = \"later\")]")]
    [InlineData("Services/A.cs", "+  var password = \"correct-horse-battery\";")]
    public void WhatIsProtected_NeedsAPerson(string path, string hunk) => Assert.NotEmpty(Judge(App, path, hunk));

    [Fact]
    public void AgentsInstructions_NeedAPerson() => Assert.Contains("steers an agent", Assert.Single(Judge(Vw, "employees/head_pmo.yaml", "+x")));

    [Fact]
    public void LargeChanges_NeedAPerson() => Assert.Contains("is large", Assert.Single(Judge(App, "Services/A.cs", string.Join("\n", Enumerable.Repeat("+x", 900)))));

    [Fact]
    public void ClaudeCode_GetsFileToolsOnly()
    {
        var args = ClaudeCodeBackend.Arguments(new BackendRequest("p", "f", "{}", false, "s1"), new BackendConfig { Model = "m" });
        Assert.Equal("Read,Edit,Write,Glob,Grep", args[args.IndexOf("--tools") + 1]);
        Assert.Contains("--restricted", args);
        Assert.Equal("s1", args[args.IndexOf("--resume") + 1]);
        Assert.Equal("Read,Glob,Grep", ClaudeCodeBackend.Arguments(new BackendRequest("p", "f", "{}", true), new BackendConfig()) is var r ? r[r.IndexOf("--tools") + 1] : "");
    }

    [Fact]
    public void ClaudeCodesStream_IsRead()
    {
        Assert.Equal("Changing A.cs", ClaudeCodeBackend.Read("""{"type":"assistant","session_id":"s","message":{"content":[{"type":"tool_use","name":"Edit","input":{"file_path":"C:\\x\\A.cs"}}]}}""").Step);
        Assert.Equal("""{"a":1}""", ClaudeCodeBackend.Read("""{"type":"result","is_error":false,"session_id":"s","result":"","structured_output":{"a":1}}""").Turn!.Json);
        Assert.Equal("limit reached", ClaudeCodeBackend.Read("""{"type":"result","is_error":true,"session_id":"s","result":"limit reached"}""").Turn!.Error);
        Assert.Equal((null, null, null), ClaudeCodeBackend.Read("not json"));
    }

    [Fact]
    public void ThisPcsValues_WinOverTheShippedOnes()
    {
        var merged = JsonSerializer.Deserialize<DeveloperConfig>(DeveloperConfig.Merge("""{"hub":{"baseUrl":"a","pollSeconds":5}, /* c */ "workRoot":"x"}""", """{"hub":{"baseUrl":"b"}}"""), Json.Options)!;
        Assert.Equal(("b", 5, "x"), (merged.Hub.BaseUrl, merged.Hub.PollSeconds, merged.WorkRoot));
    }

    [Fact]
    public async Task Children_DoNotSeeOurSecrets()
    {
        Environment.SetEnvironmentVariable("HBHDEV_TEST_TOKEN", "topsecret");
        var result = await Proc.RunAsync("cmd.exe", ["/c", "set"], Path.GetTempPath(), CancellationToken.None);
        Assert.Contains("PATH=", result.Output, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("topsecret", result.Output);
    }

    [Fact]
    public void OnlyChangedFiles_AreFormatted()
    {
        var format = App.Verify[0];
        Assert.Null(Verifier.Fill(format, "r", []));
        Assert.Equal(["--include", "a.cs", "b.cs"], Verifier.Fill(format, "r", ["a.cs", "b.cs"])![^3..]);
        Assert.Equal("r", Verifier.Fill(App.Verify[^1], "r", [])![^1]);
    }

    [Fact]
    public void TestResults_AreRead()
    {
        var folder = Directory.CreateTempSubdirectory("trx").FullName;
        File.WriteAllText(Path.Combine(folder, "a.trx"), """<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010"><Results><UnitTestResult testName="A" outcome="Passed"/><UnitTestResult testName="B" outcome="Failed"><Output><ErrorInfo><Message>boom</Message></ErrorInfo></Output></UnitTestResult></Results></TestRun>""");
        var (total, failed) = Verifier.ReadResults(folder);
        Directory.Delete(folder, true);
        Assert.Equal((2, "boom"), (total, failed["B"]));
    }

    private sealed class Handler(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var (code, text) = answer(request, request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
            return new HttpResponseMessage(code) { Content = new StringContent(text, Encoding.UTF8, "application/json") };
        }
    }

    private static HubClient Hub(Func<HttpRequestMessage, string, (HttpStatusCode, string)> answer)
        => new(new DeveloperConfig { Hub = new HubConfig { BaseUrl = "https://hub.test" } }, "k", new Log(Path.Combine(Path.GetTempPath(), "hbhdev-log")), new Handler(answer));

    [Fact]
    public async Task TheHub_IsSpokenToAsItExpects()
    {
        var sent = new List<string>();
        using var hub = Hub((r, body) =>
        {
            sent.Add($"{r.RequestUri!.PathAndQuery} {r.Headers.GetValues("X-Api-Key").Single()} {body}");
            return (HttpStatusCode.OK, r.RequestUri.AbsolutePath.EndsWith("progress") ? """{"status":"superseded","taskStatus":"Cancelled"}"""
                : r.RequestUri.AbsolutePath.EndsWith("responses") ? """{"dryRun":true,"results":[{"index":0,"ticketId":1,"action":"resolve","result":"changedSinceExport","ok":false}]}"""
                : """{"schema":"x","tickets":[{"id":1,"revision":"r","attention":"new","type":"bug","priority":"high","queue":"development","conversation":[{"id":4,"role":"reporter","internal":false,"at":"2027-01-01T00:00:00Z","text":"t"}]}]}""");
        });
        Assert.Equal("1:4", Assert.Single(await hub.TicketsAsync(default)).Key);
        await Assert.ThrowsAsync<TaskEndedException>(() => hub.ProgressAsync(5, 10, "x", default));
        // Held back in the dry run, so the real one is never sent.
        Assert.Equal(["resolve: changedSinceExport"], await hub.RespondAsync([new TicketAction { TicketId = 1, Action = "resolve" }], default));
        Assert.Equal(3, sent.Count);
        Assert.Contains("dryRun=true k", sent[2]);
        Assert.Contains("\"ticketId\": 1", sent[2]);
    }

    [Fact]
    public async Task Attachments_AreFetched_UnlessGoneOrTooLarge()
    {
        using var hub = Hub((r, _) => r.RequestUri!.AbsolutePath == "/api/support/attachments/5" ? (HttpStatusCode.OK, "abc") : (HttpStatusCode.NotFound, ""));
        Assert.Equal("abc"u8.ToArray(), await hub.AttachmentAsync(5, 10, default));
        Assert.Null(await hub.AttachmentAsync(5, 2, default));
        Assert.Null(await hub.AttachmentAsync(6, 10, default));
        Assert.Null(Attachments.PathOf(new TicketAttachment { Id = 1, FileName = "tool.exe", ContentType = "application/octet-stream" }));
    }

    /// <summary>As HBHApp writes them: its response classes keep their capital letters, its unnamed answers do not.</summary>
    [Fact]
    public async Task Answers_AreReadInTheCasingHbhAppUses()
    {
        using var hub = Hub((r, _) => (HttpStatusCode.OK, r.RequestUri!.AbsolutePath.Split("virtualworkforce/")[1] switch
        {
            "ping" => """{"Status":"ok","Service":"hbhapp","UtcNow":"2026-12-29T17:00:00Z","Scopes":["support.read"]}""",
            "agents/register" => """{"Success":true,"AgentId":1,"InstanceId":"i"}""",
            "runs/start" => """{"Success":true,"TaskId":7,"TaskNumber":"VT-7"}""",
            "tasks/claim" => """{"Success":true,"TaskId":7,"Title":"T","Input":{"ticketId":12}}""",
            "tasks/pending/hbh-developer" => """[{"TaskId":7,"TaskNumber":"VT-7","Title":"T","Priority":"Normal"}]""",
            _ => """{"answers":[{"messageId":3,"question":"q","response":"yes"}],"unanswered":[],"userMessages":[]}"""
        }));
        Assert.Equal("support.read", Assert.Single(await hub.PingAsync(default)));
        await hub.RegisterAsync(default);
        Assert.Equal(7, await hub.StartRunAsync("t", "d", default));
        Assert.Equal("12", (await hub.ClaimAsync(7, default))!.Input!["ticketId"].ToString());
        Assert.Equal(7, Assert.Single(await hub.PendingAsync(default)).TaskId);
        Assert.Equal(new Answer(3, "yes"), Assert.Single(await hub.AnswersAsync(7, default)));
    }

    [Fact]
    public async Task ABusyInstance_DoesNotKeepTheAgentFromNewWork()
    {
        using var hub = Hub((_, body) => body.Contains("instanceId") ? (HttpStatusCode.BadRequest, """{"error":"Instance is already working on task 3"}""") : (HttpStatusCode.OK, """{"success":true,"taskId":4,"title":"T","input":{"ticketId":12}}"""));
        var task = await hub.ClaimAsync(4, default);
        Assert.Equal("12", task!.Input!["ticketId"].ToString());
    }
}
