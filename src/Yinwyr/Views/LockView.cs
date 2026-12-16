using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public sealed class LockView : UserControl
{
    private readonly Border helpPanel;
    private readonly Button unlockButton;

    public event Action? UnlockRequested;

    public LockView(bool canUnlock, string? message = null)
    {
        Background = new SolidColorBrush(Color.Parse("#080808"));

        var mark = new WolfMark { Width = 64, Height = 64, HorizontalAlignment = HorizontalAlignment.Center };

        using var wordmarkStream = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/wordmark.png"));
        var wordmark = new Image
        {
            Source = new Bitmap(wordmarkStream),
            Width = 148,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        RenderOptions.SetBitmapInterpolationMode(wordmark, BitmapInterpolationMode.HighQuality);
        AutomationProperties.SetName(wordmark, "YINWYR");

        var lockBadge = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#141414")),
            BorderBrush = new SolidColorBrush(Color.Parse("#2A2A2A")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(12, 5),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Icons.Stroke(Icons.Lock, 13, new SolidColorBrush(Color.Parse("#AAAAAA"))),
                    new TextBlock
                    {
                        Text = "Locked",
                        FontSize = 12.5,
                        FontWeight = FontWeight.Medium,
                        Foreground = new SolidColorBrush(Color.Parse("#CCCCCC")),
                        VerticalAlignment = VerticalAlignment.Center
                    }
                }
            }
        };

        var subtitle = new TextBlock
        {
            Text = message ?? "Conversations and contacts are hidden while this device is locked.",
            FontSize = 14,
            LineHeight = 20,
            Foreground = new SolidColorBrush(Color.Parse("#A8A8A8")),
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };

        unlockButton = new Button
        {
            Content = "Unlock",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = canUnlock
        };
        unlockButton.Classes.Add("primary");
        unlockButton.Click += (_, _) => UnlockRequested?.Invoke();
        if (!canUnlock)
        {
            ToolTip.SetTip(unlockButton, "Vault unlock is disabled until independent key protection and storage qualify.");
        }

        helpPanel = new Border
        {
            IsVisible = false,
            Background = new SolidColorBrush(Color.Parse("#111111")),
            BorderBrush = new SolidColorBrush(Color.Parse("#282828")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(14, 12),
            Child = new TextBlock
            {
                Text = "Unlock requires the independent record kept outside this device. Android also requires hardware authorization. Losing either required factor can make local history inaccessible. Account recovery restores identity, not this vault.",
                FontSize = 12.5,
                LineHeight = 18,
                Foreground = new SolidColorBrush(Color.Parse("#A8A8A8")),
                TextWrapping = TextWrapping.Wrap
            }
        };

        var helpButton = new Button
        {
            Content = "Can't unlock?",
            HorizontalAlignment = HorizontalAlignment.Center
        };
        helpButton.Classes.Add("link");
        helpButton.Click += (_, _) => helpPanel.IsVisible = !helpPanel.IsVisible;

        var card = new StackPanel
        {
            MaxWidth = 340,
            Spacing = 18,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Children =
            {
                new StackPanel { Spacing = 10, Children = { mark, wordmark } },
                lockBadge,
                subtitle,
                unlockButton,
                helpButton,
                helpPanel
            }
        };

        Content = new ScrollViewer { Content = card, HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled };
    }

    public void FocusPrimary() => unlockButton.Focus();
}
