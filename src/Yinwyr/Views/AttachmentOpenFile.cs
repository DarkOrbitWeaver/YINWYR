using System.Text;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal static class AttachmentOpenFile
{
    private const string Prefix = "yinwyr-open-";
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(10);
    private static readonly UTF8Encoding Utf8 = new(false, true);

    internal static string? MimeType(AttachmentInfo info)
    {
        string extension = Path.GetExtension(info.Name);
        if (info.Kind == AttachmentKind.File && extension.Equals(".pdf", StringComparison.OrdinalIgnoreCase))
            return "application/pdf";
        if ((info.Kind is AttachmentKind.Text or AttachmentKind.File) && extension.Equals(".txt", StringComparison.OrdinalIgnoreCase))
            return "text/plain";
        return null;
    }

    internal static bool MatchesFormat(string mimeType, ReadOnlySpan<byte> bytes)
    {
        if (mimeType == "application/pdf")
        {
            if (bytes.Length < 9 || bytes[8] is not ((byte)'\r' or (byte)'\n')) return false;
            if (!bytes.StartsWith("%PDF-2.0"u8) &&
                !(bytes.StartsWith("%PDF-1."u8) && bytes[7] is >= (byte)'0' and <= (byte)'7')) return false;
            ReadOnlySpan<byte> tail = bytes[^Math.Min(bytes.Length, 1024)..];
            int end = tail.LastIndexOf("%%EOF"u8);
            if (end < 0) return false;
            foreach (byte b in tail[(end + 5)..])
                if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')) return false;
            return true;
        }
        if (mimeType != "text/plain" || bytes.Contains((byte)0)) return false;
        try { return Utf8.GetCharCount(bytes) > 0; }
        catch (DecoderFallbackException) { return false; }
    }

    internal static async Task<string> StageAsync(string folder, string mimeType, byte[] bytes, CancellationToken ct,
        Action<string>? revoke = null)
    {
        if (bytes.Length > AttachmentDraft.MaxFileBytes || !MatchesFormat(mimeType, bytes))
            throw new InvalidDataException("File contents do not match the open format.");
        ct.ThrowIfCancellationRequested();
        Directory.CreateDirectory(folder);
        if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("The attachment cache is a link.");
        CleanupExpired(folder, revoke);
        if (Directory.EnumerateFiles(folder, Prefix + "*").Take(8).Count() == 8)
            throw new IOException("Too many open attachments.");

        string extension = mimeType == "application/pdf" ? ".pdf" : ".txt";
        string path = Path.Combine(folder, Prefix + Guid.NewGuid().ToString("N") + extension);
        try
        {
            await using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 65536, FileOptions.Asynchronous))
                await stream.WriteAsync(bytes, ct).ConfigureAwait(false);
            if (OperatingSystem.IsWindows())
                await File.WriteAllTextAsync(path + ":Zone.Identifier", "[ZoneTransfer]\r\nZoneId=3\r\n", ct).ConfigureAwait(false);
            return path;
        }
        catch
        {
            Remove(path);
            throw;
        }
    }

    internal static async Task ExpireAsync(string path, Action<string>? revoke = null)
    {
        await Task.Delay(Lifetime).ConfigureAwait(false);
        Remove(path, revoke);
    }

    internal static void CleanupExpired(string folder, Action<string>? revoke = null)
    {
        try
        {
            if (!Directory.Exists(folder) || (File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) return;
            DateTime cutoff = DateTime.UtcNow - Lifetime;
            foreach (string path in Directory.EnumerateFiles(folder, Prefix + "*"))
                if (File.GetCreationTimeUtc(path) < cutoff) Remove(path, revoke);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't clean up the attachment open cache.");
        }
    }

    internal static void Remove(string path, Action<string>? revoke = null)
    {
        try { revoke?.Invoke(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't revoke temporary attachment access.");
        }
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't remove a temporary open attachment.");
        }
    }
}
