using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;

namespace Yinwyr.Views;

internal sealed class ChatPane : UserControl
{
    private const int MaxUtf8Bytes = 8192;

    private static readonly IBrush ChromeBrush = Brush("#0B0B0B");
    private static readonly IBrush CanvasBrush = Brush("#080808");
    private static readonly IBrush PanelBrush = Brush("#111111");
    private static readonly IBrush InsetBrush = Brush("#141414");
    private static readonly IBrush IncomingBrush = Brush("#161616");
    private static readonly IBrush OutgoingBrush = Brush("#262626");
    private static readonly IBrush IncomingBorder = Brush("#252525");
    private static readonly IBrush OutgoingBorder = Brush("#363636");
    private static readonly IBrush MatchBorder = Brush("#D8D8D8");
    private static readonly IBrush DividerBrush = Brush("#222222");
    private static readonly IBrush StrokeBrush = Brush("#2E2E2E");
    private static readonly IBrush PrimaryBrush = Brush("#F5F5F5");
    private static readonly IBrush SecondaryBrush = Brush("#AAAAAA");
    private static readonly IBrush MutedBrush = Brush("#787878");
    private static readonly IBrush WarningFill = Brush("#1A1610");
    private static readonly IBrush WarningBorder = Brush("#594A2E");
    private static readonly IBrush WarningText = Brush("#E6CF9E");

    private readonly Button backButton;
    private readonly Button headerIdentityButton;
    private readonly TextBlock avatarText;
    private readonly TextBlock titleText;
    private readonly TextBlock subtitleText;
    private readonly Button searchToggleButton;
    private readonly Button moreButton;
    private readonly Border searchBar;
    private readonly TextBox chatSearchBox;
    private readonly TextBlock searchCountText;
    private readonly Border statusBanner;
    private readonly TextBlock statusBannerText;
    private readonly ScrollViewer historyScroll;
    private readonly StackPanel timelineHost;
    private readonly TextBox composerBox;
    private readonly TextBlock byteCounterText;
    private readonly Button attachButton;
    private readonly Button sendButton;
    private readonly Border composerFrame;
    private readonly Grid timelineColumn;
    private readonly Grid composerColumn;
    private readonly TextBlock composerHintText;

    private ConversationEntry? current;
    private double textScale = 1.0;
    private bool enterSends = true;
    private bool compactMode;
    private bool isNarrow;
    private string searchTerm = "";
    private readonly List<Border> searchMatchTargets = [];
    private int activeMatchIndex = -1;
    private bool updatingComposer;
    private bool messagingAccess;
    private bool workspaceBusy;

    public event Action? BackRequested;
    public event Action? DetailsRequested;
    public event Action<string>? DraftChanged;
    public event Action<ConversationEntry, string>? SendRequested;
    public event Action? RefreshRequested;
    public event Action<ConversationEntry>? ManageMembershipRequested;
    public event Action<ConversationEntry>? PinToggled;
    public event Action<ConversationEntry>? MuteToggled;
    public event Action<ConversationEntry>? ArchiveToggled;
    public event Action<ConversationEntry>? DeleteChatRequested;
    public event Action<MessageEntry>? CopyMessageRequested;
    public event Action<MessageEntry>? MessageDetailsRequested;
    public event Action<MessageEntry>? DeleteMessageRequested;

    public string CurrentDraft => composerBox.Text ?? "";
    public Vector ScrollOffset
    {
        get => historyScroll.Offset;
        set => historyScroll.Offset = value;
    }

    public ChatPane()
    {
        Background = CanvasBrush;

        backButton = IconActionButton(Icons.ChevronLeft, "Back", 18);
        backButton.Click += (_, _) => BackRequested?.Invoke();

        avatarText = new TextBlock
        {
            FontSize = 14,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        var avatar = new Border
        {
            Width = 36,
            Height = 36,
            CornerRadius = new CornerRadius(18),
            Background = new SolidColorBrush(Color.Parse("#1D1D1D")),
            BorderBrush = new SolidColorBrush(Color.Parse("#303030")),
            BorderThickness = new Thickness(1),
            Child = avatarText
        };

        titleText = new TextBlock
        {
            FontSize = 15.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        subtitleText = new TextBlock
        {
            FontSize = 12,
            Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var identityStack = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                avatar,
                new StackPanel
                {
                    Spacing = 1,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { titleText, subtitleText }
                }
            }
        };

        headerIdentityButton = new Button
        {
            Content = identityStack,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4),
            CornerRadius = new CornerRadius(8),
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        headerIdentityButton.Classes.Add("link");
        AutomationProperties.SetName(headerIdentityButton, "Contact details");
        ToolTip.SetTip(headerIdentityButton, "Contact details");
        headerIdentityButton.Click += (_, _) => DetailsRequested?.Invoke();

        searchToggleButton = IconActionButton(Icons.Search, "Search in chat (Ctrl+F)", 17);
        searchToggleButton.Click += (_, _) => ToggleSearch();

        moreButton = IconActionButton(Icons.More, "More actions", 18);
        moreButton.Click += (_, _) => OpenHeaderMenu();

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 6,
            Margin = new Thickness(14, 10)
        };
        headerGrid.Children.Add(backButton);
        Grid.SetColumn(headerIdentityButton, 1);
        headerGrid.Children.Add(headerIdentityButton);
        Grid.SetColumn(searchToggleButton, 2);
        headerGrid.Children.Add(searchToggleButton);
        Grid.SetColumn(moreButton, 3);
        headerGrid.Children.Add(moreButton);

        var header = new Border
        {
            Background = ChromeBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            MinHeight = 58,
            Child = headerGrid
        };

        chatSearchBox = new TextBox
        {
            PlaceholderText = "Search in conversation",
            VerticalContentAlignment = VerticalAlignment.Center
        };
        chatSearchBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(chatSearchBox, "Search in conversation");
        chatSearchBox.TextChanged += (_, _) =>
        {
            searchTerm = chatSearchBox.Text?.Trim() ?? "";
            RebuildTimeline();
        };
        chatSearchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                StepMatch(e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? -1 : 1);
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                CloseSearch();
                e.Handled = true;
            }
        };

        searchCountText = new TextBlock
        {
            FontSize = 12,
            Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(6, 0)
        };

        var prevMatchBtn = IconActionButton(Icons.ChevronUp, "Previous match", 15);
        prevMatchBtn.Width = 30;
        prevMatchBtn.Height = 30;
        prevMatchBtn.Click += (_, _) => StepMatch(-1);

        var nextMatchBtn = IconActionButton(Icons.ChevronDown, "Next match", 15);
        nextMatchBtn.Width = 30;
        nextMatchBtn.Height = 30;
        nextMatchBtn.Click += (_, _) => StepMatch(1);

        var closeSearchBtn = IconActionButton(Icons.Close, "Close search", 15);
        closeSearchBtn.Width = 30;
        closeSearchBtn.Height = 30;
        closeSearchBtn.Click += (_, _) => CloseSearch();

        var searchFieldGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto,Auto"),
            ColumnSpacing = 6,
            Children =
            {
                Icons.Stroke(Icons.Search, 15, MutedBrush),
                chatSearchBox,
                searchCountText,
                prevMatchBtn,
                nextMatchBtn,
                closeSearchBtn
            }
        };
        Grid.SetColumn(chatSearchBox, 1);
        Grid.SetColumn(searchCountText, 2);
        Grid.SetColumn(prevMatchBtn, 3);
        Grid.SetColumn(nextMatchBtn, 4);
        Grid.SetColumn(closeSearchBtn, 5);

        searchBar = new Border
        {
            IsVisible = false,
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(16, 8),
            Child = searchFieldGrid
        };

        statusBannerText = new TextBlock
        {
            FontSize = 12.5,
            LineHeight = 18,
            Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusBanner = new Border
        {
            IsVisible = false,
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Padding = new Thickness(18, 8),
            Child = statusBannerText
        };

        timelineHost = new StackPanel
        {
            Spacing = 0,
            Margin = new Thickness(24, 18, 24, 18)
        };

        timelineColumn = new Grid
        {
            MaxWidth = 880,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Children = { timelineHost }
        };

        historyScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = timelineColumn
        };

        attachButton = IconActionButton(Icons.Paperclip, "Attach file", 18);
        attachButton.IsEnabled = false;
        ToolTip.SetTip(attachButton, "Attachments are held until media decoding and quota checks qualify.");

        composerBox = new TextBox
        {
            PlaceholderText = "Message",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 24,
            MaxHeight = 136,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        composerBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(composerBox, "Message");
        composerBox.TextChanged += (_, _) =>
        {
            if (updatingComposer) return;
            UpdateByteCounter();
            UpdateSendButtonState();
            DraftChanged?.Invoke(composerBox.Text ?? "");
        };
        
        composerBox.KeyDown += OnComposerKeyDown;

        byteCounterText = new TextBlock
        {
            IsVisible = false,
            FontSize = 11.5,
            Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(4, 0)
        };

        sendButton = new Button
        {
            Width = 34,
            Height = 34,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            IsEnabled = false,
            Content = Icons.Stroke(Icons.Send, 16, MutedBrush),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        sendButton.Classes.Add("primary");
        AutomationProperties.SetName(sendButton, "Send");
        ToolTip.SetTip(sendButton, "Send message");
        sendButton.Click += (_, _) => RequestSend();

        var composerInnerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            ColumnSpacing = 8,
            VerticalAlignment = VerticalAlignment.Center
        };
        composerInnerGrid.Children.Add(attachButton);
        Grid.SetColumn(composerBox, 1);
        composerInnerGrid.Children.Add(composerBox);
        Grid.SetColumn(byteCounterText, 2);
        composerInnerGrid.Children.Add(byteCounterText);
        Grid.SetColumn(sendButton, 3);
        composerInnerGrid.Children.Add(sendButton);

        composerFrame = new Border
        {
            Background = InsetBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(8, 6),
            Child = composerInnerGrid
        };
        composerBox.GotFocus += (_, _) => composerFrame.BorderBrush = new SolidColorBrush(Color.Parse("#4A4A4A"));
        composerBox.LostFocus += (_, _) => composerFrame.BorderBrush = StrokeBrush;

        composerHintText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MutedBrush,
            Margin = new Thickness(4, 5, 4, 0)
        };

        var composerStack = new StackPanel { Children = { composerFrame, composerHintText } };
        composerColumn = new Grid
        {
            MaxWidth = 880,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(24, 12, 24, 14),
            Children = { composerStack }
        };

        var composerBar = new Border
        {
            Background = ChromeBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = composerColumn
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto") };
        root.Children.Add(header);
        Grid.SetRow(searchBar, 1);
        root.Children.Add(searchBar);
        Grid.SetRow(statusBanner, 2);
        root.Children.Add(statusBanner);
        Grid.SetRow(historyScroll, 3);
        root.Children.Add(historyScroll);
        Grid.SetRow(composerBar, 4);
        root.Children.Add(composerBar);

        Content = root;
        SizeChanged += (_, e) => UpdateResponsiveMetrics(e.NewSize.Width);
        UpdateComposerHint();
    }

    public void LoadConversation(ConversationEntry entry, string draft, Vector savedScroll, bool compact)
    {
        current = entry;
        compactMode = compact;
        backButton.IsVisible = compact;

        avatarText.Text = entry.Initial;
        titleText.Text = entry.DisplayName;

        string trustLabel = entry.Trust switch
        {
            FriendTrustState.Verified => "Verified",
            FriendTrustState.PendingVerification => "Unverified contact",
            FriendTrustState.IdentityChanged => "Identity changed",
            FriendTrustState.Blocked => "Blocked",
            _ => ""
        };
        subtitleText.Text = string.IsNullOrEmpty(entry.Handle)
            ? trustLabel
            : $"@{entry.Handle} \u00B7 {trustLabel}";

        UpdateStatusBanner(entry);

        updatingComposer = true;
        composerBox.Text = draft;
        composerBox.CaretIndex = draft.Length;
        updatingComposer = false;
        UpdateByteCounter();
        UpdateSendButtonState();

        searchBar.IsVisible = false;
        chatSearchBox.Text = "";
        searchTerm = "";

        RebuildTimeline();
        historyScroll.Offset = savedScroll;
    }

    internal void RefreshConversationSettings(ConversationEntry updated)
    {
        if (current?.Id == updated.Id) current = updated;
    }

    public void SetCompactMode(bool compact)
    {
        compactMode = compact;
        backButton.IsVisible = compact;
    }

    public void ApplyPreferences(double scale, bool enterToSend)
    {
        textScale = scale;
        enterSends = enterToSend;
        composerBox.FontSize = 15 * scale;
        UpdateComposerHint();
        RebuildTimeline();
    }

    public void ToggleSearch()
    {
        if (current is null) return;
        if (searchBar.IsVisible)
        {
            CloseSearch();
            return;
        }
        searchBar.IsVisible = true;
        chatSearchBox.Focus();
    }

    public bool CloseTransientSearch()
    {
        if (!searchBar.IsVisible) return false;
        CloseSearch();
        return true;
    }

    public void FocusComposer() => composerBox.Focus();

    private void CloseSearch()
    {
        searchBar.IsVisible = false;
        chatSearchBox.Text = "";
        searchTerm = "";
        RebuildTimeline();
    }

    private void UpdateResponsiveMetrics(double width)
    {
        bool narrow = width < 520;
        if (isNarrow != narrow)
        {
            isNarrow = narrow;
            timelineHost.Margin = narrow ? new Thickness(14) : new Thickness(24, 18);
            composerColumn.Margin = narrow ? new Thickness(14, 10, 14, 12) : new Thickness(24, 12, 24, 14);
        }

        double maxBubble = narrow
            ? Math.Max(180, width - 56)
            : Math.Min(540, Math.Max(220, (Math.Min(width, 880) - 48) * 0.78));

        foreach (var child in timelineHost.Children)
        {
            if (child is Grid row && row.Tag is Border bubble)
            {
                bubble.MaxWidth = maxBubble;
            }
        }
    }

    private void UpdateStatusBanner(ConversationEntry entry)
    {
        if (entry.Trust == FriendTrustState.IdentityChanged)
        {
            statusBanner.Background = WarningFill;
            statusBanner.BorderBrush = WarningBorder;
            statusBannerText.Foreground = WarningText;
            statusBannerText.Text = $"{entry.DisplayName}'s identity changed. Check with {entry.DisplayName} another way before sending.";
            statusBanner.IsVisible = true;
        }
        else if (entry.Trust == FriendTrustState.Blocked)
        {
            statusBanner.Background = PanelBrush;
            statusBanner.BorderBrush = DividerBrush;
            statusBannerText.Foreground = SecondaryBrush;
            statusBannerText.Text = "Blocked on this device. New messages and requests are stopped.";
            statusBanner.IsVisible = true;
        }
        else if (entry.Trust == FriendTrustState.PendingVerification)
        {
            statusBanner.Background = PanelBrush;
            statusBanner.BorderBrush = DividerBrush;
            statusBannerText.Foreground = SecondaryBrush;
            statusBannerText.Text = "Not verified yet. Compare fingerprints in Contact details before trusting this chat.";
            statusBanner.IsVisible = true;
        }
        else if (!IsMessagingEnabled())
        {
            statusBanner.Background = PanelBrush;
            statusBanner.BorderBrush = DividerBrush;
            statusBannerText.Foreground = MutedBrush;
            statusBannerText.Text = "Sending is unavailable. You can still write and save drafts locally.";
            statusBanner.IsVisible = true;
        }
        else if (!string.IsNullOrWhiteSpace(entry.StatusNote))
        {
            statusBanner.Background = PanelBrush;
            statusBanner.BorderBrush = DividerBrush;
            statusBannerText.Foreground = SecondaryBrush;
            statusBannerText.Text = entry.StatusNote;
            statusBanner.IsVisible = true;
        }
        else
        {
            statusBanner.IsVisible = false;
        }
    }

    private void RebuildTimeline()
    {
        timelineHost.Children.Clear();
        searchMatchTargets.Clear();
        activeMatchIndex = -1;

        if (current is null) return;

        if (current.Messages.Count == 0)
        {
            timelineHost.Children.Add(new StackPanel
            {
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 64, 0, 24),
                Children =
                {
                    new TextBlock
                    {
                        Text = "No messages yet.",
                        FontSize = 15 * textScale,
                        FontWeight = FontWeight.Medium,
                        Foreground = SecondaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    },
                    new TextBlock
                    {
                        Text = "Opening a chat sends nothing to the other person.",
                        FontSize = 13,
                        Foreground = MutedBrush,
                        HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            });
            UpdateSearchCount();
            return;
        }

        double maxBubble = Bounds.Width > 0
            ? (isNarrow ? Math.Max(180, Bounds.Width - 56) : Math.Min(540, Math.Max(220, (Math.Min(Bounds.Width, 880) - 48) * 0.78)))
            : 460;

        string? lastDate = null;
        bool shownUnreadDivider = false;

        for (int i = 0; i < current.Messages.Count; i++)
        {
            var msg = current.Messages[i];
            var prev = i > 0 ? current.Messages[i - 1] : null;
            var next = i + 1 < current.Messages.Count ? current.Messages[i + 1] : null;

            if (msg.DateGroup != lastDate)
            {
                lastDate = msg.DateGroup;
                timelineHost.Children.Add(CreateDateDivider(msg.DateGroup, i == 0 ? 0 : 20));
            }

            if (msg.IsUnread && !shownUnreadDivider)
            {
                shownUnreadDivider = true;
                timelineHost.Children.Add(CreateUnreadDivider());
            }

            bool sameRunPrev = prev is not null &&
                               prev.IsOwn == msg.IsOwn &&
                               prev.DateGroup == msg.DateGroup &&
                               prev.IsUnread == msg.IsUnread &&
                               msg.ReplyPreview is null;

            bool sameRunNext = next is not null &&
                               next.IsOwn == msg.IsOwn &&
                               next.DateGroup == msg.DateGroup &&
                               next.IsUnread == msg.IsUnread &&
                               next.ReplyPreview is null;

            double topGap = sameRunPrev ? 4 : (i == 0 || prev?.DateGroup != msg.DateGroup ? 8 : 12);
            bool showFooter = !sameRunNext;
            bool isMatch = searchTerm.Length > 0 &&
                           msg.Body.Contains(searchTerm, StringComparison.OrdinalIgnoreCase);

            var bubble = CreateMessageBubble(msg, sameRunPrev, sameRunNext, showFooter, maxBubble, isMatch);
            if (isMatch) searchMatchTargets.Add(bubble);

            timelineHost.Children.Add(new Grid
            {
                Margin = new Thickness(0, topGap, 0, 0),
                Tag = bubble,
                Children = { bubble }
            });
        }

        if (searchMatchTargets.Count > 0)
        {
            activeMatchIndex = searchMatchTargets.Count - 1;
            HighlightActiveMatch();
        }
        UpdateSearchCount();
    }

    private static Border CreateDateDivider(string label, double topMargin) => new()
    {
        HorizontalAlignment = HorizontalAlignment.Center,
        Background = InsetBrush,
        BorderBrush = DividerBrush,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(999),
        Padding = new Thickness(12, 4),
        Margin = new Thickness(0, topMargin, 0, 8),
        Child = new TextBlock
        {
            Text = label,
            FontSize = 12,
            FontWeight = FontWeight.Medium,
            Foreground = SecondaryBrush
        }
    };

    private static Grid CreateUnreadDivider()
    {
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(0, 12, 0, 8)
        };
        var leftLine = new Border { Height = 1, Background = StrokeBrush, VerticalAlignment = VerticalAlignment.Center };
        var label = new TextBlock
        {
            Text = "First unread",
            FontSize = 11.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush
        };
        var rightLine = new Border { Height = 1, Background = StrokeBrush, VerticalAlignment = VerticalAlignment.Center };
        grid.Children.Add(leftLine);
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        Grid.SetColumn(rightLine, 2);
        grid.Children.Add(rightLine);
        return grid;
    }

    private Border CreateMessageBubble(
        MessageEntry msg,
        bool joinedAbove,
        bool joinedBelow,
        bool showFooter,
        double maxBubbleWidth,
        bool isSearchMatch)
    {
        double outer = 14;
        double inner = 5;
        CornerRadius radius = msg.IsOwn
            ? new CornerRadius(outer, joinedAbove ? inner : outer, joinedBelow ? inner : outer, outer)
            : new CornerRadius(joinedAbove ? inner : outer, outer, outer, joinedBelow ? inner : outer);

        var contentStack = new StackPanel { Spacing = 4 };

        if (!string.IsNullOrWhiteSpace(msg.ReplyPreview))
        {
            var bar = new Border
            {
                Width = 2.5,
                CornerRadius = new CornerRadius(1.5),
                Background = PrimaryBrush,
                Margin = new Thickness(0, 1)
            };
            var quoteText = new StackPanel
            {
                Spacing = 1,
                Children =
                {
                    new TextBlock { Text = msg.ReplyAuthor ?? "", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush },
                    new TextBlock { Text = msg.ReplyPreview, FontSize = 12.5, Foreground = SecondaryBrush, TextTrimming = TextTrimming.CharacterEllipsis }
                }
            };
            var quoteGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            quoteGrid.Children.Add(bar);
            Grid.SetColumn(quoteText, 1);
            quoteGrid.Children.Add(quoteText);

            contentStack.Children.Add(new Border
            {
                Background = new SolidColorBrush(Color.Parse(msg.IsOwn ? "#1E1E1E" : "#111111")),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Margin = new Thickness(0, 0, 0, 2),
                Child = quoteGrid
            });
        }

        contentStack.Children.Add(new SelectableTextBlock
        {
            Text = msg.Body,
            FontSize = 15 * textScale,
            LineHeight = 21 * textScale,
            Foreground = PrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        });

        if (showFooter)
        {
            var metaRow = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 5,
                HorizontalAlignment = HorizontalAlignment.Right,
                Margin = new Thickness(0, 2, 0, 0)
            };
            metaRow.Children.Add(new TextBlock
            {
                Text = msg.Timestamp,
                FontSize = 11.5,
                Foreground = SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (msg.IsOwn) metaRow.Children.Add(DeliveryGlyph(msg.Delivery));
            contentStack.Children.Add(metaRow);
        }

        var bubble = new Border
        {
            Child = contentStack,
            Background = msg.IsOwn ? OutgoingBrush : IncomingBrush,
            BorderBrush = isSearchMatch ? MatchBorder : (msg.IsOwn ? OutgoingBorder : IncomingBorder),
            BorderThickness = new Thickness(isSearchMatch ? 1.5 : 1),
            CornerRadius = radius,
            Padding = new Thickness(12, 8),
            MaxWidth = maxBubbleWidth,
            HorizontalAlignment = msg.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left
        };

        AutomationProperties.SetName(bubble, $"{(msg.IsOwn ? "You" : msg.Author)}, {msg.Timestamp}: {msg.Body}");
        ToolTip.SetTip(bubble, $"{msg.Timestamp} \u00B7 {DeliveryLabel(msg)}");

        var menu = new ContextMenu();
        var copyItem = new MenuItem { Header = "Copy message" };
        copyItem.Click += (_, _) => CopyMessageRequested?.Invoke(msg);
        var detailsItem = new MenuItem { Header = "Message details" };
        detailsItem.Click += (_, _) => MessageDetailsRequested?.Invoke(msg);
        var deleteItem = new MenuItem { Header = "Delete for me" };
        deleteItem.Click += (_, _) => DeleteMessageRequested?.Invoke(msg);
        menu.Items.Add(copyItem);
        menu.Items.Add(detailsItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(deleteItem);
        bubble.ContextMenu = menu;

        return bubble;
    }

    private static Control DeliveryGlyph(MessageDeliveryState state) => state switch
    {
        MessageDeliveryState.Delivered => Icons.Stroke(Icons.CheckDouble, 13, PrimaryBrush, 1.7),
        MessageDeliveryState.Sent => Icons.Stroke(Icons.Check, 13, SecondaryBrush, 1.7),
        MessageDeliveryState.Queued or MessageDeliveryState.WaitingProof or MessageDeliveryState.Sending =>
            Icons.Stroke(Icons.Clock, 12, SecondaryBrush, 1.7),
        MessageDeliveryState.Failed or MessageDeliveryState.Uncertain or MessageDeliveryState.Expired or MessageDeliveryState.Cancelled =>
            Icons.Stroke(Icons.Alert, 13, WarningText, 1.7),
        _ => new Border()
    };

    private static string DeliveryLabel(MessageEntry msg) => !msg.IsOwn ? "Received" : msg.Delivery switch
    {
        MessageDeliveryState.Delivered => "Delivered to recipient",
        MessageDeliveryState.Sent => "Accepted by service",
        MessageDeliveryState.Synced => "From your other device; recipient delivery unknown",
        MessageDeliveryState.Queued => "Queued offline",
        MessageDeliveryState.WaitingProof => "Waiting to check devices",
        MessageDeliveryState.Sending => "Sending",
        MessageDeliveryState.Uncertain => "Delivery unknown",
        MessageDeliveryState.Cancelled => "Cancelled before sending",
        MessageDeliveryState.Expired => "Delivery window expired",
        MessageDeliveryState.Failed => "Couldn't send",
        _ => "Draft"
    };

    private void StepMatch(int delta)
    {
        if (searchMatchTargets.Count == 0) return;
        activeMatchIndex = (activeMatchIndex + delta + searchMatchTargets.Count) % searchMatchTargets.Count;
        HighlightActiveMatch();
        UpdateSearchCount();
    }

    private void HighlightActiveMatch()
    {
        for (int i = 0; i < searchMatchTargets.Count; i++)
        {
            var b = searchMatchTargets[i];
            b.BorderBrush = i == activeMatchIndex ? PrimaryBrush : new SolidColorBrush(Color.Parse("#707070"));
            b.BorderThickness = new Thickness(i == activeMatchIndex ? 2 : 1);
        }
        if (activeMatchIndex >= 0 && activeMatchIndex < searchMatchTargets.Count)
        {
            searchMatchTargets[activeMatchIndex].BringIntoView();
        }
    }

    private void UpdateSearchCount()
    {
        if (searchTerm.Length == 0) searchCountText.Text = "";
        else if (searchMatchTargets.Count == 0) searchCountText.Text = "No matches";
        else searchCountText.Text = $"{activeMatchIndex + 1} of {searchMatchTargets.Count}";
    }

    private void UpdateByteCounter()
    {
        int bytes = Encoding.UTF8.GetByteCount(composerBox.Text ?? "");
        if (bytes < MaxUtf8Bytes - 1024)
        {
            byteCounterText.IsVisible = false;
            return;
        }
        byteCounterText.IsVisible = true;
        int remaining = MaxUtf8Bytes - bytes;
        byteCounterText.Text = remaining >= 0 ? $"{remaining} B left" : $"{-remaining} B over limit";
        byteCounterText.Foreground = remaining >= 0 ? SecondaryBrush : WarningText;
    }

    private void UpdateSendButtonState()
    {
        bool canSend = IsMessagingEnabled() &&
                       current is not null &&
                       current.Trust == FriendTrustState.Verified && current.PeerAccountId is not null &&
                       !workspaceBusy &&
                       !string.IsNullOrWhiteSpace(composerBox.Text) &&
                       Encoding.UTF8.GetByteCount(composerBox.Text ?? "") <= MaxUtf8Bytes;

        sendButton.IsEnabled = canSend;
        sendButton.Content = Icons.Stroke(Icons.Send, 16, canSend ? new SolidColorBrush(Color.Parse("#080808")) : MutedBrush);
    }

    internal void SetMessagingAccess(bool allowed, bool busy)
    {
        if (messagingAccess == allowed && workspaceBusy == busy) return;
        messagingAccess = allowed;
        workspaceBusy = busy;
        composerBox.IsReadOnly = busy;
        if (current is not null) UpdateStatusBanner(current);
        UpdateComposerHint();
        UpdateSendButtonState();
    }

    private void RequestSend()
    {
        if (!sendButton.IsEnabled || current is null) return;
        SendRequested?.Invoke(current, composerBox.Text ?? "");
    }

    private bool? persistentDrafts;

    internal void SetDraftPersistence(bool available)
    {
        persistentDrafts = available;
        UpdateComposerHint();
    }

    internal void ClearPrivateText()
    {
        current = null;
        avatarText.Text = titleText.Text = subtitleText.Text = statusBannerText.Text = searchCountText.Text = "";
        moreButton.ContextMenu?.Close();
        composerBox.IsUndoEnabled = false;
        chatSearchBox.IsUndoEnabled = false;
        updatingComposer = true;
        composerBox.Text = "";
        updatingComposer = false;
        chatSearchBox.Text = "";
        searchTerm = "";
        timelineHost.Children.Clear();
        searchMatchTargets.Clear();
    }

    private void UpdateComposerHint()
    {
        composerHintText.Text = !IsMessagingEnabled()
            ? persistentDrafts switch
            {
                true => "Drafts are saved on this device.",
                false => "Couldn’t save the draft. Keep this window open.",
                null => "Closing the preview discards your draft."
            }
            : (enterSends ? "Enter to send \u00B7 Shift+Enter for new line" : "Ctrl+Enter to send \u00B7 Enter for new line");
    }

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        bool sendCombo = (enterSends && e.KeyModifiers == KeyModifiers.None) || e.KeyModifiers == KeyModifiers.Control;
        if (sendCombo)
        {
            e.Handled = true;
            RequestSend();
        }
    }

    private void OpenHeaderMenu()
    {
        if (current is null) return;
        var flyout = new MenuFlyout();

        var details = new MenuItem { Header = "Contact details" };
        details.Click += (_, _) => DetailsRequested?.Invoke();
        var refresh = new MenuItem { Header = "Check for messages", IsEnabled = IsMessagingEnabled() && !workspaceBusy };
        refresh.Click += (_, _) => RefreshRequested?.Invoke();
        var search = new MenuItem { Header = "Search in chat" };
        search.Click += (_, _) => ToggleSearch();
        var pin = new MenuItem { Header = current.IsPinned ? "Unpin chat" : "Pin chat" };
        pin.Click += (_, _) => PinToggled?.Invoke(current);
        var mute = new MenuItem { Header = current.IsMuted ? "Unmute notifications" : "Mute notifications" };
        mute.Click += (_, _) => MuteToggled?.Invoke(current);
        var archive = new MenuItem { Header = current.IsArchived ? "Move to Messages" : "Archive chat" };
        archive.Click += (_, _) => ArchiveToggled?.Invoke(current);
        var clearDraft = new MenuItem { Header = "Discard draft", IsEnabled = !string.IsNullOrEmpty(composerBox.Text) };
        clearDraft.Click += (_, _) =>
        {
            composerBox.Text = "";
            DraftChanged?.Invoke("");
        };
        var delete = new MenuItem { Header = "Delete chat from this device" };
        delete.Click += (_, _) => DeleteChatRequested?.Invoke(current);

        flyout.Items.Add(details);
        flyout.Items.Add(search);
        flyout.Items.Add(refresh);
        if(AccountAvailability.CanInviteContacts && IsMessagingEnabled() && !workspaceBusy && current.Trust==FriendTrustState.Verified && !current.IsArchived)
        {
            var membership=new MenuItem { Header="Conversation devices" };
            membership.Click+=(_,_)=>ManageMembershipRequested?.Invoke(current);
            flyout.Items.Add(membership);
        }
        flyout.Items.Add(new Separator());
        flyout.Items.Add(pin);
        flyout.Items.Add(mute);
        flyout.Items.Add(archive);
        flyout.Items.Add(clearDraft);
        flyout.Items.Add(new Separator());
        flyout.Items.Add(delete);
        flyout.ShowAt(moreButton);
    }

    private static Button IconActionButton(string iconData, string name, double iconSize)
    {
        var button = new Button { Content = Icons.Stroke(iconData, iconSize, SecondaryBrush) };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

        private bool IsMessagingEnabled() => AccountAvailability.CanSendMessages && messagingAccess;

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}




