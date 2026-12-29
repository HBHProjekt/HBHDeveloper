using System.Text.RegularExpressions;

namespace HBHDeveloper;

/// <summary>
/// The fixed half of the decision "push or ask": looks only at the change, never at what the AI says
/// about it. Any reason it returns means a person decides. The AI reviewer can add reasons, not remove these.
/// </summary>
public static partial class Guard
{
    public static IReadOnlyList<string> Reasons(RepoChange change, RepoConfig repo, LimitsConfig limits)
    {
        var reasons = new List<string>();
        var perFile = Lines(change.Diff);

        foreach (var file in change.Files)
        {
            var lines = perFile.GetValueOrDefault(file.Path) ?? new FileLines();
            if (file.Status == "D")
                reasons.Add($"removes the file {file.Path}");
            if (lines.Binary)
                reasons.Add($"changes a binary file: {file.Path}");
            foreach (var rule in repo.Protected)
            {
                var hit = Matches(rule.Path, file.Path) || file.OldPath is not null && Matches(rule.Path, file.OldPath);
                if (hit && (!rule.OnlyRemovals || lines.Removed.Count > 0 || file.Status is "D" or "R"))
                    reasons.Add($"{rule.Why}: {file.Path}");
            }

            if (Net(lines, Endpoint()) > 0)
                reasons.Add($"removes or replaces an address other systems or pages call: {file.Path}");
            if (Net(lines, Access()) > 0)
                reasons.Add($"removes an access check: {file.Path}");
            if (Count(lines.Added, Anonymous()) > Count(lines.Removed, Anonymous()))
                reasons.Add($"opens something to people who are not signed in: {file.Path}");
            if (IsTest(file.Path) && (Net(lines, Test()) > 0 || lines.Added.Any(l => Skipped().IsMatch(l))))
                reasons.Add($"removes or weakens tests: {file.Path}");
            if (lines.Added.Any(l => Secret().IsMatch(l)))
                reasons.Add($"looks like it contains a password or key: {file.Path}");
        }

        var changed = perFile.Values.Sum(l => l.Added.Count + l.Removed.Count);
        if (change.Files.Count > limits.AutoMaxFiles || changed > limits.AutoMaxLines)
            reasons.Add($"is large: {change.Files.Count} files, {changed} lines");
        return reasons.Distinct().ToList();
    }

    /// <summary>"dir/**" everything below, "*" within one folder, "**/x" at any depth.</summary>
    internal static bool Matches(string pattern, string path)
    {
        var regex = Regex.Escape(pattern).Replace(@"\*\*/", "(?:.*/)?").Replace(@"\*\*", ".*").Replace(@"\*", "[^/]*");
        return Regex.IsMatch(path, $"^{regex}$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private sealed class FileLines
    {
        public List<string> Added { get; } = [];
        public List<string> Removed { get; } = [];
        public bool Binary { get; set; }
    }

    private static Dictionary<string, FileLines> Lines(string diff)
    {
        var result = new Dictionary<string, FileLines>();
        FileLines? current = null;
        var inHunk = false;
        foreach (var line in diff.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (line.StartsWith("diff --git ", StringComparison.Ordinal))
            {
                var at = line.LastIndexOf(" b/", StringComparison.Ordinal);
                result[line[(at + 3)..].TrimEnd('"')] = current = new FileLines();
                inHunk = false;
            }
            else if (current is null)
                continue;
            else if (line.StartsWith("@@", StringComparison.Ordinal))
                inHunk = true;
            else if (!inHunk)
                current.Binary |= line.StartsWith("Binary files ", StringComparison.Ordinal);
            else if (line.StartsWith('+'))
                current.Added.Add(line[1..]);
            else if (line.StartsWith('-'))
                current.Removed.Add(line[1..]);
        }
        return result;
    }

    /// <summary>Lines taken away that did not come back unchanged.</summary>
    private static int Net(FileLines lines, Regex what)
    {
        var added = lines.Added.Where(l => what.IsMatch(l)).Select(l => l.Trim()).ToList();
        return lines.Removed.Where(l => what.IsMatch(l)).Count(l => !added.Remove(l.Trim()));
    }

    private static int Count(List<string> lines, Regex what) => lines.Count(l => what.IsMatch(l));
    private static bool IsTest(string path) => path.Contains("Tests/", StringComparison.OrdinalIgnoreCase) || path.StartsWith("tests/", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"\[\s*(Http(Get|Post|Put|Patch|Delete)|Route|Area)\b|\bMap(Get|Post|Put|Patch|Delete)\(")] private static partial Regex Endpoint();
    [GeneratedRegex(@"\[\s*(Authorize|ValidateAntiForgeryToken)\b|\bHasScope\(|\bRequireApiScope\(|\bHasClaim\(|\bRequireAuthorization\(|\bPermissions\.")] private static partial Regex Access();
    [GeneratedRegex(@"\bAllowAnonymous\b|\bIgnoreAntiforgeryToken\b")] private static partial Regex Anonymous();
    [GeneratedRegex(@"\[\s*(Fact|Theory|InlineData)\b|\bAssert\.")] private static partial Regex Test();
    [GeneratedRegex(@"\bSkip\s*=")] private static partial Regex Skipped();
    [GeneratedRegex(@"-----BEGIN [A-Z ]*PRIVATE KEY|\bgh[pousr]_[A-Za-z0-9]{20,}|\bsk-[A-Za-z0-9_-]{20,}|\bhbh_[a-z]+_[A-Za-z0-9]{16,}|(password|secret|api_?key)""?\s*[:=]\s*""[^""{<%$ ]{12,}""", RegexOptions.IgnoreCase)] private static partial Regex Secret();
}
