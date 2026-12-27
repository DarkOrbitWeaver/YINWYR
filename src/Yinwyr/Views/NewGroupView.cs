using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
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
        : this(friends, onCreate, onClose, openFriends, androidLayout: OperatingSystem.IsAndroid())
    {
    }

    internal NewGroupView(
        IReadOnlyList<FriendEntry> friends,
        Action<string, IReadOnlyList<string>> onCreate,
        Action onClose,
        Action openFriends,
        bool androidLayout)
    {
        this.onCreate = onCreate;
        this.onClose = onClose;

        HorizontalAlignment = HorizontalAlignment.Stretch;

        nameBox = new TextBox
        {
            PlaceholderText = "Group name",
            MaxLength = 64,
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (androidLayout) nameBox.MinHeight = 48;
        nameBox.Classes.Add("login");
        AutomationProperties.SetName(nameBox, "Group name");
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
                if (androidLayout) check.MinHeight = 48;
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

        errorText = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Palette.WarningText,
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap
        };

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

        nameBox.IsVisible = canPickMembers;
        var fields = new StackPanel
        {
            Spacing = 12,
            Children =
            {
                nameBox,
                new TextBlock
                {
                    Text = "Members", FontSize = 12.5, FontWeight = FontWeight.Medium,
                    Foreground = Palette.Secondary, IsVisible = canPickMembers
                },
                androidLayout ? memberList : new ScrollViewer { MaxHeight = 260, Content = memberList },
                errorText
            }
        };
        if (androidLayout)
        {
            Background = Palette.Canvas;
            var scroll = new ScrollViewer
            {
                Content = fields,
                Padding = new Thickness(16, 12, 16, 8),
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled
            };
            var actions = new Grid { Margin = new Thickness(16, 8, 16, 16), Children = { createButton, friendsButton } };
            foreach (var button in new[] { createButton, friendsButton })
            {
                button.MinHeight = 48;
                button.HorizontalAlignment = HorizontalAlignment.Stretch;
                button.HorizontalContentAlignment = HorizontalAlignment.Center;
            }
            Grid.SetRow(scroll, 1);
            Grid.SetRow(actions, 2);
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Children = { new AndroidPageHeader("New group", this.onClose), scroll, actions }
            };
        }
        else
        {
            MaxWidth = 420;
            CornerRadius = new CornerRadius(14);
            Padding = new Thickness(20);
            VerticalAlignment = VerticalAlignment.Center;
            fields.Children.Insert(0, new TextBlock
            {
                Text = "New group", FontSize = 18, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary
            });
            var cancel = new Button { Content = "Cancel", Classes = { "link" } };
            cancel.Click += (_, _) => this.onClose();
            fields.Children.Add(new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancel, createButton, friendsButton }
            });
            Child = fields;
        }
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
