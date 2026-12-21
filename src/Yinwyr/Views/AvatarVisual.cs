using System.Security.Cryptography;
using System.Text;
using Avalonia.Media;

namespace Yinwyr.Views;

// Stable initial-avatar colours keyed by account identity, not the display name.
internal static class AvatarVisual
{
    private static readonly (string Background, string Foreground)[] DarkPalette =
    [
        ("#5B21B6", "#F7F7F5"),
        ("#1D4ED8", "#F7F7F5"),
        ("#0F766E", "#F7F7F5"),
        ("#8A4B08", "#F7F7F5"),
        ("#9F1239", "#F7F7F5"),
        ("#475569", "#F7F7F5"),
        ("#6B21A8", "#F7F7F5"),
        ("#166534", "#F7F7F5")
    ];

    private static readonly (string Background, string Foreground)[] SnowPalette =
    [
        ("#DDD6FE", "#21143D"),
        ("#BFDBFE", "#12233F"),
        ("#99F6E4", "#0C3B37"),
        ("#FDE68A", "#4A3000"),
        ("#FECDD3", "#57111F"),
        ("#D9E2EC", "#182533"),
        ("#E9D5FF", "#32174A"),
        ("#BBF7D0", "#12351F")
    ];

    internal static IBrush Background(string? identity) => Brush(identity, foreground: false);
    internal static IBrush Foreground(string? identity) => Brush(identity, foreground: true);

    internal static string Initials(string? displayName, string? handle)
    {
        string source = !string.IsNullOrWhiteSpace(displayName) ? displayName : handle ?? "";
        var parts = source.Split([' ', '_', '-', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return source.Length > 0 ? char.ToUpperInvariant(source[0]).ToString() : "?";
    }

    private static IBrush Brush(string? identity, bool foreground)
    {
        string key = string.IsNullOrWhiteSpace(identity) ? "yinwyr" : identity.Trim().ToLowerInvariant();
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        var palette = UiTheme.Current == UiTheme.Snow ? SnowPalette : DarkPalette;
        var pair = palette[hash[0] % palette.Length];
        return new SolidColorBrush(Color.Parse(foreground ? pair.Foreground : pair.Background));
    }
}
