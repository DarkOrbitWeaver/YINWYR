using Android.Content;
using Android.OS;
using System.Security.Cryptography;
using System.Text;
using Yinwyr.Views;

namespace Yinwyr.Android;

// Marks copied secrets as sensitive where Android supports it and removes only
// the clipboard entry this instance placed if it is still the current one.
internal sealed class AndroidSensitiveClipboard : ISensitiveClipboard
{
    private const string OwnedLabel = "YINWYR sensitive copy";
    private readonly ClipboardManager clipboard;
    private byte[]? ownedDigest;

    public AndroidSensitiveClipboard(Context context)
    {
        clipboard = (ClipboardManager?)context.GetSystemService(Context.ClipboardService)
            ?? throw new InvalidOperationException("Clipboard is unavailable.");
    }

    public Task SetSensitiveTextAsync(string text)
    {
        try
        {
            var clip = ClipData.NewPlainText(OwnedLabel, text)
                ?? throw new InvalidOperationException("Clipboard is unavailable.");
            if (OperatingSystem.IsAndroidVersionAtLeast(33) && clip.Description is { } description)
            {
                var extras = new PersistableBundle();
                extras.PutBoolean(ClipDescription.ExtraIsSensitive, true);
                description.Extras = extras;
            }
            clipboard.PrimaryClip = clip;
            ownedDigest = Digest(text);
            return Task.CompletedTask;
        }
        catch (Java.Lang.Exception ex)
        {
            throw new InvalidOperationException("Clipboard is unavailable.", ex);
        }
    }

    public Task ClearIfCurrentAsync()
    {
        if (ownedDigest is null) return Task.CompletedTask;
        try
        {
            using var clip = clipboard.PrimaryClip;
            if (clip is null) return Task.CompletedTask;
            using var item = clip.GetItemAt(0);
            bool owned = clip.ItemCount == 1 && clip.Description?.Label == OwnedLabel &&
                item?.Text is { } current && CryptographicOperations.FixedTimeEquals(Digest(current), ownedDigest);
            if (!owned)
            {
                ownedDigest = null;
                return Task.CompletedTask;
            }
            clipboard.ClearPrimaryClip();
            ownedDigest = null;
        }
        catch (Java.Lang.Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning($"Sensitive clipboard cleanup skipped ({ex.GetType().Name}).");
        }
        return Task.CompletedTask;
    }

    private static byte[] Digest(string text) => SHA256.HashData(Encoding.UTF8.GetBytes(text));
}