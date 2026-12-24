using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using System.Security.Cryptography;
using Yinwyr.Controls;
using Yinwyr.Core;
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
    private bool notificationEnabled;
    private bool notificationSound;
    private bool notificationShowPreview = true;
    private bool notificationsAvailable;
    private bool notificationPermissionRequired;
    private bool notificationPermissionGranted = true;
    private PrivacyPreferences privacy = new(AppLockMode.Normal, false);
    private bool privacyConfigurable;
    private bool downloadVerificationAvailable;
    private bool serviceAvailable;
    private bool localWorkspace;
    private LocalProfile localProfile = new(null, null);
    private WriteableBitmap? localAvatarBitmap;
    private string? pendingLocalDisplayName;
    internal string? PendingLocalDisplayName => pendingLocalDisplayName;
    internal WriteableBitmap? LocalAvatarBitmap => localAvatarBitmap;
    internal void SetLocalWorkspace() => localWorkspace = true;
    internal bool NotificationsEnabled => notificationEnabled;
    internal bool NotificationSoundEnabled => notificationSound;
    internal bool NotificationShowPreview => notificationShowPreview;
    internal bool NotificationsAvailable => notificationsAvailable;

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
        if (currentSection == SettingsSection.Privacy) Rebuild();
    }
    private bool serviceAuthenticated;
    private bool serviceConnected = true;
    private bool signInNeeded;
    private LocalStorageUsage? storageUsage;

    public void SetServiceAccess(bool available, bool authenticated, bool connected = true, bool signInNeeded = false)
    {
        authenticated = available && authenticated;
        signInNeeded = available && signInNeeded;
        if (serviceAvailable == available && serviceAuthenticated == authenticated &&
            serviceConnected == connected && this.signInNeeded == signInNeeded) return;
        serviceAvailable = available;
        serviceAuthenticated = authenticated;
        serviceConnected = connected;
        this.signInNeeded = signInNeeded;
        if (currentSection is SettingsSection.Account or SettingsSection.Devices or SettingsSection.Privacy) Rebuild();
    }

    internal void SetConnectionState(bool connected)
    {
        if (serviceConnected == connected) return;
        serviceConnected = connected;
        if (currentSection == SettingsSection.Account) Rebuild();
    }

    // Reads the signed account state on this device; null when there is no account to read.
    internal Func<bool?>? FindableReader { get; set; }
    internal event Action<bool>? FindableRequested;

    internal void RefreshPrivacy()
    {
        if (currentSection == SettingsSection.Privacy) Rebuild();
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
    public event Action<double, bool, bool, string>? PreferencesChanged;
    internal event Action<bool, bool, bool>? NotificationSettingsChanged;
    internal event Action? OpenNotificationSettingsRequested;
    public event Action? ClearDownloadsRequested;
    internal event Action<string?>? LocalProfileDisplayNameRequested;
    internal event Action? LocalProfileAvatarRequested;
    internal event Action? LocalProfileAvatarRemoveRequested;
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
            Spacing = 12,
            Margin = new Thickness(24, 24, 24, 36)
        };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
        };

        scroll.SizeChanged += (_, e) =>
        {
            body.HorizontalAlignment = HorizontalAlignment.Left;
            body.Width = Math.Clamp(e.NewSize.Width - 48, 0, 520);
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
    }

    internal void ClearPrivateText()
    {
        snapshot = WorkspaceSnapshot.Empty;
        storageUsage = null;
        localWorkspace = false;
        notificationEnabled = notificationSound = notificationsAvailable = false;
        notificationShowPreview = true;
        notificationPermissionRequired = false;
        notificationPermissionGranted = true;
        privacy = new(AppLockMode.Normal, false);
        privacyConfigurable = downloadVerificationAvailable = false;
        serviceAvailable = serviceAuthenticated = false;
        serviceConnected = true;
        signInNeeded = false;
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
        SettingsSection.CloudSync => "Cloud sync",
        SettingsSection.Notifications => "Notifications",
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
                Text = "Not signed in", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush
            });
            return;
        }
        string displayName = string.IsNullOrWhiteSpace(localProfile.DisplayNameOverride)
            ? (string.IsNullOrWhiteSpace(snapshot.AccountDisplayName) ? snapshot.AccountHandle : snapshot.AccountDisplayName)
            : localProfile.DisplayNameOverride;
        string initials = AvatarVisual.Initials(displayName, snapshot.AccountHandle);
        string identity = snapshot.AccountId ?? (string.IsNullOrWhiteSpace(snapshot.AccountHandle)
            ? displayName
            : snapshot.AccountHandle);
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
        Control avatarContent = localAvatarBitmap is { } avatarBitmap
            ? new Image { Source = avatarBitmap, Stretch = Stretch.UniformToFill }
            : new TextBlock
            {
                Text = initials, FontSize = 34, FontWeight = FontWeight.SemiBold,
                Foreground = AvatarVisual.Foreground(identity),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
        var avatar = new Border
        {
            Width = 96, Height = 96, CornerRadius = new CornerRadius(48),
            Background = AvatarVisual.Background(identity),
            ClipToBounds = true, Child = avatarContent
        };
        AutomationProperties.SetName(avatar, $"{displayName} avatar");
        var identityStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = displayName, FontSize = 20, FontWeight = FontWeight.SemiBold,
                    Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap
                },
                new TextBlock { Text = $"@{snapshot.AccountHandle}", FontSize = 13.5, Foreground = SecondaryBrush }
            }
        };
        var identityRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 14,
            Children = { avatar, identityStack }
        };
        Grid.SetColumn(identityStack, 1);
        body.Children.Add(identityRow);

        body.Children.Add(Note(!serviceConnected
            ? "Offline. This account and its drafts are still on this device."
            : signInNeeded
                ? "This device needs to sign in again to use the service."
                : serviceAuthenticated ? "This device is connected to the service."
                : "This account is stored on this device."));

        // Android stacks the account actions as full-width rows.
        var actions = new StackPanel
        {
            Orientation = OperatingSystem.IsAndroid() ? Orientation.Vertical : Orientation.Horizontal,
            Spacing = 10
        };
        if (serviceAvailable && serviceConnected && signInNeeded)
            actions.Children.Add(ActionButton("Sign in", () => SignInRequested?.Invoke(), primary: true));
        if (localWorkspace)
        {
            actions.Children.Add(ActionButton("Lock app now", () => LockRequested?.Invoke()));
            actions.Children.Add(ActionButton("Sign out of this device", () => SignOutRequested?.Invoke()));
        }
        if (actions.Children.Count > 0) body.Children.Add(actions);
        if (localWorkspace)
        {
            body.Children.Add(Note("Your profile name and photo are only visible on this device. Contacts still see the account's signed name; profile sharing isn't available."));
            body.Children.Add(SettingLabel("Display name on this device"));
            var displayNameInput = new TextBox
            {
                Text = pendingLocalDisplayName ?? localProfile.DisplayNameOverride ?? "",
                PlaceholderText = "Use the account name",
                MaxLength = 64,
                MinHeight = 44
            };
            displayNameInput.Classes.Add("login");
            AutomationProperties.SetName(displayNameInput, "Display name on this device");
            void SubmitDisplayName()
            {
                string value = displayNameInput.Text?.Trim() ?? "";
                LocalProfileDisplayNameRequested?.Invoke(value.Length == 0 ? null : value);
            }
            displayNameInput.TextChanged += (_, _) => pendingLocalDisplayName = displayNameInput.Text;
            displayNameInput.KeyDown += (_, e) =>
            {
                if (e.Key == Avalonia.Input.Key.Enter)
                {
                    e.Handled = true;
                    SubmitDisplayName();
                }
            };
            body.Children.Add(displayNameInput);
            body.Children.Add(ActionButton("Save display name", SubmitDisplayName));
            body.Children.Add(ActionButton("Change profile photo", () => LocalProfileAvatarRequested?.Invoke()));
            if (localProfile.AvatarImage is not null)
                body.Children.Add(ActionButton("Remove profile photo", () => LocalProfileAvatarRemoveRequested?.Invoke()));

            bool isApproving = snapshot.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice);
            body.Children.Add(new TextBlock
            {
                Text = isApproving ? "Delete account" : "Erase this device",
                FontSize = 15,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette.WarningText,
                Margin = new Thickness(0, 14, 0, 0)
            });
            if (isApproving)
            {
                body.Children.Add(Note("Permanently deletes your account from YINWYR and wipes all local data on this device."));
                var deleteBtn = new Button
                {
                    Content = "Delete account",
                    HorizontalAlignment = OperatingSystem.IsAndroid() || backButton.IsVisible ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                    MinWidth = OperatingSystem.IsAndroid() || backButton.IsVisible ? 0 : 180,
                    MinHeight = OperatingSystem.IsAndroid() ? 48 : 42
                };
                deleteBtn.Classes.Add("danger");
                AutomationProperties.SetName(deleteBtn, "Delete account");
                deleteBtn.Click += (_, _) => DeleteAccountRequested?.Invoke();
                body.Children.Add(deleteBtn);
            }
            else
            {
                body.Children.Add(Note("Only your approving device can delete this account. On this device, you can revoke access and erase all local data."));
                var eraseBtn = new Button
                {
                    Content = "Erase this device & revoke access",
                    HorizontalAlignment = OperatingSystem.IsAndroid() || backButton.IsVisible ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
                    MinWidth = OperatingSystem.IsAndroid() || backButton.IsVisible ? 0 : 220,
                    MinHeight = OperatingSystem.IsAndroid() ? 48 : 42
                };
                eraseBtn.Classes.Add("danger");
                AutomationProperties.SetName(eraseBtn, "Erase this device & revoke access");
                eraseBtn.Click += (_, _) => EraseDeviceRequested?.Invoke();
                body.Children.Add(eraseBtn);
            }
        }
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
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Note(string text) => new()
    {
        Text = text, FontSize = 13, LineHeight = 19, Foreground = SecondaryBrush,
        TextWrapping = TextWrapping.Wrap
    };

    private void BuildPrivacy()
    {
        bool pinOn = privacy.LockMode == AppLockMode.Pin && privacy.HasPin;
        if (privacyConfigurable)
            body.Children.Add(ActionButton("Lock app now", () => LockRequested?.Invoke()));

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
            body.Children.Add(ActionButton("Change PIN", () => ChangePinRequested?.Invoke()));

        var screenToggle = new ToggleSwitch
        {
            IsChecked = privacy.ProtectScreenContent, OnContent = "", OffContent = "", IsEnabled = privacyConfigurable
        };
        AutomationProperties.SetName(screenToggle, "Screenshot protection");
        screenToggle.IsCheckedChanged += (_, _) =>
        {
            if (!privacyConfigurable) return;
            bool on = screenToggle.IsChecked == true;
            if (on != privacy.ProtectScreenContent) ScreenProtectionRequested?.Invoke(on);
        };
        body.Children.Add(SettingRow("Screenshot protection", screenToggle));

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
        body.Children.Add(SettingRow("Clean media metadata", cleanMetadataToggle));
        body.Children.Add(Note("Removes common EXIF/GPS, IPTC and XMP metadata locally from JPEG, PNG and WebP photos "
            + "before staging. Already-staged drafts are unchanged; other formats and embedded data are not guaranteed clean."));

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
        body.Children.Add(SettingRow("Show username on lock screen", showNameOnLockToggle));
        body.Children.Add(Note("Off by default so the lock screen never displays your @username."));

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
            body.Children.Add(Note(!canChange ? "Change this on the device you approve other devices with."
                : findable ? "Anyone who knows your exact username can message you."
                : "Only people with an invite code from you can find you. People you already talk to are not affected."));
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
        body.Children.Add(SettingRow(downloadLabel, downloadToggle));
    }

    private void BuildDevices()
    {
        var list = new StackPanel { Spacing = 4 };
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
                d.IsCurrentDevice ? (d.IsApprovingDevice ? "This device · Can approve devices" : "This device") :
                d.IsApprovingDevice ? "Can approve devices" : "Linked";
            details.Children.Add(Note(status));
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
                IsVisible = false, Spacing = 4, Margin = new Thickness(54, 0, 0, 12),
                Children = { Note($"Added {d.AddedDate}"), Note($"Last checked {d.LastChecked}") }
            };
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
            snapshot.Devices.Any(d=>d.IsCurrentDevice && d.IsApprovingDevice))
        {
            var link=new Button { Content="Link a device" };
            link.Classes.Add("secondary");
            link.Click+=(_,_)=>LinkDeviceRequested?.Invoke();
            list.Children.Add(link);
        }
        if(AccountAvailability.CanLinkDevices && serviceAuthenticated)
        {
            if(snapshot.Devices.Any(d=>d.IsCurrentDevice && !d.IsApprovingDevice))
            {
                var join=new Button{Content="Finish linking this device"};
                join.Classes.Add("secondary");
                join.Click+=(_,_)=>JoinOwnerGroupRequested?.Invoke();
                list.Children.Add(join);
            }
        }

        body.Children.Add(list);
    }

    private void BuildCloudSync()
    {
        body.Children.Add(KeyValueRow("Cloud sync", "Off"));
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
            IsChecked = notificationSound, OnContent = "", OffContent = "", IsEnabled = notificationEnabled
        };
        AutomationProperties.SetName(sound, "Notification sound");
        var previews = new ToggleSwitch
        {
            IsChecked = notificationShowPreview, OnContent = "", OffContent = "", IsEnabled = notificationEnabled
        };
        AutomationProperties.SetName(previews, "Message previews");
        enable.IsCheckedChanged += (_, _) =>
        {
            bool on = enable.IsChecked == true;
            sound.IsEnabled = on;
            previews.IsEnabled = on;
            NotificationSettingsChanged?.Invoke(on, notificationSound, notificationShowPreview);
        };
        sound.IsCheckedChanged += (_, _) =>
        {
            NotificationSettingsChanged?.Invoke(notificationEnabled, sound.IsChecked == true, notificationShowPreview);
        };
        previews.IsCheckedChanged += (_, _) =>
        {
            NotificationSettingsChanged?.Invoke(notificationEnabled, notificationSound, previews.IsChecked == true);
        };

        body.Children.Add(SettingRow("Notifications", enable));
        body.Children.Add(SettingRow("Sound", sound));
        body.Children.Add(SettingRow("Message previews", previews));
        if (OperatingSystem.IsAndroid() && notificationPermissionRequired && !notificationPermissionGranted)
        {
            body.Children.Add(Note("Blocked in Android settings."));
            body.Children.Add(ActionButton("Open system settings", () => OpenNotificationSettingsRequested?.Invoke()));
        }
    }
    private void BuildAppearance()
    {
        var themeRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        themeRow.Children.Add(ThemePreset("Dark", UiTheme.Obsidian, theme == UiTheme.Obsidian,
            "#080808", "#111111", "#262626", "#F5F5F5", "#333333"));
        themeRow.Children.Add(ThemePreset("Snow", UiTheme.Snow, theme == UiTheme.Snow,
            "#F7F7F5", "#FFFFFF", "#FFFFFF", "#1A1A19", "#D4D4D0"));
        body.Children.Add(SettingLabel("Theme"));
        body.Children.Add(themeRow);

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
        // Show what is really stored. No static "Encrypted" claim and no disabled button with nothing to clear.
        if (storageUsage is not { } usage)
        {
            body.Children.Add(KeyValueRow("Downloads", "Unavailable"));
            return;
        }
        if (usage.DownloadCount == 0)
        {
            body.Children.Add(KeyValueRow("Downloads", "None"));
            return;
        }
        string files = usage.DownloadCount == 1 ? "1 file" : $"{usage.DownloadCount:N0} files";
        body.Children.Add(KeyValueRow("Downloads", $"{files} · {FormatBytes(usage.DownloadBytes)}"));
        body.Children.Add(ActionButton("Clear downloads", () => ClearDownloadsRequested?.Invoke()));
    }
    internal static string FormatBytes(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.0} MB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KB" : $"{bytes} B";

    private void BuildAbout()
    {
        body.Children.Add(new WolfMark { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Left });
        body.Children.Add(new TextBlock { Text = "YINWYR", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush });
        body.Children.Add(Note("End-to-end encrypted. The relay can see IP and timing."));
        if (!OperatingSystem.IsAndroid())
        {
            body.Children.Add(new Expander
            {
                Header = "Keyboard shortcuts",
                Content = new StackPanel
                {
                    Spacing = 2,
                    Children =
                    {
                        KeyValueRow("Chats / Friends / Settings", "Ctrl+1 / 2 / 3"),
                        KeyValueRow("Search", "Ctrl+K"),
                        KeyValueRow("Search in chat", "Ctrl+F"),
                        KeyValueRow("Lock now", "Ctrl+Shift+L"),
                        KeyValueRow("Back", "Esc / Alt+Left")
                    }
                }
            });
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

    private static Grid SettingRow(string title, Control control)
    {
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), MinHeight = 44 };
        row.Children.Add(SettingLabel(title));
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
