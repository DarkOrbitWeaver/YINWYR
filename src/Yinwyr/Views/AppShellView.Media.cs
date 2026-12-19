using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private readonly StackPanel topOverlayStack = new()
    {
        Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
        VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(16, 12, 16, 0)
    };
    private readonly Border mediaBar = new();
    private readonly TextBlock mediaTitle = new();
    private readonly TextBlock mediaStatus = new();
    private readonly TextBlock mediaTime = new();
    private readonly Button mediaPlayPauseButton = new();
    private readonly Button mediaCloseButton = new();
    private readonly Slider mediaSeek = new();
    private bool mediaPlaybackAvailable;
    private bool updatingMediaSeek;
    private bool mediaSeekInteracting;
    private double pendingMediaSeek;

    internal bool MediaBarVisible => mediaBar.IsVisible;
    internal event Action? MediaTogglePlaybackRequested;
    internal event Action? MediaCloseRequested;
    internal event Action<TimeSpan>? MediaSeekRequested;

    internal void SetMediaPlaybackAvailable(bool available)
    {
        mediaPlaybackAvailable = available;
        if (!available) HideMediaBar();
    }

    private void InitializeMediaBar()
    {
        mediaTitle.FontSize = 13.5;
        mediaTitle.FontWeight = FontWeight.SemiBold;
        mediaTitle.Foreground = PrimaryBrush;
        mediaTitle.TextTrimming = TextTrimming.CharacterEllipsis;
        mediaStatus.FontSize = 11.5;
        mediaStatus.Foreground = SecondaryBrush;
        mediaTime.FontSize = 11.5;
        mediaTime.Foreground = SecondaryBrush;
        mediaTime.VerticalAlignment = VerticalAlignment.Center;
        mediaTime.MinWidth = 78;
        mediaTime.TextAlignment = TextAlignment.Right;

        ConfigureMediaButton(mediaPlayPauseButton, Icons.Play, "Pause audio", PrimaryBrush);
        ConfigureMediaButton(mediaCloseButton, Icons.Close, "Close audio player", SecondaryBrush);
        mediaPlayPauseButton.Click += (_, _) => MediaTogglePlaybackRequested?.Invoke();
        mediaCloseButton.Click += (_, _) => MediaCloseRequested?.Invoke();

        mediaSeek.Minimum = 0;
        mediaSeek.Maximum = 1;
        mediaSeek.Value = 0;
        mediaSeek.IsEnabled = false;
        mediaSeek.MinHeight = 20;
        mediaSeek.HorizontalAlignment = HorizontalAlignment.Stretch;
        mediaSeek.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(mediaSeek, "Seek audio");
        mediaSeek.ValueChanged += (_, e) =>
        {
            if (!updatingMediaSeek) pendingMediaSeek = e.NewValue;
        };
        mediaSeek.PointerPressed += (_, _) => mediaSeekInteracting = true;
        mediaSeek.PointerReleased += (_, _) =>
        {
            mediaSeekInteracting = false;
            CommitMediaSeek();
        };
        mediaSeek.PointerCaptureLost += (_, _) =>
        {
            if (!mediaSeekInteracting) return;
            mediaSeekInteracting = false;
            CommitMediaSeek();
        };
        mediaSeek.KeyUp += (_, _) => CommitMediaSeek();

        var icon = new Border
        {
            Width = 34, Height = 34, CornerRadius = new CornerRadius(17),
            Background = Palette.Hover, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = Icons.Stroke(Icons.Music, 15, PrimaryBrush)
        };
        var labels = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center, Children = { mediaTitle, mediaStatus }
        };
        var top = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8, Children = { icon, labels, mediaPlayPauseButton, mediaCloseButton }
        };
        Grid.SetColumn(labels, 1);
        Grid.SetColumn(mediaPlayPauseButton, 2);
        Grid.SetColumn(mediaCloseButton, 3);
        var seekRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            ColumnSpacing = 8, Children = { mediaSeek, mediaTime }
        };
        Grid.SetColumn(mediaTime, 1);

        mediaBar.Child = new StackPanel { Spacing = 5, Children = { top, seekRow } };
        mediaBar.Background = RaisedBrush;
        mediaBar.BorderBrush = StrokeBrush;
        mediaBar.BorderThickness = new Thickness(1);
        mediaBar.CornerRadius = new CornerRadius(14);
        mediaBar.Padding = new Thickness(10, 8, 8, 8);
        mediaBar.Width = 380;
        mediaBar.MaxWidth = 500;
        mediaBar.HorizontalAlignment = HorizontalAlignment.Center;
        mediaBar.VerticalAlignment = VerticalAlignment.Top;
        mediaBar.IsVisible = false;
        AutomationProperties.SetName(mediaBar, "Audio player");
    }

    private static void ConfigureMediaButton(Button button, string icon, string name, IBrush brush)
    {
        button.Width = 32;
        button.Height = 32;
        button.Classes.Add("icon-btn");
        button.Content = Icons.Stroke(icon, 16, brush);
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
    }

    internal void ShowMediaBar(string title, TimeSpan duration)
    {
        if (!mediaPlaybackAvailable) return;
        mediaTitle.Text = title;
        mediaBar.IsVisible = true;
        UpdateMediaBar(TimeSpan.Zero, duration, playing: true);
    }

    internal void UpdateMediaBar(TimeSpan position, TimeSpan duration, bool playing)
    {
        if (!mediaBar.IsVisible) return;
        double total = Math.Max(0, duration.TotalSeconds);
        double current = Math.Clamp(position.TotalSeconds, 0, total > 0 ? total : 1);
        updatingMediaSeek = true;
        mediaSeek.Maximum = Math.Max(1, total);
        if (!mediaSeekInteracting)
        {
            mediaSeek.Value = current;
            pendingMediaSeek = current;
        }
        updatingMediaSeek = false;
        mediaSeek.IsEnabled = total > 0;
        mediaStatus.Text = playing ? "Playing" : "Paused";
        string name = playing ? "Pause audio" : "Play audio";
        mediaPlayPauseButton.Content = Icons.Stroke(playing ? Icons.Pause : Icons.Play, 16, PrimaryBrush);
        AutomationProperties.SetName(mediaPlayPauseButton, name);
        ToolTip.SetTip(mediaPlayPauseButton, name);
        mediaTime.Text = $"{FormatMediaTime(position)} / {FormatMediaTime(duration)}";
    }

    internal void HideMediaBar()
    {
        mediaBar.IsVisible = false;
        mediaTitle.Text = "";
        mediaStatus.Text = "";
        mediaTime.Text = "";
        mediaSeek.IsEnabled = false;
        mediaSeekInteracting = false;
    }

    private void CommitMediaSeek()
    {
        if (!mediaSeek.IsEnabled || updatingMediaSeek) return;
        MediaSeekRequested?.Invoke(TimeSpan.FromSeconds(mediaSeek.Value));
    }

    private static string FormatMediaTime(TimeSpan value)
    {
        if (value < TimeSpan.Zero) value = TimeSpan.Zero;
        return value.TotalHours >= 1
            ? $"{checked((int)value.TotalHours)}:{value.Minutes:00}:{value.Seconds:00}"
            : $"{value.Minutes}:{value.Seconds:00}";
    }
}
