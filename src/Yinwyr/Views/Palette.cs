using Avalonia.Media;

namespace Yinwyr.Views;

internal static class Palette
{
    public static readonly IBrush Canvas = Brush("#080808");
    public static readonly IBrush Chrome = Brush("#0B0B0B");
    public static readonly IBrush DeepSurface = Brush("#0E0E0E");
    public static readonly IBrush Panel = Brush("#111111");
    public static readonly IBrush Inset = Brush("#141414");
    public static readonly IBrush Incoming = Brush("#161616");
    public static readonly IBrush Raised = Brush("#181818");
    public static readonly IBrush WarningFill = Brush("#1A1610");
    public static readonly IBrush WindowBorder = Brush("#1A1A1A");
    public static readonly IBrush Avatar = Brush("#1C1C1C");
    public static readonly IBrush Hover = Brush("#1D1D1D");
    public static readonly IBrush DarkSurface = Brush("#1E1E1E");
    public static readonly IBrush NestedSurface = Brush("#1F1F1F");
    public static readonly IBrush Divider = Brush("#222222");
    public static readonly IBrush Selected = Brush("#242424");
    public static readonly IBrush IncomingBorder = Brush("#252525");
    public static readonly IBrush Outgoing = Brush("#262626");
    public static readonly IBrush SelectedAvatar = Brush("#2C2C2C");
    public static readonly IBrush AvatarBorder = Brush("#2D2D2D");
    public static readonly IBrush Stroke = Brush("#2E2E2E");
    public static readonly IBrush InputBorder = Brush("#303030");
    public static readonly IBrush NestedBorder = Brush("#343434");
    public static readonly IBrush Selection = Brush("#353535");
    public static readonly IBrush OutgoingBorder = Brush("#363636");
    public static readonly IBrush SelectedBorder = Brush("#3E3E3E");
    public static readonly IBrush StrongBorder = Brush("#484848");
    public static readonly IBrush FocusBorder = Brush("#4A4A4A");
    public static readonly IBrush WarningBorder = Brush("#594A2E");
    public static readonly IBrush Muted = Brush("#8A8A8A");
    public static readonly IBrush Meta = Brush("#969696");
    public static readonly IBrush SubtleText = Brush("#A8A8A8");
    public static readonly IBrush Secondary = Brush("#AAAAAA");
    public static readonly IBrush Waveform = Brush("#C5C5C5");
    public static readonly IBrush Match = Brush("#D8D8D8");
    public static readonly IBrush MatchFill = new SolidColorBrush(Color.FromArgb(104, 224, 190, 96));
    public static readonly IBrush Draft = Brush("#DCDCDC");
    public static readonly IBrush WarningText = Brush("#E6CF9E");
    public static readonly IBrush ErrorText = Brush("#F08B90");
    public static readonly IBrush Primary = Brush("#F5F5F5");
    public static readonly IBrush Recording = Brush("#FF8383");
    public static readonly IBrush Limit = Brush("#FF9A9A");
    public static readonly IBrush Overlay = Brush("#EE151515");
    public static readonly IBrush Scrim = new SolidColorBrush(Color.FromArgb(168, 0, 0, 0));
    public static readonly IBrush TransparentCanvas = Brush("#00080808");
    public static readonly IBrush OpaqueCanvas = Brush("#FF080808");
    public static readonly IBrush MediaBackground = Brush("#34444F");
    public static readonly IBrush MediaSelection = new SolidColorBrush(Color.FromArgb(48, 245, 245, 245));

    private static IBrush Brush(string color) => new SolidColorBrush(Color.Parse(color));
}
