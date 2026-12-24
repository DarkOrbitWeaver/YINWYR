using Avalonia.Media;

namespace Yinwyr.Views;

// Brushes are mutable so the live theme switch updates every control that already
// references them, without rebuilding conversation state.
internal static class Palette
{
    public static readonly SolidColorBrush Canvas = Brush("#080808");
    public static readonly SolidColorBrush MediaBackdrop = Brush("#080808");
    public static readonly SolidColorBrush Chrome = Brush("#0B0B0B");
    public static readonly SolidColorBrush DeepSurface = Brush("#0E0E0E");
    public static readonly SolidColorBrush Panel = Brush("#111111");
    public static readonly SolidColorBrush Inset = Brush("#141414");
    public static readonly SolidColorBrush Incoming = Brush("#161616");
    public static readonly SolidColorBrush Raised = Brush("#181818");
    public static readonly SolidColorBrush WarningFill = Brush("#1A1610");
    public static readonly SolidColorBrush WindowBorder = Brush("#1A1A1A");
    public static readonly SolidColorBrush Avatar = Brush("#1C1C1C");
    public static readonly SolidColorBrush Hover = Brush("#1D1D1D");
    public static readonly SolidColorBrush DarkSurface = Brush("#1E1E1E");
    public static readonly SolidColorBrush NestedSurface = Brush("#1F1F1F");
    public static readonly SolidColorBrush Divider = Brush("#222222");
    public static readonly SolidColorBrush Selected = Brush("#242424");
    public static readonly SolidColorBrush IncomingBorder = Brush("#363636");
    public static readonly SolidColorBrush Outgoing = Brush("#262626");
    public static readonly SolidColorBrush SelectedAvatar = Brush("#2C2C2C");
    public static readonly SolidColorBrush AvatarBorder = Brush("#2D2D2D");
    public static readonly SolidColorBrush Stroke = Brush("#2E2E2E");
    public static readonly SolidColorBrush InputBorder = Brush("#303030");
    public static readonly SolidColorBrush NestedBorder = Brush("#343434");
    public static readonly SolidColorBrush Selection = Brush("#353535");
    public static readonly SolidColorBrush OutgoingBorder = Brush("#363636");
    public static readonly SolidColorBrush SelectedBorder = Brush("#3E3E3E");
    public static readonly SolidColorBrush StrongBorder = Brush("#484848");
    public static readonly SolidColorBrush FocusBorder = Brush("#4A4A4A");
    public static readonly SolidColorBrush WarningBorder = Brush("#594A2E");
    // Keep in sync with UiTheme's MutedBrush (and DisabledTextBrush in Obsidian).
    public static readonly SolidColorBrush Muted = Brush("#888888");
    public static readonly SolidColorBrush Meta = Brush("#B0B0B0");
    public static readonly SolidColorBrush SubtleText = Brush("#A8A8A8");
    public static readonly SolidColorBrush Secondary = Brush("#AAAAAA");
    public static readonly SolidColorBrush Waveform = Brush("#C5C5C5");
    public static readonly SolidColorBrush Match = Brush("#D8D8D8");
    public static readonly SolidColorBrush MatchFill = new(Color.FromArgb(104, 224, 190, 96));
    public static readonly SolidColorBrush Draft = Brush("#DCDCDC");
    public static readonly SolidColorBrush WarningText = Brush("#E6CF9E");
    public static readonly SolidColorBrush ErrorText = Brush("#F08B90");
    public static readonly SolidColorBrush Primary = Brush("#F5F5F5");
    public static readonly SolidColorBrush PrimaryInk = Brush("#080808");
    public static readonly SolidColorBrush Recording = Brush("#FF8383");
    public static readonly SolidColorBrush Limit = Brush("#FF9A9A");
    public static readonly SolidColorBrush Overlay = new(Color.FromArgb(238, 21, 21, 21));
    public static readonly SolidColorBrush Scrim = new(Color.FromArgb(168, 0, 0, 0));
    public static readonly SolidColorBrush TransparentCanvas = new(Color.FromArgb(0, 8, 8, 8));
    public static readonly SolidColorBrush OpaqueCanvas = new(Color.FromArgb(255, 8, 8, 8));
    public static readonly SolidColorBrush MediaBackground = Brush("#34444F");
    public static readonly SolidColorBrush MediaSelection = new(Color.FromArgb(48, 245, 245, 245));
    public static readonly SolidColorBrush SelectionVeil = new(Color.FromArgb(64, 8, 8, 8));
    public static readonly SolidColorBrush PressOverlay = new(Color.FromArgb(31, 255, 255, 255));
    public static readonly SolidColorBrush VoicePlaySurface = Brush("#F5F5F5");
    public static readonly SolidColorBrush VoicePlayInk = Brush("#080808");
    public static readonly SolidColorBrush VoicePlayBorder = Brush("#F5F5F5");
    public static readonly SolidColorBrush VoicePlayScrim = new(Color.FromArgb(176, 0, 0, 0));

    internal static void Apply(bool snow)
    {
        Set(Canvas, snow ? "#F7F7F5" : "#080808");
        Set(Chrome, snow ? "#FFFFFF" : "#0B0B0B");
        Set(DeepSurface, snow ? "#EEEEEC" : "#0E0E0E");
        Set(Panel, snow ? "#FFFFFF" : "#111111");
        Set(Inset, snow ? "#F2F2F0" : "#141414");
        Set(Incoming, snow ? "#FFFFFF" : "#161616");
        Set(Raised, snow ? "#F4F4F2" : "#181818");
        Set(WarningFill, snow ? "#FFF7E6" : "#1A1610");
        Set(WindowBorder, snow ? "#E4E4E0" : "#1A1A1A");
        Set(Avatar, snow ? "#ECECEA" : "#1C1C1C");
        Set(Hover, snow ? "#EFEFEC" : "#1D1D1D");
        Set(DarkSurface, snow ? "#E9E9E6" : "#1E1E1E");
        Set(NestedSurface, snow ? "#F0F0EE" : "#1F1F1F");
        Set(Divider, snow ? "#E2E2DE" : "#222222");
        Set(Selected, snow ? "#E6E6E2" : "#242424");
        Set(IncomingBorder, snow ? "#D3D3CE" : "#363636");
        Set(Outgoing, snow ? "#E9E9E6" : "#262626");
        Set(SelectedAvatar, snow ? "#E3E3DF" : "#2C2C2C");
        Set(AvatarBorder, snow ? "#D9D9D4" : "#2D2D2D");
        Set(Stroke, snow ? "#D4D4D0" : "#2E2E2E");
        Set(InputBorder, snow ? "#CBCBC6" : "#303030");
        Set(NestedBorder, snow ? "#C9C9C4" : "#343434");
        Set(Selection, snow ? "#E0E0DC" : "#353535");
        Set(OutgoingBorder, snow ? "#D3D3CE" : "#363636");
        Set(SelectedBorder, snow ? "#C4C4BF" : "#3E3E3E");
        Set(StrongBorder, snow ? "#9C9C96" : "#484848");
        Set(FocusBorder, snow ? "#777772" : "#4A4A4A");
        Set(WarningBorder, snow ? "#D8B469" : "#594A2E");
        Set(Muted, snow ? "#6E6E6A" : "#888888");
        Set(Meta, snow ? "#50504C" : "#B0B0B0");
        Set(SubtleText, snow ? "#5C5C58" : "#A8A8A8");
        Set(Secondary, snow ? "#575752" : "#AAAAAA");
        Set(Waveform, snow ? "#4A4A46" : "#C5C5C5");
        Set(Match, snow ? "#4A4A46" : "#D8D8D8");
        Draft.Color = snow ? Color.Parse("#3F3F3B") : Color.Parse("#DCDCDC");
        MatchFill.Color = snow ? Color.FromArgb(132, 214, 174, 58) : Color.FromArgb(104, 224, 190, 96);
        WarningText.Color = snow ? Color.Parse("#855C08") : Color.Parse("#E6CF9E");
        ErrorText.Color = snow ? Color.Parse("#B63B45") : Color.Parse("#F08B90");
        Primary.Color = snow ? Color.Parse("#1A1A19") : Color.Parse("#F5F5F5");
        PrimaryInk.Color = snow ? Color.Parse("#FFFFFF") : Color.Parse("#080808");
        Recording.Color = snow ? Color.Parse("#C84747") : Color.Parse("#FF8383");
        Limit.Color = snow ? Color.Parse("#B3333D") : Color.Parse("#FF9A9A");
        Overlay.Color = snow ? Color.FromArgb(235, 255, 255, 255) : Color.FromArgb(238, 21, 21, 21);
        Scrim.Color = snow ? Color.FromArgb(96, 0, 0, 0) : Color.FromArgb(168, 0, 0, 0);
        TransparentCanvas.Color = snow ? Color.FromArgb(0, 247, 247, 245) : Color.FromArgb(0, 8, 8, 8);
        OpaqueCanvas.Color = snow ? Color.FromArgb(255, 247, 247, 245) : Color.FromArgb(255, 8, 8, 8);
        MediaBackground.Color = snow ? Color.Parse("#E4E4E0") : Color.Parse("#34444F");
        MediaSelection.Color = snow ? Color.FromArgb(34, 20, 20, 19) : Color.FromArgb(48, 245, 245, 245);
        SelectionVeil.Color = snow ? Color.FromArgb(92, 247, 247, 245) : Color.FromArgb(64, 8, 8, 8);
        PressOverlay.Color = snow ? Color.FromArgb(30, 0, 0, 0) : Color.FromArgb(31, 255, 255, 255);
        VoicePlaySurface.Color = Color.Parse(snow ? "#FFFFFF" : "#F5F5F5");
        VoicePlayInk.Color = Color.Parse(snow ? "#1A1A19" : "#080808");
        VoicePlayBorder.Color = Color.Parse(snow ? "#9C9C96" : "#F5F5F5");
    }

    private static SolidColorBrush Brush(string color) => new(Color.Parse(color));
    private static void Set(SolidColorBrush brush, string color) => brush.Color = Color.Parse(color);
}
