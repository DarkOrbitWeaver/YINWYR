using Avalonia;
using Avalonia.Media;
using Avalonia.Styling;

namespace Yinwyr.Views;

internal static class UiTheme
{
    internal const string Obsidian = "dark";
    internal const string Snow = "snow";

    private static Application? themedApplication;

    internal static string Current { get; private set; } = Obsidian;

    internal static string Normalize(string? value) =>
        string.Equals(value, Snow, StringComparison.OrdinalIgnoreCase) ? Snow : Obsidian;

    internal static void Apply(string? value)
    {
        string next = Normalize(value);
        var app = Application.Current;
        if (app is not null && ReferenceEquals(app, themedApplication) && Current == next) return;
        Current = next;
        bool snow = next == Snow;
        Palette.Apply(snow);
        if (app is null) return;
        themedApplication = app;
        app.RequestedThemeVariant = snow ? ThemeVariant.Light : ThemeVariant.Dark;
        if (snow)
        {
            ApplySnowResources();
            SetAccent("#1A1A19", "#0F0F0E", "#333331");
        }
        else
        {
            ApplyObsidianResources();
            SetAccent("#F5F5F5", "#DCDCDC", "#FFFFFF");
        }
    }

    private static void ApplyObsidianResources()
    {
        SetBrush("CanvasBrush", "#080808");
        SetBrush("ChromeBrush", "#0B0B0B");
        SetBrush("PanelBrush", "#111111");
        SetBrush("InsetBrush", "#141414");
        SetBrush("RaisedBrush", "#181818");
        SetBrush("HoverBrush", "#1D1D1D");
        SetBrush("SelectedBrush", "#242424");
        SetBrush("OutgoingBubbleBrush", "#262626");
        SetBrush("PressedBrush", "#323232");
        SetBrush("DividerBrush", "#222222");
        SetBrush("BorderBrush", "#2E2E2E");
        SetBrush("StrongBorderBrush", "#484848");
        SetBrush("PrimaryBrush", "#F5F5F5");
        SetBrush("SecondaryBrush", "#AAAAAA");
        SetBrush("MutedBrush", "#949494");
        SetBrush("DisabledSurfaceBrush", "#1E1E1E");
        SetBrush("DisabledBorderBrush", "#2A2A2A");
        SetBrush("DisabledTextBrush", "#8A8A8A");
        SetBrush("WarningSurfaceBrush", "#1A1610");
        SetBrush("WarningBorderBrush", "#594A2E");
        SetBrush("WarningTextBrush", "#E6CF9E");
        SetBrush("PrimaryInkBrush", "#080808");
        SetBrush("PrimaryHoverBrush", "#E5E5E5");
        SetBrush("PrimaryPressedBrush", "#CCCCCC");
        SetBrush("ErrorTextBrush", "#F08B90");
        SetBrush("ScrollThumbBrush", "#363636");
        SetBrush("ScrollThumbHoverBrush", "#555555");
        SetBrush("SourceSelectedBackgroundBrush", "#272727");
        SetBrush("SourceSelectedBorderBrush", "#C7C7C7");
        SetBrush("CallControlBrush", "#252525");
        SetBrush("CallControlHoverBrush", "#383838");
        SetBrush("CallSelectedBrush", "#F5F5F5");
        SetBrush("CallSelectedInkBrush", "#080808");
        SetBrush("FocusStrokeColorOuter", "#F5F5F5");
        SetBrush("FocusStrokeColorInner", "#080808");
        SetBrush("TextControlSelectionHighlightColor", "#F5F5F5");
    }

    private static void ApplySnowResources()
    {
        SetBrush("CanvasBrush", "#F7F7F5");
        SetBrush("ChromeBrush", "#FFFFFF");
        SetBrush("PanelBrush", "#FFFFFF");
        SetBrush("InsetBrush", "#F2F2F0");
        SetBrush("RaisedBrush", "#F4F4F2");
        SetBrush("HoverBrush", "#EFEFEC");
        SetBrush("SelectedBrush", "#E6E6E2");
        SetBrush("OutgoingBubbleBrush", "#E9E9E6");
        SetBrush("PressedBrush", "#DADAD6");
        SetBrush("DividerBrush", "#E2E2DE");
        SetBrush("BorderBrush", "#D4D4D0");
        SetBrush("StrongBorderBrush", "#9C9C96");
        SetBrush("PrimaryBrush", "#1A1A19");
        SetBrush("SecondaryBrush", "#575752");
        SetBrush("MutedBrush", "#62625E");
        SetBrush("DisabledSurfaceBrush", "#EFEFEC");
        SetBrush("DisabledBorderBrush", "#DDDDD8");
        SetBrush("DisabledTextBrush", "#686863");
        SetBrush("WarningSurfaceBrush", "#FFF7E6");
        SetBrush("WarningBorderBrush", "#D8B469");
        SetBrush("WarningTextBrush", "#855C08");
        SetBrush("PrimaryInkBrush", "#FFFFFF");
        SetBrush("PrimaryHoverBrush", "#333331");
        SetBrush("PrimaryPressedBrush", "#484844");
        SetBrush("ErrorTextBrush", "#B63B45");
        SetBrush("ScrollThumbBrush", "#C4C4BF");
        SetBrush("ScrollThumbHoverBrush", "#9E9E98");
        SetBrush("SourceSelectedBackgroundBrush", "#E7E7E3");
        SetBrush("SourceSelectedBorderBrush", "#8F8F89");
        SetBrush("CallControlBrush", "#ECECE8");
        SetBrush("CallControlHoverBrush", "#E1E1DC");
        SetBrush("CallSelectedBrush", "#1A1A19");
        SetBrush("CallSelectedInkBrush", "#FFFFFF");
        SetBrush("FocusStrokeColorOuter", "#1A1A19");
        SetBrush("FocusStrokeColorInner", "#FFFFFF");
        SetBrush("TextControlSelectionHighlightColor", "#1A1A19");
    }

    private static void SetBrush(string key, string color)
    {
        if (Application.Current?.Styles.TryGetResource(key, null, out var value) == true &&
            value is SolidColorBrush brush)
            brush.Color = Color.Parse(color);
    }

    private static void SetAccent(string color, string dark, string light)
    {
        if (Application.Current?.Resources is not { } resources) return;
        resources["SystemAccentColor"] = Color.Parse(color);
        resources["SystemAccentColorDark1"] = Color.Parse(dark);
        resources["SystemAccentColorLight1"] = Color.Parse(light);
    }
}
