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
    public event Action<string>? AddFriendRequested;
    public event Action<string>? CompareCodesRequested;
    public event Action<string>? RemoveFriendRequested;
    public event Action<string>? BlockRequested;
    public event Action<string>? UnblockRequested;
    public event Action<string>? EditAliasRequested;
    public event Action<string>? CallRequested;
    public event Action<string, string>? RenameGroupRequested;
    public event Action<string, string>? AddGroupMemberRequested;
    public event Action<string, string>? RemoveGroupMemberRequested;
    public event Action<string>? LeaveGroupRequested;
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

    internal void ShowGroup(ConversationEntry group, IReadOnlyList<FriendEntry> allFriends, string? ownAccountId)
    {
        currentFriend = null;
        currentChat = group;
        headerTitle.Text = "Group details";
        AutomationProperties.SetName(backButton, OperatingSystem.IsAndroid() ? "Back" : "Close group details");
        body.Children.Clear();

        var avatar = new Border
        {
            Width = 68, Height = 68, CornerRadius = new CornerRadius(34),
            Background = Palette.Avatar,
            BorderBrush = Palette.AvatarBorder,
            BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Center,
            Child = new TextBlock
            {
                Text = group.Initial, FontSize = 26, FontWeight = FontWeight.SemiBold,
                Foreground = Palette.Primary,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        body.Children.Add(avatar);

        body.Children.Add(new TextBlock
        {
            Text = group.DisplayName, FontSize = 20, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, HorizontalAlignment = HorizontalAlignment.Center,
            TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
        });
        var members = group.Members ?? [];
        body.Children.Add(new TextBlock
        {
            Text = members.Count == 1 ? "1 member" : $"{members.Count} members",
            FontSize = 13, Foreground = SecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center
        });

        bool isOwnAdmin = ownAccountId is not null && members.Any(m => m.AccountId == ownAccountId && m.IsAdmin);
        if (isOwnAdmin)
        {
            var renameBox = new TextBox { Text = group.DisplayName, MaxLength = 64, PlaceholderText = "Group name" };
            renameBox.Classes.Add("login");
            var renameBtn = new Button { Content = "Rename", Classes = { "secondary" } };
            renameBtn.Click += (_, _) =>
            {
                string trimmed = (renameBox.Text ?? "").Trim();
                if (trimmed.Length > 0 && trimmed != group.DisplayName)
                    RenameGroupRequested?.Invoke(group.Id, trimmed);
            };
            var renameRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
            renameRow.Children.Add(renameBox);
            Grid.SetColumn(renameBtn, 1);
            renameRow.Children.Add(renameBtn);
            body.Children.Add(renameRow);
        }

        body.Children.Add(new TextBlock
        {
            Text = "Members", FontSize = 13, FontWeight = FontWeight.SemiBold,
            Foreground = SecondaryBrush, Margin = new Thickness(0, 6, 0, 0)
        });
        var memberIds = new HashSet<string>(members.Select(m => m.AccountId), StringComparer.Ordinal);
        foreach (var member in members)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10, MinHeight = 42 };
            row.Children.Add(new Border
            {
                Width = 32, Height = 32, CornerRadius = new CornerRadius(16),
                Background = Palette.Avatar,
                BorderBrush = Palette.AvatarBorder,
                BorderThickness = new Thickness(1),
                Child = new TextBlock
                {
                    Text = string.IsNullOrEmpty(member.DisplayName) ? "?" : member.DisplayName[..1].ToUpperInvariant(),
                    FontSize = 13, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            });
            var info = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            info.Children.Add(new TextBlock { Text = member.DisplayName, FontSize = 13.5, Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis });
            info.Children.Add(new TextBlock
            {
                Text = member.IsAdmin ? "@" + member.Handle + " · Admin" : "@" + member.Handle,
                FontSize = 11.5, Foreground = SecondaryBrush, TextTrimming = TextTrimming.CharacterEllipsis
            });
            Grid.SetColumn(info, 1);
            row.Children.Add(info);
            if (isOwnAdmin && member.AccountId != ownAccountId)
            {
                var removeBtn = new Button { Content = "Remove", Classes = { "link" }, FontSize = 12 };
                AutomationProperties.SetName(removeBtn, $"Remove {member.DisplayName}");
                string mId = member.AccountId;
                bool confirmRemove = false;
                removeBtn.Click += (_, _) =>
                {
                    if (!confirmRemove)
                    {
                        confirmRemove = true;
                        removeBtn.Content = "Confirm";
                        removeBtn.Classes.Add("danger");
                        removeBtn.Foreground = Brushes.White;
                        return;
                    }
                    RemoveGroupMemberRequested?.Invoke(group.Id, mId);
                };
                Grid.SetColumn(removeBtn, 2);
                row.Children.Add(removeBtn);
            }
            body.Children.Add(row);
        }

        var addable = isOwnAdmin ? allFriends.Where(f => f.Trust == FriendTrustState.Verified && !memberIds.Contains(f.Id)).ToList() : [];
        if (addable.Count > 0)
        {
            body.Children.Add(new TextBlock
            {
                Text = "Add member", FontSize = 13, FontWeight = FontWeight.SemiBold,
                Foreground = SecondaryBrush, Margin = new Thickness(0, 6, 0, 0)
            });
            foreach (var f in addable)
            {
                var addRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
                addRow.Children.Add(new TextBlock
                {
                    Text = f.DisplayName + " (@" + f.Handle + ")", FontSize = 13,
                    Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center,
                    TextTrimming = TextTrimming.CharacterEllipsis
                });
                var addBtn = new Button { Content = "Add", Classes = { "secondary" }, FontSize = 12 };
                string fid = f.Id;
                addBtn.Click += (_, _) => AddGroupMemberRequested?.Invoke(group.Id, fid);
                Grid.SetColumn(addBtn, 1);
                addRow.Children.Add(addBtn);
                body.Children.Add(addRow);
            }
        }

        bool soleAdminWithMembers = isOwnAdmin && members.Count > 1 &&
            !members.Any(m => m.IsAdmin && m.AccountId != ownAccountId);
        var leaveBtn = new Button
        {
            Content = "Leave group",
            Classes = { "danger" },
            Foreground = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, 12, 0, 0)
        };
        if (soleAdminWithMembers)
            body.Children.Add(new TextBlock
            {
                Text = "Another member becomes admin when you leave.",
                FontSize = 12, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
            });
        bool confirmLeave = false;
        leaveBtn.Click += (_, _) =>
        {
            if (!confirmLeave)
            {
                confirmLeave = true;
                leaveBtn.Content = "Confirm leave";
                return;
            }
            LeaveGroupRequested?.Invoke(group.Id);
        };
        body.Children.Add(leaveBtn);
        UiTextScale.Apply(this, UiTextScale.Current);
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
        if (friend.LocalAlias is not null && friend.ProfileName is { } profileName)
            body.Children.Add(new TextBlock
            {
                Text = $"Profile name · {profileName}", Foreground = SecondaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, TextWrapping = TextWrapping.Wrap
            });
        if (!fromChat && (!localWorkspace || chat is not null || friend.Trust is FriendTrustState.Verified or FriendTrustState.Pinned))
            body.Children.Add(messageBtn);
        if (!knownContact && (friend.Trust is FriendTrustState.Verified or FriendTrustState.Pinned))
        {
            var addFriendBtn = new Button
            {
                Content = "Add friend",
                HorizontalAlignment = HorizontalAlignment.Center,
                MinWidth = 136
            };
            addFriendBtn.Classes.Add("secondary");
            AutomationProperties.SetName(addFriendBtn, "Add friend");
            addFriendBtn.Click += (_, _) => AddFriendRequested?.Invoke(friend.Id);
            body.Children.Add(addFriendBtn);
        }
        if (callAccess && chat is { CanCall: true })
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
                    new TextBlock { Text = "Not in your friends", Foreground = WarningText, FontWeight = FontWeight.SemiBold },
                    new TextBlock { Text = "Confirm who this is before sharing anything private.", Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap } } } });
        }
        if (knownContact && localWorkspace)
        {
            body.Children.Add(ActionRow(friend.LocalAlias is null ? "Add private nickname" : "Edit private nickname", Icons.Edit,
                () => EditAliasRequested?.Invoke(friend.Id)));
        }
        if (friend.Trust is FriendTrustState.IdentityChanged or FriendTrustState.Blocked)
            body.Children.Add(BuildTrustCard(friend));
        if (serviceAuthenticated && friend.Trust is FriendTrustState.IdentityChanged or FriendTrustState.PendingVerification)
            body.Children.Add(ActionRow("Compare safety codes", Icons.ShieldCheck, () => CompareCodesRequested?.Invoke(friend.Id)));

        // Pin, mute and archive belong to the chat menu and long-press sheet; the profile
        // only carries actions about this person or the media shared with them.
        if (chat is not null && serviceAuthenticated && AccountAvailability.CanSendAttachments)
        {
            body.Children.Add(new Border { Height = 1, Background = DividerBrush });
            body.Children.Add(ActionRow("Shared items", Icons.Image, () => SharedItemsRequested?.Invoke(chat.Id)));
        }

        bool canRemoveFriend = knownContact;
        bool canBlockContact = !localWorkspace || AccountAvailability.CanInviteContacts;
        if (canRemoveFriend || canBlockContact)
        {
            var safetyActions = new StackPanel { Spacing = 4 };
            safetyActions.Children.Add(new Border { Height = 1, Background = DividerBrush, Margin = new Thickness(0, 0, 0, 4) });
            if (canRemoveFriend) safetyActions.Children.Add(ActionRow("Remove friend", Icons.UserMinus, () => RemoveFriendRequested?.Invoke(friend.Id)));
            if (canBlockContact && friend.Trust == FriendTrustState.Blocked)
                safetyActions.Children.Add(ActionRow("Unblock", Icons.ShieldCheck, () => UnblockRequested?.Invoke(friend.Id)));
            else if (canBlockContact)
                safetyActions.Children.Add(ActionRow("Block", Icons.ShieldAlert, () => BlockRequested?.Invoke(friend.Id), destructive: true));
            body.Children.Add(safetyActions);
        }
        UiTextScale.Apply(this, UiTextScale.Current);
    }

    private static Border BuildTrustCard(FriendEntry friend)
    {
        bool warn = friend.Trust is FriendTrustState.IdentityChanged;
        string title = warn ? "Identity changed" : "Blocked";

        string detail = friend.Trust switch
        {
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

        if (friend.Trust is FriendTrustState.IdentityChanged &&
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



