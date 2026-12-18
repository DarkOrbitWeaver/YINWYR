using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public sealed class PinLockView : UserControl
{
    private readonly TextBox input;
    private readonly TextBlock error;
    private readonly Button unlockButton;
    private readonly Button revealButton;

    public event Action<string>? UnlockRequested;
    public event Action? UseSavedKeyRequested;

    internal string EnteredPin => input.Text ?? "";
    internal bool HasError => error.IsVisible;

    public PinLockView(string? message = null)
    {
        Background = Palette.Canvas;
        AutomationProperties.SetName(this, "YINWYR locked");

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

        var title = new TextBlock
        {
            Text = "YINWYR is locked",
            FontSize = 20,
            FontWeight = FontWeight.Medium,
            Foreground = Palette.Primary,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var subtitle = new TextBlock
        {
            Text = string.IsNullOrWhiteSpace(message) ? "Enter your PIN to continue." : message,
            FontSize = 14,
            LineHeight = 20,
            Foreground = Palette.SubtleText,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };

        input = new TextBox
        {
            PasswordChar = '\u25CF',
            IsUndoEnabled = false,
            MaxLength = 128,
            PlaceholderText = "PIN",
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        input.Classes.Add("login");
        TextInputOptions.SetIsSensitive(input, true);
        TextInputOptions.SetShowSuggestions(input, false);
        TextInputOptions.SetAutoCapitalization(input, false);
        AutomationProperties.SetName(input, "PIN");

        revealButton = new Button { Content = "Show", MinWidth = 58, MinHeight = 46, Padding = new Thickness(10, 6) };
        revealButton.Classes.Add("secondary");
        AutomationProperties.SetName(revealButton, "Show PIN");
        ToolTip.SetTip(revealButton, "Show PIN");
        revealButton.Click += (_, _) =>
        {
            input.RevealPassword = !input.RevealPassword;
            revealButton.Content = input.RevealPassword ? "Hide" : "Show";
            AutomationProperties.SetName(revealButton, input.RevealPassword ? "Hide PIN" : "Show PIN");
            ToolTip.SetTip(revealButton, input.RevealPassword ? "Hide PIN" : "Show PIN");
            input.Focus();
        };

        var inputRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        inputRow.Children.Add(input);
        Grid.SetColumn(revealButton, 1);
        inputRow.Children.Add(revealButton);

        error = new TextBlock
        {
            IsVisible = false,
            FontSize = 13,
            LineHeight = 19,
            Foreground = Palette.WarningText,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };

        unlockButton = new Button
        {
            Content = "Unlock",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        unlockButton.Classes.Add("primary");
        unlockButton.Click += (_, _) => Submit();

        var recovered = new Button { Content = "Use saved unlock key", HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 44 };
        recovered.Classes.Add("link");
        AutomationProperties.SetName(recovered, "Use saved unlock key");
        recovered.Click += (_, _) => UseSavedKeyRequested?.Invoke();

        input.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
        };

        var card = new StackPanel
        {
            MaxWidth = 340,
            Spacing = 16,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Children =
            {
                new StackPanel { Spacing = 10, Children = { mark, wordmark } },
                title,
                subtitle,
                inputRow,
                error,
                unlockButton,
                recovered
            }
        };

        Content = new ScrollViewer
        {
            Content = card,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    internal void FocusPrimary() => input.Focus();

    internal void SetBusy(bool busy)
    {
        input.IsEnabled = !busy;
        revealButton.IsEnabled = !busy;
        unlockButton.IsEnabled = !busy;
    }

    internal void ShowError(string message)
    {
        error.Text = message;
        error.IsVisible = !string.IsNullOrWhiteSpace(message);
        input.Text = "";
        SetBusy(false);
        input.Focus();
    }

    internal void SetInput(string value) => input.Text = value;

    private void Submit()
    {
        string code = input.Text ?? "";
        if (code.Length == 0)
        {
            ShowError("Enter your PIN.");
            return;
        }
        SetBusy(true);
        UnlockRequested?.Invoke(code);
    }
}
