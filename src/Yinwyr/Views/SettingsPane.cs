using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed class SettingsPane : UserControl
{
    private static readonly IBrush CanvasBrush = Brush("#080808");
    private static readonly IBrush ChromeBrush = Brush("#0B0B0B");
    private static readonly IBrush PanelBrush = Brush("#111111");
    private static readonly IBrush RaisedBrush = Brush("#181818");
    private static readonly IBrush DividerBrush = Brush("#222222");
    private static readonly IBrush StrokeBrush = Brush("#2E2E2E");
    private static readonly IBrush PrimaryBrush = Brush("#F5F5F5");
    private static readonly IBrush SecondaryBrush = Brush("#AAAAAA");
    private static readonly IBrush MutedBrush = Brush("#787878");

    private readonly Button backButton;
    private readonly TextBlock headerTitle;
    private readonly StackPanel body;

    private WorkspaceSnapshot snapshot = WorkspaceSnapshot.Empty;
    private SettingsSection currentSection = SettingsSection.Account;
    private double textScale = 1.0;
    private bool enterSends = true;
    private bool reduceMotion;
    private bool serviceAvailable;
    private bool localWorkspace;

    internal void SetLocalWorkspace() => localWorkspace = true;
    private bool serviceAuthenticated;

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
    public event Action<double, bool, bool>? PreferencesChanged;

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
            MaxWidth = 680,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Spacing = 16,
            Margin = new Thickness(24, 24, 24, 36)
        };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = body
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
        localWorkspace = false;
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
        SettingsSection.Appearance => "Appearance and accessibility",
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
        var hasIdentity = !string.IsNullOrWhiteSpace(snapshot.AccountHandle);
        body.Children.Add(Card(
            "Identity on this device",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Display name", hasIdentity ? snapshot.AccountDisplayName : "No local account"),
                    KeyValueRow("Username", hasIdentity ? $"@{snapshot.AccountHandle}" : "Not registered"),
                    KeyValueRow("Sign-in authority", "Passkey + local device key"),
                    KeyValueRow("Service session", serviceAuthenticated ? "Authenticated" : "Not connected"),
                    new TextBlock
                    {
                        Text = "Your account ID and recovery verification key identify you across handle and device changes. Support cannot unlock a vault or recover lost messages.",
                        FontSize = 12.5,
                        LineHeight = 18,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }));

        if (hasIdentity)
        {
            var connect = new Button { Content = "Sign in", IsEnabled = serviceAvailable && !serviceAuthenticated };
            connect.Classes.Add("secondary");
            connect.Click += (_, _) => SignInRequested?.Invoke();
            var signOut = new Button { Content = "Sign out and lock" };
            signOut.Classes.Add("secondary");
            signOut.Click += (_, _) => SignOutRequested?.Invoke();
            body.Children.Add(Card("Service access", new StackPanel { Spacing = 8, Children = { connect, signOut } }));
        }

        body.Children.Add(Card(
            "Recovery key",
            new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    new TextBlock
                    {
                        Text = "Your offline recovery key restores your identity and lets you reset devices. It never restores saved chat history if every device is lost.",
                        FontSize = 13,
                        LineHeight = 19,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    },
                    DisabledNotice("Account registration, handle rename, and account deletion remain disabled until protocol and vault checks qualify.")
                }
            }));
    }

    private void BuildPrivacy()
    {
        var lockBtn = new Button
        {
            Content = "Lock now",
            HorizontalAlignment = HorizontalAlignment.Left
        };
        lockBtn.Classes.Add("secondary");
        lockBtn.Click += (_, _) => LockRequested?.Invoke();

        body.Children.Add(Card(
            "Screen and vault lock",
            new StackPanel
            {
                Spacing = 12,
                Children =
                {
                    new TextBlock
                    {
                        Text = "YINWYR hides conversations and closes local secrets on manual lock (Ctrl+Shift+L), OS lock, suspend, or two minutes of inactivity or Android backgrounding.",
                        FontSize = 13,
                        LineHeight = 19,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    },
                    lockBtn
                }
            }));

        body.Children.Add(Card(
            "Capture, clipboard, and blocks",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Blocked contacts", snapshot.Conversations.Count(c => c.Trust == FriendTrustState.Blocked).ToString()),
                    KeyValueRow("Read receipts and typing", "Not available"),
                    new TextBlock
                    {
                        Text = "YINWYR never inspects your clipboard automatically. Copying a message warns that other apps or clipboard history may keep a copy.",
                        FontSize = 12.5,
                        LineHeight = 18,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }));
    }

    private void BuildDevices()
    {
        var list = new StackPanel { Spacing = 8 };
        if (snapshot.Devices.Count == 0)
        {
            list.Children.Add(new TextBlock
            {
                Text = "No linked devices recorded on this installation.",
                FontSize = 13,
                Foreground = SecondaryBrush
            });
        }
        else
        {
            foreach (var d in snapshot.Devices)
            {
                var role = d.IsApprovingDevice ? "Approving device" : "Linked device";
                var badgeText = d.IsCurrentDevice ? $"This device \u00B7 {role}" : role;

                list.Children.Add(new Border
                {
                    Background = PanelBrush,
                    BorderBrush = DividerBrush,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(8),
                    Padding = new Thickness(12, 10),
                    Child = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                        RowDefinitions = new RowDefinitions("Auto,Auto"),
                        RowSpacing = 3,
                        Children =
                        {
                            new TextBlock { Text = d.Label, FontSize = 14, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush },
                            CreatePill(badgeText, 1),
                            CreateSubtext($"Added {d.AddedDate} \u00B7 Last checked {d.LastChecked}", 1, 0)
                        }
                    }
                });
                if (AccountAvailability.CanLinkDevices && serviceAuthenticated && !d.IsCurrentDevice &&
                    snapshot.Devices.Any(x=>x.IsCurrentDevice && x.IsApprovingDevice))
                {
                    var remove=new Button { Content="Remove "+d.Label };
                    remove.Classes.Add("secondary");
                    remove.Click+=(_,_)=>RevokeDeviceRequested?.Invoke(d.Id);
                    list.Children.Add(remove);
                }
            }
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
                var join=new Button{Content="Import device-group Welcome"};
                join.Classes.Add("secondary");
                join.Click+=(_,_)=>JoinOwnerGroupRequested?.Invoke();
                list.Children.Add(join);
            }
            var repair=new Button{Content="Repair established device group"};
            repair.Classes.Add("secondary");
            repair.Click+=(_,_)=>RepairOwnerGroupRequested?.Invoke();
            list.Children.Add(repair);
        }
        else list.Children.Add(DisabledNotice("Linking and removing devices require qualified MLS membership and independent freshness checks."));
        body.Children.Add(Card("Registered installations", list));
    }

    private void BuildCloudSync()
    {
        body.Children.Add(Card(
            "Cloud sync is off",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Status", "Off (not qualified)"),
                    KeyValueRow("Saved online", "Not available"),
                    new TextBlock
                    {
                        Text = "Cloud sync is optional and off by default. It is never a manual backup system.",
                        FontSize = 13,
                        LineHeight = 19,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    },
                    DisabledNotice("Cloud history sync remains hidden/disabled until key grants, deletion floors, and storage controls pass qualification.")
                }
            }));

        body.Children.Add(Card(
            "What stays where",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    DisclosureItem("This device", "Conversations, drafts, and downloaded media stay in your local encrypted vault."),
                    DisclosureItem("Saved online", "When enabled on an approving device, eligible history is encrypted with keys the service never sees."),
                    DisclosureItem("Delivery", "Temporary encrypted envelopes stay queued only until devices acknowledge delivery or expire."),
                    DisclosureItem("Other people", "Recipients and their devices keep their own copies. Turning off sync or deleting cloud data cannot remove them.")
                }
            }));
    }

    private void BuildNotifications()
    {
        body.Children.Add(Card(
            "Private alerts",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Desktop notifications", "Off"),
                    KeyValueRow("Lock-screen content", "Hidden"),
                    new TextBlock
                    {
                        Text = "When notifications are enabled in a future qualified build, locked alerts only say \"Open YINWYR to check for messages.\" without sender names or message previews.",
                        FontSize = 13,
                        LineHeight = 19,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }));
    }

    private void BuildAppearance()
    {
        var enterToggle = new ToggleSwitch
        {
            IsChecked = enterSends,
            OnContent = "Enter sends",
            OffContent = "Ctrl+Enter sends"
        };
        enterToggle.IsCheckedChanged += (_, _) =>
        {
            enterSends = enterToggle.IsChecked == true;
            PreferencesChanged?.Invoke(textScale, enterSends, reduceMotion);
        };

        var motionToggle = new ToggleSwitch
        {
            IsChecked = reduceMotion,
            OnContent = "Reduced",
            OffContent = "Default"
        };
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

        body.Children.Add(Card(
            "Theme and readability",
            new StackPanel
            {
                Spacing = 14,
                Children =
                {
                    KeyValueRow("Palette", "Monochrome dark (Obsidian)"),
                    new StackPanel
                    {
                        Spacing = 6,
                        Children =
                        {
                            new TextBlock { Text = "Message text size", FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush },
                            scaleButtons
                        }
                    },
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = "Send key on desktop", FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush },
                            enterToggle
                        }
                    },
                    new StackPanel
                    {
                        Spacing = 4,
                        Children =
                        {
                            new TextBlock { Text = "Reduce motion", FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush },
                            motionToggle
                        }
                    }
                }
            }));

        body.Children.Add(Card(
            "Keyboard shortcuts",
            new StackPanel
            {
                Spacing = 8,
                Children =
                {
                    KeyValueRow("Messages / Friends / Settings", "Ctrl+1, Ctrl+2, Ctrl+3"),
                    KeyValueRow("Search chats and friends", "Ctrl+K"),
                    KeyValueRow("Search inside conversation", "Ctrl+F"),
                    KeyValueRow("Lock now", "Ctrl+Shift+L"),
                    KeyValueRow("Back / close transient panel", "Esc or Alt+Left")
                }
            }));
    }

    private void BuildStorage()
    {
        body.Children.Add(Card(
            "This device",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Encrypted local vault", localWorkspace ? "Open" : "Not initialized"),
                    KeyValueRow("Downloaded media cache", "Not available"),
                    new TextBlock
                    {
                        Text = "Media cache management is not available in this build.",
                        FontSize = 12.5,
                        LineHeight = 18,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }));
    }

    private void BuildAbout()
    {
        body.Children.Add(Card(
            "YINWYR",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    KeyValueRow("Stage", "Pre-qualification build"),
                    KeyValueRow("Update checking", "Off by default (manual verification only)"),
                    new TextBlock
                    {
                        Text = "Authentication, local encrypted storage, and MLS messaging remain disabled until independent cryptographic and platform checks pass.",
                        FontSize = 12.5,
                        LineHeight = 18,
                        Foreground = SecondaryBrush,
                        TextWrapping = TextWrapping.Wrap
                    }
                }
            }));

        body.Children.Add(Card(
            "What YINWYR can see",
            new StackPanel
            {
                Spacing = 10,
                Children =
                {
                    DisclosureItem("Content keys", "Your devices hold message and history keys. The service cannot decrypt message text or media."),
                    DisclosureItem("Network metadata", "Relays observe connecting IP addresses, timing, packet sizes, and group routing identifiers."),
                    DisclosureItem("Recipients", "People you message receive readable plaintext and may keep copies or demonstrate authorship.")
                }
            }));
    }

    private static Border Card(string title, Control content) => new()
    {
        Background = RaisedBrush,
        BorderBrush = StrokeBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(10),
        Padding = new Thickness(18, 16),
        Child = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                new TextBlock { Text = title, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush },
                content
            }
        }
    };

    private static Grid KeyValueRow(string key, string value)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        var k = new TextBlock { Text = key, FontSize = 13.5, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap };
        var v = new TextBlock { Text = value, FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush, HorizontalAlignment = HorizontalAlignment.Right };
        grid.Children.Add(k);
        Grid.SetColumn(v, 1);
        grid.Children.Add(v);
        return grid;
    }

    private static StackPanel DisclosureItem(string title, string detail) => new()
    {
        Spacing = 2,
        Children =
        {
            new TextBlock { Text = title, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush },
            new TextBlock { Text = detail, FontSize = 12.5, LineHeight = 18, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap }
        }
    };

    private static Border DisabledNotice(string text) => new()
    {
        Background = PanelBrush,
        BorderBrush = DividerBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(8),
        Padding = new Thickness(12, 9),
        Child = new TextBlock
        {
            Text = text,
            FontSize = 12.5,
            LineHeight = 18,
            Foreground = MutedBrush,
            TextWrapping = TextWrapping.Wrap
        }
    };

    private static Border CreatePill(string text, int column)
    {
        var pill = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#1F1F1F")),
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(999),
            Padding = new Thickness(9, 3),
            HorizontalAlignment = HorizontalAlignment.Right,
            Child = new TextBlock { Text = text, FontSize = 11.5, FontWeight = FontWeight.Medium, Foreground = SecondaryBrush }
        };
        Grid.SetColumn(pill, column);
        return pill;
    }

    private static TextBlock CreateSubtext(string text, int row, int column)
    {
        var tb = new TextBlock { Text = text, FontSize = 12, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap };
        Grid.SetRow(tb, row);
        Grid.SetColumn(tb, column);
        Grid.SetColumnSpan(tb, 2);
        return tb;
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}

