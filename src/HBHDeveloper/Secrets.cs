using System.Security.Cryptography;
using System.Text;

namespace HBHDeveloper;

/// <summary>The HBHApp API key, encrypted by Windows for this user on this PC (DPAPI).</summary>
public static class Secrets
{
    private static string PathOf(string root) => Path.Combine(root, "api-key.dat");

    public static void SaveKey(string root, string key)
    {
        Directory.CreateDirectory(root);
        File.WriteAllBytes(PathOf(root), ProtectedData.Protect(Encoding.UTF8.GetBytes(key.Trim()), null, DataProtectionScope.CurrentUser));
    }

    public static string? LoadKey(string root)
        => File.Exists(PathOf(root)) ? Encoding.UTF8.GetString(ProtectedData.Unprotect(File.ReadAllBytes(PathOf(root)), null, DataProtectionScope.CurrentUser)) : null;
}

public sealed class Log(string root)
{
    private readonly Lock _gate = new();

    public void Info(string text) => Write("INFO ", text);
    public void Warn(string text) => Write("WARN ", text);
    public void Error(string text, Exception? ex = null) => Write("ERROR", ex is null ? text : $"{text}: {ex}");

    private void Write(string level, string text)
    {
        var line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {level} {text}";
        lock (_gate)
        {
            Console.WriteLine(line);
            try
            {
                var folder = Path.Combine(root, "logs");
                Directory.CreateDirectory(folder);
                File.AppendAllText(Path.Combine(folder, $"{DateTime.Now:yyyy-MM-dd}.log"), line + Environment.NewLine);
            }
            catch (IOException) { /* logging never stops the work */ }
        }
    }
}
