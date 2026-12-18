using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public sealed class PinLockView : UserControl
{
    private readonly PasswordInput input;
    private readonly TextBlock error;
    private readonly Button unlockButton;

    public event Action<string>? UnlockRequested;
    public event Action? UsePasswordRequested;

    internal string EnteredPin => input.Text;
    internal bool HasError => error.IsVisible;

    public PinLockView(string? message = null)
    {
        Background = Palette.Canvas;
        AutomationProperties.SetName(this, "Enter PIN");

        var mark = new WolfMark { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center };
        using var wordmarkStream = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/wordmark.png"));
        var wordmark = new Image
        {
            Source = new Bitmap(wordmarkStream),
            Width = 140,
            Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        RenderOptions.SetBitmapInterpolationMode(wordmark, BitmapInterpolationMode.HighQuality);
        AutomationProperties.SetName(wordmark, "YINWYR");

        var title = new TextBlock
        {
            Text = "Enter your PIN",
            FontSize = 22,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var subtitle = new TextBlock
        {
            Text = message ?? "",
            IsVisible = !string.IsNullOrWhiteSpace(message),
            FontSize = 13.5,
            LineHeight = 19,
            Foreground = Palette.SubtleText,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };

        input = new PasswordInput("PIN", 128, "PIN", "PIN", fontSize: 24, minHeight: 56, centered: true);
        input.OnKeyDown(Key.Enter, Submit);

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
            MinHeight = 46
        };
        unlockButton.Classes.Add("primary");
        unlockButton.Click += (_, _) => Submit();

        var recovered = new Button { Content = "Use password instead", HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 44 };
        recovered.Classes.Add("link");
        AutomationProperties.SetName(recovered, "Use password instead");
        recovered.Click += (_, _) => UsePasswordRequested?.Invoke();

        var card = new StackPanel
        {
            MaxWidth = 360,
            Spacing = 18,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(24),
            Children =
            {
                new StackPanel { Spacing = 8, Children = { mark, wordmark } },
                title,
                subtitle,
                input,
                error,
                unlockButton,
                recovered
            }
        };

        Content = new ScrollViewer
        {
            Content = new Grid { Children = { card } },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
    }

    internal void FocusPrimary() => input.FocusInput();

    internal void SetBusy(bool busy)
    {
        input.SetEnabled(!busy);
        unlockButton.IsEnabled = !busy;
    }

    internal void ShowError(string message)
    {
        error.Text = message;
        error.IsVisible = !string.IsNullOrWhiteSpace(message);
        input.Clear();
        SetBusy(false);
        input.FocusInput();
    }

    internal void SetInput(string value) => input.Text = value;

    private void Submit()
    {
        string code = input.Text;
        if (code.Length == 0)
        {
            ShowError("Enter your PIN.");
            return;
        }
        SetBusy(true);
        UnlockRequested?.Invoke(code);
    }
}