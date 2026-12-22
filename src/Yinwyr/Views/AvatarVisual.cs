using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Media;

namespace Yinwyr.Views;

// Stable initial-avatar colours keyed by account identity, not the display name.
internal static class AvatarVisual
{
    // Fixed, high-contrast pairs keyed only by account identity. Keeping the same
    // colours in both themes avoids stale avatars after a live theme switch.
    private static readonly (string Background, string Foreground)[] Colors =
    [
        ("#5B21B6", "#F7F7F5"),
        ("#1D4ED8", "#F7F7F5"),
        ("#0F766E", "#F7F7F5"),
        ("#8A4B08", "#F7F7F5"),
        ("#9F1239", "#F7F7F5"),
        ("#475569", "#F7F7F5"),
        ("#86198F", "#F7F7F5"),
        ("#166534", "#F7F7F5")
    ];

    private static readonly SolidColorBrush[] BackgroundBrushes = Colors.Select(pair => new SolidColorBrush(Color.Parse(pair.Background))).ToArray();
    private static readonly SolidColorBrush[] ForegroundBrushes = Colors.Select(pair => new SolidColorBrush(Color.Parse(pair.Foreground))).ToArray();

    internal static IBrush Background(string? identity) => BackgroundBrushes[ColorIndex(identity)];
    internal static IBrush Foreground(string? identity) => ForegroundBrushes[ColorIndex(identity)];

    internal static string Initials(string? displayName, string? handle)
    {
        string source = !string.IsNullOrWhiteSpace(displayName) ? displayName : handle ?? "";
        var parts = source.Split([' ', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return FirstTextElement(parts[0]) + FirstTextElement(parts[1]);
        return source.Length > 0 ? FirstTextElement(source) : "?";
    }

    // A char can be half of a surrogate pair, or a base letter without its
    // combining marks. Take the whole first text element instead.
    private static string FirstTextElement(string part) =>
        StringInfo.GetNextTextElement(part).ToUpperInvariant();

    private static int ColorIndex(string? identity)
    {
        string key = string.IsNullOrWhiteSpace(identity) ? "yinwyr" : identity.Trim().ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return hash[0] % Colors.Length;
    }
}
