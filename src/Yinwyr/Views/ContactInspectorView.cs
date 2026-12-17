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
    private static readonly IBrush PanelBrush = Brush("#111111");
    private static readonly IBrush ChromeBrush = Brush("#0B0B0B");
    private static readonly IBrush RaisedBrush = Brush("#181818");
    private static readonly IBrush DividerBrush = Brush("#222222");
    private static readonly IBrush StrokeBrush = Brush("#2E2E2E");
    private static readonly IBrush PrimaryBrush = Brush("#F5F5F5");
    private static readonly IBrush SecondaryBrush = Brush("#AAAAAA");
    private static readonly IBrush MutedBrush = Brush("#787878");
    private static readonly IBrush WarningFill = Brush("#1A1610");
    private static readonly IBrush WarningBorder = Brush("#594A2E");
    private static readonly IBrush WarningText = Brush("#E6CF9E");

    private readonly StackPanel body;
    private readonly Button backButton;
    private readonly TextBlock headerTitle;
    private bool localWorkspace; private bool knownContact = true;
    private bool serviceAuthenticated;
    private FriendEntry? currentFriend;
    private ConversationEntry? currentChat;
    private bool dockedView;

    public event Action? CloseRequested;
    public event Action<string>? OpenMessageRequested;
    public event Action<string>? PinToggled;
    public event Action<string>? MuteToggled;
    public event Action<string>? ArchiveToggled;
    public event Action<string>? RemoveFriendRequested;
    public event Action<string>? BlockRequested;
    public event Action<string>? EditAliasRequested;
    public event Action<string, SharedAttachmentEntry>? AttachmentOpenRequested;
    internal Func<string, SharedAttachmentFilter, int, int, IReadOnlyList<SharedAttachmentEntry>>? SharedItemsReader { get; set; }

    public ContactInspectorView()
    {
        Background = PanelBrush;

        backButton = new Button
        {
            Content = Icons.Stroke(Icons.Close, 16, SecondaryBrush)
        };
        backButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(backButton, "Close contact details");
        ToolTip.SetTip(backButton, "Close");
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
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 12)
        };
        headerGrid.Children.Add(headerTitle);
        Grid.SetColumn(backButton, 1);
        headerGrid.Children.Add(backButton);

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
            Spacing = 16,
            MaxWidth = 480,
            Margin = new Thickness(20, 28, 20, 24)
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

    internal void SetLocalWorkspace() => localWorkspace = true;

    internal void SetServiceAccess(bool authenticated)
    {
        if (serviceAuthenticated == authenticated) return;
        serviceAuthenticated = authenticated;
        if (currentFriend is { } friend) ShowContact(friend, currentChat, dockedView, knownContact);
    }

    internal void ClearPrivateText()
    {
        currentFriend = null;
        currentChat = null;
        body.Children.Clear();
    }

    public void ShowContact(FriendEntry friend, ConversationEntry? chat, bool docked, bool known = true)
    {
        currentFriend = friend; knownContact = known;
        currentChat = chat;
        dockedView = docked;
        headerTitle.Text = "Contact details";
        backButton.Content = Icons.Stroke(docked ? Icons.Close : Icons.ChevronLeft, 16, SecondaryBrush);
        AutomationProperties.SetName(backButton, docked ? "Close contact details" : "Back");
        ToolTip.SetTip(backButton, docked ? "Close" : "Back");

        body.Children.Clear();

        var avatar = new Border
        {
            Width = 64,
            Height = 64,
            CornerRadius = new CornerRadius(32),
            Background = new SolidColorBrush(Color.Parse("#1F1F1F")),
            BorderBrush = new SolidColorBrush(Color.Parse("#343434")),
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = friend.Initial,
                FontSize = 24,
                FontWeight = FontWeight.SemiBold,
                Foreground = PrimaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };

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
        if (friend.LocalAlias is not null && friend.ProfileName is { } profileName)
            body.Children.Add(new TextBlock
            {
                Text = $"Profile name · {profileName}", Foreground = SecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
        if (!docked && (!localWorkspace || chat is not null ||
            serviceAuthenticated && AccountAvailability.CanInviteContacts && friend.Trust == FriendTrustState.Verified))
            body.Children.Add(messageBtn);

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
            var chatControls = new StackPanel { Spacing = 8 };
            chatControls.Children.Add(new Border { Height = 1, Background = DividerBrush });
            chatControls.Children.Add(ActionRow(chat.IsPinned ? "Unpin chat" : "Pin chat", chat.IsPinned ? Icons.Unpin : Icons.Pin, () => PinToggled?.Invoke(chat.Id)));
            chatControls.Children.Add(ActionRow(chat.IsMuted ? "Unmute notifications" : "Mute notifications", chat.IsMuted ? Icons.Bell : Icons.BellOff, () => MuteToggled?.Invoke(chat.Id)));
            chatControls.Children.Add(ActionRow(chat.IsArchived ? "Unarchive chat" : "Archive chat", chat.IsArchived ? Icons.Unarchive : Icons.Archive, () => ArchiveToggled?.Invoke(chat.Id)));
            body.Children.Add(chatControls);
            if (serviceAuthenticated && AccountAvailability.CanSendAttachments && SharedItemsReader is { } read)
            {
                var shared = new SharedAttachmentsView((filter, offset, count) => read(chat.Id, filter, offset, count));
                shared.OpenRequested += message => AttachmentOpenRequested?.Invoke(chat.Id, message);
                body.Children.Add(new Border { Height = 1, Background = DividerBrush });
                body.Children.Add(shared);
            }
        }

        if (!localWorkspace || serviceAuthenticated && AccountAvailability.CanInviteContacts && friend.Trust != FriendTrustState.Blocked)
        {
            var safetyActions = new StackPanel { Spacing = 8 };
            safetyActions.Children.Add(new Border { Height = 1, Background = DividerBrush });
            if (!localWorkspace && knownContact) safetyActions.Children.Add(ActionRow("Remove friend", Icons.UserMinus, () => RemoveFriendRequested?.Invoke(friend.Id)));
            safetyActions.Children.Add(ActionRow(
                friend.Trust == FriendTrustState.Blocked ? "Blocked on this device" : "Block",
                Icons.ShieldAlert,
                () => BlockRequested?.Invoke(friend.Id),
                enabled: friend.Trust != FriendTrustState.Blocked));
            body.Children.Add(safetyActions);
        }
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
                Background = new SolidColorBrush(Color.Parse("#0E0E0E")),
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

    private static Button ActionRow(string label, string iconData, Action onClick, bool enabled = true)
    {
        var row = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 10,
            Margin = new Thickness(12, 9)
        };
        row.Children.Add(Icons.Stroke(iconData, 16, enabled ? SecondaryBrush : MutedBrush));
        var text = new TextBlock
        {
            Text = label,
            FontSize = 13.5,
            Foreground = enabled ? PrimaryBrush : MutedBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(text, 1);
        row.Children.Add(text);

        var btn = new Button
        {
            Content = row,
            IsEnabled = enabled,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            MinHeight = 44
        };
        btn.Classes.Add("list-row");
        AutomationProperties.SetName(btn, label);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}



