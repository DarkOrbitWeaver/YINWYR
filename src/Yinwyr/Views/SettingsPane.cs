using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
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
    private bool notificationEnabled;
    private bool notificationSound;
    private bool notificationsAvailable;
    private bool notificationPermissionRequired;
    private bool notificationPermissionGranted = true;
    private AppLockMode privacyMode = AppLockMode.Normal;
    private bool privacyHasPin;
    private bool privacyConfigurable;
    private bool serviceAvailable;
    private bool localWorkspace;

    internal void SetLocalWorkspace() => localWorkspace = true;
    internal bool NotificationsEnabled => notificationEnabled;
    internal bool NotificationSoundEnabled => notificationSound;
    internal bool NotificationsAvailable => notificationsAvailable;

    internal void SetNotifications(bool enabled, bool sound)
    {
        notificationEnabled = enabled;
        notificationSound = sound;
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

    internal void SetPrivacyState(AppLockMode mode, bool hasPin, bool configurable)
    {
        if (privacyMode == mode && privacyHasPin == hasPin && privacyConfigurable == configurable) return;
        privacyMode = mode;
        privacyHasPin = hasPin;
        privacyConfigurable = configurable;
        if (currentSection == SettingsSection.Privacy) Rebuild();
    }
    private bool serviceAuthenticated;
    private LocalStorageUsage? storageUsage;

    public void SetServiceAccess(bool available, bool authenticated)
    {
        authenticated = available && authenticated;
        if (serviceAvailable == available && serviceAuthenticated == authenticated) return;
        serviceAvailable = available;
        serviceAuthenticated = authenticated;
        if (currentSection is SettingsSection.Account or SettingsSection.Devices) Rebuild();
    }

    public event Action? SignInRequested;
    public event Action? SignOutRequested;
    public event Action? LinkDeviceRequested;
    public event Action? JoinOwnerGroupRequested;
    public event Action? RepairOwnerGroupRequested;
    public event Action<string>? RevokeDeviceRequested;

    public event Action? BackRequested;
    public event Action? LockRequested;
    internal event Action<AppLockMode>? LockModeRequested;
    internal event Action? ChangePinRequested;
    public event Action<double, bool, bool>? PreferencesChanged;
    internal event Action<bool, bool>? NotificationSettingsChanged;
    internal event Action? OpenNotificationSettingsRequested;
    public event Action? ClearDownloadsRequested;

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
    }

    public void ShowSection(
        SettingsSection section,
        WorkspaceSnapshot workspace,
        bool compact,
        double currentTextScale,
        bool currentEnterSends,
        bool currentReduceMotion)
    {
        currentSection = section;
        snapshot = workspace;
        textScale = currentTextScale;
        enterSends = currentEnterSends;
        reduceMotion = currentReduceMotion;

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
        notificationPermissionRequired = false;
        notificationPermissionGranted = true;
        privacyMode = AppLockMode.Normal;
        privacyHasPin = privacyConfigurable = false;
        serviceAvailable = serviceAuthenticated = false;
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
    }

    private void BuildAccount()
    {
        bool hasIdentity = !string.IsNullOrWhiteSpace(snapshot.AccountHandle);
        string displayName = hasIdentity
            ? (string.IsNullOrWhiteSpace(snapshot.AccountDisplayName) ? snapshot.AccountHandle : snapshot.AccountDisplayName)
            : "No account";
        if (!hasIdentity)
        {
            body.Children.Add(new TextBlock
            {
                Text = displayName,
                FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush,
                TextWrapping = TextWrapping.Wrap
            });
            return;
        }

        string initials = Initials(displayName, snapshot.AccountHandle);
        var avatar = new Border
        {
            Width = 54, Height = 54, CornerRadius = new CornerRadius(27),
            Background = Palette.NestedSurface, BorderBrush = Palette.NestedBorder,
            BorderThickness = new Thickness(1),
            Child = new TextBlock
            {
                Text = initials, FontSize = 20, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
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

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 10 };
        if (!localWorkspace)
            actions.Children.Add(ActionButton("Edit profile preview", BuildProfilePreview));
        if (serviceAvailable && !serviceAuthenticated)
            actions.Children.Add(ActionButton("Sign in", () => SignInRequested?.Invoke()));
        if (localWorkspace)
            actions.Children.Add(ActionButton("Sign out and lock", () => SignOutRequested?.Invoke()));

        body.Children.Add(identityRow);
        if (actions.Children.Count > 0) body.Children.Add(actions);
        body.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 4) });
        body.Children.Add(SettingLabel("Recovery key"));
        body.Children.Add(Note("Keep your recovery key somewhere safe. It restores your account, not lost chat history."));
    }

    private static string Initials(string displayName, string handle)
    {
        string source = !string.IsNullOrWhiteSpace(displayName) ? displayName : handle;
        var parts = source.Split([' ', '_', '-'], StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length >= 2)
            return $"{char.ToUpperInvariant(parts[0][0])}{char.ToUpperInvariant(parts[1][0])}";
        return source.Length > 0 ? char.ToUpperInvariant(source[0]).ToString() : "?";
    }

    private void BuildProfilePreview()
    {
        body.Children.Clear();
        body.Children.Add(SettingLabel("Edit profile · Preview"));
        body.Children.Add(Note("Changes in this preview are not published. Display names, usernames and avatars do not verify an identity."));
        var name = new TextBox { Text = snapshot.AccountDisplayName, MaxLength = 64, PlaceholderText = "Display name" };
        var handle = new TextBox { Text = snapshot.AccountHandle, MaxLength = 64, PlaceholderText = "Username" };
        var avatar = new Border { Width = 72, Height = 72, CornerRadius = new CornerRadius(36), Background = RaisedBrush,
            HorizontalAlignment = HorizontalAlignment.Left, Child = Icons.Stroke(Icons.User, 34, SecondaryBrush) };
        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        foreach (string color in new[] { "#383838", "#34444F", "#4E3D49" })
        {
            var option = new Button { Content = new Border { Width = 22, Height = 22, Background = Brush(color), CornerRadius = new CornerRadius(11) }, MinHeight = 44 };
            AutomationProperties.SetName(option, "Sample avatar color " + color);
            option.Click += (_, _) => avatar.Background = Brush(color);
            choices.Children.Add(option);
        }
        body.Children.Add(avatar);
        body.Children.Add(SettingLabel("Sample avatar"));
        body.Children.Add(choices);
        body.Children.Add(SettingLabel("Display name"));
        AutomationProperties.SetName(name, "Display name");
        body.Children.Add(name);
        body.Children.Add(SettingLabel("Username"));
        AutomationProperties.SetName(handle, "Username");
        body.Children.Add(handle);
        body.Children.Add(Note("Username availability and image upload require account services."));
        body.Children.Add(ActionButton("Close preview", Rebuild));
    }

    private Button ActionButton(string text, Action action)
    {
        var button = new Button
        {
            Content = text,
            HorizontalAlignment = OperatingSystem.IsAndroid() || backButton.IsVisible ? HorizontalAlignment.Stretch : HorizontalAlignment.Left,
            MinWidth = OperatingSystem.IsAndroid() || backButton.IsVisible ? 0 : 180,
            MinHeight = 40
        };
        button.Classes.Add("secondary");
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
        if (privacyMode != AppLockMode.Normal)
            body.Children.Add(ActionButton("Lock now", () => LockRequested?.Invoke()));
        string summary = privacyMode switch
        {
            AppLockMode.Pin => "PIN mode asks for your PIN on launch, when you leave the app and on Lock now. Sync can keep running in the background.",
            AppLockMode.RequireUnlockKey => "Require unlock key closes the vault and stops sync whenever YINWYR locks. Your saved unlock key opens it again.",
            _ => "YINWYR opens straight to your chats. Turn on app lock to require a PIN on this device."
        };
        body.Children.Add(Note(summary));
        body.Children.Add(SettingLabel("Privacy mode"));
        body.Children.Add(PrivacyModeRow(AppLockMode.Normal, "Normal", "Auto-unlocked like an ordinary messenger."));
        body.Children.Add(PrivacyModeRow(AppLockMode.Pin, "PIN app lock",
            privacyHasPin ? "PIN is on. Sync can continue while the app is locked." : "Set a PIN to block the app without stopping background sync."));
        body.Children.Add(PrivacyModeRow(AppLockMode.RequireUnlockKey, "Require unlock key",
            "Closes the vault and turns sync off until your saved key opens it."));
        if (privacyMode == AppLockMode.Pin && privacyHasPin)
            body.Children.Add(ActionButton("Change PIN", () => ChangePinRequested?.Invoke()));
        if (!privacyConfigurable)
            body.Children.Add(Note("Privacy modes become available after sign-in on this device."));
        else if (privacyMode == AppLockMode.Pin)
            body.Children.Add(Note("The PIN stays on this device and never unlocks the vault key by itself. Five wrong attempts require your saved unlock key."));
        body.Children.Add(KeyValueRow("Blocked contacts", snapshot.Friends.Count(c => c.Trust == FriendTrustState.Blocked).ToString()));
        body.Children.Add(SettingLabel("Clipboard privacy"));
        body.Children.Add(Note("Other apps and clipboard history may retain messages you copy."));
    }

    private Button PrivacyModeRow(AppLockMode mode, string title, string description)
    {
        bool active = privacyMode == mode;
        var marker = new Border
        {
            Width = 18,
            Height = 18,
            CornerRadius = new CornerRadius(9),
            BorderBrush = active ? PrimaryBrush : StrokeBrush,
            BorderThickness = new Thickness(1.5),
            Background = Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center,
            Child = active ? new Border
            {
                Width = 8, Height = 8, CornerRadius = new CornerRadius(4), Background = PrimaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            } : null
        };
        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = title, FontSize = 14.5, FontWeight = active ? FontWeight.SemiBold : FontWeight.Medium, Foreground = PrimaryBrush },
                new TextBlock { Text = description, FontSize = 12.5, LineHeight = 18, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap }
            }
        };
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(12, 10)
        };
        grid.Children.Add(marker);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var button = new Button
        {
            Content = grid,
            MinHeight = 56,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            IsEnabled = privacyConfigurable
        };
        button.Classes.Add("list-row");
        if (active) button.Classes.Add("active");
        AutomationProperties.SetName(button, active ? $"{title}, selected. {description}" : $"{title}. {description}");
        button.Click += (_, _) => { if (!active) LockModeRequested?.Invoke(mode); };
        return button;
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
            var repair=new Button{Content="Reconnect devices"};
            repair.Classes.Add("secondary");
            repair.Click+=(_,_)=>RepairOwnerGroupRequested?.Invoke();
            list.Children.Add(new Expander { Header = "Troubleshooting", Content = repair });
        }

        body.Children.Add(list);
    }

    private void BuildCloudSync()
    {
        body.Children.Add(KeyValueRow("Cloud sync", "Off"));
        body.Children.Add(Note("Your conversations remain on this device."));
    }

    private void BuildNotifications()
    {
        if (!notificationsAvailable)
        {
            body.Children.Add(KeyValueRow("Notifications", "Unavailable"));
            body.Children.Add(Note("Notifications become available with secure message delivery."));
            return;
        }
        bool android = OperatingSystem.IsAndroid();
        var enable = new ToggleSwitch { IsChecked = notificationEnabled, OnContent = "", OffContent = "" };
        AutomationProperties.SetName(enable, "Notifications");
        var sound = new ToggleSwitch
        {
            IsChecked = notificationSound, OnContent = "", OffContent = "", IsEnabled = notificationEnabled
        };
        AutomationProperties.SetName(sound, "Notification sound");
        enable.IsCheckedChanged += (_, _) =>
        {
            bool on = enable.IsChecked == true;
            sound.IsEnabled = on;
            NotificationSettingsChanged?.Invoke(on, notificationSound);
        };
        sound.IsCheckedChanged += (_, _) =>
            NotificationSettingsChanged?.Invoke(notificationEnabled, sound.IsChecked == true);

        body.Children.Add(SettingRow("Notifications", enable));
        body.Children.Add(SettingRow("Notification sound", sound));
        if (android)
        {
            body.Children.Add(Note("Shows the sender and \"New message\", never message text. While PIN locked, alerts say only \"New message\"."));
            body.Children.Add(Note("Uses a local YINWYR connection and system notifications. No Google push service is used."));
            body.Children.Add(Note("A low-priority connection notification stays visible while background sync is active. Android battery controls can still delay delivery."));
            body.Children.Add(Note("Sync stops when YINWYR is closed or locked with Require unlock key."));
            if (notificationPermissionRequired && !notificationPermissionGranted)
            {
                body.Children.Add(Note("Android notification permission is off."));
                body.Children.Add(ActionButton("Open system settings", () => OpenNotificationSettingsRequested?.Invoke()));
            }
        }
        else
        {
            body.Children.Add(Note("Shows the sender name and \"New message\", never message text."));
            body.Children.Add(Note("Alerts stop when YINWYR locks and only arrive while YINWYR is open on this device."));
        }
        body.Children.Add(Note("The sound is a short, quiet chime. You can turn it off independently."));
    }

    private void BuildAppearance()
    {
        var enterToggle = new ToggleSwitch
        {
            IsChecked = enterSends,
            OnContent = "", OffContent = ""
        };
        AutomationProperties.SetName(enterToggle, "Enter to send");
        enterToggle.IsCheckedChanged += (_, _) =>
        {
            enterSends = enterToggle.IsChecked == true;
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion);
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
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion);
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
                PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion);
                Rebuild();
            };
            scaleButtons.Children.Add(btn);
        }

        body.Children.Add(SettingLabel("Message text size"));
        body.Children.Add(scaleButtons);
        if (!OperatingSystem.IsAndroid())
            body.Children.Add(SettingRow("Enter to send", enterToggle));
        body.Children.Add(SettingRow("Reduce motion", motionToggle));


    }

    private void BuildStorage()
    {
        body.Children.Add(KeyValueRow("Local storage", localWorkspace ? "Encrypted" : "Not initialized"));
        if (storageUsage is not { } usage)
        {
            if (localWorkspace) body.Children.Add(Note("Storage usage is unavailable."));
            return;
        }
        body.Children.Add(KeyValueRow("Vault file", FormatBytes(usage.VaultBytes)));
        body.Children.Add(KeyValueRow("Downloaded files", $"{usage.DownloadCount} · {FormatBytes(usage.DownloadBytes)}"));
        var clear = ActionButton("Clear downloads", () => ClearDownloadsRequested?.Invoke());
        clear.IsEnabled = usage.DownloadCount > 0;
        body.Children.Add(clear);
        body.Children.Add(Note("Clearing downloads keeps messages and outgoing files. Vault file space may be reused without shrinking the file."));
    }

    internal static string FormatBytes(long bytes) => bytes >= 1024 * 1024 ? $"{bytes / (1024.0 * 1024):0.0} MiB"
        : bytes >= 1024 ? $"{bytes / 1024.0:0.0} KiB" : $"{bytes} B";

    private void BuildAbout()
    {
        body.Children.Add(new TextBlock { Text = "YINWYR", FontSize = 23, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush });
        body.Children.Insert(0, new WolfMark { Width = 56, Height = 56, HorizontalAlignment = HorizontalAlignment.Left }); body.Children.Add(Note("Development build"));
        body.Children.Add(SettingLabel("Privacy"));
        body.Children.Add(Note("Your devices hold message keys. Relays can observe network metadata such as IP addresses and timing. Recipients may retain copies."));
        if (!OperatingSystem.IsAndroid())
        {
            body.Children.Add(SettingLabel("Keyboard shortcuts"));
            body.Children.Add(KeyValueRow("Messages / Friends / Settings", "Ctrl+1 / 2 / 3"));
            body.Children.Add(KeyValueRow("Search chats and friends", "Ctrl+K"));
            body.Children.Add(KeyValueRow("Search conversation", "Ctrl+F"));
            body.Children.Add(KeyValueRow("Lock now", "Ctrl+Shift+L"));
            body.Children.Add(KeyValueRow("Back / close panel", "Esc / Alt+Left"));
        }
        body.Children.Add(new Expander { Header = "Open-source licenses", Content = Note("Emoji artwork: OpenMoji 17.0, by HfG Schwäbisch Gmünd and contributors. CC BY-SA 4.0 · openmoji.org") });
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
