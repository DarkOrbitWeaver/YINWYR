namespace Yinwyr.Core.Messaging;

// Exported attachments are written outside the encrypted vault, so names from
// the wire are treated as untrusted input and reduced to one safe file name.
public static class AttachmentExportFile
{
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
        var builder = new System.Text.StringBuilder(file.Length);
        foreach (char c in file)
            builder.Append(char.IsControl(c) || Array.IndexOf(InvalidChars, c) >= 0 ? '_' : c);
        string cleaned = builder.ToString().Trim().TrimEnd('.');
        if (cleaned.Length == 0) cleaned = "file";
        if (cleaned.Length > 150)
        {
            string extension = Path.GetExtension(cleaned);
            if (extension.Length > 20) extension = "";
            cleaned = cleaned[..(150 - extension.Length)].TrimEnd('.', ' ') + extension;
        }
        string stem = Path.GetFileNameWithoutExtension(cleaned);
        if (Array.Exists(ReservedNames, reserved => string.Equals(reserved, stem, StringComparison.OrdinalIgnoreCase)))
            cleaned = "_" + cleaned;
        return cleaned;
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

    public static async Task<string> WriteAsync(string directory, string? name, byte[] bytes, CancellationToken ct)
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
            string path = UniquePath(directory, name);
            File.Move(staging, path, overwrite: false);
            return Path.GetFileName(path);
        }
        finally
        {
            File.Delete(staging);
        }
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
