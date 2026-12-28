using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using System.Security.Cryptography;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

internal sealed class SettingsPane : UserControl
{
    private static readonly IBrush CanvasBrush = Palette.Canvas;
    private static readonly IBrush ChromeBrush = Palette.Chrome;
    private static readonly IBrush PanelBrush = Palette.Panel;
    private static readonly IBrush RaisedBrush = Palette.Raised;
    private static readonly IBrush DividerBrush = Palette.Divider;
    private static readonly IBrush StrokeBrush = Palette.Stroke;
    private static readonly IBrush PrimaryBrush = Palette.Primary;
    private static readonly IBrush SecondaryBrush = Palette.Secondary;
    private static readonly IBrush MutedBrush = Palette.Muted;

    private readonly Button backButton;
    private readonly TextBlock headerTitle;
    private readonly StackPanel body;

    private WorkspaceSnapshot snapshot = WorkspaceSnapshot.Empty;
    private SettingsSection currentSection = SettingsSection.Account;
    private double textScale = 1.0;
    private bool enterSends = true;
    private bool reduceMotion;
    private string theme = UiTheme.Obsidian;
    private bool notificationEnabled = true;
    private bool notificationSound = true;
    private bool notificationShowPreview = true;
    private bool desktopTrayAvailable;
    private bool keepInTrayOnClose = true;
    private bool startWithWindows;
    private bool callRingtoneEnabled = true;
    private bool callCuesEnabled = true;
    private bool notificationsAvailable;
    private bool notificationPermissionRequired;
    private bool notificationPermissionGranted = true;
    private PrivacyPreferences privacy = new(AppLockMode.Normal, false);
    private bool privacyConfigurable;
    private bool downloadVerificationAvailable;
    private bool serviceAvailable;
    private LocalProfile localProfile = new(null, null);
    private WriteableBitmap? localAvatarBitmap;
    private string? pendingLocalDisplayName;
    private bool deviceRemoved;
    private bool wallpaperAvailable;
    internal string? PendingLocalDisplayName => pendingLocalDisplayName;
    internal WriteableBitmap? LocalAvatarBitmap => localAvatarBitmap;
    internal LocalProfile CurrentLocalProfile => localProfile;
    internal void SetLocalWorkspace() { }
    internal void SetWallpaperAvailable(bool value)
    {
        if (wallpaperAvailable == value) return;
        wallpaperAvailable = value;
        if (currentSection == SettingsSection.Appearance) Rebuild();
    }
    internal bool NotificationsEnabled => notificationEnabled;
    internal bool NotificationSoundEnabled => notificationSound;
    internal bool NotificationShowPreview => notificationShowPreview;
    internal bool NotificationsAvailable => notificationsAvailable;

    internal void SetDeviceRemoved(bool removed)
    {
        if (deviceRemoved == removed) return;
        deviceRemoved = removed;
        if (currentSection is SettingsSection.Account or SettingsSection.Devices) Rebuild();
    }

    internal void SetNotifications(bool enabled, bool sound, bool showPreview)
    {
        notificationEnabled = enabled;
        notificationSound = sound;
        notificationShowPreview = showPreview;
        if (currentSection == SettingsSection.Notifications) Rebuild();
    }

    internal void SetNotificationsAvailable(bool available)
    {
        if (notificationsAvailable == available) return;
        notificationsAvailable = available;
        if (currentSection == SettingsSection.Notifications) Rebuild();
    }

    internal void SetNotificationPermissionState(bool required, bool granted)
    {
        if (notificationPermissionRequired == required && notificationPermissionGranted == granted) return;
        notificationPermissionRequired = required;
        notificationPermissionGranted = granted;
        if (currentSection == SettingsSection.Notifications) Rebuild();
    }

    internal void SetPrivacyState(PrivacyPreferences preferences, bool configurable, bool verificationAvailable)
    {
        if (privacy == preferences && privacyConfigurable == configurable &&
            downloadVerificationAvailable == verificationAvailable) return;
        privacy = preferences;
        privacyConfigurable = configurable;
        downloadVerificationAvailable = verificationAvailable;
        if (currentSection is SettingsSection.Privacy or SettingsSection.Account) Rebuild();
    }

    private bool serviceAuthenticated;
    private bool serviceConnected = true;
    private bool signInNeeded;
    private LocalStorageUsage? storageUsage;

    public void SetServiceAccess(bool available, bool authenticated, bool connected = true, bool signInNeeded = false, bool deviceRemoved = false)
    {
        authenticated = available && authenticated;
        signInNeeded = available && signInNeeded;
        deviceRemoved = available && deviceRemoved;
        if (serviceAvailable == available && serviceAuthenticated == authenticated &&
            serviceConnected == connected && this.signInNeeded == signInNeeded && this.deviceRemoved == deviceRemoved) return;
        serviceAvailable = available;
        serviceAuthenticated = authenticated;
        serviceConnected = connected;
        this.signInNeeded = signInNeeded;
        this.deviceRemoved = deviceRemoved;
        if (currentSection is SettingsSection.Account or SettingsSection.Devices or SettingsSection.Privacy) Rebuild();
    }

    internal void SetConnectionState(bool connected)
    {
        if (serviceConnected == connected) return;
        serviceConnected = connected;
        // Single top Offline indicator handles connectivity; Account stays clean.
        if (currentSection == SettingsSection.Account) Rebuild();
    }

    // Reads the signed account state on this device; null when there is no account to read.
    internal Func<bool?>? FindableReader { get; set; }
    internal event Action<bool>? FindableRequested;

    internal void RefreshPrivacy()
    {
        if (currentSection is SettingsSection.Privacy or SettingsSection.Account) Rebuild();
    }

    public event Action? SignInRequested;
    public event Action? SignOutRequested;
    public event Action? DeleteAccountRequested;
    public event Action? EraseDeviceRequested;
    public event Action? LinkDeviceRequested;
    public event Action? JoinOwnerGroupRequested;
    public event Action<string>? RevokeDeviceRequested;
    public event Action<string>? UnblockContactRequested;

    public event Action? BackRequested;
    public event Action? LockRequested;
    internal event Action<AppLockMode>? LockModeRequested;
    internal event Action? ChangePinRequested;
    internal event Action<bool>? ScreenProtectionRequested;
    internal event Action<bool>? CleanMediaMetadataRequested;
    internal event Action<bool>? DownloadVerificationRequested;
    internal event Action<bool>? ShowAccountNameOnLockScreenRequested;
    internal event Action<OnlineStatusVisibility>? OnlineStatusVisibilityRequested;
    internal event Action<bool>? TypingIndicatorsRequested;
    internal event Action<bool>? GroupTypingIndicatorsRequested;
    internal event Action<double, bool, bool, string>? PreferencesChanged;
    internal event Action<bool, bool>? DesktopBehaviorChanged;
    internal event Action? ChatWallpaperRequested;

    internal void SetDesktopBehavior(bool available, bool closeToTray, bool launchAtStartup)
    {
        desktopTrayAvailable = available;
        keepInTrayOnClose = closeToTray;
        startWithWindows = launchAtStartup;
        if (currentSection == SettingsSection.Appearance) Rebuild();
    }
    internal event Action<bool, bool, bool>? NotificationSettingsChanged;
    internal event Action<bool, bool>? SoundSettingsChanged;
    internal void SetSoundSettings(bool callRingtone, bool callCues)
    {
        callRingtoneEnabled = callRingtone;
        callCuesEnabled = callCues;
        if (currentSection == SettingsSection.Notifications) Rebuild();
    }
    internal event Action? OpenNotificationSettingsRequested;
    public event Action? ClearDownloadsRequested;
    internal event Action? EditProfileRequested;
#pragma warning disable CS0067
    internal event Action<string?>? LocalProfileDisplayNameRequested;
    internal event Action? LocalProfileAvatarRequested;
    internal event Action? LocalProfileAvatarRemoveRequested;
#pragma warning restore CS0067

    internal void SetLocalProfile(LocalProfile profile)
    {
        if (localProfile.AvatarImage is { } oldImage && !ReferenceEquals(oldImage, profile.AvatarImage))
            CryptographicOperations.ZeroMemory(oldImage);
        if (localAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(localAvatarBitmap);
        localAvatarBitmap = null;
        localProfile = profile;
        pendingLocalDisplayName = null;
        if (currentSection == SettingsSection.Account) Rebuild();
    }

    internal void SetStorageUsage(LocalStorageUsage? usage)
    {
        storageUsage = usage;
        if (currentSection == SettingsSection.Storage) Rebuild();
    }

    public SettingsPane()
    {
        Background = CanvasBrush;

        backButton = new Button { Content = Icons.Stroke(Icons.ChevronLeft, 18, SecondaryBrush) };
        backButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(backButton, "Back");
        ToolTip.SetTip(backButton, "Back");
        backButton.Click += (_, _) => BackRequested?.Invoke();

        headerTitle = new TextBlock
        {
            Text = "Settings",
            FontSize = 16,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(16, 12)
        };
        headerGrid.Children.Add(backButton);
        Grid.SetColumn(headerTitle, 1);
        headerGrid.Children.Add(headerTitle);

        var header = new Border
        {
            Background = ChromeBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            MinHeight = 58,
            Child = headerGrid
        };

        body = new StackPanel
        {
            MaxWidth = 520,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Spacing = 14,
            Margin = new Thickness(28, 28, 28, 40)
        };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };

        scroll.SizeChanged += (_, e) =>
        {
            body.HorizontalAlignment = HorizontalAlignment.Left;
            body.Width = Math.Clamp(e.NewSize.Width - 56, 0, 520);
        };
        var root = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { header, scroll }
        };
        Grid.SetRow(scroll, 1);
        Content = root;
        AttachedToVisualTree += (_, _) => UiTextScale.Apply(this, textScale);
    }

    public void ShowSection(
        SettingsSection section,
        WorkspaceSnapshot workspace,
        bool compact,
        double currentTextScale,
        bool currentEnterSends,
        bool currentReduceMotion,
        string currentTheme)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
        long allocated = GC.GetAllocatedBytesForCurrentThread();
#endif
        if (section != SettingsSection.Account)
        {
            pendingLocalDisplayName = null;
        }
        currentSection = section;
        snapshot = workspace;
        textScale = currentTextScale;
        enterSends = currentEnterSends;
        reduceMotion = currentReduceMotion;
        theme = UiTheme.Normalize(currentTheme);

        backButton.IsVisible = compact;
        headerTitle.Text = SectionTitle(section);
        Rebuild();
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("settings-section-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()),
            GC.GetAllocatedBytesForCurrentThread() - allocated);
#endif
    }

    internal void ClearPrivateText()
    {
        snapshot = WorkspaceSnapshot.Empty;
        storageUsage = null;
        notificationEnabled = notificationSound = notificationsAvailable = false;
        callRingtoneEnabled = callCuesEnabled = true;
        notificationShowPreview = true;
        notificationPermissionRequired = false;
        notificationPermissionGranted = true;
        privacy = new(AppLockMode.Normal, false);
        privacyConfigurable = downloadVerificationAvailable = false;
        serviceAvailable = serviceAuthenticated = false;
        serviceConnected = true;
        signInNeeded = false;
        deviceRemoved = false;
        pendingLocalDisplayName = null;
        if (localProfile.AvatarImage is { } oldImage) CryptographicOperations.ZeroMemory(oldImage);
        localProfile = new LocalProfile(null, null);
        if (localAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(localAvatarBitmap);
        localAvatarBitmap = null;
        body.Children.Clear();
    }

    public void SetCompactMode(bool compact) => backButton.IsVisible = compact;

    public static string SectionTitle(SettingsSection section) => section switch
    {
        SettingsSection.Account => "Account",
        SettingsSection.Privacy => "Privacy",
        SettingsSection.Devices => "Devices",
        SettingsSection.CloudSync => "Online sync",
        SettingsSection.Notifications => "Notifications & sounds",
        SettingsSection.Appearance => "Appearance",
        SettingsSection.Storage => "Storage",
        SettingsSection.About => "About",
        _ => "Settings"
    };

    private void Rebuild()
    {
        body.Children.Clear();
        switch (currentSection)
        {
            case SettingsSection.Account:
                BuildAccount();
                break;
            case SettingsSection.Privacy:
                BuildPrivacy();
                break;
            case SettingsSection.Devices:
                BuildDevices();
                break;
            case SettingsSection.CloudSync:
                BuildCloudSync();
                break;
            case SettingsSection.Notifications:
                BuildNotifications();
                break;
            case SettingsSection.Appearance:
                BuildAppearance();
                break;
            case SettingsSection.Storage:
                BuildStorage();
                break;
            case SettingsSection.About:
                BuildAbout();
                break;
        }
        if (this.IsAttachedToVisualTree()) UiTextScale.Apply(this, textScale);
    }

    private void BuildAccount()
    {
        if (string.IsNullOrWhiteSpace(snapshot.AccountHandle))
        {
            body.Children.Add(new TextBlock
            {
                Text = "Not signed in",
                FontSize = 20,
                FontWeight = FontWeight.SemiBold,
                Foreground = PrimaryBrush
            });
            return;
        }

        bool hideProfileDetails = localProfile.Visibility == ProfileVisibility.Nobody;
        string resolvedName = string.IsNullOrWhiteSpace(localProfile.DisplayNameOverride)
            ? (string.IsNullOrWhiteSpace(snapshot.AccountDisplayName) ? snapshot.AccountHandle : snapshot.AccountDisplayName)
            : localProfile.DisplayNameOverride;
        string shownTitle = hideProfileDetails ? "@" + snapshot.AccountHandle : resolvedName;
        string initials = AvatarVisual.Initials(resolvedName, snapshot.AccountHandle);
        string identity = snapshot.AccountId ?? snapshot.AccountHandle;

        WriteableBitmap? shownAvatar = null;
        if (!hideProfileDetails)
        {
            if (localAvatarBitmap is null && localProfile.AvatarImage is { Length: > 0 } avatarBytes)
            {
                try
                {
                    using var decoded = AttachmentImageDecoder.DecodeThumbnail(avatarBytes, CancellationToken.None, 256);
                    localAvatarBitmap = AttachmentBitmap.Create(decoded);
                }
                catch (Exception ex) when (ex is InvalidDataException or ArgumentException or InvalidOperationException or IOException)
                {
                    localAvatarBitmap = null;
                }
            }
            shownAvatar = localAvatarBitmap;
        }

        Control avatarContent = shownAvatar is { } avatarBitmap
            ? new Image { Source = avatarBitmap, Stretch = Stretch.UniformToFill }
            : new TextBlock
            {
                Text = hideProfileDetails ? "@" : initials,
                FontSize = hideProfileDetails ? 32 : 34,
                FontWeight = FontWeight.SemiBold,
                Foreground = AvatarVisual.Foreground(identity),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
        var avatarCircle = new Border
        {
            Width = 88,
            Height = 88,
            CornerRadius = new CornerRadius(44),
            Background = AvatarVisual.Background(identity),
            ClipToBounds = true,
            Child = avatarContent
        };
        var penBadge = new Border
        {
            Width = 28,
            Height = 28,
            CornerRadius = new CornerRadius(14),
            Background = PrimaryBrush,
            BorderBrush = CanvasBrush,
            BorderThickness = new Thickness(2.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = Icons.Stroke(Icons.Edit, 13.5, CanvasBrush, 2.1)
        };
        var avatarGrid = new Grid
        {
            Width = 92,
            Height = 92,
            Children = { avatarCircle, penBadge }
        };
        var avatarTrigger = new Button
        {
            Content = avatarGrid,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Left,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        AutomationProperties.SetName(avatarTrigger, $"{shownTitle} avatar");
        avatarTrigger.Click += (_, _) => EditProfileRequested?.Invoke();

        var identityStack = new StackPanel
        {
            Spacing = 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = shownTitle,
                    FontSize = 22,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = PrimaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
            }
        };
        if (!hideProfileDetails)
        {
            identityStack.Children.Add(new TextBlock
            {
                Text = $"@{snapshot.AccountHandle}",
                FontSize = 14,
                Foreground = SecondaryBrush
            });
        }

        var heroRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 18,
            Children = { avatarTrigger, identityStack }
        };
        Grid.SetColumn(identityStack, 1);

        var editProfileBtn = IconActionButton("Edit profile", Icons.Edit, () => EditProfileRequested?.Invoke(), compactPill: true);
        AutomationProperties.SetName(editProfileBtn, "Edit profile");

        var heroSection = new StackPanel
        {
            Spacing = 14,
            Margin = new Thickness(0, 4, 0, 10),
            Children = { heroRow, editProfileBtn }
        };
        body.Children.Add(heroSection);

        bool isApproving = snapshot.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice);
        bool pinOn = privacy.LockMode == AppLockMode.Pin && privacy.HasPin;

        if (deviceRemoved)
        {
            body.Children.Add(Note("This device was removed from your account."));
            body.Children.Add(IconActionButton("Link this device again", Icons.QrCode, () => LinkDeviceRequested?.Invoke(), primary: true));
        }
        else if (serviceAvailable && signInNeeded && serviceConnected)
        {
            body.Children.Add(IconActionButton("Sign in again", Icons.Key, () => SignInRequested?.Invoke(), primary: true));
        }

        var actionsList = new StackPanel
        {
            Spacing = 10,
            Margin = new Thickness(0, 8, 0, 0)
        };
        if (pinOn && !deviceRemoved)
            actionsList.Children.Add(IconActionButton("Lock now", Icons.Lock, () => LockRequested?.Invoke()));
        actionsList.Children.Add(IconActionButton("Sign out", Icons.SignOut, () => SignOutRequested?.Invoke()));
        body.Children.Add(actionsList);

        body.Children.Add(new Border
        {
            Height = 1,
            Background = DividerBrush,
            Margin = new Thickness(0, 18, 0, 6)
        });

        var dangerList = new StackPanel { Spacing = 10 };
        dangerList.Children.Add(IconActionButton(AccountHost.EraseDeviceButtonText, Icons.Trash, () => EraseDeviceRequested?.Invoke(), danger: true));
        dangerList.Children.Add(Note("Removes chats and files from this device. Your account stays."));
        if (isApproving && !deviceRemoved)
        {
            dangerList.Children.Add(IconActionButton(AccountHost.DeleteAccountActionText, Icons.Trash, () => DeleteAccountRequested?.Invoke(), danger: true));
            dangerList.Children.Add(Note("Closes your account and removes data on this device."));
        }
        body.Children.Add(dangerList);
    }

    private Button IconActionButton(string text, string iconPath, Action action, bool primary = false, bool danger = false, bool compactPill = false)
    {
        IBrush fg = primary ? Palette.PrimaryInk : danger ? Brushes.White : PrimaryBrush;
        var label = new TextBlock
        {
            Text = text,
            FontSize = 14.5,
            FontWeight = FontWeight.Medium,
            Foreground = fg,
            VerticalAlignment = VerticalAlignment.Center
        };
        var content = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            HorizontalAlignment = compactPill ? HorizontalAlignment.Center : HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Icons.Stroke(iconPath, 17, fg, 2.0),
                label
            }
        };
        var btn = new Button
        {
            Content = content,
            HorizontalAlignment = OperatingSystem.IsAndroid() || backButton.IsVisible
                ? (compactPill ? HorizontalAlignment.Left : HorizontalAlignment.Stretch)
                : HorizontalAlignment.Left,
            MinWidth = compactPill ? 0 : (OperatingSystem.IsAndroid() || backButton.IsVisible ? 0 : 220),
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 42,
            Padding = new Thickness(16, 10),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        btn.Classes.Add(danger ? "danger" : primary ? "primary" : "secondary");
        AutomationProperties.SetName(btn, text);
        btn.Click += (_, _) => action();
        return btn;
    }

    private Button ActionButton(string text, Action action, bool primary = false, bool danger = false)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = OperatingSystem.IsAndroid() || backButton.IsVisible ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            MinWidth = OperatingSystem.IsAndroid() || backButton.IsVisible ? 0 : 180,
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 40
        };
        button.Classes.Add(danger ? "danger" : primary ? "primary" : "secondary");
        AutomationProperties.SetName(button, text);
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text,
        FontSize = 13,
        LineHeight = 19,
        Foreground = MutedBrush,
        TextWrapping = TextWrapping.Wrap
    };

    private void BuildPrivacy()
    {
        bool pinOn = privacy.LockMode == AppLockMode.Pin && privacy.HasPin;
        var pinToggle = new ToggleSwitch
        {
            IsChecked = pinOn, OnContent = "", OffContent = "", IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(pinToggle, "PIN lock");
        pinToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = pinToggle.IsChecked == true;
            if (on != pinOn) LockModeRequested?.Invoke(on ? AppLockMode.Pin : AppLockMode.Normal);
        };
        body.Children.Add(SettingRow("PIN lock", pinToggle));
        if (pinOn)
        {
            var pinActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            pinActions.Children.Add(ActionButton("Change PIN", () => ChangePinRequested?.Invoke()));
            if (privacyConfigurable)
                pinActions.Children.Add(ActionButton("Lock now", () => LockRequested?.Invoke()));
            body.Children.Add(pinActions);
        }

        var screenToggle = new ToggleSwitch
        {
            IsChecked = privacy.ProtectScreenContent, OnContent = "", OffContent = "", IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(screenToggle, "Screen protection (this device)");
        screenToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = screenToggle.IsChecked == true;
            if (on != privacy.ProtectScreenContent) ScreenProtectionRequested?.Invoke(on);
        };
        body.Children.Add(SettingRow("Screen protection (this device)", screenToggle));

        var cleanMetadataToggle = new ToggleSwitch
        {
            IsChecked = privacy.CleanMediaMetadata, OnContent = "", OffContent = "",
            IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(cleanMetadataToggle, "Clean media metadata");
        cleanMetadataToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = cleanMetadataToggle.IsChecked == true;
            if (on != privacy.CleanMediaMetadata) CleanMediaMetadataRequested?.Invoke(on);
        };
        body.Children.Add(SettingRow("Clean media metadata", cleanMetadataToggle,
            "Removes details like location from JPEG, PNG and WebP photos you send."));

        var showNameOnLockToggle = new ToggleSwitch
        {
            IsChecked = privacy.ShowAccountNameOnLockScreen, OnContent = "", OffContent = "", IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(showNameOnLockToggle, "Show username on lock screen");
        showNameOnLockToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = showNameOnLockToggle.IsChecked == true;
            if (on != privacy.ShowAccountNameOnLockScreen) ShowAccountNameOnLockScreenRequested?.Invoke(on);
        };
        body.Children.Add(SettingRow("Show username on PIN screen", showNameOnLockToggle));

        var onlineCombo = new ComboBox
        {
            ItemsSource = new[] { "Friends only", "Everyone", "Nobody" },
            SelectedIndex = privacy.OnlineStatusVisibility switch
            {
                OnlineStatusVisibility.Everyone => 1,
                OnlineStatusVisibility.Nobody => 2,
                _ => 0
            },
            MinWidth = 140,
            IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(onlineCombo, "Online status");
        onlineCombo.SelectionChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            var picked = onlineCombo.SelectedIndex switch
            {
                1 => OnlineStatusVisibility.Everyone,
                2 => OnlineStatusVisibility.Nobody,
                _ => OnlineStatusVisibility.FriendsOnly
            };
            if (picked != privacy.OnlineStatusVisibility) OnlineStatusVisibilityRequested?.Invoke(picked);
        };
        body.Children.Add(SettingRow("Online status", onlineCombo));

        var typingToggle = new ToggleSwitch
        {
            IsChecked = privacy.ShowTypingIndicators, OnContent = "", OffContent = "", IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(typingToggle, "Typing indicators");
        typingToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = typingToggle.IsChecked == true;
            if (on != privacy.ShowTypingIndicators) TypingIndicatorsRequested?.Invoke(on);
        };
        body.Children.Add(SettingRow("Typing indicators", typingToggle));

        if (AccountLifecycle.GroupTypingAvailable)
        {
            var groupTypingToggle = new ToggleSwitch
            {
                IsChecked = privacy.ShowGroupTypingIndicators,
                OnContent = "",
                OffContent = "",
                IsEnabled = privacyConfigurable && privacy.ShowTypingIndicators
            };
            AutomationProperties.SetName(groupTypingToggle, "Typing in groups");
            groupTypingToggle.IsCheckedChanged += (_, _) =>
            {
                if (!groupTypingToggle.IsEnabled) return;
                bool on = groupTypingToggle.IsChecked == true;
                if (on != privacy.ShowGroupTypingIndicators) GroupTypingIndicatorsRequested?.Invoke(on);
            };
            body.Children.Add(SettingRow("Typing in groups", groupTypingToggle, "Visible to verified group members."));
        }

        if (serviceAuthenticated && FindableReader?.Invoke() is { } findable)
        {
            bool canChange = snapshot.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice);
            var findToggle = new ToggleSwitch { IsChecked = findable, OnContent = "", OffContent = "", IsEnabled = canChange };
            AutomationProperties.SetName(findToggle, "Find me by username");
            findToggle.IsCheckedChanged += (_, _) =>
            {
                bool on = findToggle.IsChecked == true;
                if (on == findable) return;
                // The service has to accept the signed change first, so the switch moves when it has.
                findToggle.IsChecked = findable;
                FindableRequested?.Invoke(on);
            };
            body.Children.Add(SettingRow("Find me by username", findToggle));
            if (!canChange)
                body.Children.Add(Note("Approving device only."));
            else if (!findable)
                body.Children.Add(Note("Invite code only."));
        }

        var blocked = (snapshot.Blocked ?? snapshot.Friends.Where(f => f.Trust == FriendTrustState.Blocked))
            .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase).ToList();
        if (blocked.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "Blocked contacts", FontSize = 14, FontWeight = FontWeight.SemiBold,
                Foreground = PrimaryBrush, Margin = new Thickness(0, 10, 0, 0)
            });
            foreach (var contact in blocked)
            {
                var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10, MinHeight = 48 };
                var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center, Spacing = 2 };
                info.Children.Add(new TextBlock
                {
                    Text = contact.DisplayName, FontSize = 14, Foreground = PrimaryBrush,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                info.Children.Add(Note("@" + contact.Handle));
                row.Children.Add(info);
                var unblock = new Button
                {
                    Content = "Unblock", MinHeight = OperatingSystem.IsAndroid() ? 48 : 36,
                    VerticalAlignment = VerticalAlignment.Center
                };
                unblock.Classes.Add("secondary");
                AutomationProperties.SetName(unblock, $"Unblock {contact.DisplayName}");
                string blockedId = contact.Id;
                unblock.Click += (_, _) => UnblockContactRequested?.Invoke(blockedId);
                Grid.SetColumn(unblock, 1);
                row.Children.Add(unblock);
                body.Children.Add(row);
            }
        }

        if (!downloadVerificationAvailable && !privacy.VerifyDownloads) return;
        var downloadToggle = new ToggleSwitch
        {
            IsChecked = privacy.VerifyDownloads, OnContent = "", OffContent = "", IsEnabled = downloadVerificationAvailable
        };
        const string downloadLabel = "Verify downloads";
        AutomationProperties.SetName(downloadToggle, downloadLabel);
        downloadToggle.IsCheckedChanged += (_, _) =>
        {
            bool enabled = downloadToggle.IsChecked == true;
            if (!downloadVerificationAvailable || enabled == privacy.VerifyDownloads) return;
            downloadToggle.IsChecked = privacy.VerifyDownloads;
            DownloadVerificationRequested?.Invoke(enabled);
        };
        body.Children.Add(SettingRow(downloadLabel, downloadToggle,
            "Ask for device verification before saving an unencrypted copy outside YINWYR."));
    }

    private void BuildDevices()
    {
        var list = new StackPanel { Spacing = 6 };
        if (deviceRemoved)
        {
            list.Children.Add(Note("This device was removed from your account."));
            list.Children.Add(IconActionButton("Link this device again", Icons.QrCode, () => LinkDeviceRequested?.Invoke(), primary: true));
            body.Children.Add(list);
            return;
        }

        bool canManage = AccountAvailability.CanLinkDevices && serviceAuthenticated &&
            snapshot.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice);
        if (snapshot.Devices.Count == 0)
            list.Children.Add(Note("No linked devices"));
        foreach (var d in snapshot.Devices.OrderByDescending(d => d.IsCurrentDevice))
        {
            var row = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 12, MinHeight = 60, Margin = new Thickness(0, 3)
            };
            row.Children.Add(new Border
            {
                Width = 42, Height = 42, CornerRadius = new CornerRadius(12),
                Background = RaisedBrush, VerticalAlignment = VerticalAlignment.Center,
                Child = Icons.Stroke(Icons.Devices, 21, SecondaryBrush)
            });
            var details = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
            details.Children.Add(new TextBlock
            {
                Text = d.Label, FontSize = 15, FontWeight = FontWeight.Medium,
                Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap
            });
            var status = d.PendingRemoval ? "Removal pending" :
                d.IsCurrentDevice ? (d.IsApprovingDevice ? "This device · Approving device" : "This device") :
                d.IsApprovingDevice ? "Approving device" : "Linked";
            details.Children.Add(Note(status));
            if (d.IsApprovingDevice && !d.PendingRemoval)
                details.Children.Add(Note("Can approve new devices, remove linked devices and delete the account."));
            Grid.SetColumn(details, 1);
            row.Children.Add(details);
            var arrow = new ContentControl
            {
                Content = Icons.Stroke(Icons.ChevronDown, 16, SecondaryBrush),
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(arrow, 2);
            row.Children.Add(arrow);

            var activity = new StackPanel
            {
                IsVisible = false, Spacing = 6, Margin = new Thickness(54, 0, 0, 12),
                Children = { Note($"Added {d.AddedDate}") }
            };
            if (!string.IsNullOrWhiteSpace(d.LastChecked) &&
                !string.Equals(d.LastChecked, "Not checked", StringComparison.OrdinalIgnoreCase))
                activity.Children.Add(Note($"Last checked {d.LastChecked}"));
            var expand = new Button { Content = row, MinHeight = 64 };
            expand.Classes.Add("list-row");
            AutomationProperties.SetName(expand, $"{d.Label}, {status}. Show details");
            expand.Click += (_, _) =>
            {
                activity.IsVisible = !activity.IsVisible;
                arrow.Content = Icons.Stroke(activity.IsVisible ? Icons.ChevronUp : Icons.ChevronDown, 16, SecondaryBrush);
                AutomationProperties.SetName(expand, $"{d.Label}, {status}. {(activity.IsVisible ? "Hide" : "Show")} details");
            };
            if (canManage && !d.IsCurrentDevice && !d.PendingRemoval)
            {
                var remove = new Button { Content = "Remove device", HorizontalAlignment = HorizontalAlignment.Left, MinHeight = 44 };
                remove.Classes.Add("secondary");
                AutomationProperties.SetName(remove, $"Remove {d.Label}");
                remove.Click += (_, _) => RevokeDeviceRequested?.Invoke(d.Id);
                activity.Children.Add(remove);
            }
            list.Children.Add(expand);
            list.Children.Add(activity);
            list.Children.Add(new Border { Height = 1, Background = DividerBrush });
        }

        if (AccountAvailability.CanLinkDevices && serviceAuthenticated &&
            snapshot.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice))
        {
            list.Children.Add(IconActionButton("Link a device", Icons.QrCode, () => LinkDeviceRequested?.Invoke()));
        }
        if (AccountAvailability.CanLinkDevices && serviceAuthenticated &&
            snapshot.Devices.Any(d => d.IsCurrentDevice && !d.IsApprovingDevice))
        {
            list.Children.Add(IconActionButton("Finish linking this device", Icons.Devices, () => JoinOwnerGroupRequested?.Invoke()));
        }

        body.Children.Add(list);
    }

    private void BuildCloudSync()
    {
        if (snapshot.Devices.Count <= 1)
        {
            body.Children.Add(KeyValueRow("Online sync", "Off"));
            return;
        }
        var toggle = new ToggleSwitch
        {
            IsChecked = true,
            OnContent = "",
            OffContent = "",
            IsEnabled = false
        };
        AutomationProperties.SetName(toggle, "Online sync");
        body.Children.Add(SettingRow("Online sync", toggle));
        body.Children.Add(Note("Always on with multiple devices."));
    }

    private void BuildNotifications()
    {
        if (!notificationsAvailable)
        {
            body.Children.Add(KeyValueRow("Notifications", "Unavailable"));
            return;
        }

        var enable = new ToggleSwitch { IsChecked = notificationEnabled, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(enable, "Notifications");
        var sound = new ToggleSwitch
        {
            IsChecked = notificationSound, OnContent = "", OffContent = ""
        };
        AutomationProperties.SetName(sound, "Message sounds");
        var previews = new ToggleSwitch
        {
            IsChecked = notificationShowPreview, OnContent = "", OffContent = ""
        };
        AutomationProperties.SetName(previews, "Message previews");
        var soundRow = SettingRow("Message sounds", sound);
        var previewsRow = SettingRow("Message previews", previews);
        soundRow.IsVisible = notificationEnabled;
        previewsRow.IsVisible = notificationEnabled;
        enable.IsCheckedChanged += (_, _) =>
        {
            bool on = enable.IsChecked == true;
            notificationEnabled = on;
            soundRow.IsVisible = on;
            previewsRow.IsVisible = on;
            NotificationSettingsChanged?.Invoke(on, notificationSound, notificationShowPreview);
        };
        sound.IsCheckedChanged += (_, _) =>
        {
            notificationSound = sound.IsChecked == true;
            NotificationSettingsChanged?.Invoke(notificationEnabled, notificationSound, notificationShowPreview);
        };
        previews.IsCheckedChanged += (_, _) =>
        {
            notificationShowPreview = previews.IsChecked == true;
            NotificationSettingsChanged?.Invoke(notificationEnabled, notificationSound, notificationShowPreview);
        };

        body.Children.Add(SettingRow("Notifications", enable));
        body.Children.Add(soundRow);
        body.Children.Add(previewsRow);
        if (OperatingSystem.IsAndroid() && notificationPermissionRequired && !notificationPermissionGranted)
        {
            body.Children.Add(Note("Blocked in Android settings."));
            body.Children.Add(ActionButton("Open system settings", () => OpenNotificationSettingsRequested?.Invoke()));
        }

        var ringToggle = new ToggleSwitch { IsChecked = callRingtoneEnabled, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(ringToggle, "Call ringtone");
        ringToggle.IsCheckedChanged += (_, _) =>
        {
            callRingtoneEnabled = ringToggle.IsChecked == true;
            SoundSettingsChanged?.Invoke(callRingtoneEnabled, callCuesEnabled);
        };
        var cuesToggle = new ToggleSwitch { IsChecked = callCuesEnabled, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(cuesToggle, "Call connected and ended");
        cuesToggle.IsCheckedChanged += (_, _) =>
        {
            callCuesEnabled = cuesToggle.IsChecked == true;
            SoundSettingsChanged?.Invoke(callRingtoneEnabled, callCuesEnabled);
        };
        body.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 12, 0, 4) });
        body.Children.Add(SettingLabel("Sounds"));
        body.Children.Add(SettingRow("Call ringtone", ringToggle));
        body.Children.Add(SettingRow("Call connected & ended", cuesToggle));
    }

    private void BuildAppearance()
    {
        var themeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        themeRow.Children.Add(ThemePreset("Obsidian", UiTheme.Obsidian, theme == UiTheme.Obsidian,
            "#080808", "#111111", "#262626", "#F5F5F5", "#333333"));
        themeRow.Children.Add(ThemePreset("Snow", UiTheme.Snow, theme == UiTheme.Snow,
            "#F7F7F5", "#FFFFFF", "#FFFFFF", "#1A1A19", "#D4D4D0"));
        body.Children.Add(SettingLabel("Theme"));
        body.Children.Add(themeRow);
        if (wallpaperAvailable)
        {
            var wallpaper = new Button { Content = "Choose", Classes = { "secondary" }, MinHeight = 44 };
            AutomationProperties.SetName(wallpaper, "Chat wallpaper");
            wallpaper.Click += (_, _) => ChatWallpaperRequested?.Invoke();
            body.Children.Add(SettingRow("Chat wallpaper", wallpaper));
        }

        var enterToggle = new ToggleSwitch
        {
            IsChecked = enterSends,
            OnContent = "", OffContent = ""
        };
        AutomationProperties.SetName(enterToggle, "Enter to send");
        enterToggle.IsCheckedChanged += (_, _) =>
        {
            enterSends = enterToggle.IsChecked == true;
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion, theme);
        };

        var motionToggle = new ToggleSwitch
        {
            IsChecked = reduceMotion,
            OnContent = "", OffContent = ""
        };
        AutomationProperties.SetName(motionToggle, "Reduce motion");
        motionToggle.IsCheckedChanged += (_, _) =>
        {
            reduceMotion = motionToggle.IsChecked == true;
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion, theme);
        };

        var scaleButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (var (label, scale) in new[] { ("100%", 1.0), ("115%", 1.15), ("130%", 1.30) })
        {
            var btn = new Button
            {
                Content = label,
                MinWidth = 64
            };
            btn.Classes.Add(Math.Abs(textScale - scale) < 0.01 ? "primary" : "secondary");
            btn.Click += (_, _) =>
            {
                textScale = scale;
                PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion, theme);
                Rebuild();
            };
            scaleButtons.Children.Add(btn);
        }

        body.Children.Add(SettingLabel("Text size"));
        body.Children.Add(scaleButtons);
        if (!OperatingSystem.IsAndroid())
            body.Children.Add(SettingRow("Enter to send", enterToggle));
        body.Children.Add(SettingRow("Reduce motion", motionToggle));
        if (OperatingSystem.IsWindows() && desktopTrayAvailable)
        {
            var trayToggle = new ToggleSwitch
            {
                IsChecked = keepInTrayOnClose,
                OnContent = "", OffContent = ""
            };
            AutomationProperties.SetName(trayToggle, "Keep running in tray when closed");
            trayToggle.IsCheckedChanged += (_, _) =>
            {
                keepInTrayOnClose = trayToggle.IsChecked == true;
                DesktopBehaviorChanged?.Invoke(keepInTrayOnClose, startWithWindows);
            };
            body.Children.Add(SettingRow("Keep running in tray", trayToggle));

            var startupToggle = new ToggleSwitch
            {
                IsChecked = startWithWindows,
                OnContent = "", OffContent = ""
            };
            AutomationProperties.SetName(startupToggle, "Start with Windows");
            startupToggle.IsCheckedChanged += (_, _) =>
            {
                startWithWindows = startupToggle.IsChecked == true;
                DesktopBehaviorChanged?.Invoke(keepInTrayOnClose, startWithWindows);
            };
            body.Children.Add(SettingRow("Start with Windows", startupToggle));
        }
    }

    private Button ThemePreset(string label, string key, bool selected,
        string canvas, string panel, string bubble, string ink, string line)
    {
        var rail = new Border
        {
            Background = Brush(panel),
            BorderBrush = Brush(line),
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = new StackPanel
            {
                Spacing = 5,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children =
                {
                    new Border { Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = Brush(ink), Opacity = 0.55 },
                    new Border { Width = 8, Height = 3, CornerRadius = new CornerRadius(1.5), Background = Brush(ink), Opacity = 0.22 },
                    new Border { Width = 8, Height = 3, CornerRadius = new CornerRadius(1.5), Background = Brush(ink), Opacity = 0.22 }
                }
            }
        };
        var chat = new StackPanel
        {
            Margin = new Thickness(8, 8, 8, 8),
            Spacing = 5,
            Children =
            {
                new Border { Height = 4, Width = 30, CornerRadius = new CornerRadius(2), Background = Brush(ink), Opacity = 0.4, HorizontalAlignment = HorizontalAlignment.Left },
                new Border { Height = 11, Width = 46, CornerRadius = new CornerRadius(5.5), Background = Brush(bubble), BorderBrush = Brush(line), BorderThickness = new Thickness(1), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 2, 0, 0) },
                new Border { Height = 11, Width = 36, CornerRadius = new CornerRadius(5.5), Background = Brush(ink), Opacity = 0.78, HorizontalAlignment = HorizontalAlignment.Right }
            }
        };
        Grid.SetColumn(chat, 1);
        var mock = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("20,*"),
            Children = { rail, chat }
        };
        var frame = new Border
        {
            Width = 118,
            Height = 70,
            CornerRadius = new CornerRadius(10),
            Background = Brush(canvas),
            BorderBrush = selected ? PrimaryBrush : StrokeBrush,
            BorderThickness = new Thickness(selected ? 2 : 1),
            ClipToBounds = true,
            Child = mock
        };
        var caption = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = label,
                    FontSize = 13.5,
                    FontWeight = selected ? FontWeight.SemiBold : FontWeight.Normal,
                    Foreground = selected ? PrimaryBrush : SecondaryBrush
                }
            }
        };
        if (selected) caption.Children.Insert(0, Icons.Stroke(Icons.Check, 13, PrimaryBrush));
        var card = new Button
        {
            Content = new StackPanel { Spacing = 7, Children = { frame, caption } },
            Padding = new Thickness(4),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        card.Classes.Add("theme-card");
        AutomationProperties.SetName(card, label + " theme");
        card.Click += (_, _) =>
        {
            if (theme == key) return;
            theme = key;
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion, theme);
            Rebuild();
        };
        return card;
    }

    private void BuildStorage()
    {
        if (storageUsage is not { } usage)
        {
            body.Children.Add(Note("Storage usage is unavailable."));
            return;
        }
        body.Children.Add(KeyValueRow("Vault file", FormatBytes(usage.VaultBytes)));
        string files = usage.DownloadCount == 1 ? "1 file" : $"{usage.DownloadCount:N0} files";
        body.Children.Add(KeyValueRow("Cached downloads", usage.DownloadCount == 0 ? files : $"{files} · {FormatBytes(usage.DownloadBytes)}"));
        body.Children.Add(Note("Clearing cached files leaves your messages and copies saved outside YINWYR."));
        if (usage.DownloadCount > 0)
            body.Children.Add(ActionButton("Clear cached downloads", () => ClearDownloadsRequested?.Invoke()));
    }

    internal static string FormatBytes(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.0} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";

    internal const string ReleasesUrl = "https://github.com/DarkOrbitWeaver/YINWYR/releases";

    private void BuildAbout()
    {
        body.Children.Add(new WolfMark { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Left });
        body.Children.Add(new TextBlock { Text = "YINWYR", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush });
        string? appVersion = (System.Reflection.Assembly.GetEntryAssembly() ?? typeof(SettingsPane).Assembly).GetName().Version?.ToString(3);
        body.Children.Add(Note($"Version {appVersion ?? "0.1.0"}"));
        body.Children.Add(Note("Encrypted messaging. Relay sees IP and timing."));

        body.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 6, 0, 4) });
        body.Children.Add(new TextBlock { Text = "Updates", FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush });
        body.Children.Add(Note("Manual only, from GitHub. No background checks or update notifications."));

        var updateStatus = Note("");
        updateStatus.IsVisible = false;

        var acknowledge = new CheckBox
        {
            Content = new TextBlock
            {
                Text = "I understand this can compromise my safety",
                FontSize = 13.5,
                Foreground = PrimaryBrush,
                TextWrapping = TextWrapping.Wrap
            },
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 32
        };
        AutomationProperties.SetName(acknowledge, "I understand this can compromise my safety");

        var continueButton = new Button
        {
            Content = "Continue",
            IsEnabled = false,
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 40,
            MinWidth = OperatingSystem.IsAndroid() ? 0 : 120,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        continueButton.Classes.Add("primary");
        AutomationProperties.SetName(continueButton, "Continue to GitHub releases");

        var cancelButton = new Button
        {
            Content = "Cancel",
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 40,
            MinWidth = OperatingSystem.IsAndroid() ? 0 : 100,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        cancelButton.Classes.Add("secondary");
        AutomationProperties.SetName(cancelButton, "Cancel update check");

        acknowledge.IsCheckedChanged += (_, _) =>
        {
            continueButton.IsEnabled = acknowledge.IsChecked == true;
        };

        var gateActions = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"),
            ColumnSpacing = 10,
            Children = { cancelButton }
        };
        Grid.SetColumn(continueButton, 1);
        gateActions.Children.Add(continueButton);

        var warningGate = new Border
        {
            IsVisible = false,
            Background = RaisedBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14),
            Child = new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Updates are dangerous if the endpoint is compromised.",
                        FontSize = 14,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = PrimaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    },
                    Note("Verify the publisher signature before installing."),
                    acknowledge,
                    gateActions
                }
            }
        };

        var checkButton = ActionButton("Check for updates", () =>
        {
            updateStatus.IsVisible = false;
            acknowledge.IsChecked = false;
            continueButton.IsEnabled = false;
            warningGate.IsVisible = true;
        });

        cancelButton.Click += (_, _) =>
        {
            acknowledge.IsChecked = false;
            continueButton.IsEnabled = false;
            warningGate.IsVisible = false;
            updateStatus.IsVisible = false;
        };

        continueButton.Click += async (_, _) =>
        {
            if (acknowledge.IsChecked != true) return;
            acknowledge.IsChecked = false;
            continueButton.IsEnabled = false;
            warningGate.IsVisible = false;

            bool opened = false;
            try
            {
                var launcher = TopLevel.GetTopLevel(this)?.Launcher;
                if (launcher is not null)
                    opened = await launcher.LaunchUriAsync(new Uri(ReleasesUrl));
            }
            catch (Exception)
            {
                opened = false;
            }

            if (!opened)
            {
                updateStatus.Text = "Couldn't open your browser. Visit github.com/DarkOrbitWeaver/YINWYR/releases.";
                updateStatus.IsVisible = true;
            }
        };

        body.Children.Add(checkButton);
        body.Children.Add(warningGate);
        body.Children.Add(updateStatus);

        if (!OperatingSystem.IsAndroid())
        {
            var shortcuts = new StackPanel
            {
                Spacing = 2,
                Children =
                {
                    KeyValueRow("Messages / Friends / Settings", "Ctrl+1 / 2 / 3"),
                    KeyValueRow("Search", "Ctrl+K"),
                    KeyValueRow("Search in chat", "Ctrl+F")
                }
            };
            if (privacy.LockMode == AppLockMode.Pin && privacy.HasPin)
                shortcuts.Children.Add(KeyValueRow("Lock now", "Ctrl+Shift+L"));
            shortcuts.Children.Add(KeyValueRow("Back", "Esc / Alt+Left"));
            body.Children.Add(new Expander { Header = "Keyboard shortcuts", Content = shortcuts });
        }
        body.Children.Add(new Expander
        {
            Header = "Open-source licenses",
            Content = Note("Emoji artwork: OpenMoji 17.0, by HfG Schwäbisch Gmünd and contributors. CC BY-SA 4.0 · openmoji.org")
        });
    }

    private static TextBlock SettingLabel(string title) => new()
    {
        Text = title, FontSize = 14, Foreground = PrimaryBrush,
        VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap
    };

    private static Grid SettingRow(string title, Control control, string? description = null)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 44 };
        var label = SettingLabel(title);
        if (description is null) row.Children.Add(label);
        else
        {
            row.ColumnSpacing = 8;
            row.Children.Add(new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center,
                Children = { label, Note(description) } });
            AutomationProperties.SetHelpText(control, description);
        }
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        row.Children.Add(control);
        return row;
    }

    private static Grid KeyValueRow(string key, string value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12, MinHeight = 40 };
        var k = new TextBlock { Text = key, FontSize = 14, Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        var v = new TextBlock { Text = value, FontSize = 13.5, Foreground = SecondaryBrush, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
        grid.Children.Add(k);
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        return grid;
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
