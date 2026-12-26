using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed class NewGroupView : Border
{
    private readonly TextBox nameBox;
    private readonly Button createButton;
    private readonly TextBlock errorText;
    private readonly HashSet<string> selectedIds = new(StringComparer.Ordinal);
    private readonly Action<string, IReadOnlyList<string>> onCreate;
    private readonly Action onClose;

    public NewGroupView(
        IReadOnlyList<FriendEntry> friends,
        Action<string, IReadOnlyList<string>> onCreate,
        Action onClose,
        Action openFriends)
    {
        this.onCreate = onCreate;
        this.onClose = onClose;

        MaxWidth = 420;
        CornerRadius = new CornerRadius(14);
        Padding = new Thickness(20);
        HorizontalAlignment = HorizontalAlignment.Stretch;
        VerticalAlignment = VerticalAlignment.Center;

        var title = new TextBlock
        {
            Text = "New group",
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary
        };

        nameBox = new TextBox
        {
            PlaceholderText = "Group name",
            MaxLength = 64,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        nameBox.Classes.Add("login");
        nameBox.TextChanged += (_, _) => UpdateButton();

        var memberList = new StackPanel { Spacing = 4 };
        var available = friends.Where(f => f.Trust == FriendTrustState.Verified).ToList();
        bool canPickMembers = available.Count > 0;
        if (!canPickMembers)
        {
            memberList.Children.Add(new TextBlock
            {
                Text = "In Friends, open a profile and choose Compare safety codes to verify them.",
                FontSize = 13,
                Foreground = Palette.Secondary,
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 6)
            });
        }
        else
        {
            foreach (var friend in available)
            {
                var check = new CheckBox
                {
                    Content = new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        Spacing = 10,
                        Children =
                        {
                            new Border
                            {
                                Width = 30,
                                Height = 30,
                                CornerRadius = new CornerRadius(15),
                                Background = Palette.Avatar,
                                BorderBrush = Palette.AvatarBorder,
                                BorderThickness = new Thickness(1),
                                Child = new TextBlock
                                {
                                    Text = friend.Initial,
                                    FontSize = 13,
                                    FontWeight = FontWeight.SemiBold,
                                    Foreground = Palette.Primary,
                                    HorizontalAlignment = HorizontalAlignment.Center,
                                    VerticalAlignment = VerticalAlignment.Center
                                }
                            },
                            new StackPanel
                            {
                                VerticalAlignment = VerticalAlignment.Center,
                                Children =
                                {
                                    new TextBlock { Text = friend.DisplayName, FontSize = 13.5, FontWeight = FontWeight.Medium, Foreground = Palette.Primary },
                                    new TextBlock { Text = "@" + friend.Handle, FontSize = 12, Foreground = Palette.Secondary }
                                }
                            }
                        }
                    },
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    Margin = new Thickness(0, 2)
                };
                string fid = friend.Id;
                check.IsCheckedChanged += (_, _) =>
                {
                    if (check.IsChecked == true) selectedIds.Add(fid);
                    else selectedIds.Remove(fid);
                    UpdateButton();
                };
                memberList.Children.Add(check);
            }
        }

        var scroller = new ScrollViewer
        {
            MaxHeight = 260,
            Content = memberList
        };

        errorText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Palette.WarningText,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap
        };

        var cancelButton = new Button
        {
            Content = "Cancel",
            Classes = { "link" }
        };
        cancelButton.Click += (_, _) => this.onClose();

        createButton = new Button
        {
            Content = "Create group",
            Classes = { "primary" },
            IsEnabled = false,
            IsVisible = canPickMembers
        };
        createButton.Click += (_, _) => Submit();

        var friendsButton = new Button
        {
            Content = "Go to Friends",
            Classes = { "primary" },
            IsVisible = !canPickMembers
        };
        friendsButton.Click += (_, _) => openFriends();

        var footer = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Right,
            Children = { cancelButton, createButton, friendsButton }
        };

        nameBox.IsVisible = canPickMembers;
        Child = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                title,
                nameBox,
                new TextBlock
                {
                    Text = "Members", FontSize = 12.5, FontWeight = FontWeight.Medium,
                    Foreground = Palette.Secondary, IsVisible = canPickMembers
                },
                scroller,
                errorText,
                footer
            }
        };
        Loaded += (_, _) =>
        {
            if (!canPickMembers) friendsButton.Focus();
        };
    }

    private void UpdateButton()
    {
        string trimmed = (nameBox.Text ?? "").Trim();
        createButton.IsEnabled = trimmed.Length > 0 && selectedIds.Count > 0;
        errorText.IsVisible = false;
    }

    private void Submit()
    {
        string trimmed = (nameBox.Text ?? "").Trim();
        if (trimmed.Length == 0 || selectedIds.Count == 0)
        {
            errorText.Text = "Enter a group name and pick at least one member.";
            errorText.IsVisible = true;
            return;
        }
        onCreate(trimmed, selectedIds.ToList());
    }
}
