using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using System.Diagnostics;
using Yinwyr.Controls;
using Yinwyr.Core.Identity;

namespace Yinwyr.Views;

public sealed partial class LoginView : UserControl
{
    private bool? compact;
    private bool? loadedCompactArtwork;
    private CancellationTokenSource? artworkLoad;
    private bool skipped;
    private DispatcherTimer? revealTimer;
    private readonly Stopwatch revealClock = new();

    private bool usernameRequired;
    private string? savedAccountHandle;

    public event Action<string, string>? SignInRequested;
    public event Action? CreateRequested;
    public event Action? LinkRequested;
    public event Action? RecoveryRequested;
    public event Action? ResetPasswordRequested;
    public event Action? RetryStorageRequested;
    public event Action? LocalRecoveryRequested;
    public event Action? EraseDeviceRequested;
    public event Action? LinkAgainRequested;

    public void SetAvailability(bool hasLocalAccount, bool canSignIn, bool canCreate, string message,
        bool canLink = false, bool canRecover = false,
        bool hasLocalVault = false, bool canRetryStorage = false, bool canOpenLocalRecovery = false,
        bool showAccountName = false, string? accountHandle = null, bool showRelink = false)
    {
        savedAccountHandle = accountHandle;
        usernameRequired = hasLocalAccount && showAccountName;
        bool isGuest = !hasLocalAccount && !showRelink;
        bool isBareUnlock = hasLocalAccount && !showRelink && !showAccountName;
        Heading.Text = showRelink
            ? "Device removed"
            : hasLocalAccount
                ? (showAccountName ? "Sign in" : "")
                : "Do you believe in security?";
        Heading.IsVisible = !isBareUnlock;
        Heading.FontSize = isGuest ? 19 : 22;
        Heading.FontWeight = isGuest ? Avalonia.Media.FontWeight.Medium : Avalonia.Media.FontWeight.SemiBold;
        Heading.Foreground = isGuest ? Palette.Secondary : Palette.Primary;
        TaglineAccent.IsVisible = isGuest;
        SignInPanel.IsVisible = hasLocalAccount;
        GuestPanel.IsVisible = isGuest;
        LocalVaultNotice.Text = !hasLocalAccount && hasLocalVault && !showRelink
            ? "Saved account on this device"
            : "";
        LocalVaultNotice.IsVisible = !string.IsNullOrWhiteSpace(LocalVaultNotice.Text);
        LocalVaultBadge.IsVisible = LocalVaultNotice.IsVisible;
        AccessNotice.Text = message;
        AccessNotice.IsVisible = !string.IsNullOrWhiteSpace(message);

        bool enabled = hasLocalAccount ? canSignIn : canCreate;
        SignInButton.Content = usernameRequired ? "Sign in" : "Unlock";
        SignInButton.IsVisible = !showRelink || hasLocalAccount;
        SignInButton.IsEnabled = enabled;
        UsernameBox.IsVisible = usernameRequired;
        UsernameBox.IsEnabled = enabled && usernameRequired;
        if (usernameRequired && !string.IsNullOrWhiteSpace(accountHandle))
            UsernameBox.Text = accountHandle;
        else if (!usernameRequired)
            UsernameBox.Text = "";
        PasswordRow.IsVisible = !showRelink;
        PasswordBox.IsEnabled = enabled;
        RevealButton.IsEnabled = enabled;
        ResetPasswordButton.IsVisible = hasLocalAccount && !showRelink;
        ResetPasswordButton.IsEnabled = enabled;
        LinkAgainButton.IsVisible = showRelink && canLink;
        LinkAgainButton.IsEnabled = showRelink && canLink;
        EraseDeviceButton.IsVisible = hasLocalVault;
        EraseDeviceButton.IsEnabled = hasLocalVault;
        AccountActionsPanel.IsVisible = LinkAgainButton.IsVisible || EraseDeviceButton.IsVisible;
        CreateButton.IsEnabled = canCreate;
        LinkButton.IsVisible = !hasLocalAccount;
        LinkButton.IsEnabled = canLink;
        RecoveryButton.IsVisible = false;
        RecoveryButton.IsEnabled = canRecover;

        RetryStorageButton.IsVisible = canRetryStorage;
        RetryStorageButton.IsEnabled = canRetryStorage;
        LocalRecoveryButton.IsVisible = canOpenLocalRecovery;
        LocalRecoveryButton.IsEnabled = canOpenLocalRecovery;
        LocalRecoveryPanel.IsVisible = canRetryStorage || canOpenLocalRecovery;

        SignInError.IsVisible = false;
        SignInError.Text = "";
        if (hasLocalAccount) ClearPassword();
    }

    internal void SetSavedAccountHandle(string? accountHandle, bool showAccountName)
    {
        savedAccountHandle = accountHandle;
        if (usernameRequired && showAccountName && !string.IsNullOrWhiteSpace(accountHandle))
            UsernameBox.Text = accountHandle;
    }

    public LoginView()
    {
        InitializeComponent();
        TextInputOptions.SetShowSuggestions(UsernameBox, false);
        TextInputOptions.SetAutoCapitalization(UsernameBox, false);
        TextInputOptions.SetIsSensitive(PasswordBox, true);
        TextInputOptions.SetShowSuggestions(PasswordBox, false);
        TextInputOptions.SetAutoCapitalization(PasswordBox, false);
        UpdateRevealButton();
        PasswordBox.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.RevealPasswordProperty) UpdateRevealButton();
        };
        PasswordBox.LostFocus += (_, _) => PasswordBox.RevealPassword = false;

        SignInButton.Click += (_, _) => Submit();
        CreateButton.Click += (_, _) => CreateRequested?.Invoke();
        LinkButton.Click += (_, _) => LinkRequested?.Invoke();
        RecoveryButton.Click += (_, _) => RecoveryRequested?.Invoke();
        ResetPasswordButton.Click += (_, _) => ResetPasswordRequested?.Invoke();
        RetryStorageButton.Click += (_, _) => RetryStorageRequested?.Invoke();
        LocalRecoveryButton.Click += (_, _) => LocalRecoveryRequested?.Invoke();
        EraseDeviceButton.Click += (_, _) => EraseDeviceRequested?.Invoke();
        LinkAgainButton.Click += (_, _) => LinkAgainRequested?.Invoke();
        RevealButton.Click += (_, _) =>
        {
            if (PasswordBox.IsFocused || PasswordBox.Focus())
                PasswordBox.RevealPassword = !PasswordBox.RevealPassword;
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
        AttachedToVisualTree += (_, _) => LoadArtwork();
        DetachedFromVisualTree += (_, _) =>
        {
            if (revealTimer is not null) Skip();
            artworkLoad?.Cancel();
            artworkLoad = null;
            ReleaseArtwork();
        };
    }

    private void UpdateRevealButton()
    {
        bool revealed = PasswordBox.RevealPassword;
        RevealButton.Content = Icons.Stroke(revealed ? Icons.EyeOff : Icons.Eye, 18, Palette.Secondary);
        string label = revealed ? "Hide password" : "Show password";
        AutomationProperties.SetName(RevealButton, label);
        ToolTip.SetTip(RevealButton, label);
    }

    private void ClearPassword()
    {
        PasswordBox.Text = "";
        PasswordBox.RevealPassword = false;
    }

    private void Submit()
    {
        string username = usernameRequired ? (UsernameBox.Text?.Trim() ?? "") : "";
        string password = PasswordBox.Text ?? "";
        if (password.Length == 0 || (usernameRequired && username.Length == 0))
        {
            ShowError(usernameRequired ? "Enter your username and password." : "Enter your password.");
            return;
        }
        if (usernameRequired)
        {
            try { HandleRules.NormalizeAndValidate(username); }
            catch (ArgumentException)
            {
                ShowError("That username or password is incorrect.");
                ClearPassword();
                return;
            }
        }
        AccountPasswordCheck check = AccountPassword.Validate(password);
        if (!check.IsValid)
        {
            ShowError(usernameRequired ? "That username or password is incorrect." : "Incorrect password.");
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
        WideFade.IsVisible = !narrow;
        CompactFade.IsVisible = narrow;
        Form.Margin = narrow ? new Thickness(24, 16, 24, 36) : new Thickness(36, 44);
        LoadArtwork();
    }

    private void LoadArtwork()
    {
        if (!this.IsAttachedToVisualTree() || compact is not { } narrow) return;
        artworkLoad?.Cancel();
        artworkLoad = null;
        if (loadedCompactArtwork == narrow) return;

        var cancellation = new CancellationTokenSource();
        artworkLoad = cancellation;
        _ = LoadArtworkAsync(narrow, cancellation);
    }

    private async Task LoadArtworkAsync(bool narrow, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        Bitmap? decoded = null;
        try
        {
            decoded = await Task.Run(() =>
            {
                string name = narrow ? "wolf-login-compact.jpg" : "wolf-login.jpg";
                using var stream = AssetLoader.Open(new Uri($"avares://Yinwyr/Assets/{name}"));
                return new Bitmap(stream);
            }, token);
            if (token.IsCancellationRequested || !ReferenceEquals(artworkLoad, cancellation)) return;

            ReleaseArtwork();
            Hero.Source = decoded;
            decoded = null;
            loadedCompactArtwork = narrow;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException)
        {
            Trace.TraceWarning($"Could not load the login artwork ({ex.GetType().Name}).");
        }
        finally
        {
            decoded?.Dispose();
            if (ReferenceEquals(artworkLoad, cancellation)) artworkLoad = null;
            cancellation.Dispose();
        }
    }

    private void ReleaseArtwork()
    {
        var artwork = Hero.Source as Bitmap;
        Hero.Source = null;
        loadedCompactArtwork = null;
        artwork?.Dispose();
    }
}
