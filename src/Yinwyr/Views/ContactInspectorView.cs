using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed class ContactInspectorView : UserControl
{
    private static readonly IBrush PanelBrush = Palette.Panel;
    private static readonly IBrush ChromeBrush = Palette.Chrome;
    private static readonly IBrush RaisedBrush = Palette.Raised;
    private static readonly IBrush DividerBrush = Palette.Divider;
    private static readonly IBrush StrokeBrush = Palette.Stroke;
    private static readonly IBrush PrimaryBrush = Palette.Primary;
    private static readonly IBrush SecondaryBrush = Palette.Secondary;
    private static readonly IBrush MutedBrush = Palette.Muted;
    private static readonly IBrush WarningFill = Palette.WarningFill;
    private static readonly IBrush WarningBorder = Palette.WarningBorder;
    private static readonly IBrush WarningText = Palette.WarningText;

    private readonly StackPanel body;
    private readonly Button backButton;
    private readonly TextBlock headerTitle;
    private bool localWorkspace; private bool knownContact = true;
    private bool openedFromChat;
    private bool serviceAuthenticated;
    private FriendEntry? currentFriend;
    private ConversationEntry? currentChat;
    private bool callAccess;
    private bool callVideoAccess;

    public event Action? CloseRequested;
    public event Action<string>? OpenMessageRequested;
    public event Action<string>? PinToggled;
    public event Action<string>? MuteToggled;
    public event Action<string>? ArchiveToggled;
    public event Action<string>? RemoveFriendRequested;
    public event Action<string>? BlockRequested;
    public event Action<string>? EditAliasRequested;
    public event Action<string>? CallRequested;
    public event Action<string>? VideoCallRequested;
    internal event Action<string>? SharedItemsRequested;

    public ContactInspectorView()
    {
        Background = OperatingSystem.IsAndroid() ? Palette.Canvas : PanelBrush;

        backButton = new Button
        {
            Width = OperatingSystem.IsAndroid() ? 44 : 40,
            Height = OperatingSystem.IsAndroid() ? 44 : 40,
            Content = Icons.Stroke(OperatingSystem.IsAndroid() ? Icons.ChevronLeft : Icons.Close,
                OperatingSystem.IsAndroid() ? 20 : 16, SecondaryBrush)
        };
        backButton.Classes.Add("icon-btn");
        string backName = OperatingSystem.IsAndroid() ? "Back" : "Close contact details";
        AutomationProperties.SetName(backButton, backName);
        ToolTip.SetTip(backButton, OperatingSystem.IsAndroid() ? "Back" : "Close");
        backButton.Click += (_, _) => CloseRequested?.Invoke();

        headerTitle = new TextBlock
        {
            Text = "Contact details",
            FontSize = 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(OperatingSystem.IsAndroid() ? "Auto,*" : "*,Auto"),
            Margin = new Thickness(16, 12)
        };
        if (OperatingSystem.IsAndroid())
        {
            headerGrid.Children.Add(backButton);
            Grid.SetColumn(headerTitle, 1);
            headerGrid.Children.Add(headerTitle);
        }
        else
        {
            headerGrid.Children.Add(headerTitle);
            Grid.SetColumn(backButton, 1);
            headerGrid.Children.Add(backButton);
        }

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
            Spacing = 12,
            MaxWidth = 480,
            Margin = new Thickness(20, 20, 20, 24)
        };

        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            HorizontalContentAlignment = HorizontalAlignment.Center,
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

    internal void SetLocalWorkspace() => localWorkspace = true;

    internal void SetCallAccess(bool allowed, bool video = false)
    {
        if (callAccess == allowed && callVideoAccess == video) return;
        callAccess = allowed;
        callVideoAccess = video;
        if (currentFriend is not null) ShowContact(currentFriend, currentChat, knownContact, openedFromChat);
    }

    internal void FocusCloseButton() => backButton.Focus();

    internal void SetServiceAccess(bool authenticated)
    {
        if (serviceAuthenticated == authenticated) return;
        serviceAuthenticated = authenticated;
        if (currentFriend is { } friend) ShowContact(friend, currentChat, knownContact, openedFromChat);
    }

    internal void ClearPrivateText()
    {
        currentFriend = null;
        currentChat = null;
        body.Children.Clear();
    }

    public void ShowContact(FriendEntry friend, ConversationEntry? chat, bool known = true, bool fromChat = false)
    {
        currentFriend = friend; knownContact = known; openedFromChat = fromChat;
        currentChat = chat;
        headerTitle.Text = "Contact details";
        backButton.Content = Icons.Stroke(OperatingSystem.IsAndroid() ? Icons.ChevronLeft : Icons.Close,
            OperatingSystem.IsAndroid() ? 20 : 16, SecondaryBrush);
        string backName = OperatingSystem.IsAndroid() ? "Back" : "Close contact details";
        AutomationProperties.SetName(backButton, backName);
        ToolTip.SetTip(backButton, OperatingSystem.IsAndroid() ? "Back" : "Close");

        body.Children.Clear();

        const double avatarSize = 108;
        var avatar = new Border
        {
            Width = avatarSize,
            Height = avatarSize,
            CornerRadius = new CornerRadius(avatarSize / 2),
            Background = AvatarVisual.Background(friend.Id),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = AvatarVisual.Initials(friend.DisplayName, friend.Handle),
                FontSize = 40,
                FontWeight = FontWeight.SemiBold,
                Foreground = AvatarVisual.Foreground(friend.Id),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        AutomationProperties.SetName(avatar, $"{friend.DisplayName} avatar");

        var nameText = new TextBlock
        {
            Text = friend.DisplayName,
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };

        var handleText = new TextBlock
        {
            Text = $"@{friend.Handle}",
            FontSize = 13,
            Foreground = SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center
        };

        var messageBtn = new Button
        {
            Content = "Message",
            HorizontalAlignment = HorizontalAlignment.Center,
            MinWidth = 136
        };
        messageBtn.Classes.Add("primary");
        messageBtn.Click += (_, _) => OpenMessageRequested?.Invoke(friend.Id);

        body.Children.Add(new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { avatar, nameText, handleText }
        });
        if (friend.Trust == FriendTrustState.Verified)
            body.Children.Add(new TextBlock
            {
                Text = "Identity verified", FontSize = 12, Foreground = SecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center
            });
        if (friend.LocalAlias is not null && friend.ProfileName is { } profileName)
            body.Children.Add(new TextBlock
            {
                Text = $"Profile name · {profileName}", Foreground = SecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
        if (!fromChat && (!localWorkspace || chat is not null ||
            serviceAuthenticated && AccountAvailability.CanInviteContacts && friend.Trust == FriendTrustState.Verified))
            body.Children.Add(messageBtn);
        if (callAccess && friend.Trust == FriendTrustState.Verified && chat is not null)
        {
            var callActions = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 12,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            callActions.Children.Add(CallVisuals.CreateSquareButton(Icons.Phone, "Voice call",
                () => CallRequested?.Invoke(chat.Id), 48));
            if (callVideoAccess)
                callActions.Children.Add(CallVisuals.CreateSquareButton(Icons.Video, "Video call",
                    () => VideoCallRequested?.Invoke(chat.Id), 48));
            body.Children.Add(callActions);
        }

        if (!knownContact)
        {
            body.Children.Add(new Border { Background = WarningFill, BorderBrush = WarningBorder, BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(8), Padding = new Thickness(12),
                Child = new StackPanel { Spacing = 6, Children = {
                    new TextBlock { Text = "Not in your contacts", Foreground = WarningText, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = "Names, usernames and avatars can change. Check the account identity before trusting a new contact.", Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap } } } });
        }
        if (knownContact && localWorkspace)
        {
            body.Children.Add(ActionRow(friend.LocalAlias is null ? "Add private nickname" : "Edit private nickname", Icons.Edit,
                () => EditAliasRequested?.Invoke(friend.Id)));
        }
        if (friend.Trust != FriendTrustState.Verified)
            body.Children.Add(BuildTrustCard(friend));

        if (chat is not null)
        {
            var chatControls = new StackPanel { Spacing = 4 };
            chatControls.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 0, 0, 4) });
            chatControls.Children.Add(ActionRow(chat.IsPinned ? "Unpin chat" : "Pin chat", chat.IsPinned ? Icons.Unpin : Icons.Pin, () => PinToggled?.Invoke(chat.Id)));
            chatControls.Children.Add(ActionRow(chat.IsMuted ? "Unmute notifications" : "Mute notifications", chat.IsMuted ? Icons.Bell : Icons.BellOff, () => MuteToggled?.Invoke(chat.Id)));
            chatControls.Children.Add(ActionRow(chat.IsArchived ? "Unarchive chat" : "Archive chat", chat.IsArchived ? Icons.Unarchive : Icons.Archive, () => ArchiveToggled?.Invoke(chat.Id)));
            body.Children.Add(chatControls);
            if (serviceAuthenticated && AccountAvailability.CanSendAttachments)
            {
                body.Children.Add(new Border { Height = 1, Background = DividerBrush });
                body.Children.Add(ActionRow("Shared items", Icons.Image, () => SharedItemsRequested?.Invoke(chat.Id)));
            }
        }

        bool canRemoveFriend = knownContact;
        bool canBlockContact = !localWorkspace || serviceAuthenticated && AccountAvailability.CanInviteContacts;
        if (canRemoveFriend || canBlockContact)
        {
            var safetyActions = new StackPanel { Spacing = 4 };
            safetyActions.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 0, 0, 4) });
            if (canRemoveFriend) safetyActions.Children.Add(ActionRow("Remove friend", Icons.UserMinus, () => RemoveFriendRequested?.Invoke(friend.Id)));
            if (canBlockContact) safetyActions.Children.Add(ActionRow(
                friend.Trust == FriendTrustState.Blocked ? "Blocked on this device" : "Block",
                Icons.ShieldAlert,
                () => BlockRequested?.Invoke(friend.Id),
                enabled: friend.Trust != FriendTrustState.Blocked,
                destructive: friend.Trust != FriendTrustState.Blocked));
            body.Children.Add(safetyActions);
        }
        UiTextScale.Apply(this, UiTextScale.Current);
    }

    private static Border BuildTrustCard(FriendEntry friend)
    {
        bool warn = friend.Trust is FriendTrustState.IdentityChanged or FriendTrustState.PendingVerification;
        string title = friend.Trust switch
        {
            FriendTrustState.PendingVerification => "Not verified yet",
            FriendTrustState.IdentityChanged => "Identity changed",
            FriendTrustState.Blocked => "Blocked",
            _ => "Unknown"
        };

        string detail = friend.Trust switch
        {
            FriendTrustState.PendingVerification => "Confirm this contact’s identity before sending.",
            FriendTrustState.IdentityChanged => "Sending is paused. Confirm with this person using a trusted channel.",
            FriendTrustState.Blocked => "Messages and invitations from this account are stopped on this device.",
            _ => ""
        };

        var stack = new StackPanel { Spacing = 8 };
        stack.Children.Add(new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children =
            {
                Icons.Stroke(warn ? Icons.ShieldAlert : Icons.ShieldCheck, 16, warn ? WarningText : PrimaryBrush),
                new TextBlock
                {
                    Text = title,
                    FontSize = 13.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = warn ? WarningText : PrimaryBrush,
                    VerticalAlignment = VerticalAlignment.Center
                }
            }
        });

        stack.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 12.5,
            LineHeight = 18,
            Foreground = warn ? WarningText : SecondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });

        if ((friend.Trust is FriendTrustState.PendingVerification or FriendTrustState.IdentityChanged) &&
            !string.IsNullOrWhiteSpace(friend.VerificationFingerprint))
        {
            stack.Children.Add(new Expander
            {
                Header = "Safety code",
                Content = new Border
                {
                Background = Palette.DeepSurface,
                BorderBrush = DividerBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(10, 8),
                Child = new SelectableTextBlock
                {
                    Text = friend.VerificationFingerprint,
                    FontFamily = new FontFamily("Consolas, Segoe UI"),
                    FontSize = 12,
                    LineHeight = 18,
                    Foreground = PrimaryBrush,
                    TextWrapping = TextWrapping.Wrap
                }
                }
            });
        }

        return new Border
        {
            Background = warn ? WarningFill : RaisedBrush,
            BorderBrush = warn ? WarningBorder : StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(14, 12),
            Child = stack
        };
    }

    private static Button ActionRow(string label, string iconData, Action onClick, bool enabled = true, bool destructive = false)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Margin = new Thickness(4, 7)
        };
        var iconBrush = !enabled ? MutedBrush : destructive ? Palette.ErrorText : SecondaryBrush;
        var textBrush = !enabled ? MutedBrush : destructive ? Palette.ErrorText : PrimaryBrush;
        row.Children.Add(Icons.Stroke(iconData, 18, iconBrush));
        var text = new TextBlock
        {
            Text = label,
            FontSize = 13.5,
            Foreground = textBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var btn = new Button
        {
            Content = row,
            IsEnabled = enabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 40
        };
        btn.Classes.Add("list-row");
        AutomationProperties.SetName(btn, label);
        btn.Click += (_, _) => onClick();
        return btn;
    }

}



