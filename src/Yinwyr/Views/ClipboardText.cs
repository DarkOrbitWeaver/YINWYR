using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input.Platform;

namespace Yinwyr.Views;

internal static class ClipboardText
{
    internal const string Unavailable = "Couldn't copy. Another app may be using the clipboard; try again.";

    // Windows lets one app hold the clipboard at a time, so copying can fail for reasons that pass.
    internal static async Task<bool> TryCopyAsync(Visual owner, string text)
    {
        if (TopLevel.GetTopLevel(owner)?.Clipboard is not { } clipboard) return false;
        try
        {
            await clipboard.SetTextAsync(text);
            return true;
        }
        catch (Exception ex) when (IsFailure(ex))
        {
            System.Diagnostics.Trace.TraceWarning($"Copy failed ({ex.GetType().Name}).");
            return false;
        }
    }

    internal static bool IsFailure(Exception ex) =>
        ex is TimeoutException or ExternalException or InvalidOperationException or NotSupportedException;
}
