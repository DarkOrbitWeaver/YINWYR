using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using System.Diagnostics;
using Yinwyr.Controls;
using Yinwyr.Core.Identity;

namespace Yinwyr.Views;

public sealed partial class LoginView : UserControl
{
    private bool? compact;
    private bool skipped;
    private DispatcherTimer? revealTimer;
    private bool passwordRevealed;
    private readonly Stopwatch revealClock = new();

    public event Action<string, string>? SignInRequested;
    public event Action? CreateRequested;
    public event Action? LinkRequested;
    public event Action? RecoveryRequested;
    public event Action? ResetPasswordRequested;

    public void SetAvailability(bool hasLocalAccount, bool canSignIn, bool canCreate, string message,
        bool canLink = false, bool canRecover = false)
    {
        Heading.Text = hasLocalAccount ? "Sign in" : "Get started";
        SignInPanel.IsVisible = hasLocalAccount;
        GuestPanel.IsVisible = !hasLocalAccount;
        AccessNotice.Text = message;
        AccessNotice.IsVisible = !string.IsNullOrWhiteSpace(message);

        bool enabled = hasLocalAccount ? canSignIn : canCreate;
        SignInButton.IsEnabled = enabled;
        UsernameBox.IsEnabled = enabled;
        PasswordBox.IsEnabled = enabled;
        RevealButton.IsEnabled = enabled;
        ResetPasswordButton.IsVisible = hasLocalAccount;
        ResetPasswordButton.IsEnabled = enabled;
        CreateButton.IsEnabled = canCreate;
        LinkButton.IsVisible = !hasLocalAccount;
        LinkButton.IsEnabled = canLink;
        RecoveryButton.IsVisible = !hasLocalAccount;
        RecoveryButton.IsEnabled = canRecover;

        SignInError.IsVisible = false;
        SignInError.Text = "";
        if (hasLocalAccount) ClearPassword();
    }

    public LoginView()
    {
        InitializeComponent();
        TextInputOptions.SetShowSuggestions(UsernameBox, false);
        TextInputOptions.SetAutoCapitalization(UsernameBox, false);
        TextInputOptions.SetIsSensitive(PasswordBox, true);
        TextInputOptions.SetShowSuggestions(PasswordBox, false);
        TextInputOptions.SetAutoCapitalization(PasswordBox, false);
        RevealButton.Content = Icons.Stroke(Icons.Eye, 18, Palette.Secondary);
        ToolTip.SetTip(RevealButton, "Show password");
        PasswordBox.LostFocus += (_, _) => { if (passwordRevealed) SetPasswordRevealed(false); };

        SignInButton.Click += (_, _) => Submit();
        CreateButton.Click += (_, _) => CreateRequested?.Invoke();
        LinkButton.Click += (_, _) => LinkRequested?.Invoke();
        RecoveryButton.Click += (_, _) => RecoveryRequested?.Invoke();
        ResetPasswordButton.Click += (_, _) => ResetPasswordRequested?.Invoke();
        RevealButton.Click += (_, _) =>
        {
            SetPasswordRevealed(!passwordRevealed);
            PasswordBox.Focus();
        };
        UsernameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { PasswordBox.Focus(); e.Handled = true; }
        };
        PasswordBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { Submit(); e.Handled = true; }
        };

        SizeChanged += (_, e) => ArrangeLayout(e.NewSize);
        AddHandler(InputElement.PointerPressedEvent, (_, _) => Skip(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.KeyDownEvent, (_, _) => Skip(), RoutingStrategies.Tunnel, true);
        DetachedFromVisualTree += (_, _) => { if (revealTimer is not null) Skip(); };
    }

    private void SetPasswordRevealed(bool revealed)
    {
        passwordRevealed = revealed;
        PasswordBox.RevealPassword = revealed;
        UpdateRevealButton();
    }

    private void UpdateRevealButton()
    {
        RevealButton.Content = Icons.Stroke(passwordRevealed ? Icons.EyeOff : Icons.Eye, 18, Palette.Secondary);
        string label = passwordRevealed ? "Hide password" : "Show password";
        AutomationProperties.SetName(RevealButton, label);
        ToolTip.SetTip(RevealButton, label);
    }

    private void ClearPassword()
    {
        PasswordBox.Text = "";
        SetPasswordRevealed(false);
    }

    private void Submit()
    {
        string username = UsernameBox.Text?.Trim() ?? "";
        string password = PasswordBox.Text ?? "";
        if (username.Length == 0 || password.Length == 0)
        {
            ShowError("Enter your username and password.");
            return;
        }
        try { HandleRules.NormalizeAndValidate(username); }
        catch (ArgumentException)
        {
            ShowError("That username or password is incorrect.");
            ClearPassword();
            return;
        }
        AccountPasswordCheck check = AccountPassword.Validate(password);
        if (!check.IsValid)
        {
            ShowError("That username or password is incorrect.");
            ClearPassword();
            return;
        }
        SignInError.IsVisible = false;
        SignInButton.IsEnabled = false;
        SignInRequested?.Invoke(username, password);
        ClearPassword();
    }

    private void ShowError(string message)
    {
        SignInError.Text = message;
        SignInError.IsVisible = true;
        PasswordBox.Focus();
    }

    private void Skip()
    {
        skipped = true;
        revealTimer?.Stop();
        revealTimer = null;
        revealClock.Stop();
        Mark.SetRevealProgress(600);
        Wordmark.Opacity = 1;
    }

    public void PlayReveal(bool reduceMotion = false)
    {
        if (skipped || reduceMotion || revealTimer is not null)
        {
            Skip();
            return;
        }

        Mark.SetRevealProgress(0);
        Wordmark.Opacity = 0;
        revealClock.Restart();
        revealTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        revealTimer.Tick += (_, _) =>
        {
            double elapsed = revealClock.Elapsed.TotalMilliseconds;
            if (elapsed >= 600) { Skip(); return; }
            Mark.SetRevealProgress(elapsed);
            Wordmark.Opacity = Math.Clamp((elapsed - 360) / 240, 0, 1);
        };
        revealTimer.Start();
    }

    private void ArrangeLayout(Size size)
    {
        var narrow = size.Width < 700;
        Layout.MinHeight = Math.Max(0, size.Height);
        Artwork.Height = narrow ? (size.Height < 580 ? 160 : 208) : Math.Max(500, size.Height);

        if (compact == narrow) return;

        compact = narrow;
        Layout.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,*");
        Layout.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
        Grid.SetColumn(Form, narrow ? 0 : 1);
        Grid.SetRow(Form, narrow ? 1 : 0);
        Mark.Width = Mark.Height = narrow ? 44 : 72;
        WideHero.IsVisible = !narrow;
        WideFade.IsVisible = !narrow;
        CompactHero.IsVisible = narrow;
        CompactFade.IsVisible = narrow;
        Form.Margin = narrow ? new Thickness(24, 16, 24, 36) : new Thickness(36, 44);
    }
}