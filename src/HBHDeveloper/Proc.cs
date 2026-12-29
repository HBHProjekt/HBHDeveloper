using System.Diagnostics;
using System.Text;

namespace HBHDeveloper;

public sealed record ProcResult(int ExitCode, string Output, string Error)
{
    public bool Ok => ExitCode == 0;
    public string All => (Output + Environment.NewLine + Error).Trim();
}

public static class Proc
{
    /// <summary>
    /// What a child process gets from our environment. Everything else — tokens above all — stays here,
    /// because the children read ticket text or run code that was written for one.
    /// </summary>
    private static readonly string[] Kept =
    [
        "PATH", "PATHEXT", "SystemRoot", "SystemDrive", "windir", "ComSpec", "TEMP", "TMP", "USERPROFILE", "USERNAME", "USERDOMAIN",
        "HOMEDRIVE", "HOMEPATH", "APPDATA", "LOCALAPPDATA", "ProgramData", "ProgramFiles", "ProgramFiles(x86)", "ProgramW6432",
        "CommonProgramFiles", "CommonProgramFiles(x86)", "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "OS", "COMPUTERNAME"
    ];

    public static async Task<ProcResult> RunAsync(string file, IEnumerable<string> args, string folder, CancellationToken ct,
        IReadOnlyDictionary<string, string>? env = null, string? input = null, TimeSpan? timeout = null, Action<string>? onLine = null)
    {
        var info = new ProcessStartInfo
        {
            FileName = file,
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            StandardInputEncoding = new UTF8Encoding(false)
        };
        foreach (var arg in args)
            info.ArgumentList.Add(arg);
        info.Environment.Clear();
        foreach (var name in Kept)
            if (Environment.GetEnvironmentVariable(name) is { Length: > 0 } value)
                info.Environment[name] = value;
        foreach (var (name, value) in env ?? new Dictionary<string, string>())
            info.Environment[name] = value;

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, e) => { if (e.Data is null) return; lock (output) output.AppendLine(e.Data); onLine?.Invoke(e.Data); };
        process.ErrorDataReceived += (_, e) => { if (e.Data is not null) lock (error) error.AppendLine(e.Data); };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        if (timeout is { } t)
            limit.CancelAfter(t);
        try
        {
            if (input is not null)
                await process.StandardInput.WriteAsync(input.AsMemory(), limit.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(limit.Token);
        }
        catch (IOException) when (!limit.IsCancellationRequested)
        {
            // It ended without reading its input; its exit code says why.
            await process.WaitForExitAsync(limit.Token);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            ct.ThrowIfCancellationRequested();
            throw new TimeoutException($"{Path.GetFileName(file)} did not finish within {timeout!.Value.TotalMinutes:0} minutes.");
        }
        lock (output) lock (error)
            return new ProcResult(process.ExitCode, output.ToString(), error.ToString());
    }

    /// <summary>A program by name, also where this PC keeps it off the PATH.</summary>
    public static string Find(string name)
    {
        var known = name switch
        {
            "dotnet" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "dotnet", "dotnet.exe"),
            "git" => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "cmd", "git.exe"),
            _ => name
        };
        return File.Exists(known) ? known : name;
    }

    public static string Tail(string text, int max) => text.Length <= max ? text : "…" + text[^max..];
}
