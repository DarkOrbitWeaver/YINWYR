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
    private readonly TextBlock subtitle;
    private readonly Button unlockButton;
    private readonly Button usePasswordButton;
    private readonly Button eraseButton;
    private readonly StackPanel lockPanel;
    private readonly StackPanel confirmErasePanel;
    private readonly Button cancelEraseButton;
    private readonly Button confirmEraseButton;
    private bool pinAvailable = true;

    public event Action<string>? UnlockRequested;
    public event Action? UsePasswordRequested;
    public event Action? EraseDeviceRequested;

    internal bool HasError => error.IsVisible;
    internal bool IsConfirmingErase => confirmErasePanel.IsVisible;

    public PinLockView(string? message = null, double? textScale = null)
    {
        Background = Palette.Canvas;
        AutomationProperties.SetName(this, "Enter PIN");

        var mark = new WolfMark { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Center };
        Control wordmark;
        if (string.Equals(UiTheme.Current, UiTheme.Snow, StringComparison.Ordinal))
        {
            wordmark = new TextBlock
            {
                Text = "YINWYR",
                FontSize = 22,
                FontWeight = FontWeight.Bold,
                LetterSpacing = 4,
                Foreground = Palette.Primary,
                HorizontalAlignment = HorizontalAlignment.Center
            };
        }
        else
        {
            using var wordmarkStream = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/wordmark.png"));
            var img = new Image
            {
                Source = new Bitmap(wordmarkStream),
                Width = 140,
                Stretch = Stretch.Uniform,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            RenderOptions.SetBitmapInterpolationMode(img, BitmapInterpolationMode.HighQuality);
            wordmark = img;
        }
        AutomationProperties.SetName(wordmark, "YINWYR");

        subtitle = new TextBlock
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
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);

        unlockButton = new Button
        {
            Content = "Unlock",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 46
        };
        unlockButton.Classes.Add("primary");
        unlockButton.Click += (_, _) => Submit();

        usePasswordButton = new Button { Content = "Use password instead", HorizontalAlignment = HorizontalAlignment.Center, MinHeight = 44 };
        usePasswordButton.Classes.Add("link");
        AutomationProperties.SetName(usePasswordButton, "Use password instead");
        usePasswordButton.Click += (_, _) => UsePasswordRequested?.Invoke();

        eraseButton = new Button
        {
            Content = AccountHost.EraseDeviceButtonText,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        eraseButton.Classes.Add("danger");
        AutomationProperties.SetName(eraseButton, AccountHost.EraseDeviceButtonText);
        eraseButton.Click += (_, _) => ShowEraseConfirmation();

        var heading = new TextBlock
        {
            Text = "Enter PIN",
            FontSize = 20,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary,
            TextAlignment = TextAlignment.Center
        };

        lockPanel = new StackPanel
        {
            Spacing = 18,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children =
            {
                heading,
                subtitle,
                input,
                error,
                unlockButton,
                usePasswordButton,
                eraseButton
            }
        };

        var confirmTitle = new TextBlock
        {
            Text = "Erase this device?",
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary,
            TextAlignment = TextAlignment.Center
        };
        var confirmBody = new TextBlock
        {
            Text = "Erases local data and revokes this device if online. Cannot be undone.",
            FontSize = 13.5,
            LineHeight = 20,
            Foreground = Palette.Secondary,
            TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center
        };
        cancelEraseButton = new Button
        {
            Content = "Cancel",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 46
        };
        cancelEraseButton.Classes.Add("primary");
        cancelEraseButton.Click += (_, _) => HideEraseConfirmation();

        confirmEraseButton = new Button
        {
            Content = "Erase now",
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        confirmEraseButton.Classes.Add("danger");
        confirmEraseButton.Click += (_, _) =>
        {
            confirmEraseButton.IsEnabled = false;
            cancelEraseButton.IsEnabled = false;
            EraseDeviceRequested?.Invoke();
        };

        confirmErasePanel = new StackPanel
        {
            IsVisible = false,
            Spacing = 14,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { confirmTitle, confirmBody, cancelEraseButton, confirmEraseButton }
        };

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
                lockPanel,
                confirmErasePanel
            }
        };

        Content = new ScrollViewer
        {
            Content = new Grid { Children = { card } },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled
        };
        UiTextScale.Apply(card, textScale ?? UiTextScale.Current);
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && confirmErasePanel.IsVisible)
            {
                HideEraseConfirmation();
                e.Handled = true;
            }
        };
    }

    internal void FocusPrimary() => input.FocusInput();

    internal void SetMessage(string? message)
    {
        subtitle.Text = message;
        subtitle.IsVisible = !string.IsNullOrWhiteSpace(message);
    }

    internal void DisablePin(string message)
    {
        pinAvailable = false;
        ShowError(message);
        usePasswordButton.Focus();
    }

    internal void SetBusy(bool busy)
    {
        unlockButton.Content = busy ? "Unlocking…" : "Unlock";
        input.SetEnabled(!busy && pinAvailable);
        unlockButton.IsEnabled = !busy && pinAvailable;
        usePasswordButton.IsEnabled = !busy;
        eraseButton.IsEnabled = !busy;
    }

    internal void ShowError(string message)
    {
        HideEraseConfirmation();
        error.Text = message;
        error.IsVisible = !string.IsNullOrWhiteSpace(message);
        input.Clear();
        SetBusy(false);
        input.FocusInput();
    }

    internal void SetInput(string value) => input.Text = value;

    internal void ShowEraseConfirmation()
    {
        input.Clear();
        lockPanel.IsVisible = false;
        confirmErasePanel.IsVisible = true;
        cancelEraseButton.IsEnabled = true;
        confirmEraseButton.IsEnabled = true;
        cancelEraseButton.Focus();
    }

    internal void HideEraseConfirmation()
    {
        confirmErasePanel.IsVisible = false;
        lockPanel.IsVisible = true;
        SetBusy(false);
        input.FocusInput();
    }

    private void Submit()
    {
        if (!unlockButton.IsEnabled) return;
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
