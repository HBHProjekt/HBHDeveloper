namespace HBHDeveloper;

/// <summary>Puts a ticket's attachments where the AI can look at them: beside the repositories, never inside one.</summary>
public static class Attachments
{
    public const string Folder = "attachments";
    internal const int MaxFiles = 20;
    internal const int MaxBytes = 15 * 1024 * 1024;

    /// <summary>What a file reader can show; other kinds are only named.</summary>
    private static readonly string[] Readable = [".png", ".jpg", ".jpeg", ".gif", ".webp", ".pdf", ".txt", ".log", ".csv", ".json", ".xml", ".md"];

    /// <summary>The path within the job's folder; null for a kind that cannot be shown.</summary>
    internal static string? PathOf(TicketAttachment attachment)
    {
        // The name comes from whoever uploaded it: only its harmless characters and its known ending are used.
        var ending = Path.GetExtension(attachment.FileName).ToLowerInvariant();
        if (!Readable.Contains(ending))
            ending = attachment.ContentType.ToLowerInvariant() switch { "image/png" => ".png", "image/jpeg" => ".jpg", "image/webp" => ".webp", "image/gif" => ".gif", "application/pdf" => ".pdf", _ => "" };
        if (ending.Length == 0 || attachment.Id <= 0)
            return null;
        var name = new string(Path.GetFileNameWithoutExtension(attachment.FileName).Where(c => char.IsLetterOrDigit(c) || c is '-' or '_').Take(40).ToArray());
        return $"{Folder}/{attachment.Id}-{name}{ending}";
    }

    /// <summary>Fetches what is not there yet and notes on each attachment where it lies.</summary>
    public static async Task FetchAsync(IHub hub, Ticket ticket, string jobFolder, CancellationToken ct)
    {
        foreach (var attachment in ticket.Attachments.Take(MaxFiles))
        {
            if (PathOf(attachment) is not { } path)
                continue;
            var file = Path.Combine(jobFolder, path);
            if (!File.Exists(file))
            {
                if (await hub.AttachmentAsync(attachment.Id, MaxBytes, ct) is not { } content)
                    continue;
                Directory.CreateDirectory(Path.GetDirectoryName(file)!);
                await File.WriteAllBytesAsync(file, content, ct);
            }
            attachment.LocalPath = path;
        }
    }
}
