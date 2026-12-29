using System.Globalization;
using System.Text;

namespace Yinwyr.Core.Messaging;

// Serializes the final publication decision against cancellation/lock. A commit
// that enters first wins; cancellation that enters first prevents publication.
public sealed class AttachmentExportGate
{
    private readonly object gate = new();
    private bool cancelled;

    public void Cancel()
    {
        lock (gate) cancelled = true;
    }

    public bool TryCommit(Func<bool> stillAllowed, Action commit)
    {
        ArgumentNullException.ThrowIfNull(stillAllowed);
        ArgumentNullException.ThrowIfNull(commit);
        lock (gate)
        {
            if (cancelled || !stillAllowed()) return false;
            commit();
            return true;
        }
    }
}

// Exported attachments are written outside the encrypted vault, so names from
// the wire are treated as untrusted input and reduced to one safe file name.
// A file picked for sending gets the same treatment: phones allow names that a
// PC, and so the recipient, would refuse.
public static class AttachmentExportFile
{
    private const int MaxNameLength = 150;
    // Android's limit is 255 bytes; this leaves room for " (1)".
    private const int MaxNameBytes = 240;
    private static readonly char[] InvalidChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*'];
    private static readonly string[] ReservedNames =
    [
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    ];

    public static string SafeFileName(string? name)
    {
        string file = Path.GetFileName(name ?? "");
        var builder = new StringBuilder(file.Length);
        foreach (Rune rune in file.EnumerateRunes())
        {
            // Invisible characters can make a name read backwards and hide its real extension.
            if (Rune.GetUnicodeCategory(rune) == UnicodeCategory.Format) continue;
            bool invalid = Rune.IsControl(rune) || rune.IsBmp && Array.IndexOf(InvalidChars, (char)rune.Value) >= 0;
            builder.Append(invalid ? "_" : rune.ToString());
        }
        string cleaned = builder.ToString().TrimStart().TrimEnd('.', ' ');
        if (cleaned.Length == 0) cleaned = "file";
        if (cleaned.Length > MaxNameLength || System.Text.Encoding.UTF8.GetByteCount(cleaned) > MaxNameBytes) cleaned = Shorten(cleaned);
        // Windows picks the device from the text before the first dot, so "NUL.tar.gz" is still NUL.
        int firstDot = cleaned.IndexOf('.');
        string device = (firstDot < 0 ? cleaned : cleaned[..firstDot]).TrimEnd(' ');
        if (IsReservedDeviceName(device))
        {
            cleaned = "_" + cleaned;
            if (cleaned.Length > MaxNameLength || System.Text.Encoding.UTF8.GetByteCount(cleaned) > MaxNameBytes)
                cleaned = Shorten(cleaned);
        }
        return cleaned;
    }

    private static bool IsReservedDeviceName(string name)
    {
        if (Array.Exists(ReservedNames, reserved => string.Equals(reserved, name, StringComparison.OrdinalIgnoreCase)) ||
            string.Equals(name, "CONIN$", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(name, "CONOUT$", StringComparison.OrdinalIgnoreCase))
            return true;
        // COM0, LPT0 and the superscript digits are reserved too.
        return name.Length == 4 && name[3] is ('0' or '\u00B9' or '\u00B2' or '\u00B3') &&
            (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase));
    }

    private static string Shorten(string name)
    {
        string extension = Path.GetExtension(name);
        if (extension.Length > 20) extension = "";
        int length = 0, bytes = System.Text.Encoding.UTF8.GetByteCount(extension);
        foreach (Rune rune in name.AsSpan(0, name.Length - extension.Length).EnumerateRunes())
        {
            bytes += rune.Utf8SequenceLength;
            if (length + rune.Utf16SequenceLength + extension.Length > MaxNameLength || bytes > MaxNameBytes) break;
            length += rune.Utf16SequenceLength;
        }
        return name[..length].TrimEnd('.', ' ') + extension;
    }

    public static string UniquePath(string directory, string? name)
    {
        string file = SafeFileName(name);
        string stem = Path.GetFileNameWithoutExtension(file);
        string extension = Path.GetExtension(file);
        for (int i = 0; i < 10_000; i++)
        {
            string candidate = Path.Combine(directory, i == 0 ? file : $"{stem} ({i}){extension}");
            if (!File.Exists(candidate) && !Directory.Exists(candidate)) return candidate;
        }
        throw new IOException("No free file name is available.");
    }

    public static string WindowsDownloadDirectory(string? userProfile, string? documents)
    {
        string root = !string.IsNullOrWhiteSpace(userProfile) ? userProfile :
            !string.IsNullOrWhiteSpace(documents) ? documents : "";
        if (root.Length == 0) throw new IOException("No downloads folder is available.");
        return Path.Combine(root, "Downloads", "YINWYR");
    }

    public static string FormatSavedSummary(IReadOnlyList<string> saved)
    {
        if (saved.Count == 0) return "";
        if (saved.Count == 1) return "Saved to " + saved[0];
        var folders = new List<(string Folder, int Count)>();
        foreach (string item in saved)
        {
            int separator = item.LastIndexOfAny(['/', '\\']);
            string folder = separator > 0 ? item[..separator] : ".";
            int existing = folders.FindIndex(entry => string.Equals(entry.Folder, folder, StringComparison.OrdinalIgnoreCase));
            if (existing < 0) folders.Add((folder, 1));
            else folders[existing] = (folder, folders[existing].Count + 1);
        }
        if (folders.Count == 1) return $"Saved {saved.Count} files to {folders[0].Folder}";
        return $"Saved {saved.Count} files: " +
            string.Join("; ", folders.Select(entry => $"{entry.Count} in {entry.Folder}"));
    }

    public static int CleanupStalePartials(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        int removed = 0;
        foreach (string path in Directory.EnumerateFiles(directory, ".yinwyr-*.partial", SearchOption.TopDirectoryOnly))
        {
            try
            {
                File.Delete(path);
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // An open partial belongs to an in-progress export.
            }
        }
        return removed;
    }

    public static async Task<string> WriteAsync(string directory, string? name, byte[] bytes, CancellationToken ct,
        Func<bool>? stillAuthorized = null, AttachmentExportGate? commitGate = null)
    {
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(directory);
        string staging = Path.Combine(directory, $".yinwyr-{Guid.NewGuid():N}.partial");
        var file = new FileStream(staging, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 81920, FileOptions.Asynchronous);
        try
        {
            await using (file.ConfigureAwait(false))
                await file.WriteAsync(bytes, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (stillAuthorized is not null && !stillAuthorized()) throw new OperationCanceledException();
            string? published = null;
            // Pick the final name inside the commit. Another export or program
            // can take the name between an early pick and the move, so retry
            // with the next numbered name instead of failing the export.
            void Publish()
            {
                for (int attempt = 0; attempt < 100; attempt++)
                {
                    string candidate = UniquePath(directory, name);
                    try
                    {
                        if (OperatingSystem.IsWindows())
                        {
                            // MoveFile without replace fails if the name is taken, in one step.
                            File.Move(staging, candidate, overwrite: false);
                        }
                        else
                        {
                            // Unix rename replaces silently and File.Move only checks first, so
                            // claim the name with CreateNew and replace the empty placeholder.
                            using (new FileStream(candidate, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { }
                            try { File.Move(staging, candidate, overwrite: true); }
                            catch
                            {
                                try { File.Delete(candidate); }
                                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                                throw;
                            }
                        }
                        published = candidate;
                        return;
                    }
                    catch (IOException) when (File.Exists(candidate) || Directory.Exists(candidate))
                    {
                        // The candidate was taken after UniquePath saw it free.
                    }
                }
                throw new IOException("No free file name is available.");
            }
            if (commitGate is null)
            {
                Publish();
                if (ct.IsCancellationRequested || (stillAuthorized is not null && !stillAuthorized()))
                {
                    try { File.Delete(published!); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        throw new IOException("Couldn't remove an export after cancellation.", ex);
                    }
                    throw new OperationCanceledException();
                }
            }
            else if (!commitGate.TryCommit(() => !ct.IsCancellationRequested &&
                         (stillAuthorized?.Invoke() ?? true), Publish))
            {
                throw new OperationCanceledException();
            }
            return Path.GetFileName(published!);
        }
        finally
        {
            File.Delete(staging);
        }
    }

    // Pending MediaStore inserts use a random per-install namespace so startup
    // reconciliation can remove only rows this app created, never unrelated files.
    public static string PendingMediaName(string namespaceToken, Guid operationId)
    {
        ValidateNamespaceToken(namespaceToken);
        return $".yinwyr-{namespaceToken}-{operationId:N}.partial";
    }

    public static string PendingMediaPattern(string namespaceToken)
    {
        ValidateNamespaceToken(namespaceToken);
        return $".yinwyr-{namespaceToken}-%.partial";
    }

    private static void ValidateNamespaceToken(string namespaceToken)
    {
        if (namespaceToken.Length != 32 || namespaceToken.Any(c => (c < '0' || c > '9') && (c < 'a' || c > 'f')))
            throw new ArgumentException("Invalid pending-export namespace.", nameof(namespaceToken));
    }

    // Android MediaStore folder for each kind. Keep in step with the collection AndroidMediaExport
    // writes to. Downloads use Android's own folder name, Download.
    public static string AndroidFolderName(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Image or AttachmentKind.Sticker => "Pictures",
        AttachmentKind.Video => "Movies",
        AttachmentKind.Audio or AttachmentKind.Voice => "Music",
        _ => "Download"
    };
}
