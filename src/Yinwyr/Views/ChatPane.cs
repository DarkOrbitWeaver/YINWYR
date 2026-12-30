using System.Collections.ObjectModel;
using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Documents;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane : UserControl
{
    private const int MaxUtf8Bytes = AuthenticatedAppEvent.MaxBodyUtf8Bytes;

    private static readonly IBrush ChromeBrush = Palette.Chrome;
    private static readonly IBrush CanvasBrush = Palette.Canvas;
    private static readonly IBrush PanelBrush = Palette.Panel;
    private static readonly IBrush InsetBrush = Palette.Inset;
    private static readonly IBrush IncomingBrush = Palette.Incoming;
    private static readonly IBrush OutgoingBrush = Palette.Outgoing;
    private static readonly IBrush SelectedMessageBrush = Palette.Selection;
    private static readonly IBrush IncomingBorder = Palette.IncomingBorder;
    private static readonly IBrush OutgoingBorder = Palette.OutgoingBorder;
    private static readonly IBrush MatchBorder = Palette.Match;
    private static readonly IBrush DividerBrush = Palette.Divider;
    private static readonly IBrush StrokeBrush = Palette.Stroke;
    private static readonly IBrush PrimaryBrush = Palette.Primary;
    private static readonly IBrush SecondaryBrush = Palette.Secondary;
    private static readonly IBrush MutedBrush = Palette.Meta;
    private static readonly IBrush WarningFill = Palette.WarningFill;
    private static readonly IBrush WarningBorder = Palette.WarningBorder;
    private static readonly IBrush WarningText = Palette.WarningText;
    private static readonly IBrush ComposerLimitBrush = Palette.Limit;

    private readonly Button backButton;
    private readonly Button headerIdentityButton;
    private readonly TextBlock avatarText;
    private readonly Border headerAvatar;
    private readonly Control headerBookmarkIcon;
    private readonly Border emptyHistoryState;
    private readonly TextBlock titleText;
    private readonly Control headerGroupIcon;
    private readonly TextBlock subtitleText;
    private readonly Button searchToggleButton;
    private readonly Button moreButton;
    private readonly Border searchBar;
    private readonly TextBox chatSearchBox;
    private readonly TextBlock searchCountText;
    private readonly Border statusBanner;
    private readonly TextBlock statusBannerText;
    private readonly ContentControl statusBannerIcon;
    private readonly Button addFriendButton;
    private readonly Button compareCodesButton;
    private CancellationTokenSource? bannerMotion;
    private readonly ScrollViewer historyScroll;
    private readonly Image chatWallpaper = new()
    {
        Name = "ChatWallpaper", Stretch = Stretch.UniformToFill, IsHitTestVisible = false
    };

    internal void SetChatWallpaper(Bitmap? image, double opacity)
    {
        chatWallpaper.Source = image;
        chatWallpaper.Opacity = opacity;
    }
    private readonly ItemsControl timelineHost;
    private ObservableCollection<TimelineRow> timelineRows = [];
    private readonly Dictionary<string, int> messageIndices = new(StringComparer.Ordinal);
    private readonly Dictionary<string, int> expandedMessageLengths = new(StringComparer.Ordinal);
    private const int CollapsedMessageLength = 700;
    private const int MessageExpansionStep = 1400;
    private int historyRevision;
    private double maxBubbleWidth = 460;
    private HistoryPosition? resizeAnchor;
    private Size lastMeasureSize;
    private bool restorePending;
    private readonly TextBox composerBox;
    private readonly TextBlock byteCounterText;
    private readonly Grid composerLimit;
    private readonly Button attachButton;
    private readonly Button emojiButton;
    private string? emojiTarget;
    private (int Start, int End)? emojiSelection;
    private MediaPicker? mediaPicker;
    private Border? pickerPrewarmHost;
    private bool chatStylesLoaded;
    private readonly Border mobilePickerHost;
    private readonly Grid chatSurface;
    internal ContentControl MediaBarHost { get; } = new();
    private IInputPane? pickerInputPane;
    private double mobilePickerHeight;
    private MediaPicker? mobileReactionPicker;
    private MessageEntry? mobileReactionTarget;
    private double mobileFullHeight;
    private DispatcherTimer? keyboardHandoff;
    private readonly Button sendButton;
    private int displayedSendCount;
    private bool displayedReviewAction;
    private bool displayedEditing;
    private bool displayedTextPending;
    private string? displayedSendTip;
    private readonly HashSet<(string ChatId, string Text)> pendingTextSends = [];
#if YINWYR_PERFORMANCE_TRACE
    private bool inputFramePending;
    private int measurePasses;
    private int arrangePasses;
#endif
    private readonly Grid composerActions;
    private readonly Button mobileDraftReviewButton;
    private readonly TextBlock mobileDraftReviewText;
    private readonly Border composerFrame;
    private bool reducedMotion;
    private readonly Border voiceComposer;
    private readonly Button callButton;
    private readonly Button callVideoButton;
    private readonly Border olderHistoryIndicator;
    private readonly Border newerHistoryIndicator;
    private readonly Grid timelineColumn;
    private readonly Grid composerColumn;
    private readonly TextBlock composerHintText;
    private readonly Border replyBar;
    private readonly TextBlock replyName;
    private readonly TextBlock replyText;
    private readonly Border editBar;
    private readonly TextBlock editPreview = new()
    {
        FontSize = 13, Foreground = Palette.Secondary,
        TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
    };
    private readonly Dictionary<string, string> replies = new(StringComparer.Ordinal);
    private MessageEntry? editingMessage;
    private MessageRevision? editingRevision;
    private string? draftBeforeEdit;

    private ConversationEntry? current;
    private readonly Dictionary<string, string?> presenceByChat = new(StringComparer.Ordinal);
    private PeerAvatarCache? peerAvatarCache;
    private Func<string, (byte[] Bytes, long Revision)?>? peerAvatarLoader;
    private DateTimeOffset lastTypingSentUtc;
    private bool lastTypingState;
    private double textScale = 1.0;
    private bool enterSends = true;
    private bool compactMode;
    private bool isNarrow;
    private string searchTerm = "";
    private readonly List<int> searchMatchTargets = [];
    private int activeMatchIndex = -1;
    private bool updatingComposer;
    private bool messagingAccess;
    private bool messagingSessionExpired;
    private bool cleanMediaMetadata = true;
    private bool canQueueMessages;
    private bool callAccess;
    private bool videoCallAccess;
    private bool previewMessagingAccess;
    private bool workspaceBusy;
    private MenuFlyout? headerMenu;
    private Flyout? reactionPicker;
    private Flyout? reactionDetails;
    private bool localWorkspace;
    private bool rebuildingTimeline;
    private string? expandedInfoMessageId;
    private bool? savedHeaderLayout;
    private bool? statusBannerWarning;
    internal Func<string, string, MessageDetails?>? MessageDetailsReader;

    public event Action? BackRequested;
    public event Action? DetailsRequested;
    internal event Action<ConversationEntry>? CallRequested;
    internal event Action<ConversationEntry>? VideoCallRequested;
    public event Action<string>? DraftChanged;
    public event Action<string, bool>? TypingChanged;
    public event Action<ConversationEntry, string, string?>? SendRequested;
    public event Action<ConversationEntry>? ManageMembershipRequested;
    public event Action<ConversationEntry>? AddFriendRequested;
    public event Action<ConversationEntry>? PinToggled;
    public event Action<ConversationEntry>? MuteToggled;
    public event Action<ConversationEntry>? ArchiveToggled;
    public event Action<ConversationEntry>? DeleteChatRequested;
    internal event Action<string>? ChatWallpaperRequested;
    internal bool CanChangeWallpaper { get; set; }
    public event Action<MessageEntry>? CopyMessageRequested;
    public event Action<MessageEntry>? DeleteMessageRequested;
    internal event Action<ConversationEntry, IReadOnlyList<string>>? DeleteMessagesRequested;
    internal event Action<IReadOnlyList<Uri>>? ReviewLinksRequested;
    internal event Action<ConversationEntry, MessageEntry>? EditMessageRequested;
    internal event Action<MessageEntry>? SelectTextRequested;
    internal event Action<ConversationEntry, MessageEntry, string, MessageRevision>? EditSubmitRequested;
    internal event Action<ConversationEntry, MessageEntry>? WithdrawMessageRequested;
    internal event Action<ConversationEntry, MessageEntry>? ForwardMessageRequested;
    internal event Action<ConversationEntry, MessageEntry>? SaveMessageRequested;
    public event Action<ConversationEntry, string, string>? ReactionRequested;
    internal event Action<ConversationEntry, MessageEntry>? CancelPendingSendRequested;
    internal event Action<ConversationEntry, MessageEntry>? RetryPendingSendRequested;
    // Raised when the chat can only continue after the safety codes were compared.
    internal event Action<ConversationEntry>? CompareCodesRequested;
    internal event Action<ConversationEntry, MessageEntry>? DeleteUploadRequested;

    internal string? CurrentConversationId => current?.Id;
    public string CurrentDraft => editingMessage is not null ? draftBeforeEdit ?? "" : composerBox.Text ?? "";
    internal bool IsEditingMessage => editingMessage is not null;
    internal sealed record HistoryPosition(string? MessageId, double Top, bool FollowLatest, Vector Offset);
    internal event Action? TimelineViewportChanged;
    private string? firstUnreadMessageId;

    internal IReadOnlyList<string> VisibleUnreadMessages(IReadOnlySet<string> unread)
    {
        if (restorePending || mobileAttachmentReview.IsVisible || mobilePickerHost.IsVisible || emojiTarget is not null ||
            reactionPicker is { IsOpen: true } || reactionDetails is { IsOpen: true } ||
            historyScroll.Viewport.Height <= 0)
            return [];

        var visible = new List<string>();
        foreach (var container in timelineHost.GetRealizedContainers())
        {
            int index = timelineHost.IndexFromContainer(container);
            if (index < 0 || index >= timelineRows.Count || timelineRows[index].Message is not { IsOwn: false } message ||
                !unread.Contains(message.Id) || container.TranslatePoint(default, historyScroll) is not { } point)
                continue;
            double height = container.Bounds.Height;
            double bottom = point.Y + height;
            // A message taller than the viewport is read when its end comes into view.
            if (height > 0 && bottom > 0 && bottom <= historyScroll.Viewport.Height + 0.5 &&
                (point.Y >= -0.5 || height >= historyScroll.Viewport.Height))
            {
                visible.Add(message.Id);
                if (visible.Count >= 100) break;
            }
        }
        return visible;
    }

    internal HistoryPosition CaptureHistoryPosition(bool pinShortWindowToTop = false)
    {
        bool hasOverflow = historyScroll.Extent.Height > historyScroll.Viewport.Height + 1;
        bool atEnd = historyScroll.Extent.Height - historyScroll.Viewport.Height - historyScroll.Offset.Y <= 24;
        if (pinShortWindowToTop && !hasOverflow)
            return new HistoryPosition(null, 0, false, new Vector(historyScroll.Offset.X, 0));
        // A short window is pinned to its end for ordinary refreshes. When an older page
        // is about to be prepended, anchor its first visible row instead so the short
        // window never reaches RestoreHistoryPosition as FollowLatest and jumps to the end.
        bool follow = atEnd && (hasOverflow || !pinShortWindowToTop);
        if (!follow)
        {
            foreach (var container in timelineHost.GetRealizedContainers().OrderBy(timelineHost.IndexFromContainer))
            {
                int index = timelineHost.IndexFromContainer(container);
                if (index < 0 || index >= timelineRows.Count || timelineRows[index].Message is not { } msg) continue;
                if (container.TranslatePoint(default, historyScroll) is { } point &&
                    point.Y + container.Bounds.Height > 0 && point.Y < historyScroll.Viewport.Height)
                    return new HistoryPosition(msg.Id, point.Y, false, historyScroll.Offset);
            }
        }
        return new HistoryPosition(null, 0, follow, historyScroll.Offset);
    }

    private void RestoreHistoryPosition(HistoryPosition? position)
    {
        int revision = ++historyRevision;
        restorePending = true;
        // Run ahead of the next frame, or that frame shows the rebuilt rows at the old offset.
        // A pane that is not attached yet has to wait for its first layout.
        var priority = TopLevel.GetTopLevel(this) is null ? DispatcherPriority.Loaded : DispatcherPriority.Normal;
        Dispatcher.UIThread.Post(() =>
        {
            if (revision != historyRevision) return;
            UpdateLayout();
            restorePending = false;
            if (current is not null && TopLevel.GetTopLevel(this) is not null)
            {
                TimelineViewportChanged?.Invoke();
                if (position is null || position.FollowLatest)
                {
                    // A refresh that was already pinned to the latest message only needs to
                    // stay at the end; forcing ScrollIntoView + UpdateLayout there visibly jolts.
                    if (position is null && timelineRows.Count > 0)
                    {
                        timelineHost.ScrollIntoView(timelineRows.Count - 1);
                        timelineHost.UpdateLayout();
                    }
                    historyScroll.ScrollToEnd();
                }
                else
                {
                    bool restored = false;
                    if (position.MessageId is not null && messageIndices.TryGetValue(position.MessageId, out int index))
                    {
                        var container = timelineHost.ContainerFromIndex(index);
                        if (container is null)
                        {
                            timelineHost.ScrollIntoView(index);
                            timelineHost.UpdateLayout();
                            container = timelineHost.ContainerFromIndex(index);
                        }
                        if (container?.TranslatePoint(default, historyScroll) is { } point)
                        {
                            var offset = historyScroll.Offset;
                            historyScroll.Offset = new Vector(offset.X, offset.Y + point.Y - position.Top);
                            restored = true;
                        }
                    }
                    if (!restored) historyScroll.Offset = position.Offset;
                }
            }
            UpdateJumpToLatest();
            // A short window can still sit at the edge after restoring; let paging fill it.
            Dispatcher.UIThread.Post(RequestHistoryNearEdge, DispatcherPriority.Background);
        }, priority);
    }

    public ChatPane()
    {
        if (!OperatingSystem.IsAndroid()) MediaPicker.PrewarmCatalog();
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
        headerBookmarkIcon = Icons.Stroke(Icons.Bookmark, 17, PrimaryBrush);

        headerAvatar = new Border
        {
            Width = OperatingSystem.IsAndroid() ? 40 : 36,
            Height = OperatingSystem.IsAndroid() ? 40 : 36,
            CornerRadius = new CornerRadius(OperatingSystem.IsAndroid() ? 20 : 18),
            Background = Palette.Hover,
            BorderBrush = Palette.InputBorder,
            BorderThickness = new Thickness(1),
            Child = avatarText
        };

        titleText = new TextBlock
        {
            FontSize = OperatingSystem.IsAndroid() ? 16.5 : 15.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        headerGroupIcon = Icons.Stroke(Icons.Friends, 15, SecondaryBrush);
        headerGroupIcon.Name = "GroupHeaderIcon";
        headerGroupIcon.IsVisible = false;
        headerGroupIcon.IsHitTestVisible = false;
        headerGroupIcon.Margin = new Thickness(0, 0, 5, 0);
        Grid.SetColumn(titleText, 1);
        var titleRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { headerGroupIcon, titleText }
        };

        subtitleText = new TextBlock
        {
            FontSize = OperatingSystem.IsAndroid() ? 13 : 12,
            Foreground = MutedBrush,
            TextTrimming = TextTrimming.CharacterEllipsis
        };

        var identityGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 11,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { headerAvatar }
        };
        var names = new StackPanel
        {
            Spacing = 1,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleRow, subtitleText }
        };
        Grid.SetColumn(names, 1);
        identityGrid.Children.Add(names);

        headerIdentityButton = new Button
        {
            Content = identityGrid,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(6, 4),
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 0,
            CornerRadius = new CornerRadius(8),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        headerIdentityButton.Classes.Add("link");
        AutomationProperties.SetName(headerIdentityButton, "Contact details");
        ToolTip.SetTip(headerIdentityButton, "Contact details");
        headerIdentityButton.Click += (_, _) => DetailsRequested?.Invoke();

        double headerCallSize = OperatingSystem.IsAndroid() ? 48 : 40;
        callButton = CallVisuals.CreateSimpleButton(Icons.Phone, "Voice call", () =>
        {
            if (current is not null && callAccess && !workspaceBusy) CallRequested?.Invoke(current);
        }, headerCallSize);
        callButton.IsVisible = false;
        callVideoButton = CallVisuals.CreateSimpleButton(Icons.Video, "Video call", () =>
        {
            if (current is not null && callAccess && videoCallAccess && !workspaceBusy)
                VideoCallRequested?.Invoke(current);
        }, headerCallSize);
        callVideoButton.IsVisible = false;
        var callActions = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = OperatingSystem.IsAndroid() ? 6 : 4,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { callButton, callVideoButton }
        };

        searchToggleButton = IconActionButton(Icons.Search, "Search in chat (Ctrl+F)", 18);
        searchToggleButton.Click += (_, _) => ToggleSearch();

        moreButton = IconActionButton(Icons.More, "More actions", 18);
        moreButton.Click += (_, _) => OpenHeaderMenu();

        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto,Auto"),
            ColumnSpacing = OperatingSystem.IsAndroid() ? 4 : 6,
            Margin = OperatingSystem.IsAndroid() ? new Thickness(6, 5) : new Thickness(14, 6)
        };
        headerGrid.Children.Add(backButton);
        Grid.SetColumn(headerIdentityButton, 1);
        headerGrid.Children.Add(headerIdentityButton);
        Grid.SetColumn(callActions, 2);
        headerGrid.Children.Add(callActions);
        Grid.SetColumn(searchToggleButton, 3);
        headerGrid.Children.Add(searchToggleButton);
        Grid.SetColumn(moreButton, 4);
        headerGrid.Children.Add(moreButton);

        var header = new Border
        {
            Background = ChromeBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 0, 1),
            MinHeight = OperatingSystem.IsAndroid() ? 54 : 58,
            Child = headerGrid
        };

        chatSearchBox = new TextBox
        {
            PlaceholderText = "Search in conversation",
            MaxLength = 256,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        chatSearchBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(chatSearchBox, "Search in conversation");
        chatSearchBox.TextChanged += (_, _) =>
        {
            string nextTerm = chatSearchBox.Text?.Trim() ?? "";
            bool termChanged = !string.Equals(searchTerm, nextTerm, StringComparison.Ordinal);
            if (!termChanged) return;
            searchTerm = nextTerm;
            if (!rebuildingTimeline) RequestHistorySearch();
            if (!rebuildingTimeline) RefreshRealizedSearchText();
            if (!rebuildingTimeline) UpdateSearchMatches(preserveMatch: false, bringIntoView: true);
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

        // 30 px suits a mouse. Android needs a 44 px touch target for next/previous/close.
        double searchButtonSize = OperatingSystem.IsAndroid() ? 44 : 30;
        var prevMatchBtn = IconActionButton(Icons.ChevronUp, "Previous match", 15);
        prevMatchBtn.Width = searchButtonSize;
        prevMatchBtn.Height = searchButtonSize;
        prevMatchBtn.Click += (_, _) => StepMatch(-1);

        var nextMatchBtn = IconActionButton(Icons.ChevronDown, "Next match", 15);
        nextMatchBtn.Width = searchButtonSize;
        nextMatchBtn.Height = searchButtonSize;
        nextMatchBtn.Click += (_, _) => StepMatch(1);

        var closeSearchBtn = IconActionButton(Icons.Close, "Close search", 15);
        closeSearchBtn.Width = searchButtonSize;
        closeSearchBtn.Height = searchButtonSize;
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
            FontSize = 13,
            LineHeight = 18,
            Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center
        };
        statusBannerIcon = new ContentControl { VerticalAlignment = VerticalAlignment.Center };
        addFriendButton = new Button
        {
            Content = "Add friend", IsVisible = false, FontSize = 13, Padding = new Thickness(11, 5),
            MinHeight = OperatingSystem.IsAndroid() ? 44 : 32, VerticalAlignment = VerticalAlignment.Center
        };
        addFriendButton.Classes.Add("secondary");
        addFriendButton.Click += (_, _) => { if (current is { } chat) AddFriendRequested?.Invoke(chat); };
        compareCodesButton = new Button
        {
            Content = "Compare codes", IsVisible = false, FontSize = 13, Padding = new Thickness(11, 5),
            MinHeight = OperatingSystem.IsAndroid() ? 44 : 32, VerticalAlignment = VerticalAlignment.Center
        };
        compareCodesButton.Classes.Add("secondary");
        compareCodesButton.Click += (_, _) =>
        {
            if (current is { } chat) CompareCodesRequested?.Invoke(chat);
        };
        var bannerContent = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 8 };
        bannerContent.Children.Add(statusBannerIcon);
        Grid.SetColumn(statusBannerText, 1);
        bannerContent.Children.Add(statusBannerText);
        Grid.SetColumn(compareCodesButton, 2);
        bannerContent.Children.Add(compareCodesButton);
        Grid.SetColumn(addFriendButton, 3);
        bannerContent.Children.Add(addFriendButton);
        statusBanner = new Border
        {
            IsVisible = false,
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MinHeight = 36,
            Margin = new Thickness(8, 4),
            Padding = new Thickness(12, 6),
            Child = bannerContent
        };

        timelineHost = new ItemsControl
        {
            Margin = new Thickness(24, 18, 24, 18),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<TimelineRow>((row, _) => CreateTimelineRow(row), supportsRecycling: false),
            ItemsSource = timelineRows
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
        historyScroll.ScrollChanged += (_, _) =>
        {
            TimelineViewportChanged?.Invoke();
            RequestHistoryNearEdge();
            UpdateJumpToLatest();
        };
        BindHistoryOverscroll();

        olderHistoryIndicator = CreateHistoryIndicator("Loading earlier messages");
        olderHistoryIndicator.Margin = new Thickness(0, 26, 0, 2);
        newerHistoryIndicator = CreateHistoryIndicator("Loading newer messages");
        newerHistoryIndicator.Margin = new Thickness(0, 2, 0, 26);
        emptyHistoryState = new Border
        {
            IsVisible = false, IsHitTestVisible = false,
            Child = new StackPanel
            {
                Spacing = 10, MaxWidth = 320,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(24),
                Children =
                {
                    new WolfMark { Width = 64, Height = 64, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center },
                    new TextBlock
                    {
                        Text = "No messages yet.", FontSize = 15, FontWeight = FontWeight.Medium,
                        Foreground = SecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center
                    }
                }
            }
        };
        // Loading indicators float over the viewport. Giving them layout rows used to
        // resize the scroll viewport as soon as paging started, shifting the anchor.
        var historyArea = new Grid { ClipToBounds = true };
        olderHistoryIndicator.VerticalAlignment = VerticalAlignment.Top;
        olderHistoryIndicator.HorizontalAlignment = HorizontalAlignment.Center;
        newerHistoryIndicator.VerticalAlignment = VerticalAlignment.Bottom;
        newerHistoryIndicator.HorizontalAlignment = HorizontalAlignment.Center;
        historyArea.Children.Add(historyScroll);
        historyArea.Children.Add(olderHistoryIndicator);
        historyArea.Children.Add(newerHistoryIndicator);
        emptyHistoryState.VerticalAlignment = VerticalAlignment.Stretch;
        historyArea.Children.Add(emptyHistoryState);
        historyArea.Children.Add(BuildPendingUploadCard());
        historyArea.Children.Add(BuildJumpToLatest());

        attachButton = IconActionButton(Icons.Paperclip, "Attach file", 18);
        attachButton.IsVisible = false;

        composerBox = new TextBox
        {
            PlaceholderText = "Message",
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            MinHeight = 26,
            MaxHeight = OperatingSystem.IsAndroid() ? 128 : 120,
            FontSize = MessageFontSize,
            LineHeight = OperatingSystem.IsAndroid() ? 22 : 21,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        if (!OperatingSystem.IsAndroid()) composerBox.ClearSelectionOnLostFocus = false;
        composerBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(composerBox, "Message");
        // Android chooses the IME action from TextInputOptions, not AcceptsReturn: ask for a
        // multiline field whose Enter key inserts a line break instead of showing Done.
        TextInputOptions.SetMultiline(composerBox, true);
        TextInputOptions.SetReturnKeyType(composerBox, TextInputReturnKeyType.Return);
        composerBox.TextChanged += (_, _) =>
        {
            if (updatingComposer) return;
#if YINWYR_PERFORMANCE_TRACE
            AppShellView.TraceDispatcherWait();
            if (!inputFramePending && TopLevel.GetTopLevel(this) is { } top)
            {
                inputFramePending = true;
                long started = PerformanceTrace.Timestamp();
                top.RequestAnimationFrame(_ =>
                {
                    inputFramePending = false;
                    PerformanceTrace.Record("input-frame-request-us",
                        PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
                });
            }
#endif
            string raw = composerBox.Text ?? "";
            string composerText = NormalizeComposerText(raw);
            if (!string.Equals(composerText, raw, StringComparison.Ordinal))
            {
                int prevCaret = composerBox.CaretIndex;
                int removed = raw.Length - composerText.Length;
                updatingComposer = true;
                composerBox.Text = composerText;
                composerBox.CaretIndex = Math.Clamp(prevCaret - removed, 0, composerText.Length);
                updatingComposer = false;
            }
            UpdateComposerTextAttachments();
            UpdateSendButtonState();
            if (current is { IsSelfConversation: false } activeChat &&
                (!activeChat.IsGroup || (composerBox.IsFocused && editingMessage is null)))
            {
                bool hasText = !string.IsNullOrWhiteSpace(composerText);
                var nowUtc = DateTimeOffset.UtcNow;
                if (hasText && (!lastTypingState || (nowUtc - lastTypingSentUtc).TotalSeconds >= 3))
                {
                    lastTypingState = true;
                    lastTypingSentUtc = nowUtc;
                    TypingChanged?.Invoke(activeChat.Id, true);
                }
                else if (!hasText && lastTypingState)
                {
                    lastTypingState = false;
                    lastTypingSentUtc = nowUtc;
                    TypingChanged?.Invoke(activeChat.Id, false);
                }
            }
            if (editingMessage is not null)
                editPreview.Text = TextExcerpt(composerText);
            else
                DraftChanged?.Invoke(composerText);
        };
        
        composerBox.AddHandler(InputElement.KeyDownEvent, OnComposerKeyDown,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        composerBox.PastingFromClipboard += OnComposerPaste;

        emojiButton = IconActionButton(Icons.Smile, "Insert emoji", 18);
        if (!OperatingSystem.IsAndroid()) emojiButton.Width = emojiButton.Height = 38;
        var emojiFlyout = new Flyout
        {
            Placement = PlacementMode.TopEdgeAlignedLeft,
            ShowMode = FlyoutShowMode.Transient,
            OverlayDismissEventPassThrough = true,
            OverlayInputPassThroughElement = composerBox
        };
        emojiFlyout.Opening += (_, _) =>
        {
            emojiTarget = current?.Id;
            emojiSelection = CaptureTextSelection(composerBox);
            double width = Math.Clamp(Bounds.Width - 28, 280, 420);
            mediaPicker ??= CreateMediaPicker(width);
            mediaPicker.SetStickersAvailable(CanPickSticker());
            mediaPicker.SetViewport(width, Math.Min(420, Bounds.Height * 0.72));
            emojiFlyout.Content = mediaPicker;
            mediaPicker.ShowNotice(null);
        };
        emojiFlyout.Opened += (_, _) => FocusEmojiInput(composerBox, emojiSelection);
        emojiFlyout.Closed += (_, _) => { emojiTarget = null; emojiSelection = null; };
        if (OperatingSystem.IsAndroid())
            emojiButton.Click += (_, _) => ToggleMobilePicker();
        else emojiButton.Flyout = emojiFlyout;
        emojiButton.IsEnabled = false;

        byteCounterText = new TextBlock
        {
            IsVisible = false,
            FontSize = 11.5,
            Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Right
        };
        AutomationProperties.SetLiveSetting(byteCounterText, AutomationLiveSetting.Polite);
        composerLimit = new Grid
        {
            Margin = new Thickness(4, 3, 4, 0),
            Children = { byteCounterText }
        };

        sendButton = new Button
        {
            Width = OperatingSystem.IsAndroid() ? 48 : 38,
            Height = OperatingSystem.IsAndroid() ? 48 : 38,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(OperatingSystem.IsAndroid() ? 24 : 10),
            IsEnabled = false,
            Content = Icons.Stroke(Icons.Send, OperatingSystem.IsAndroid() ? 20 : 16, MutedBrush),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        sendButton.Classes.Add("primary");
        // Touch on Android must not move input focus off the composer and dismiss the IME.
        sendButton.Focusable = !OperatingSystem.IsAndroid();
        AutomationProperties.SetName(sendButton, "Send");
        ToolTip.SetTip(sendButton, "Send (Enter)");
        sendButton.Click += (_, _) => RequestSend();
        voiceButton = IconActionButton(Icons.Mic, "Record voice note", 18);
        if (!OperatingSystem.IsAndroid()) voiceButton.Width = voiceButton.Height = 38;
        voiceButton.IsVisible = false;
        voiceButton.Click += (_, _) =>
        {
            if (CanUseAttachments() && AccountAvailability.CanUseVoiceNotes && current is { StagedFiles.Count: 0 })
                VoiceNoteRequested?.Invoke(current, null);
        };
        if (OperatingSystem.IsAndroid())
            voiceButton.AddHandler(InputElement.PointerPressedEvent, OnVoiceTouchPressed, Avalonia.Interactivity.RoutingStrategies.Tunnel);
        composerActions = new Grid { Children = { sendButton, voiceButton } };
        mobileDraftReviewText = new TextBlock
        {
            FontSize = 13, FontWeight = Avalonia.Media.FontWeight.Medium, Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        mobileDraftReviewButton = new Button
        {
            IsVisible = false, HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(4, 0, 4, 4), Padding = new Thickness(12, 6),
            MinHeight = 36, CornerRadius = new CornerRadius(18),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 6,
                Children = { Icons.Stroke(Icons.Paperclip, 15, SecondaryBrush), mobileDraftReviewText }
            }
        };
        mobileDraftReviewButton.Classes.Add("secondary");
        mobileDraftReviewButton.Click += (_, _) =>
        {
            if (HasMobileFiles && current is { } chat)
                ShowMobileAttachmentReview(chat.Id);
        };

        var composerInnerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*,Auto"),
            ColumnSpacing = OperatingSystem.IsAndroid() ? 2 : 6,
            VerticalAlignment = VerticalAlignment.Bottom
        };
        attachButton.VerticalAlignment = VerticalAlignment.Bottom;
        emojiButton.VerticalAlignment = VerticalAlignment.Bottom;
        composerActions.VerticalAlignment = VerticalAlignment.Bottom;
        composerInnerGrid.Children.Add(attachButton);
        Grid.SetColumn(emojiButton, 1);
        composerInnerGrid.Children.Add(emojiButton);
        Grid.SetColumn(composerBox, 2);
        composerInnerGrid.Children.Add(composerBox);
        Grid.SetColumn(composerActions, 3);
        composerInnerGrid.Children.Add(composerActions);

        composerFrame = new Border
        {
            Background = InsetBrush,
            BorderBrush = OperatingSystem.IsAndroid() ? Brushes.Transparent : StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(OperatingSystem.IsAndroid() ? 24 : 14),
            Padding = OperatingSystem.IsAndroid() ? new Thickness(6, 4) : new Thickness(6, 5),
            Child = composerInnerGrid
        };
        SetReducedMotion(false);
        composerBox.GotFocus += (_, _) =>
        {
            composerFrame.BorderBrush = Palette.FocusBorder;
            if (mobilePickerHost?.IsVisible == true && keyboardHandoff is null) ClosePicker();
        };
        composerBox.LostFocus += (_, _) => composerFrame.BorderBrush = OperatingSystem.IsAndroid() ? Brushes.Transparent : StrokeBrush;
        if (OperatingSystem.IsAndroid())
        {
            composerBox.AddHandler(InputElement.PointerPressedEvent, (_, _) =>
            {
                if (emojiTarget is not null) SwitchPickerToKeyboard();
            }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            DetachedFromVisualTree += (_, _) =>
            {
                pendingVoiceHold?.Dispose();
                voiceHintMotion?.Cancel();
                ClosePicker();
            };
        }

        composerHintText = new TextBlock
        {
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Foreground = MutedBrush,
            Margin = new Thickness(4, 5, 4, 0)
        };

        replyName = new TextBlock { FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush };
        replyText = new TextBlock { FontSize = 13, Foreground = SecondaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 };
        var clearReply = IconActionButton(Icons.Close, "Cancel reply", 18);
        clearReply.MinWidth = clearReply.MinHeight = 44;
        clearReply.Click += (_, _) =>
        {
            if (current is not null) replies.Remove(current.Id);
            UpdateReplyBar();
            UpdateSendButtonState();
        };
        var replyGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*,Auto"), ColumnSpacing = 10 };
        replyGrid.Children.Add(new Border { Background = PrimaryBrush, CornerRadius = new CornerRadius(2) });
        var replyDetails = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { replyName, replyText } };
        Grid.SetColumn(replyDetails, 1);
        Grid.SetColumn(clearReply, 2);
        replyGrid.Children.Add(replyDetails);
        replyGrid.Children.Add(clearReply);
        replyBar = new Border { IsVisible = false, Child = replyGrid, Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 6), Background = InsetBrush, CornerRadius = new CornerRadius(8) };
        var clearEdit = IconActionButton(Icons.Close, "Cancel edit", 18);
        clearEdit.MinWidth = clearEdit.MinHeight = 44;
        clearEdit.Click += (_, _) => CancelMessageEdit();
        var editGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("3,*,Auto"), ColumnSpacing = 10 };
        editGrid.Children.Add(new Border { Background = PrimaryBrush, CornerRadius = new CornerRadius(2) });
        var editDetails = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { new TextBlock { Text = "Editing message", FontSize = 12, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush }, editPreview } };
        Grid.SetColumn(editDetails, 1);
        Grid.SetColumn(clearEdit, 2);
        editGrid.Children.Add(editDetails);
        editGrid.Children.Add(clearEdit);
        editBar = new Border { IsVisible = false, Child = editGrid, Padding = new Thickness(10, 0, 0, 0),
            Margin = new Thickness(0, 0, 0, 6), Background = InsetBrush, CornerRadius = new CornerRadius(8) };
        mobilePickerHost = new Border
        {
            IsVisible = false, Padding = new Thickness(4, 0, 4, 6), ClipToBounds = true, Background = ChromeBrush
        };
        attachmentBar = BuildAttachmentBar();
        voiceComposer = new Border
        {
            IsVisible = false, Background = InsetBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Padding = new Thickness(8, 2)
        };
        var composerStack = new StackPanel { Children = { replyBar, editBar, attachmentBar, mobileDraftReviewButton, composerFrame, voiceComposer, composerLimit, composerHintText } };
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
            BorderThickness = OperatingSystem.IsAndroid() ? new Thickness(0) : new Thickness(0, 1, 0, 0),
            Child = new StackPanel { Children = { composerColumn, mobilePickerHost } }
        };

        var root = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,Auto,*,Auto") };
        chatSurface = root;
        // Keep wallpaper behind the full chat pane so composer growth doesn't resize it.
        Grid.SetRowSpan(chatWallpaper, root.RowDefinitions.Count);
        root.Children.Add(chatWallpaper);
        root.Children.Add(header);
        Grid.SetRow(MediaBarHost, 1);
        root.Children.Add(MediaBarHost);
        var interactionBars = new StackPanel { Children = { searchBar, CreateSelectionBar() } };
        Grid.SetRow(interactionBars, 2);
        root.Children.Add(interactionBars);
        Grid.SetRow(statusBanner, 3);
        root.Children.Add(statusBanner);
        Grid.SetRow(historyArea, 4);
        root.Children.Add(historyArea);
        Grid.SetRow(composerBar, 5);
        root.Children.Add(composerBar);
        Grid.SetRowSpan(voiceOverlay, root.RowDefinitions.Count);
        voiceOverlay.Children.Add(voiceHoldHint);
        root.Children.Add(voiceOverlay);
        LayoutUpdated += PositionVoiceOverlay;
        InitializeAttachmentDrop(root);
        if (OperatingSystem.IsAndroid()) ConfigureAndroidAttachmentMenu();
        else attachButton.Click += async (_, _) => await PickAttachmentAsync();

        Content = new Grid { Children = { root, mobileAttachmentReview, mediaLibraryLayer } };
        SizeChanged += (_, e) =>
        {
            UpdateResponsiveMetrics(e.NewSize.Width);
            composerBox.MaxHeight = OperatingSystem.IsAndroid()
                ? Math.Clamp(e.NewSize.Height * 0.24, 64, 128)
                : Math.Clamp(e.NewSize.Height * 0.22, 64, 120);
            RefreshFileTray();
            if (mobilePickerHost.IsVisible)
            {
                if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) > 1)
                    mobileFullHeight = e.NewSize.Height + (pickerInputPane?.State == InputPaneState.Open
                        ? pickerInputPane.OccludedRect.Height : 0);
                UpdateMobilePickerViewport();
            }
            if (resizeAnchor is { } anchor)
            {
                resizeAnchor = null;
                RestoreHistoryPosition(anchor);
            }
        };
        UpdateComposerHint();
        AttachedToVisualTree += (_, _) =>
        {
            if (textScale != 1) UiTextScale.Apply(this, textScale);
            if (OperatingSystem.IsAndroid() && mediaPicker is null && Content is Grid)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (this.IsAttachedToVisualTree()) MediaPicker.PrewarmCatalog();
                }, DispatcherPriority.Background);
                DispatcherTimer.RunOnce(PrewarmPicker, TimeSpan.FromMilliseconds(700));
            }
        };
    }

    protected override Size MeasureOverride(Size availableSize)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        if (current is not null && !restorePending && lastMeasureSize.Width > 0 &&
            lastMeasureSize != availableSize)
            resizeAnchor ??= CaptureHistoryPosition();
        lastMeasureSize = availableSize;
        Size size = base.MeasureOverride(availableSize);
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("chat-measure-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), ++measurePasses);
#endif
        return size;
    }

#if YINWYR_PERFORMANCE_TRACE
    protected override Size ArrangeOverride(Size finalSize)
    {
        long started = PerformanceTrace.Timestamp();
        Size size = base.ArrangeOverride(finalSize);
        PerformanceTrace.Record("chat-arrange-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), ++arrangePasses);
        return size;
    }
#endif

    public void LoadConversation(ConversationEntry entry, string draft, HistoryPosition? savedPosition, bool compact)
    {
        if (!chatStylesLoaded)
        {
            Styles.Add(new ChatStyles());
            chatStylesLoaded = true;
        }
        bool sameChat = current?.Id == entry.Id;
        bool messagesChanged = !sameChat || !SameTimelineMessages(current!.Messages, entry.Messages) ||
            current.HasOlderMessages != entry.HasOlderMessages || current.HasNewerMessages != entry.HasNewerMessages;
        bool stagedFilesChanged = !sameChat || !current!.StagedFiles.SequenceEqual(entry.StagedFiles);
        if (!sameChat)
        {
            lastTypingState = false;
            lastTypingSentUtc = default;
            ClearVoiceMetadata();
            ResetEditState(restoreDraft: false);
            firstUnreadMessageId = null;
            CloseMediaLibrary();
            CloseMobileAttachmentReview();
            ClosePicker();
            ResetHistoryPaging();
            ResetHistorySearch();
            expandedInfoMessageId = null;
            attachmentProgress = null;
            transferFileName = null;
        }
        if (!sameChat) ClearMessageSelection();
        if (!sameChat && !IsEditingMessage) CloseMenus();
        current = entry;
        unreadBelow = entry.UnreadCount;
        if (messagesChanged) PruneMessageSelection();
        UpdateReplyBar();
        bool emojiEnabled = current is not null;
        if (emojiButton.IsEnabled != emojiEnabled) emojiButton.IsEnabled = emojiEnabled;
        compactMode = compact;
        if (backButton.IsVisible != compact) backButton.IsVisible = compact;
        UpdateCallButton();

        bool savedConversation = entry.IsSelfConversation;
        string avatarInitial = savedConversation ? "" : entry.Initial;
        if (!string.Equals(avatarText.Text, avatarInitial, StringComparison.Ordinal)) avatarText.Text = avatarInitial;
        if (savedConversation)
        {
            headerAvatar.Background = Palette.Hover;
            avatarText.Foreground = PrimaryBrush;
        }
        else
        {
            headerAvatar.Background = AvatarVisual.Background(entry.ContactId);
            avatarText.Foreground = AvatarVisual.Foreground(entry.ContactId);
        }
        Control headerContent = savedConversation ? headerBookmarkIcon : avatarText;
        if (!ReferenceEquals(headerAvatar.Child, headerContent)) headerAvatar.Child = headerContent;
        if (savedHeaderLayout != savedConversation)
        {
            savedHeaderLayout = savedConversation;
            headerIdentityButton.IsHitTestVisible = !savedConversation;
            headerIdentityButton.Focusable = !savedConversation;
        }
        moreButton.IsVisible = !savedConversation || CanChangeWallpaper;
        string detailsLabel = savedConversation ? "Saved messages" : entry.IsGroup ? "Group details" : "Contact details";
        if (AutomationProperties.GetName(headerIdentityButton) != detailsLabel)
        {
            AutomationProperties.SetName(headerIdentityButton, detailsLabel);
            ToolTip.SetTip(headerIdentityButton, savedConversation ? null : detailsLabel);
        }
        if (!string.Equals(titleText.Text, entry.DisplayName, StringComparison.Ordinal)) titleText.Text = entry.DisplayName;
        headerGroupIcon.IsVisible = entry.IsGroup;

        string trustLabel = entry.Trust switch
        {
            FriendTrustState.Pinned when entry.IsNewPerson => "New person",
            FriendTrustState.IdentityChanged => "Identity changed",
            FriendTrustState.Blocked => "Blocked",
            _ => ""
        };
        if (savedConversation)
        {
            SetSubtitle(SavedSubtitleText(entry), true);
        }
        else
        {
            string? livePresence = presenceByChat.GetValueOrDefault(entry.Id);
            string baseLabel = entry.IsGroup
                ? (entry.MemberCount == 1 ? "1 member" : $"{entry.MemberCount} members")
                : (string.IsNullOrEmpty(entry.Handle) ||
                    string.Equals(entry.Handle, entry.DisplayName, StringComparison.OrdinalIgnoreCase) ? "" : $"@{entry.Handle}");
            string primarySub = !string.IsNullOrEmpty(livePresence) ? livePresence : baseLabel;
            SetSubtitle(string.Join(" · ", new[] { primarySub, trustLabel }.Where(t => t.Length > 0)), false);
        }

        UpdateStatusBanner(entry);

        string restoredDraft = MessageText.Normalize(draft);
        // Compare normal forms so a refresh does not strip a trailing space the user is typing.
        bool draftChanged = !sameChat || !IsEditingMessage &&
            !string.Equals(MessageText.Normalize(composerBox.Text), restoredDraft, StringComparison.Ordinal);
        if (draftChanged)
        {
            // Undo must never restore text from a different chat or an already committed send.
            updatingComposer = true;
            composerBox.IsUndoEnabled = false;
            composerBox.Text = restoredDraft;
            composerBox.CaretIndex = restoredDraft.Length;
            composerBox.SelectionStart = composerBox.SelectionEnd = restoredDraft.Length;
            composerBox.IsUndoEnabled = true;
            updatingComposer = false;
        }
        if (stagedFilesChanged || draftChanged) UpdateAttachmentBar();
        UpdateSendButtonState();

        if (!sameChat)
        {
            searchBar.IsVisible = false;
            chatSearchBox.IsUndoEnabled = false;
            rebuildingTimeline = true;
            chatSearchBox.Text = "";
            searchTerm = "";
            rebuildingTimeline = false;
            chatSearchBox.IsUndoEnabled = true;
        }

        if (messagesChanged)
        {
            RebuildTimeline(preserveMatch: sameChat, replaceAll: !sameChat, animateReactions: sameChat);
            RestoreHistoryPosition(savedPosition);
        }

        void SetSubtitle(string text, bool saved)
        {
            bool visible = saved || text.Length > 0;
            if (!string.Equals(subtitleText.Text, text, StringComparison.Ordinal)) subtitleText.Text = text;
            if (subtitleText.IsVisible != visible) subtitleText.IsVisible = visible;
        }
    }

    internal void SetPeerAvatarSource(PeerAvatarCache cache, Func<string, (byte[] Bytes, long Revision)?> loader)
    {
        peerAvatarCache = cache;
        peerAvatarLoader = loader;
    }

    internal void SetPeerPresence(string chatId, string? presenceText)
    {
        if (string.IsNullOrEmpty(presenceText)) presenceByChat.Remove(chatId);
        else presenceByChat[chatId] = presenceText;
        if (current is { IsSelfConversation: false } active && active.Id == chatId)
        {
            string trustLabel = active.Trust switch
            {
                FriendTrustState.Pinned when active.IsNewPerson => "New person",
                FriendTrustState.IdentityChanged => "Identity changed",
                FriendTrustState.Blocked => "Blocked",
                _ => ""
            };
            string baseLabel = active.IsGroup
                ? (active.MemberCount == 1 ? "1 member" : $"{active.MemberCount} members")
                : (string.IsNullOrEmpty(active.Handle) ||
                    string.Equals(active.Handle, active.DisplayName, StringComparison.OrdinalIgnoreCase) ? "" : $"@{active.Handle}");
            string primarySub = !string.IsNullOrEmpty(presenceText) ? presenceText : baseLabel;
            string combined = string.Join(" · ", new[] { primarySub, trustLabel }.Where(t => t.Length > 0));
            if (!string.Equals(subtitleText.Text, combined, StringComparison.Ordinal)) subtitleText.Text = combined;
            subtitleText.IsVisible = combined.Length > 0;
        }
    }

    private Avalonia.Media.Imaging.Bitmap? ResolvePeerAvatarBitmap(string? accountId, long revision)
    {
        if (peerAvatarCache is null || string.IsNullOrEmpty(accountId) || revision <= 0) return null;
        if (peerAvatarCache.Get(accountId, revision) is { } cached) return cached;
        if (peerAvatarLoader?.Invoke(accountId) is { } loaded && loaded.Revision >= revision)
            return peerAvatarCache.Put(accountId, loaded.Revision, loaded.Bytes);
        return null;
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
        bool changed = textScale != scale;
        textScale = scale;
        enterSends = enterToSend;
        UpdateComposerHint();
        UpdateSendButtonState();
        if (changed && current is not null)
        {
            var position = CaptureHistoryPosition();
            RebuildTimeline(preserveMatch: true, replaceAll: true);
            RestoreHistoryPosition(position);
        }
        if (this.IsAttachedToVisualTree()) UiTextScale.Apply(this, scale);
    }

    internal void SetReducedMotion(bool reduced)
    {
        reducedMotion = reduced;
        if (reduced) bannerMotion?.Cancel();
        composerFrame.Transitions = reduced ? null : new Transitions
        {
            new BrushTransition { Property = Border.BorderBrushProperty, Duration = MotionPrefs.Focus(false) }
        };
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
        if (CloseLibraryPhotoPreview()) return true;
        if (OperatingSystem.IsAndroid() && TopLevel.GetTopLevel(this)?.InputPane?.State == InputPaneState.Open &&
            (composerBox.IsFocused || chatSearchBox.IsFocused))
        {
            if (composerBox.IsFocused) emojiButton.Focus();
            else historyScroll.Focus();
            return true;
        }
        if (focusedCaptionBox is not null)
        {
            CommitFocusedCaption();
            if (mobileAttachmentReview.IsVisible) mobileAttachmentReview.Focus();
            else emojiButton.Focus();
            return true;
        }
        if (CloseMobileAttachmentReview()) return true;
        if (mediaLibraryLayer.IsVisible) { CancelMediaLibrary(); return true; }
        if (selectedMessages.Count > 0) { ClearMessageSelection(); return true; }
        if (reactionPicker is { IsOpen: true } reactions)
        {
            reactions.Hide();
            return true;
        }
        if (reactionDetails is { IsOpen: true } details) { details.Hide(); return true; }
        if (mobilePickerHost.IsVisible && (mediaPicker?.EndTouchSearch() == true || mobileReactionPicker?.EndTouchSearch() == true)) return true;
        if (emojiTarget is not null)
        {
            ClosePicker();
            return true;
        }
        if (expandedInfoMessageId is not null)
        {
            var position = CaptureHistoryPosition();
            expandedInfoMessageId = null;
            RebuildTimeline(preserveMatch: true);
            RestoreHistoryPosition(position);
            return true;
        }
        if (!searchBar.IsVisible) return false;
        CloseSearch();
        return true;
    }

    public void FocusComposer() => composerBox.Focus();

    private void CloseSearch()
    {
        // Hiding the bar would drop keyboard focus. Android would raise the keyboard instead.
        bool returnFocus = !OperatingSystem.IsAndroid() && searchBar.IsKeyboardFocusWithin;
        searchBar.IsVisible = false;
        chatSearchBox.Text = "";
        if (searchTerm.Length > 0)
        {
            searchTerm = "";
            RequestHistorySearch();
            RefreshRealizedSearchText();
        }
        UpdateSearchMatches(preserveMatch: false, bringIntoView: false);
        if (returnFocus) composerBox.Focus();
    }

    private void UpdateResponsiveMetrics(double width)
    {
        bool narrow = width < 520;
        if (isNarrow != narrow)
        {
            isNarrow = narrow;
            timelineHost.Margin = narrow ? new Thickness(14) : new Thickness(24, 18);
            composerColumn.Margin = OperatingSystem.IsAndroid() ? new Thickness(8, 6) :
                narrow ? new Thickness(14, 10, 14, 12) : new Thickness(24, 12, 24, 14);
        }

        // Leave a 40px narrow gutter for the 32px hover reaction trigger and its 6px gap.
        maxBubbleWidth = narrow
            ? Math.Max(180, width - 68)
            : Math.Min(540, Math.Max(220, (Math.Min(width, 880) - 48) * 0.78));

        foreach (var bubble in RealizedBubbles()) bubble.MaxWidth = maxBubbleWidth;
    }

    private void UpdateStatusBanner(ConversationEntry entry)
    {
        bool wasVisible = statusBanner.IsVisible;
        bool stopped = entry.Trust is not (FriendTrustState.Verified or FriendTrustState.Pinned);
        bool warning = entry.Trust == FriendTrustState.IdentityChanged || !stopped && !string.IsNullOrWhiteSpace(entry.StatusNote);
        string? text = entry switch
        {
            { IsSelfConversation: true } => null,
            { Trust: FriendTrustState.IdentityChanged } =>
                $"{entry.DisplayName} recovered their account, which replaces their devices. Nothing sends until you compare the safety codes.",
            { Trust: FriendTrustState.Blocked } => "Blocked on this device. New messages and requests are stopped.",
            { Trust: FriendTrustState.PendingVerification } => "Confirm this contact's identity before sending.",
            _ when warning => entry.StatusNote,
            { AwaitsFirstContact: true } => $"Waiting for {entry.DisplayName} to come online. Your messages send then.",
            { IsNewPerson: true } => $"{entry.DisplayName} isn't in your friends yet.",
            _ => null
        };
        addFriendButton.IsVisible = text is not null && !stopped && !warning && entry is { IsNewPerson: true, AwaitsFirstContact: false };
        compareCodesButton.IsVisible = entry.Trust == FriendTrustState.IdentityChanged && entry.PeerAccountId is { Length: > 0 };
        statusBanner.IsVisible = text is not null;
        if (text is null)
        {
            bannerMotion?.Cancel();
            return;
        }
        if (statusBannerWarning != warning)
        {
            statusBannerWarning = warning;
            statusBannerIcon.Content = Icons.Stroke(warning ? Icons.Alert : Icons.Info, 16, warning ? WarningText : SecondaryBrush);
            statusBanner.Background = warning ? WarningFill : PanelBrush;
            statusBanner.BorderBrush = warning ? WarningBorder : DividerBrush;
            statusBannerText.Foreground = warning ? WarningText : SecondaryBrush;
        }
        statusBannerText.Text = text;
        if (!wasVisible && !reducedMotion) AnimateBanner();
    }

    private async void AnimateBanner()
    {
        bannerMotion?.Cancel();
        using var motion = new CancellationTokenSource();
        bannerMotion = motion;
        try { await ViewMotion.EnterAsync(statusBanner, MotionPrefs.Panel(false), y: -8, cancellation: motion.Token); }
        finally { if (ReferenceEquals(bannerMotion, motion)) bannerMotion = null; }
    }

    private sealed record TimelineRow(MessageEntry? Message, bool NewDate = false, bool FirstUnread = false,
        bool JoinedAbove = false, bool JoinedBelow = false, bool ShowFooter = false, double TopGap = 0, bool First = false,
        bool ShowInfo = false, bool SuppressedByAlbum = false, IReadOnlyList<MessageEntry>? AlbumMessages = null)
    {
        public bool AnimateReactions { get; set; }
        public bool AnimateInsert { get; set; }
    }

    private sealed class MessageBubble : Border
    {
        internal Border? PressOverlay { get; init; }
    }

    private static bool SameReactions(MessageEntry left, MessageEntry right) =>
        left.OwnReaction == right.OwnReaction &&
        (left.Reactions ?? []).SequenceEqual(right.Reactions ?? [], StringComparer.Ordinal);

    private static bool SameTimelineMessage(MessageEntry? left, MessageEntry? right)
    {
        if (left == right) return true;
        if (left is null || right is null || ReferenceEquals(left.Reactions, right.Reactions)) return false;
        return SameReactions(left, right) &&
            (left with { Reactions = null }) == (right with { Reactions = null });
    }

    private static bool SameTimelineMessages(IReadOnlyList<MessageEntry> left, IReadOnlyList<MessageEntry> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left.Count != right.Count) return false;
        for (int i = 0; i < left.Count; i++)
            if (!SameTimelineMessage(left[i], right[i])) return false;
        return true;
    }

    private static bool SameTimelineRow(TimelineRow left, TimelineRow right) =>
        left.NewDate == right.NewDate && left.FirstUnread == right.FirstUnread &&
        left.JoinedAbove == right.JoinedAbove && left.JoinedBelow == right.JoinedBelow &&
        left.ShowFooter == right.ShowFooter && left.TopGap == right.TopGap && left.First == right.First &&
        left.ShowInfo == right.ShowInfo && left.SuppressedByAlbum == right.SuppressedByAlbum &&
        SameTimelineMessage(left.Message, right.Message) &&
        (left.AlbumMessages is null && right.AlbumMessages is null ||
         left.AlbumMessages is not null && right.AlbumMessages is not null &&
         SameTimelineMessages(left.AlbumMessages, right.AlbumMessages));

    private IEnumerable<Border> RealizedBubbles() =>
        timelineHost.GetRealizedContainers().SelectMany(c => c.GetVisualDescendants().OfType<Border>())
            .Where(b => b.Tag is MessageEntry);

    private void RebuildTimeline(bool preserveMatch = false, bool replaceAll = false, bool animateReactions = false)
    {
        string? previousMatch = preserveMatch ? ActiveMatchId() : null;
        if (replaceAll) CloseMenus(closeComposer: false);
        var rows = new List<TimelineRow>();
        var messages = current?.Messages;
        if (messages is { Count: > 0 })
        {
            var albumGroups = new Dictionary<Guid, List<MessageEntry>>();
            foreach (var message in messages)
            {
                if (message.IsWithdrawn || message.Album is not { } album) continue;
                if (!albumGroups.TryGetValue(album.Id, out var group))
                {
                    group = [];
                    albumGroups[album.Id] = group;
                }
                group.Add(message);
            }
            foreach (var group in albumGroups.Values)
                group.Sort((left, right) => (left.Album?.Index ?? 0).CompareTo(right.Album?.Index ?? 0));
            var suppressedIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var group in albumGroups.Values)
                if (group.Count > 1)
                    for (int i = 1; i < group.Count; i++) suppressedIds.Add(group[i].Id);

            string? lastDate = null;
            firstUnreadMessageId ??= messages.FirstOrDefault(message => message.IsUnread)?.Id;
            for (int i = 0; i < messages.Count; i++)
            {
                var msg = messages[i];
                int previousIndex = i - 1;
                while (previousIndex >= 0 && suppressedIds.Contains(messages[previousIndex].Id)) previousIndex--;
                var prev = previousIndex >= 0 ? messages[previousIndex] : null;
                int nextIndex = i + 1;
                while (nextIndex < messages.Count && suppressedIds.Contains(messages[nextIndex].Id)) nextIndex++;
                var next = nextIndex < messages.Count ? messages[nextIndex] : null;
                bool newDate = msg.DateGroup != lastDate;
                lastDate = msg.DateGroup;
                bool firstUnread = msg.Id == firstUnreadMessageId;
                IReadOnlyList<MessageEntry>? albumMessages = null;
                bool suppressedByAlbum = suppressedIds.Contains(msg.Id);
                if (!msg.IsWithdrawn && msg.Album is { } album &&
                    albumGroups.TryGetValue(album.Id, out var group) && group.Count > 1)
                {
                    if (group[0].Id == msg.Id) albumMessages = group;
                }
                bool joins = albumMessages is null && !suppressedByAlbum;
                bool joinedAbove = joins && prev is not null && prev.IsOwn == msg.IsOwn &&
                    prev.Author == msg.Author && prev.DateGroup == msg.DateGroup && prev.IsUnread == msg.IsUnread && msg.ReplyPreview is null;
                bool joinedBelow = joins && next is not null && next.IsOwn == msg.IsOwn &&
                    next.Author == msg.Author && next.DateGroup == msg.DateGroup && next.IsUnread == msg.IsUnread && next.ReplyPreview is null;
                rows.Add(new TimelineRow(msg, newDate, firstUnread, joinedAbove, joinedBelow,
                    albumMessages is not null || !joinedBelow || msg.IsEdited || msg.IsWithdrawn ||
                    msg.Reactions is { Count: > 0 } || msg.IsOwn && msg.Delivery != next?.Delivery,
                    joinedAbove ? 3 : newDate ? 6 : 9, i == 0, ShowInfo: expandedInfoMessageId == msg.Id,
                    SuppressedByAlbum: suppressedByAlbum, AlbumMessages: albumMessages));
            }
        }
        emptyHistoryState.IsVisible = current is not null && rows.Count == 0;

        messageIndices.Clear();
        for (int i = 0; i < rows.Count; i++)
            if (rows[i].Message is { } message) messageIndices[message.Id] = i;

        if (expandedInfoMessageId is not null && !messageIndices.ContainsKey(expandedInfoMessageId))
            expandedInfoMessageId = null;

        if (replaceAll || timelineRows.Count == 0 || rows.Count == 0)
        {
            timelineRows = new ObservableCollection<TimelineRow>(rows);
            timelineHost.ItemsSource = timelineRows;
        }
        else
        {
            // Keep unchanged containers attached so normal incoming messages don't
            // reset the stock scroll anchor or disturb a text selection.
            int prefix = 0;
            while (prefix < timelineRows.Count && prefix < rows.Count && SameTimelineRow(timelineRows[prefix], rows[prefix])) prefix++;
            int suffix = 0;
            while (suffix < timelineRows.Count - prefix && suffix < rows.Count - prefix &&
                SameTimelineRow(timelineRows[timelineRows.Count - suffix - 1], rows[rows.Count - suffix - 1])) suffix++;
            int oldCount = timelineRows.Count - prefix - suffix;
            int newCount = rows.Count - prefix - suffix;
            int overlap = Math.Min(oldCount, newCount);
            bool appendedRows = animateReactions && prefix == timelineRows.Count && suffix == 0 &&
                oldCount == 0 && newCount > 0;
            for (int i = prefix; i < prefix + overlap; i++)
            {
                var before = timelineRows[i];
                var after = rows[i];
                if (SameTimelineRow(before, after)) continue;
                if (animateReactions && before.Message is { } previous && after.Message is { } updated &&
                    previous.Id == updated.Id && !SameReactions(previous, updated))
                    after.AnimateReactions = true;
                timelineRows[i] = after;
            }
            for (int i = overlap; i < oldCount; i++) timelineRows.RemoveAt(prefix + overlap);
            for (int i = overlap; i < newCount; i++)
            {
                if (appendedRows) rows[prefix + i].AnimateInsert = true;
                timelineRows.Insert(prefix + i, rows[prefix + i]);
            }
        }
        UpdateSearchMatches(previousMatch, bringIntoView: false);
    }

    private Control? CreateTimelineRow(TimelineRow? row)
    {
        if (row is null) return null;
        if (row.SuppressedByAlbum) return new Border { IsVisible = false, Height = 0 };
        if (row.Message is not { } msg) return null;

        var panel = new StackPanel();
        if (row.NewDate) panel.Children.Add(CreateDateDivider(msg.DateGroup, row.First ? 0 : 20));
        if (row.FirstUnread) panel.Children.Add(CreateUnreadDivider());
        var bubble = CreateMessageBubble(msg, row.AlbumMessages is null && row.JoinedAbove,
            row.AlbumMessages is null && row.JoinedBelow, row.ShowFooter,
            maxBubbleWidth, IsMatch(msg), row.AlbumMessages);
        bubble.Tag = msg;
        ApplyMatch(bubble, msg);
        AttachMessageSelection(bubble, msg);
        bubble.DetachedFromVisualTree += (_, _) =>
        {
            bubble.ContextMenu?.Close();
            if (reactionPicker is { } picker && ReferenceEquals(picker.Target, bubble)) picker.Hide();
        };
        Control message = !OperatingSystem.IsAndroid() && !msg.IsWithdrawn && !msg.IsPendingSend ? WithReactionButton(bubble, msg) : bubble;
        if (current?.IsGroup == true && !msg.IsOwn)
        {
            var groupRow = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8 };
            if (!row.JoinedAbove)
            {
                var bmp = ResolvePeerAvatarBitmap(msg.SenderAccountId, msg.SenderAvatarRevision);
                Control avatarInner = bmp is not null
                    ? new Image { Source = bmp, Stretch = Stretch.UniformToFill }
                    : new TextBlock
                    {
                        Text = string.IsNullOrEmpty(msg.Author) ? "?" : msg.Author[..1].ToUpperInvariant(),
                        FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush,
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    };
                groupRow.Children.Add(new Border
                {
                    Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
                    Background = Palette.Avatar, BorderBrush = Palette.AvatarBorder, BorderThickness = new Thickness(1),
                    ClipToBounds = true, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0),
                    Child = avatarInner
                });
            }
            else
            {
                groupRow.Children.Add(new Border { Width = 28, Height = 1 });
            }
            Grid.SetColumn(message, 1);
            groupRow.Children.Add(message);
            message = groupRow;
        }
        var messageRow = new Grid
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, row.TopGap, 0, 0),
            Children = { message }
        };
        bool hasReactions = !msg.IsWithdrawn && msg.Reactions is { Count: > 0 };
        if (hasReactions || row.ShowInfo)
        {
            var rowDefs = new RowDefinitions("Auto");
            if (hasReactions)
            {
                rowDefs.Add(new RowDefinition(GridLength.Auto));
                var badge = CreateReactionSummary(msg, row.AnimateReactions);
                row.AnimateReactions = false;
                Grid.SetRow(badge, 1);
                messageRow.Children.Add(badge);
            }
            if (row.ShowInfo)
            {
                rowDefs.Add(new RowDefinition(GridLength.Auto));
                var info = CreateMessageInfoCard(msg);
                Grid.SetRow(info, hasReactions ? 2 : 1);
                messageRow.Children.Add(info);
            }
            messageRow.RowDefinitions = rowDefs;
        }
        if (!msg.IsWithdrawn && !msg.IsPendingSend)
        {
            AttachReplySwipe(messageRow, bubble, msg);
            if (OperatingSystem.IsAndroid()) AttachRowTouchHold(messageRow, bubble, msg);
        }
        panel.Children.Add(messageRow);
        if (row.AnimateInsert && !reducedMotion && this.IsAttachedToVisualTree())
        {
            panel.AttachedToVisualTree += async (_, _) =>
            {
                if (!row.AnimateInsert) return;
                row.AnimateInsert = false;
                await ViewMotion.EnterAsync(panel, MotionPrefs.TabSwap(reducedMotion), y: 8, initialOpacity: 0.55);
            };
        }
        if (textScale != 1 && this.IsAttachedToVisualTree()) UiTextScale.Apply(panel, textScale);
        return panel;
    }

    private bool IsMatch(MessageEntry msg) => !msg.IsWithdrawn && searchTerm.Length > 0 &&
        msg.Body.Contains(searchTerm, StringComparison.OrdinalIgnoreCase);

    private string? ActiveMatchId() =>
        HasHistorySearch ? ActiveHistoryMatch?.EventId :
        activeMatchIndex >= 0 && activeMatchIndex < searchMatchTargets.Count &&
        searchMatchTargets[activeMatchIndex] < timelineRows.Count
            ? timelineRows[searchMatchTargets[activeMatchIndex]].Message?.Id : null;

    private void UpdateSearchMatches(bool preserveMatch, bool bringIntoView) =>
        UpdateSearchMatches(preserveMatch ? ActiveMatchId() : null, bringIntoView);

    private void UpdateSearchMatches(string? previousMatch, bool bringIntoView)
    {
        if (HasHistorySearch)
        {
            HighlightActiveMatch(bringIntoView);
            UpdateSearchCount();
            return;
        }
        searchMatchTargets.Clear();
        activeMatchIndex = -1;
        if (searchTerm.Length > 0)
        {
            for (int i = 0; i < timelineRows.Count; i++)
                if (timelineRows[i].Message is { } msg && IsMatch(msg)) searchMatchTargets.Add(i);
            if (searchMatchTargets.Count > 0)
            {
                int previousIndex = previousMatch is not null && messageIndices.TryGetValue(previousMatch, out int index)
                    ? searchMatchTargets.BinarySearch(index) : -1;
                activeMatchIndex = previousIndex >= 0 ? previousIndex : searchMatchTargets.Count - 1;
            }
        }
        HighlightActiveMatch(bringIntoView);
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
        bool isSearchMatch,
        IReadOnlyList<MessageEntry>? albumMessages = null)
    {
        bool largeEmoji = IsEmojiOnly(msg, out int emojiCount);
        bool inlineMedia = CanViewAttachments && !msg.IsWithdrawn && !msg.IsPendingSend &&
            msg.Attachment?.Kind is AttachmentKind.Image or AttachmentKind.Video or AttachmentKind.Sticker;
        bool transparentChrome = largeEmoji || inlineMedia;
        double outer = 14;
        double inner = 5;
        CornerRadius radius = msg.IsOwn
            ? new CornerRadius(outer, joinedAbove ? inner : outer, joinedBelow ? inner : outer, outer)
            : new CornerRadius(joinedAbove ? inner : outer, outer, outer, joinedBelow ? inner : outer);

        var contentStack = new StackPanel { Spacing = 4 };
        if (current?.IsGroup == true && !msg.IsOwn && !joinedAbove && !msg.IsWithdrawn)
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = msg.Author,
                FontSize = 11.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = PrimaryBrush,
                Margin = new Thickness(0, 0, 0, 1)
            });
        }

        if (!msg.IsWithdrawn && !string.IsNullOrWhiteSpace(msg.ReplyPreview))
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
                Background = msg.IsOwn ? Palette.DarkSurface : Palette.Panel,
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(8, 6),
                Margin = new Thickness(0, 0, 0, 2),
                Child = quoteGrid
            });
        }

        MessageDeliveryState markerDelivery = msg.Delivery;
        if (albumMessages is { Count: > 1 })
        {
            // One marker for the album: the state that needs attention wins over a settled one.
            if (albumMessages.Any(m => m.Delivery == MessageDeliveryState.Failed)) markerDelivery = MessageDeliveryState.Failed;
            else if (albumMessages.Any(m => m.Delivery == MessageDeliveryState.Uncertain)) markerDelivery = MessageDeliveryState.Uncertain;
            else if (albumMessages.Any(m => m.Delivery is MessageDeliveryState.Expired or MessageDeliveryState.Cancelled)) markerDelivery = MessageDeliveryState.Failed;
            else if (albumMessages.Any(m => m.Delivery is MessageDeliveryState.Queued or MessageDeliveryState.WaitingProof or MessageDeliveryState.Sending)) markerDelivery = MessageDeliveryState.Queued;
            else if (albumMessages.All(m => m.Delivery == MessageDeliveryState.Synced)) markerDelivery = MessageDeliveryState.Synced;
            else if (albumMessages.All(m => m.Delivery == MessageDeliveryState.Saved)) markerDelivery = MessageDeliveryState.Saved;
        }
        StackPanel? meta = null;
        if (showFooter)
        {
            meta = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Center
            };
            meta.Children.Add(new TextBlock
            {
                Text = msg.IsEdited && !msg.IsWithdrawn ? $"Edited · {msg.Timestamp}" : msg.Timestamp,
                FontSize = 11.5, Foreground = SecondaryBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
            if (msg.IsOwn) meta.Children.Add(DeliveryGlyph(markerDelivery, current?.IsSelfConversation == true));
        }

        SelectableTextBlock? selectableBody = null;
        Control body;
        if (msg.IsWithdrawn)
        {
            body = new TextBlock
            {
                Text = "Message deleted", FontStyle = FontStyle.Italic,
                FontSize = 14, Foreground = SecondaryBrush,
                TextWrapping = TextWrapping.Wrap
            };
        }
        else if (CanViewAttachments && msg.Attachment is { } info)
        {
            bool inlineFooter = info.Kind == AttachmentKind.Audio ||
                info.Kind == AttachmentKind.Voice && string.IsNullOrWhiteSpace(info.Caption);
            body = AttachmentMessageBody(msg, info, albumMessages, inlineFooter ? meta : null);
            if (inlineFooter) meta = null;
        }
        else if (msg.Attachment is { } unavailable)
            body = GatedAttachmentRow(unavailable);
        else if (largeEmoji)
            body = CreateLargeEmojiText(msg.Body.Trim(), emojiCount);
        else
            body = CreateCollapsibleMessageText(msg, out selectableBody);

        if (meta is not null)
        {
            if (largeEmoji)
            {
                meta.HorizontalAlignment = msg.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left;
                contentStack.Children.Add(body);
                contentStack.Children.Add(meta);
            }
            else if (msg.Attachment is not null && CanViewAttachments)
            {
                contentStack.Children.Add(body);
                contentStack.Children.Add(meta);
            }
            else contentStack.Children.Add(new MessageBodyLayout(body, meta, 21 * textScale));
        }
        else contentStack.Children.Add(body);

        if (!showFooter && !msg.IsWithdrawn && msg.IsOwn && current?.IsSelfConversation == true)
        {
            // Grouped saved messages keep a compact state marker on every item.
            var marker = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            marker.Children.Add(DeliveryGlyph(markerDelivery, true));
            contentStack.Children.Add(marker);
        }

        if (!msg.IsWithdrawn && msg.Attachment is null)
        {
            var links = MessageLinks.Find(msg.Body);
            if (links.Count > 0)
            {
                var review = new Button { Content = links.Count == 1 ? "Review link" : $"Review links ({links.Count})" };
                review.Classes.Add("link");
                review.Click += (_, _) =>
                {
                    if (!workspaceBusy && selectedMessages.Count == 0 && IsCurrentMessage(msg)) ReviewLinksRequested?.Invoke(links);
                };
                contentStack.Children.Add(review);
            }
        }
        if (msg.IsPendingSend && !string.IsNullOrWhiteSpace(msg.DeliveryNote))
        {
            contentStack.Children.Add(new TextBlock
            {
                Text = msg.DeliveryNote, FontSize = 11.5,
                Foreground = msg.Delivery == MessageDeliveryState.Failed ? Palette.ErrorText : SecondaryBrush,
                TextWrapping = TextWrapping.Wrap, MaxWidth = maxBubbleWidth
            });
        }
        // A retry cannot succeed while the identity is in question or the contact is blocked. Those
        // states still get the action that clears them, so the failure never ends in a dead end.
        if (msg.IsPendingSend && msg.Delivery == MessageDeliveryState.Failed && current?.Trust is not FriendTrustState.Blocked)
        {
            bool identity = current?.Trust == FriendTrustState.IdentityChanged ||
                msg.DeliveryNote == MessagingEngine.IdentityChangedNote ||
                msg.DeliveryNote == MessagingEngine.IdentityMismatchNote;
            var action = new Button
            {
                Name = identity ? "CompareCodes" : "RetrySend", Content = identity ? "Compare safety codes" : "Retry",
                HorizontalAlignment = HorizontalAlignment.Right,
                MinHeight = OperatingSystem.IsAndroid() ? 48 : 36, MinWidth = OperatingSystem.IsAndroid() ? 64 : 0,
                VerticalContentAlignment = VerticalAlignment.Center,
                Foreground = Palette.ErrorText, FontWeight = FontWeight.SemiBold
            };
            action.Classes.Add("link");
            AutomationProperties.SetName(action, identity ? "Compare safety codes" : "Retry send");
            action.Click += (_, _) =>
            {
                if (workspaceBusy || selectedMessages.Count != 0 || current is not { } chat || !IsCurrentMessage(msg)) return;
                if (identity) CompareCodesRequested?.Invoke(chat);
                else RetryPendingSendRequested?.Invoke(chat, msg);
            };
            contentStack.Children.Add(action);
        }

        var pressOverlay = new Border
        {
            Background = Palette.PressOverlay, CornerRadius = radius, IsVisible = false,
            IsHitTestVisible = false, Margin = new Thickness(-12, -8)
        };
        var bubble = new MessageBubble
        {
            Child = new Grid { Children = { contentStack, pressOverlay } },
            Background = transparentChrome ? Brushes.Transparent : msg.IsOwn ? OutgoingBrush : IncomingBrush,
            BorderBrush = isSearchMatch ? MatchBorder : transparentChrome ? Brushes.Transparent : (msg.IsOwn ? OutgoingBorder : IncomingBorder),
            BorderThickness = new Thickness(1),
            CornerRadius = radius,
            Padding = inlineMedia ? new Thickness(2) : largeEmoji ? new Thickness(6, 3) : new Thickness(11, 6),
            MaxWidth = maxBubbleWidth,
            HorizontalAlignment = msg.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            ClipToBounds = true,
            PressOverlay = pressOverlay
        };
        if (largeEmoji) bubble.Classes.Add("emoji-only");
        if (inlineMedia) bubble.Classes.Add("inline-media");

        AutomationProperties.SetName(bubble, $"{(msg.IsOwn ? "You" : msg.Author)}, {msg.Timestamp}: {(msg.IsWithdrawn ? "Message deleted" : msg.Body)}");

        var menu = new ContextMenu();
        var touchActions = new List<TouchAction>();
        // Icon visuals and the quick reaction row are built when the menu first opens, not for
        // every row the timeline realizes.
        var pendingIcons = new List<(MenuItem Item, string Icon, bool Destructive)>();
        void AddAction(string label, string icon, Action run, Func<bool>? available = null, bool destructive = false)
        {
            if (OperatingSystem.IsAndroid())
            {
                touchActions.Add(new TouchAction(label, icon, run, available, destructive));
                return;
            }
            var item = new MenuItem { Header = label };
            if (destructive) item.Classes.Add("danger");
            pendingIcons.Add((item, icon, destructive));
            item.Click += (_, _) => { if (available?.Invoke() != false) run(); };
            if (available is not null) menu.Opening += (_, _) => item.IsVisible = available();
            menu.Items.Add(item);
        }

        if (msg.IsPendingSend)
        {
            if (msg.Delivery == MessageDeliveryState.Failed)
                AddAction("Retry send", Icons.Send, () => RetryPendingSendRequested?.Invoke(current!, msg),
                    () => !workspaceBusy && IsCurrentMessage(msg));
            AddAction("Cancel send", Icons.Close, () => CancelPendingSendRequested?.Invoke(current!, msg),
                () => !workspaceBusy && IsCurrentMessage(msg), destructive: true);
        }
        else if (!msg.IsWithdrawn)
        {
            if (!OperatingSystem.IsAndroid())
            {
                var quickItem = new MenuItem { Focusable = false };
                quickItem.Classes.Add("quick-react-host");
                var quickSeparator = new Separator();
                menu.Opening += (_, _) =>
                {
                    bool canReact = CanReact(msg);
                    quickItem.IsVisible = canReact;
                    quickSeparator.IsVisible = canReact;
                    if (!canReact || quickItem.Header is not null) return;
                    var quickRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
                    foreach (var (glyph, name) in QuickReactions)
                    {
                        bool own = glyph == msg.OwnReaction;
                        var react = new Button
                        {
                            Content = new TextBlock
                            {
                                Text = glyph, FontFamily = MediaPicker.EmojiFont, FontSize = 18,
                                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                            },
                            Width = 36, Height = 36, MinWidth = 36, MinHeight = 36, Padding = new Thickness(0),
                            HorizontalContentAlignment = HorizontalAlignment.Center,
                            VerticalContentAlignment = VerticalAlignment.Center
                        };
                        react.Classes.Add("picker-category");
                        if (own) react.Classes.Add("active");
                        AutomationProperties.SetName(react, own ? $"Remove {name} reaction" : name);
                        react.Click += (_, _) =>
                        {
                            menu.Close();
                            if (CanReact(msg) && current is { } chat)
                                ReactionRequested?.Invoke(chat, msg.Id, own ? "" : glyph);
                        };
                        quickRow.Children.Add(react);
                    }
                    var moreReactions = IconActionButton(Icons.Plus, "More reactions", 16);
                    moreReactions.Width = moreReactions.Height = 36;
                    moreReactions.MinWidth = moreReactions.MinHeight = 36;
                    moreReactions.Click += (_, _) =>
                    {
                        menu.Close();
                        OpenReactionPicker(bubble, msg, fullCatalog: true);
                    };
                    quickRow.Children.Add(moreReactions);
                    quickItem.Header = quickRow;
                };
                menu.Items.Add(quickItem);
                menu.Items.Add(quickSeparator);
            }

            AddAction("Reply", Icons.Reply, () => SelectReply(msg));
            if (msg.Attachment is null)
                AddAction("Copy", Icons.Copy, () => CopyMessageRequested?.Invoke(msg), () => IsCurrentMessage(msg));
            if (OperatingSystem.IsAndroid() && msg.Attachment is null)
                AddAction("Select text", Icons.TextSelect, () => SelectTextRequested?.Invoke(msg), () => IsCurrentMessage(msg));
            bool selfChat = current?.IsSelfConversation == true;
            if (msg.IsOwn && msg.Revision.HasValue)
                AddAction("Edit message", Icons.Edit, () => EditMessageRequested?.Invoke(current!, msg), () => CanChangeOwnMessage(msg));
            if (msg.CanForward && localWorkspace)
                AddAction("Forward", Icons.Forward, () => ForwardMessageRequested?.Invoke(current!, msg), () => CanForwardMessage(msg));
            if (msg.Attachment is { } attachment)
            {
                if (ExternalAttachmentOpeningAvailable && attachment.Kind == AttachmentKind.Text &&
                    AttachmentOpenFile.MimeType(attachment) is not null)
                    AddAction("Open in another app", Icons.File, () => ExternalAttachmentOpenRequested?.Invoke(current!.Id, msg),
                        () => CanViewAttachments && !workspaceBusy && IsCurrentMessage(msg));
                string saveLabel = OperatingSystem.IsAndroid() && attachment.Kind is AttachmentKind.Image or AttachmentKind.Video
                    ? "Save to gallery" : "Save a copy";
                AddAction(saveLabel, Icons.Download, () => AttachmentDownloadRequested?.Invoke(current!.Id, msg),
                    () => CanViewAttachments && !workspaceBusy && IsCurrentMessage(msg));
            }
            if (msg.CanSave && localWorkspace && !selfChat)
                AddAction("Save to Saved messages", Icons.Bookmark,
                    () => SaveMessageRequested?.Invoke(current!, msg), () => !workspaceBusy && IsCurrentMessage(msg));
            if (OperatingSystem.IsAndroid() && msg.Attachment is null)
            {
                bubble.AddHandler(InputElement.DoubleTappedEvent, (_, e) =>
                {
                    if (e.Handled || e.Source is not Visual source ||
                        !ReferenceEquals(source, body) && !source.GetVisualAncestors().Contains(body) ||
                        selectedMessages.Count != 0 || !CanReact(msg) || current is not { } chat) return;
                    e.Handled = true;
                    ReactionRequested?.Invoke(chat, msg.Id, msg.OwnReaction == "❤️" ? "" : "❤️");
                }, Avalonia.Interactivity.RoutingStrategies.Bubble);
            }
        }
        if (localWorkspace && !msg.IsPendingSend)
            AddAction("Select messages", Icons.Select, () => ToggleMessageSelection(msg));
        AddAction("Info", Icons.Info, () => ToggleMessageInfo(msg), () => IsCurrentMessage(msg));
        if (!msg.IsPendingSend)
        {
            if (!OperatingSystem.IsAndroid()) menu.Items.Add(new Separator());
            if (current?.IsSelfConversation == true)
            {
                AddAction("Delete message", Icons.Trash, () => DeleteMessageRequested?.Invoke(msg),
                    () => !workspaceBusy && IsCurrentMessage(msg), destructive: true);
            }
            else
            {
                AddAction("Delete for me", Icons.Trash, () => DeleteMessageRequested?.Invoke(msg),
                    () => !workspaceBusy && IsCurrentMessage(msg), destructive: true);
                if (msg.IsOwn)
                    AddAction("Delete for everyone", Icons.Trash, () => WithdrawMessageRequested?.Invoke(current!, msg),
                        () => CanChangeOwnMessage(msg), destructive: true);
            }
        }
        if (!OperatingSystem.IsAndroid() && pendingIcons.Count > 0)
            menu.Opening += (_, _) =>
            {
                foreach (var (item, icon, destructive) in pendingIcons)
                    item.Icon ??= Icons.Stroke(icon, 17, destructive ? Palette.ErrorText : SecondaryBrush);
            };
        if (OperatingSystem.IsAndroid()) BindTouchMessageActions(bubble, msg, touchActions);
        else
        {
            bubble.ContextMenu = menu;
            if (selectableBody is not null)
            {
                selectableBody.AddHandler(InputElement.ContextRequestedEvent, (_, e) =>
                {
                    if (selectableBody.SelectionEnd > selectableBody.SelectionStart) return;
                    e.Handled = true;
                    menu.Open(selectableBody);
                }, Avalonia.Interactivity.RoutingStrategies.Tunnel);
            }
        }

        return bubble;
    }

    private Control WithReactionButton(Border bubble, MessageEntry message)
    {
        // Use the side gutter so revealing the button does not move the bubble.
        var react = IconActionButton(Icons.Smile, "React to message", 16);
        react.Width = react.Height = 32;
        react.MinWidth = react.MinHeight = 32;
        react.CornerRadius = new CornerRadius(16);
        react.Background = Palette.Panel;
        react.BorderBrush = DividerBrush;
        react.BorderThickness = new Thickness(1);
        react.VerticalAlignment = VerticalAlignment.Center;
        react.HorizontalAlignment = HorizontalAlignment.Center;
        react.Opacity = 0;
        react.IsHitTestVisible = false;
        // The transparent bridge covers the 6px gap between bubble and trigger so slow or
        // diagonal pointer movement keeps the trigger inside the hover area.
        var bridge = new Border
        {
            Background = Brushes.Transparent,
            Padding = message.IsOwn ? new Thickness(0, 0, 6, 0) : new Thickness(6, 0, 0, 0),
            HorizontalAlignment = message.IsOwn ? HorizontalAlignment.Left : HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = message.IsOwn ? new Thickness(-38, 0, 0, 0) : new Thickness(0, 0, -38, 0),
            Child = react,
            IsHitTestVisible = false
        };
        if (!reducedMotion) react.Transitions = new Transitions
        {
            new DoubleTransition { Property = OpacityProperty, Duration = MotionPrefs.Hover(false) }
        };

        bool hovering = false;
        bool focused = false;
        void UpdateAffordance()
        {
            bool eligible = CanReact(message);
            bool visible = eligible && (hovering || focused || reactionPicker is { IsOpen: true } picker && ReferenceEquals(picker.Target, react));
            react.Focusable = eligible;
            react.Opacity = visible ? 1 : 0;
            react.IsHitTestVisible = visible;
            bridge.IsHitTestVisible = visible;
        }

        react.Click += (_, _) =>
        {
            OpenReactionPicker(bubble, message);
            UpdateAffordance();
        };
        react.GotFocus += (_, _) => { focused = true; UpdateAffordance(); };
        react.LostFocus += (_, _) => { focused = false; UpdateAffordance(); };

        var panel = new Grid
        {
            Background = Brushes.Transparent,
            HorizontalAlignment = bubble.HorizontalAlignment,
            Children = { bubble, bridge }
        };
        panel.PointerEntered += (_, e) =>
        {
            if (e.Pointer.Type != PointerType.Mouse) return;
            hovering = true;
            UpdateAffordance();
        };
        panel.PointerExited += (_, _) => { hovering = false; UpdateAffordance(); };
        UpdateAffordance();
        return panel;
    }


    // One quick-reaction set for the desktop context menu, the hover picker and the Android sheet.
    internal static readonly (string Glyph, string Name)[] QuickReactions =
    [
        ("\u2764\uFE0F", "Heart"),
        ("\U0001F44D", "Thumbs up"),
        ("\U0001F602", "Laugh"),
        ("\U0001F62E", "Surprised"),
        ("\U0001F622", "Sad"),
        ("\U0001F525", "Fire")
    ];

    private bool CanReact(MessageEntry message) =>
        !workspaceBusy && selectedMessages.Count == 0 && IsMessagingEnabled() && !message.IsWithdrawn && !message.IsPendingSend &&
        current is { IsSelfConversation: false, IsGroup: false, Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null } && IsCurrentMessage(message);

    private bool CanChangeOwnMessage(MessageEntry message) =>
        !workspaceBusy && message.IsOwn && !message.IsWithdrawn && !message.IsPendingSend && IsCurrentMessage(message) &&
        current is { } chat && (chat.IsSelfConversation ||
            IsMessagingEnabled() && chat is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null });

    private bool CanForwardMessage(MessageEntry message) =>
        !workspaceBusy && selectedMessages.Count == 0 && IsMessagingEnabled() && message.CanForward && !message.IsWithdrawn && !message.IsPendingSend &&
        (message.Attachment is null || CanUseAttachments()) &&
        current is { } chat && !chat.IsGroup && (chat.IsSelfConversation ||
            chat is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null }) && IsCurrentMessage(message);

    private void OpenReactionPicker(Control anchor, MessageEntry message, bool fullCatalog = false)
    {
        if (!CanReact(message)) return;
        reactionPicker?.Hide();
        // Anchored to the bubble so the picker opens above the message instead of over it,
        // with the far edge lined up so it stays over the chat surface.
        var picker = new Flyout
        {
            Placement = message.IsOwn ? PlacementMode.TopEdgeAlignedRight : PlacementMode.TopEdgeAlignedLeft
        };
        reactionPicker = picker;
        void Choose(string glyph)
        {
            picker.Hide();
            if (CanReact(message) && current is { } chat)
                ReactionRequested?.Invoke(chat, message.Id, glyph == message.OwnReaction ? "" : glyph);
        }

        picker.Closed += (_, _) => { if (ReferenceEquals(reactionPicker, picker)) reactionPicker = null; };
        if (fullCatalog)
        {
            if (OperatingSystem.IsAndroid())
            {
                OpenMobileReactionPicker(message);
                return;
            }
            picker.Content = new MediaPicker(Choose, Math.Clamp(Bounds.Width - 40, 240, 420));
            picker.ShowAt(anchor);
            return;
        }

        var choices = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 };
        foreach (var (glyph, name) in QuickReactions)
        {
            bool own = glyph == message.OwnReaction;
            var button = new Button
            {
                Content = new TextBlock
                {
                    Text = glyph, FontFamily = MediaPicker.EmojiFont, FontSize = 20,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                },
                Width = 38, Height = 38, MinWidth = 38, MinHeight = 38, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("picker-category");
            if (own) button.Classes.Add("active");
            AutomationProperties.SetName(button, own ? $"Remove {name} reaction" : name);
            button.Click += (_, _) => Choose(glyph);
            choices.Children.Add(button);
        }
        var more = IconActionButton(Icons.Plus, "More reactions", 17);
        more.Width = more.Height = 38;
        more.MinWidth = more.MinHeight = 38;
        more.Click += (_, _) => picker.Content = new MediaPicker(Choose, Math.Clamp(Bounds.Width - 40, 240, 420));
        choices.Children.Add(more);
        picker.Content = choices;
        picker.ShowAt(anchor);
    }

    private const int MaxLargeEmojiCount = 3;

    // A message made only of one to three emoji reads as a large emoji block, not a bubble.
    // Replies, attachments and text mixed with emoji keep the normal bubble.
    private static bool IsEmojiOnly(MessageEntry msg, out int emojiCount)
    {
        emojiCount = 0;
        if (msg.IsWithdrawn || msg.Attachment is not null || !string.IsNullOrWhiteSpace(msg.ReplyPreview)) return false;
        string body = msg.Body.Trim();
        if (body.Length == 0) return false;
        foreach (var (part, emoji) in MediaPicker.TextRuns(body))
        {
            if (string.IsNullOrWhiteSpace(part)) continue;
            if (!emoji) return false;
            emojiCount++;
            if (emojiCount > MaxLargeEmojiCount) return false;
        }
        return emojiCount is > 0 and <= MaxLargeEmojiCount;
    }

    private TextBlock CreateLargeEmojiText(string text, int count)
    {
        double size = count switch { 1 => 46d, 2 => 38d, _ => 32d } * textScale;
        return new TextBlock
        {
            Text = text,
            FontFamily = MediaPicker.EmojiFont,
            FontSize = size,
            LineHeight = size * 1.18,
            Foreground = PrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
    }

    private Control CreateCollapsibleMessageText(MessageEntry msg, out SelectableTextBlock? selectable)
    {
        string text = msg.Body;
        bool collapsed = text.Length > CollapsedMessageLength;
        int visible = collapsed
            ? Math.Clamp(expandedMessageLengths.GetValueOrDefault(msg.Id, CollapsedMessageLength), CollapsedMessageLength, text.Length)
            : text.Length;
        bool more = collapsed && visible < text.Length;
        string shown = more ? text[..visible] + "…" : text;
        TextBlock block = CreateMessageText(shown, out selectable);
        if (!more) return block;
        var stack = new StackPanel { Spacing = 0 };
        stack.Children.Add(block);
        var moreButton = new Button { Content = "More…", HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0, 2, 0, 0) };
        moreButton.Classes.Add("link");
        AutomationProperties.SetName(moreButton, "Show more of this message");
        moreButton.Click += (_, _) =>
        {
            expandedMessageLengths[msg.Id] = Math.Min(text.Length, visible + MessageExpansionStep);
            var position = CaptureHistoryPosition();
            if (messageIndices.TryGetValue(msg.Id, out int index) && index < timelineRows.Count)
                timelineRows[index] = timelineRows[index] with { };
            RestoreHistoryPosition(position);
        };
        stack.Children.Add(moreButton);
        return stack;
    }

    private static double MessageFontSize => OperatingSystem.IsAndroid() ? 16 : 15;

    private TextBlock CreateMessageText(string text, out SelectableTextBlock? selectable)
    {
        TextBlock body = OperatingSystem.IsAndroid() ? new TextBlock() : new SelectableTextBlock();
        selectable = body as SelectableTextBlock;
        body.FontSize = MessageFontSize;
        body.Foreground = PrimaryBrush;
        body.TextWrapping = TextWrapping.Wrap;
        body.Classes.Add("message-body-text");
        body.Tag = text;
        SetMessageText(body, text);
        return body;
    }

    private void RefreshRealizedSearchText()
    {
        foreach (var bubble in RealizedBubbles())
        {
            foreach (var body in bubble.GetVisualDescendants().OfType<TextBlock>())
            {
                if ((body.Classes.Contains("message-body-text") || body.Classes.Contains("message-caption-text")) && body.Tag is string text)
                    SetMessageText(body, text);
            }
        }
    }

    private void SetMessageText(TextBlock body, string text)
    {
        var runs = MediaPicker.TextRuns(text).ToArray();
        bool hasEmoji = runs.Any(r => r.Emoji);
        body.LineHeight = (hasEmoji ? 26 : 21) * textScale;
        body.Text = null;
        body.Inlines?.Clear();
        if (hasEmoji || searchTerm.Length > 0)
        {
            foreach (var (part, emoji) in runs)
            {
                if (emoji)
                {
                    body.Inlines!.Add(new Run(part) { FontFamily = MediaPicker.EmojiFont, FontSize = 22 * textScale });
                }
                else if (searchTerm.Length == 0)
                {
                    body.Inlines!.Add(new Run(part));
                }
                else AddSearchHighlightRuns(body.Inlines!, part, searchTerm);
            }
        }
        else body.Text = text;
    }

    private static void AddSearchHighlightRuns(InlineCollection target, string text, string term)
    {
        int cursor = 0;
        while (cursor < text.Length)
        {
            int hit = text.IndexOf(term, cursor, StringComparison.OrdinalIgnoreCase);
            if (hit < 0)
            {
                target.Add(new Run(text[cursor..]));
                return;
            }
            if (hit > cursor) target.Add(new Run(text[cursor..hit]));
            target.Add(new Run(text.Substring(hit, term.Length)) { Background = Palette.MatchFill });
            cursor = hit + term.Length;
        }
    }

    private Button CreateReactionSummary(MessageEntry message, bool animate = false)
    {
        var reactions = message.Reactions!;
        var counts = reactions.GroupBy(r => r, StringComparer.Ordinal)
            .Select(g => (Glyph: g.Key, Count: g.Count(), Own: g.Key == message.OwnReaction))
            .OrderByDescending(g => g.Own).ThenByDescending(g => g.Count).ToArray();
        var summary = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var reaction in counts.Take(counts.Length > 3 ? 2 : 3))
        {
            summary.Children.Add(new TextBlock
            {
                Text = reaction.Glyph, FontFamily = MediaPicker.EmojiFont, FontSize = 15,
                MinWidth = 20, TextAlignment = TextAlignment.Center,
                Padding = new Thickness(0, 1, 0, 0),
                Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center
            });
        }
        if (reactions.Count > 1)
            summary.Children.Add(new TextBlock { Text = reactions.Count.ToString(), FontSize = 11.5,
                FontWeight = FontWeight.Medium, Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center });

        bool hasOwn = message.OwnReaction is not null;
        var pill = new Border
        {
            Padding = new Thickness(8, 2), CornerRadius = new CornerRadius(13), MinHeight = 26,
            Background = hasOwn ? Palette.Selected : InsetBrush,
            BorderBrush = hasOwn ? Palette.StrongBorder : StrokeBrush,
            BorderThickness = new Thickness(1), Child = summary
        };
        bool touch = OperatingSystem.IsAndroid();
        // Text bubbles let the pill hug the bottom edge. Media keeps a real gap so the
        // reaction reads below the timestamp instead of sitting on the picture or video.
        double gap = message.Attachment is not null ? (touch ? 0 : 3) : (touch ? -20 : -4);
        var badge = new Button
        {
            Content = pill, MinHeight = touch ? 44 : 26, MinWidth = touch ? 44 : 28,
            HorizontalAlignment = message.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            HorizontalContentAlignment = message.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Bottom, Padding = new Thickness(0),
            Margin = new Thickness(8, gap, 8, 2), Tag = message.Id
        };
        if (animate)
        {
            async void Enter(object? sender, VisualTreeAttachmentEventArgs args)
            {
                badge.AttachedToVisualTree -= Enter;
                if (!reducedMotion)
                    await ViewMotion.EnterAsync(badge, MotionPrefs.Panel(false), y: -4, initialOpacity: 0.35);
            }
            badge.AttachedToVisualTree += Enter;
        }
        badge.Classes.Add("link");
        badge.Classes.Add("reaction-badge");
        AutomationProperties.SetName(badge, reactions.Count == 1 ? "1 reaction" : $"{reactions.Count} reactions");
        if (message.OwnReaction is { } own) AutomationProperties.SetHelpText(badge, $"You reacted {own}");
        Control BuildBreakdown(Action dismiss)
        {
            var breakdown = new StackPanel
            {
                Spacing = 5,
                Margin = touch ? default : new Thickness(10, 6),
                VerticalAlignment = VerticalAlignment.Center
            };
            foreach (var reaction in counts.Take(24))
            {
                var glyph = new TextBlock
                {
                    Text = reaction.Glyph, FontFamily = MediaPicker.EmojiFont, FontSize = 16,
                    VerticalAlignment = VerticalAlignment.Center
                };
                var count = new TextBlock { Text = reaction.Own ? $"{reaction.Count} · You · Tap to remove" : reaction.Count.ToString(),
                    VerticalAlignment = VerticalAlignment.Center };
                var row = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                    Children = { glyph, count }
                };
                if (reaction.Own)
                {
                    var remove = new Button
                    {
                        Content = row,
                        MinHeight = OperatingSystem.IsAndroid() ? 48 : 36,
                        Padding = new Thickness(6, 4),
                        VerticalContentAlignment = VerticalAlignment.Center
                    };
                    remove.Classes.Add("list-row");
                    AutomationProperties.SetName(remove, $"Tap to remove your {reaction.Glyph} reaction");
                    remove.Click += (_, _) =>
                    {
                        dismiss();
                        if (CanReact(message) && current is { } chat && message.OwnReaction == reaction.Glyph)
                            ReactionRequested?.Invoke(chat, message.Id, "");
                    };
                    breakdown.Children.Add(remove);
                }
                else breakdown.Children.Add(row);
            }
            if (counts.Length > 24) breakdown.Children.Add(new TextBlock { Text = $"+{counts.Length - 24} more types" });
            return breakdown;
        }

        if (touch)
        {
            badge.Click += (_, _) =>
            {
                if (!IsCurrentMessage(message)) return;
                var heading = new TextBlock { Text = reactions.Count == 1 ? "1 reaction" : $"{reactions.Count} reactions",
                    FontSize = 15, FontWeight = FontWeight.SemiBold, Margin = new Thickness(8, 0, 8, 6) };
                var details = new StackPanel { Margin = new Thickness(8, 0, 8, 4),
                    Children = { heading, BuildBreakdown(() => TouchActionsClosed?.Invoke()) } };
                TouchActionsRequested?.Invoke(details);
            };
            return badge;
        }

        // The badge sits below the bubble. Open below it so the breakdown does not cover
        // the message, aligned to the badge's outer edge.
        var flyout = new Flyout
        {
            Placement = message.IsOwn ? PlacementMode.BottomEdgeAlignedRight : PlacementMode.BottomEdgeAlignedLeft
        };
        flyout.Opening += (_, _) =>
        {
            if (!ReferenceEquals(reactionDetails, flyout)) reactionDetails?.Hide();
            reactionDetails = flyout;
            flyout.Content = new ScrollViewer { MaxHeight = 224, Content = BuildBreakdown(flyout.Hide) };
        };
        flyout.Closed += (_, _) =>
        {
            flyout.Content = null;
            if (ReferenceEquals(reactionDetails, flyout)) reactionDetails = null;
        };
        badge.DetachedFromVisualTree += (_, _) => flyout.Hide();
        badge.Flyout = flyout;
        return badge;
    }

    private void ToggleMessageInfo(MessageEntry msg)
    {
        if (!IsCurrentMessage(msg)) return;
        expandedInfoMessageId = expandedInfoMessageId == msg.Id ? null : msg.Id;
        var position = CaptureHistoryPosition();
        RebuildTimeline(preserveMatch: true);
        RestoreHistoryPosition(position);
        if (expandedInfoMessageId == msg.Id)
        {
            string targetId = msg.Id;
            Dispatcher.UIThread.Post(() =>
            {
                if (expandedInfoMessageId == targetId && messageIndices.TryGetValue(targetId, out int index))
                    timelineHost.ContainerFromIndex(index)?.BringIntoView();
            }, DispatcherPriority.Loaded);
        }
    }

    internal void RefreshMessageInfo(MessageEntry msg)
    {
        if (expandedInfoMessageId != msg.Id) return;
        ToggleMessageInfo(msg);
        ToggleMessageInfo(msg);
    }

    private Control CreateMessageInfoCard(MessageEntry msg)
    {
        MessageDetails? info = null;
        bool readFailed = false;
        if (!msg.IsPendingSend && MessageDetailsReader is { } reader && current is { } chat)
        {
            try { info = reader(chat.Id, msg.Id); }
            catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            { readFailed = true; }
        }

        var lines = new StackPanel { Spacing = 5 };
        if (readFailed)
        {
            lines.Children.Add(new TextBlock
            {
                Text = "Couldn't verify this message.",
                FontSize = 12, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
            });
        }
        else if (!msg.IsPendingSend && MessageDetailsReader is not null && info is null)
        {
            lines.Children.Add(new TextBlock
            {
                Text = "This message is no longer available on this device.",
                FontSize = 12, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
            });
        }
        else
        {
            string status = info is not null
                ? (info.IsWithdrawn ? "Withdrawn" : DeliveryLabel(info.IsOwn, info.Delivery, current?.IsSelfConversation == true))
                : (msg.IsWithdrawn ? "Withdrawn" : DeliveryLabel(msg, current?.IsSelfConversation == true));
            string time = info is not null ? LocalMessageTime(info.CreatedAt) : $"{msg.DateGroup}, {msg.Timestamp}";
            static Grid InfoRow(string label, string value, IBrush valueBrush)
            {
                var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 14 };
                grid.Children.Add(new TextBlock { Text = label, FontSize = 12, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center });
                var val = new TextBlock
                {
                    Text = value, FontSize = 12, FontWeight = FontWeight.Medium, Foreground = valueBrush,
                    HorizontalAlignment = HorizontalAlignment.Right, TextWrapping = TextWrapping.Wrap
                };
                Grid.SetColumn(val, 1);
                grid.Children.Add(val);
                return grid;
            }
            // An incoming message's status is always "Received", which the time row already says.
            bool ownMessage = info?.IsOwn ?? msg.IsOwn;
            bool withdrawn = info?.IsWithdrawn ?? msg.IsWithdrawn;
            if (ownMessage || withdrawn)
                lines.Children.Add(InfoRow("Status", status, PrimaryBrush));
            // A message that has not left this device has no sent time yet.
            bool unsent = msg.Delivery is MessageDeliveryState.Draft or MessageDeliveryState.Queued or
                MessageDeliveryState.WaitingProof or MessageDeliveryState.Sending or MessageDeliveryState.Failed or
                MessageDeliveryState.Cancelled or MessageDeliveryState.Expired;
            string timeRow = current?.IsSelfConversation == true ? "Saved" : !msg.IsOwn ? "Received" : unsent ? "Created" : "Sent";
            lines.Children.Add(InfoRow(timeRow, time, PrimaryBrush));
            if (msg.IsPendingSend && !string.IsNullOrWhiteSpace(msg.DeliveryNote))
                lines.Children.Add(InfoRow("Details", msg.DeliveryNote!, SecondaryBrush));
            // The bubble already says "Edited"; add a row only when the edit time is known.
            if (info is { IsWithdrawn: false, EditedAt: { } edited })
                lines.Children.Add(InfoRow("Edited", LocalMessageTime(edited), SecondaryBrush));
            if (info?.ExpiresAt is { } expires)
                lines.Children.Add(InfoRow("Expires", LocalMessageTime(expires), SecondaryBrush));
            // Saving lives in the message menu so the card does not repeat it.
            if (info?.Upload == UploadState.Deleted)
                lines.Children.Add(InfoRow("Uploaded file", "Deleted", SecondaryBrush));
            else if (info?.Upload == UploadState.Available && attachmentAccess)
            {
                var delete = new Button
                {
                    Content = "Delete uploaded file", FontSize = 12, Padding = new Thickness(0),
                    MinHeight = OperatingSystem.IsAndroid() ? 44 : 28, HorizontalAlignment = HorizontalAlignment.Left
                };
                delete.Classes.Add("link");
                delete.Click += (_, _) => { if (current is { } chat) DeleteUploadRequested?.Invoke(chat, msg); };
                lines.Children.Add(delete);
            }
        }

        var close = IconActionButton(Icons.Close, "Hide message info", 12);
        // 28 px on desktop and a 44 px touch target on Android; negative margins keep the
        // header row as compact as before.
        double closeSize = OperatingSystem.IsAndroid() ? 44 : 28;
        close.Width = close.Height = closeSize;
        close.MinWidth = close.MinHeight = closeSize;
        close.Margin = OperatingSystem.IsAndroid() ? new Thickness(0, -12, -10, -12) : new Thickness(0, -3, -4, -3);
        close.VerticalAlignment = VerticalAlignment.Center;
        close.Click += (_, _) =>
        {
            if (expandedInfoMessageId == msg.Id) ToggleMessageInfo(msg);
        };

        var headerRow = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12 };
        headerRow.Children.Add(new TextBlock
        {
            Text = "Message info", FontSize = 11.5, FontWeight = FontWeight.SemiBold,
            Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center
        });
        Grid.SetColumn(close, 1);
        headerRow.Children.Add(close);

        var layout = new StackPanel { Spacing = 6, Children = { headerRow, new Border { Height = 1, Background = DividerBrush }, lines } };

        return new Border
        {
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 8),
            Margin = new Thickness(0, 4, 0, 2),
            MinWidth = 220,
            MaxWidth = maxBubbleWidth,
            HorizontalAlignment = msg.IsOwn ? HorizontalAlignment.Right : HorizontalAlignment.Left,
            Child = layout
        };
    }

    private static string LocalMessageTime(long seconds)
    {
        // One short line that matches the 24-hour bubble time, e.g. "19 Dec 2026, 14:27".
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("d MMM yyyy, HH':'mm", CultureInfo.CurrentCulture); }
        catch (ArgumentOutOfRangeException) { return "Time unavailable"; }
    }

    // Short text and time share a line. Wrapped text retains the full bubble width.
    private sealed class MessageBodyLayout : Panel
    {
        private readonly Control body;
        private readonly Control meta;
        private readonly double lineHeight;
        private bool inline;
        private const double Gap = 9;

        public MessageBodyLayout(Control body, Control meta, double lineHeight)
        {
            this.body = body;
            this.meta = meta;
            this.lineHeight = lineHeight;
            Children.Add(body);
            Children.Add(meta);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            body.Measure(availableSize);
            meta.Measure(availableSize);
            var b = body.DesiredSize;
            var m = meta.DesiredSize;
            inline = b.Height <= lineHeight + 2 && b.Width + Gap + m.Width <= availableSize.Width;
            return inline
                ? new Size(b.Width + Gap + m.Width, Math.Max(b.Height, m.Height))
                : new Size(Math.Max(b.Width, m.Width), b.Height + 2 + m.Height);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            var b = body.DesiredSize;
            var m = meta.DesiredSize;
            double right = Math.Max(0, finalSize.Width - m.Width);
            body.Arrange(new Rect(0, 0, inline ? Math.Max(0, right - Gap) : finalSize.Width, b.Height));
            meta.Arrange(new Rect(right, inline ? Math.Max(0, b.Height - m.Height) : b.Height + 2,
                Math.Min(m.Width, finalSize.Width), m.Height));
            return finalSize;
        }
    }

    internal bool BeginMessageEdit(ConversationEntry chat, MessageEntry message, string body, MessageRevision revision)
    {
        bool allowed = chat.IsSelfConversation ||
            IsMessagingEnabled() && chat is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null };
        if (current?.Id != chat.Id || workspaceBusy || !allowed || message.IsWithdrawn) return false;
        body = MessageText.Normalize(body);
        if (editingMessage is not null) ResetEditState(restoreDraft: true);
        draftBeforeEdit = composerBox.Text ?? "";
        editingMessage = message;
        editingRevision = revision;
        editPreview.Text = TextExcerpt(body);
        editBar.IsVisible = true;
        updatingComposer = true;
        composerBox.Text = body;
        composerBox.CaretIndex = body.Length;
        composerBox.SelectionStart = composerBox.SelectionEnd = body.Length;
        updatingComposer = false;
        UpdateAttachmentBar();
        UpdateReplyBar();
        UpdateSendButtonState();
        composerBox.Focus();
        return true;
    }

    internal void CancelMessageEdit()
    {
        if (editingMessage is null) return;
        ResetEditState(restoreDraft: true);
        UpdateAttachmentBar();
        UpdateReplyBar();
        UpdateSendButtonState();
        composerBox.Focus();
    }

    internal void CompleteMessageEdit(string chatId, string eventId)
    {
        if (current?.Id != chatId || editingMessage?.Id != eventId) return;
        ResetEditState(restoreDraft: true);
        UpdateAttachmentBar();
        UpdateReplyBar();
        UpdateSendButtonState();
        composerBox.Focus();
    }

    private void ResetEditState(bool restoreDraft)
    {
        if (editingMessage is null) return;
        string restore = draftBeforeEdit ?? "";
        editingMessage = null;
        editingRevision = null;
        draftBeforeEdit = null;
        editBar.IsVisible = false;
        if (!restoreDraft) return;
        updatingComposer = true;
        composerBox.Text = restore;
        composerBox.CaretIndex = restore.Length;
        composerBox.SelectionStart = composerBox.SelectionEnd = restore.Length;
        updatingComposer = false;
    }

    internal void SelectReply(MessageEntry message)
    {
        if (current is null || workspaceBusy || message.IsWithdrawn || !IsCurrentMessage(message)) return;
        replies[current.Id] = message.Id;
        UpdateReplyBar();
        UpdateSendButtonState();
        if (!OperatingSystem.IsAndroid()) FocusEmojiInput(composerBox);
    }

    private static (int Start, int End) CaptureTextSelection(TextBox editor)
    {
        string text = editor.Text ?? "";
        int start = Math.Clamp(Math.Min(editor.SelectionStart, editor.SelectionEnd), 0, text.Length);
        int end = Math.Clamp(Math.Max(editor.SelectionStart, editor.SelectionEnd), start, text.Length);
        return (start, end);
    }

    private static void FocusEmojiInput(TextBox editor, (int Start, int End)? selection = null)
    {
        if (editor.IsFocused) return;
        string text = editor.Text ?? "";
        var (start, end) = selection ?? CaptureTextSelection(editor);
        start = Math.Clamp(start, 0, text.Length);
        end = Math.Clamp(end, start, text.Length);
        if (!editor.Focus()) return;
        editor.CaretIndex = end;
        editor.SelectionStart = start;
        editor.SelectionEnd = end;
    }

    private void UpdateReplyBar()
    {
        var target = current is not null && replies.TryGetValue(current.Id, out var id)
            ? current.Messages.FirstOrDefault(m => m.Id == id && !m.IsWithdrawn) : null;
        replyName.Text = target is null ? "" : target.IsOwn ? "You" : target.Author;
        replyText.Text = target?.Body ?? "";
        replyBar.IsVisible = editingMessage is null && target is not null;
        // Keep an invalidated selection until explicitly cancelled; never send an unquoted reply.
        if (target is null && current is not null && replies.ContainsKey(current.Id))
        {
            replyName.Text = "Message unavailable";
            replyText.Text = "Cancel reply to continue";
            replyBar.IsVisible = editingMessage is null;
        }
    }

    internal void CompleteReply(string chatId, string? replyId)
    {
        if (replyId is not null && replies.TryGetValue(chatId, out var selected) && selected == replyId)
            replies.Remove(chatId);
        if (current?.Id == chatId) { UpdateReplyBar(); UpdateSendButtonState(); }
    }

    internal bool CanSwipeBack => selectedMessages.Count == 0 && !workspaceBusy && !IsEditingMessage;

    private void AttachReplySwipe(Grid row, Border bubble, MessageEntry message)
    {
        const double LockSlop = 10;
        const double TriggerDistance = 48;
        const double MaxVisualShift = 68;

        IPointer? pointer = null;
        Point start = default;
        bool horizontal = false;
        bool scrollGuardAttached = false;
        double lockedScrollY = 0;
        double distance = 0;

        var shift = new TranslateTransform();
        bubble.RenderTransform = shift;

        var replyScale = new ScaleTransform(0.65, 0.65);
        var replyGlyph = new Border
        {
            Width = 30, Height = 30, CornerRadius = new CornerRadius(15),
            Background = Palette.Raised, BorderBrush = Palette.Divider, BorderThickness = new Thickness(1),
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0),
            Opacity = 0,
            IsHitTestVisible = false,
            RenderTransform = replyScale,
            RenderTransformOrigin = RelativePoint.Center,
            Child = Icons.Stroke(Icons.Reply, 16, PrimaryBrush, 1.8)
        };
        row.Children.Insert(0, replyGlyph);

        void BlockScrollGesture(object? sender, ScrollGestureEventArgs e)
        {
            if (horizontal) e.Handled = true;
        }

        void AttachScrollGuard()
        {
            if (scrollGuardAttached) return;
            scrollGuardAttached = true;
            lockedScrollY = historyScroll.Offset.Y;
            historyScroll.AddHandler(InputElement.ScrollGestureEvent, BlockScrollGesture,
                Avalonia.Interactivity.RoutingStrategies.Tunnel, handledEventsToo: true);
        }

        void DetachScrollGuard()
        {
            if (!scrollGuardAttached) return;
            scrollGuardAttached = false;
            historyScroll.RemoveHandler(InputElement.ScrollGestureEvent, BlockScrollGesture);
        }

        void UpdateReplyIndicator(double x)
        {
            double progress = Math.Clamp(x / TriggerDistance, 0, 1);
            replyGlyph.Opacity = progress;
            double scale = progress >= 1 ? 1.0 : 0.65 + (0.35 * progress);
            replyScale.ScaleX = scale;
            replyScale.ScaleY = scale;
        }

        void Snap()
        {
            DetachScrollGuard();
            pointer = null;
            horizontal = false;
            distance = 0;
            shift.Transitions = null;
            shift.X = 0;
            UpdateReplyIndicator(0);
        }

        // A released swipe that did not ask for a reply glides back instead of jumping.
        void Settle()
        {
            DetachScrollGuard();
            bool moved = shift.X < -0.5;
            pointer = null;
            horizontal = false;
            distance = 0;
            UpdateReplyIndicator(0);
            if (!moved || reducedMotion)
            {
                shift.Transitions = null;
                shift.X = 0;
                return;
            }
            shift.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = TranslateTransform.XProperty,
                    Duration = MotionPrefs.Panel(reducedMotion),
                    Easing = new Avalonia.Animation.Easings.CubicEaseOut()
                }
            };
            shift.X = 0;
        }

        row.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
        {
            if (pointer is not null || e.Pointer.Type != PointerType.Touch || workspaceBusy || selectedMessages.Count != 0) return;
            if (message.Id == voicePlaybackEventId && voiceCards.TryGetValue(message.Id, out var voice) &&
                new Rect(voice.Owner.Bounds.Size).Contains(e.GetPosition(voice.Owner))) return;
            pointer = e.Pointer;
            // Anchor in ChatPane viewport coordinates so tiny scroll nudges do not warp delta.
            start = e.GetPosition(this);
            lockedScrollY = historyScroll.Offset.Y;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        row.AddHandler(InputElement.PointerMovedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var delta = e.GetPosition(this) - start;
            if (!horizontal)
            {
                if (delta.X > LockSlop) { Snap(); return; }
                if (Math.Abs(delta.Y) >= LockSlop && Math.Abs(delta.Y) > Math.Abs(delta.X) * 1.15) { Snap(); return; }
                if (-delta.X < LockSlop || -delta.X < Math.Abs(delta.Y) * 1.05) return;
                horizontal = true;
                e.Pointer.Capture(row);
                AttachScrollGuard();
                if (Math.Abs(historyScroll.Offset.Y - lockedScrollY) > 0.5)
                    historyScroll.Offset = new Vector(historyScroll.Offset.X, lockedScrollY);
                if (bubble is MessageBubble mb && mb.PressOverlay is { } overlay)
                    overlay.IsVisible = false;
            }
            distance = Math.Max(0, -delta.X);
            double visualShift = distance <= TriggerDistance
                ? distance
                : Math.Min(MaxVisualShift, TriggerDistance + (distance - TriggerDistance) * 0.25);
            shift.Transitions = null;
            shift.X = -visualShift;
            UpdateReplyIndicator(visualShift);
            e.Handled = true;
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        row.AddHandler(InputElement.PointerReleasedEvent, (_, e) =>
        {
            if (pointer != e.Pointer) return;
            var releasedDelta = e.GetPosition(this) - start;
            double released = Math.Max(0, -releasedDelta.X);
            bool activate = horizontal && released >= TriggerDistance;
            bool captured = horizontal;
            if (captured)
            {
                e.Pointer.Capture(null);
                e.Handled = true;
            }
            Settle();
            if (activate) SelectReply(message);
        }, Avalonia.Interactivity.RoutingStrategies.Tunnel, true);
        row.PointerCaptureLost += (_, e) => { if (pointer == e.Pointer) Settle(); };
        row.DetachedFromVisualTree += (_, _) => Snap();
    }

    private bool IsCurrentMessage(MessageEntry message) =>
        messageIndices.TryGetValue(message.Id, out int index) && index < timelineRows.Count &&
        timelineRows[index].Message == message;

    internal void RevealMessage(string eventId)
    {
        if (!messageIndices.TryGetValue(eventId, out int index)) return;
        historyRevision++;
        restorePending = false;
        resizeAnchor = null;
        timelineHost.ScrollIntoView(index);
    }

    private bool savedSyncEnabled;
    private int savedActiveDevices;

    internal void SetSavedSyncState(bool syncEnabled, int activeDevices)
    {
        savedSyncEnabled = syncEnabled;
        savedActiveDevices = activeDevices;
        if (current is { IsSelfConversation: true } entry)
            SetSavedSubtitle(entry);
    }

    private void SetSavedSubtitle(ConversationEntry entry)
    {
        string text = SavedSubtitleText(entry);
        if (!string.Equals(subtitleText.Text, text, StringComparison.Ordinal)) subtitleText.Text = text;
        if (!subtitleText.IsVisible) subtitleText.IsVisible = true;
    }

    private string SavedSubtitleText(ConversationEntry entry)
    {
        if (!savedSyncEnabled || savedActiveDevices <= 1) return "On this device";
        if (entry.Messages.Any(m => m.IsOwn && m.Delivery is MessageDeliveryState.Queued or MessageDeliveryState.Sending))
            return "Syncing saved messages";
        if (entry.Messages.Any(m => m.IsOwn && m.Delivery == MessageDeliveryState.WaitingProof))
            return "Checking your devices";
        if (entry.Messages.Any(m => m.IsOwn && m.Delivery is MessageDeliveryState.Failed or MessageDeliveryState.Uncertain))
            return "Saved on this device";
        return "Device sync on";
    }

    internal void SetLocalWorkspace() => localWorkspace = true;

    private void CloseMenus(bool closeComposer = true)
    {
        if (closeComposer)
        {
            ClosePicker();
        }
        headerMenu?.Hide();
        headerMenu = null;
        reactionPicker?.Hide();
        reactionDetails?.Hide();
        foreach (var bubble in RealizedBubbles()) bubble.ContextMenu?.Close();
    }

    private static Control DeliveryGlyph(MessageDeliveryState state, bool isSavedChat = false)
    {
        Control glyph = state switch
        {
            MessageDeliveryState.Delivered => Icons.Stroke(Icons.CheckDouble, 13, PrimaryBrush, 1.7),
            MessageDeliveryState.Synced => Icons.Stroke(Icons.CheckDouble, 13, SecondaryBrush, 1.7),
            MessageDeliveryState.Saved => Icons.Stroke(Icons.Check, 13, SecondaryBrush, 1.7),
            MessageDeliveryState.Sent => Icons.Stroke(Icons.Check, 13, SecondaryBrush, 1.7),
            MessageDeliveryState.Queued or MessageDeliveryState.WaitingProof or MessageDeliveryState.Sending =>
                Icons.Stroke(Icons.Clock, 12, SecondaryBrush, 1.7),
            MessageDeliveryState.Failed or MessageDeliveryState.Uncertain or MessageDeliveryState.Expired or MessageDeliveryState.Cancelled =>
                Icons.Stroke(Icons.Alert, 16, Palette.ErrorText, 1.8),
            _ => new Border()
        };
        if (glyph is Viewbox)
        {
            // Stroke icons are raw visuals and get no UI Automation peer on their own.
            // Wrap the glyph in a peer-backed Label so screen readers announce the state.
            string label = DeliveryLabel(true, state, isSavedChat);
            AutomationProperties.SetName(glyph, label);
            var host = new Label
            {
                Content = glyph,
                Padding = new Thickness(0),
                Margin = new Thickness(0),
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Focusable = false,
                IsHitTestVisible = false,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(host, label);
            AutomationProperties.SetAccessibilityView(host, AccessibilityView.Content);
            return host;
        }
        return glyph;
    }

    internal static string DeliveryLabel(MessageEntry msg, bool isSavedChat = false) => DeliveryLabel(msg.IsOwn, msg.Delivery, isSavedChat);

    internal static string DeliveryLabel(bool isOwn, MessageDeliveryState delivery, bool isSavedChat = false) => !isOwn ? "Received" : delivery switch
    {
        // Short status words. The glyph and the inline info card both use these labels.
        MessageDeliveryState.Delivered => "Delivered",
        MessageDeliveryState.Sent => "Sent",
        MessageDeliveryState.Synced => isSavedChat ? "Saved · No sync pending" : "Sent from your other device",
        MessageDeliveryState.Saved => isSavedChat ? "Saved on this device" : "Saved",
        MessageDeliveryState.Queued => isSavedChat ? "Syncing" : "Waiting for network",
        MessageDeliveryState.WaitingProof => "Checking devices",
        MessageDeliveryState.Sending => isSavedChat ? "Syncing" : "Sending",
        MessageDeliveryState.Uncertain => "Delivery unknown",
        MessageDeliveryState.Cancelled => "Cancelled",
        MessageDeliveryState.Expired => "Expired before delivery",
        MessageDeliveryState.Failed => "Couldn't send",
        _ => "Draft"
    };

    private void StepMatch(int delta)
    {
        if (HasHistorySearch) { StepHistoryMatch(delta); return; }
        if (searchMatchTargets.Count == 0) return;
        activeMatchIndex = (activeMatchIndex + delta + searchMatchTargets.Count) % searchMatchTargets.Count;
        HighlightActiveMatch();
        UpdateSearchCount();
    }

    private void ApplyMatch(Border bubble, MessageEntry msg)
    {
        bool match = IsMatch(msg);
        bool active = match && msg.Id == ActiveMatchId();
        bool selected = selectedMessages.Contains(msg.Id) || ReferenceEquals(bubble, touchActionTarget);
        bool transparentChrome = bubble.Classes.Contains("emoji-only") || bubble.Classes.Contains("inline-media");
        bool highlighted = selected || active || bubble.IsFocused &&
            (selectedMessages.Count > 0 || ReferenceEquals(bubble, keyboardFocusedBubble));
        bubble.Background = selected
            ? transparentChrome ? Palette.MediaSelection : SelectedMessageBrush
            : transparentChrome ? Brushes.Transparent : msg.IsOwn ? OutgoingBrush : IncomingBrush;
        bubble.BorderBrush = highlighted ? PrimaryBrush : match ? MatchBorder :
            transparentChrome ? Brushes.Transparent : msg.IsOwn ? OutgoingBorder : IncomingBorder;
        // A search result must not alter row measurement or the current scroll anchor.
        bubble.BorderThickness = new Thickness(1);
    }

    private void HighlightActiveMatch(bool bringIntoView = true)
    {
        foreach (var bubble in RealizedBubbles())
            if (bubble.Tag is MessageEntry msg) ApplyMatch(bubble, msg);
        if (bringIntoView && HasHistorySearch)
        {
            if (ActiveHistoryMatch is { } match)
            {
                if (messageIndices.ContainsKey(match.EventId)) RevealMessage(match.EventId);
                else if (current is { } chat) SearchTargetRequested?.Invoke(chat.Id, match);
            }
            return;
        }
        if (bringIntoView && activeMatchIndex >= 0 && activeMatchIndex < searchMatchTargets.Count)
        {
            historyRevision++;
            restorePending = false;
            resizeAnchor = null;
            timelineHost.ScrollIntoView(searchMatchTargets[activeMatchIndex]);
        }
    }

    private void UpdateSearchCount()
    {
        if (HasHistorySearch) { UpdateHistorySearchCount(); return; }
        if (searchTerm.Length == 0) searchCountText.Text = "";
        else if (searchMatchTargets.Count == 0) searchCountText.Text = "No matches";
        else searchCountText.Text = $"{activeMatchIndex + 1} of {searchMatchTargets.Count}";
    }

    private void UpdateByteCounter(string text, int bytes)
    {
        composerLimit.IsVisible = composerFrame.IsVisible && composerBox.IsVisible && bytes >= MaxUtf8Bytes - 1024;
        if (!composerLimit.IsVisible) return;
        byteCounterText.IsVisible = true;
        // The limit is in UTF-8 bytes, so say bytes plainly instead of mixing chars and bytes.
        int remaining = MaxUtf8Bytes - bytes;
        byteCounterText.Text = remaining >= 0 ? $"{remaining:N0} bytes left" : $"{-remaining:N0} bytes over limit";
        AutomationProperties.SetName(byteCounterText, byteCounterText.Text);
        byteCounterText.Foreground = remaining >= 0 ? SecondaryBrush : ComposerLimitBrush;
    }

    private void UpdateSendButtonState()
    {
        // Measure the text that would actually be sent.
        string text = MessageText.Normalize(composerBox.Text);
        int byteCount = Encoding.UTF8.GetByteCount(text);
        UpdateByteCounter(text, byteCount);
        bool editing = editingMessage is not null;
        bool textPending = !editing && current is not null && pendingTextSends.Contains((current.Id, text));
        bool hasStagedFiles = !editing && current is { StagedFiles.Count: > 0 };
        bool reviewChangedText = !editing && SpecialAttachment?.IsTextDraft == true &&
            !string.Equals(reviewedText, text, StringComparison.Ordinal);
        // An edit needs the service at once. A new message can wait in the queue.
        bool messaging = current?.IsSelfConversation == true ||
            (IsMessagingEnabled() || canQueueMessages && !editing) && current is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null };
        bool canSend = editing
            ? messaging && current is not null && current.PeerAccountId is not null &&
                !string.IsNullOrWhiteSpace(text) && byteCount <= MaxUtf8Bytes
            : hasStagedFiles
                ? CanUseAttachmentsForDisplay && persistentDrafts != false && !replies.ContainsKey(current!.Id) &&
                    (!reviewChangedText || byteCount is > MaxUtf8Bytes and <= AttachmentDraft.MaxFileBytes)
                : messaging && current is not null && current.PeerAccountId is not null &&
                           persistentDrafts != false &&
                           (!replies.TryGetValue(current.Id, out var replyId) || current.Messages.Any(m => m.Id == replyId && !m.IsWithdrawn)) &&
                           !string.IsNullOrWhiteSpace(text) &&
                           byteCount <= MaxUtf8Bytes;

        string label = editing ? "Save edit" : current?.StagedFiles.Count switch
        {
            int count when count > 1 => $"Send {count} attachments",
            1 when reviewChangedText => "Review changed text",
            1 when SpecialAttachment?.IsTextDraft == true => "Send as text file",
            1 when SpecialAttachment?.Info.Kind == AttachmentKind.Voice => "Send voice note",
            1 => "Send attachment",
            _ => "Send message"
        };
        canSend &= !textPending;
        if (textPending) label = "Saving message";
        string tip = OperatingSystem.IsAndroid() ? label : enterSends ? $"{label} (Enter)" : $"{label} (Ctrl+Enter)";
        if (displayedSendTip != tip)
        {
            displayedSendTip = tip;
            AutomationProperties.SetName(sendButton, label);
            ToolTip.SetTip(sendButton, tip);
        }
        UpdateMobileReviewSend(canSend, label);
        int countLabel = !editing && current?.StagedFiles.Count is int quantity && quantity > 1 ? quantity : 0;
        bool reviewAction = !editing && reviewChangedText;
        if (sendButton.IsEnabled != canSend || displayedSendCount != countLabel || displayedReviewAction != reviewAction ||
            displayedEditing != editing || displayedTextPending != textPending)
        {
            sendButton.IsEnabled = canSend;
            displayedSendCount = countLabel;
            displayedReviewAction = reviewAction;
            displayedEditing = editing;
            displayedTextPending = textPending;
            var ink = canSend ? Palette.Canvas : MutedBrush;
            var icon = Icons.Stroke(textPending ? Icons.Clock : editing ? Icons.Check : reviewAction ? Icons.Eye : Icons.Send,
                OperatingSystem.IsAndroid() ? 22 : 16, ink);
            sendButton.Content = countLabel == 0 ? icon : new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 3,
                Children = { icon, new TextBlock { Text = countLabel.ToString(), Foreground = ink, FontSize = 11,
                    VerticalAlignment = VerticalAlignment.Center } }
            };
            sendButton.Width = OperatingSystem.IsAndroid() ? countLabel == 0 ? 48 : 58 : countLabel == 0 ? 38 : 48;
        }
    }

    internal void SetTextSendPending(string chatId, string text, bool pending)
    {
        var key = (chatId, MessageText.Normalize(text));
        if (pending) pendingTextSends.Add(key);
        else pendingTextSends.Remove(key);
        if (current?.Id == chatId) UpdateSendButtonState();
    }

    // Isolated synthetic previews only; production hosts never set this. Real send paths recheck AccountAvailability.
    internal void SetPreviewMessagingAccess(bool enabled)
    {
        previewMessagingAccess = enabled;
        UpdateCallButton();
        UpdateComposerHint();
        UpdateSendButtonState();
    }

    internal void SetCallAccess(bool allowed, bool video = false)
    {
        if (callAccess == allowed && videoCallAccess == video) return;
        callAccess = allowed;
        videoCallAccess = video;
        UpdateCallButton();
    }

    internal void SetCleanMediaMetadataPolicy(bool enabled)
    {
        if (cleanMediaMetadata == enabled) return;
        cleanMediaMetadata = enabled;
        RefreshFileTray(thumbnailChanged: true);
        if (mobileAttachmentReview.IsVisible) RefreshMobileAttachmentReview(force: true);
        if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
    }

    private void UpdateCallButton()
    {
        bool visible = callAccess && IsMessagingEnabled() &&
            current is { IsSelfConversation: false, PeerAccountId: not null, CanCall: true };
        if (callButton.IsVisible != visible) callButton.IsVisible = visible;
        if (callButton.IsEnabled != visible) callButton.IsEnabled = visible;
        bool videoVisible = visible && videoCallAccess;
        if (callVideoButton.IsVisible != videoVisible) callVideoButton.IsVisible = videoVisible;
        if (callVideoButton.IsEnabled != videoVisible) callVideoButton.IsEnabled = videoVisible;
    }

    internal void SetMessagingAccess(bool allowed, bool busy, bool attachmentsAllowed = false, bool sessionExpired = false,
        bool canQueue = false)
    {
        if (messagingAccess == allowed && workspaceBusy == busy && attachmentAccess == attachmentsAllowed &&
            messagingSessionExpired == sessionExpired && canQueueMessages == canQueue) return;
        messagingSessionExpired = sessionExpired;
        bool attachmentViewChanged = attachmentAccess != attachmentsAllowed;
        bool accessChanged = messagingAccess != allowed || attachmentViewChanged || canQueueMessages != canQueue;
        canQueueMessages = canQueue;
        bool busyChanged = workspaceBusy != busy;
        messagingAccess = allowed;
        workspaceBusy = busy;
        if (deleteSelection is not null) deleteSelection.IsEnabled = !busy && selectedMessages.Count > 0;
        attachmentAccess = attachmentsAllowed;
        if (!busy) attachmentProgress = null;
        if (!busy) transferFileName = null;
        if (accessChanged && attachmentViewChanged && current is not null)
        {
            var position = CaptureHistoryPosition();
            RebuildTimeline(preserveMatch: true, replaceAll: true);
            RestoreHistoryPosition(position);
        }
        // Busy changes only affect upload progress and the staged review, not the
        // call icon or the composer controls. Refreshing those on every send is what
        // made them blink while the operation ran.
        if (accessChanged || busyChanged)
        {
            UpdateAttachmentBar();
            if (mediaLibraryLayer.IsVisible) UpdateMediaLibraryFooter();
            UpdateMobileReviewBusy();
        }
        // Busy means a background operation is running, not that the composer lost focus.
        // Changing IsReadOnly or closing the picker dismisses the Android IME on every send.
        if (accessChanged) UpdateCallButton();
        if (busy) reactionPicker?.Hide();
        if (accessChanged && current is not null) UpdateStatusBanner(current);
        UpdateComposerHint();
        if (accessChanged) UpdateSendButtonState();
    }

    private void ToggleMobilePicker()
    {
        if (mobilePickerHost.IsVisible)
        {
            SwitchPickerToKeyboard();
            return;
        }
        if (emojiTarget is not null) { ClosePicker(); return; }
        if (current is null || workspaceBusy) return;
        emojiTarget = current.Id;
        emojiSelection = CaptureTextSelection(composerBox);
        pickerInputPane = TopLevel.GetTopLevel(this)?.InputPane;
        double keyboardHeight = pickerInputPane?.State == InputPaneState.Open ? pickerInputPane.OccludedRect.Height : 0;
        mobilePickerHeight = keyboardHeight;
        mobileFullHeight = Bounds.Height + keyboardHeight;
        if (pickerInputPane is not null) pickerInputPane.StateChanged += OnPickerImeStateChanged;
        OpenMobilePicker();
        emojiButton.Focus();
    }

    private void OnPickerImeStateChanged(object? sender, InputPaneStateEventArgs e)
    {
        if (!mobilePickerHost.IsVisible) return;
        if (e.NewState == InputPaneState.Closed && mediaPicker?.IsSearching == true)
            mediaPicker.EndTouchSearch();
        else if (e.NewState == InputPaneState.Closed && mobileReactionPicker?.IsSearching == true)
            mobileReactionPicker.EndTouchSearch();
        UpdateMobilePickerViewport();
    }

    private void SwitchPickerToKeyboard()
    {
        if (!mobilePickerHost.IsVisible || keyboardHandoff is not null) return;
        if (pickerInputPane is null || pickerInputPane.State == InputPaneState.Open)
        {
            ClosePicker();
            composerBox.Focus();
            return;
        }
        keyboardHandoff = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(420) };
        keyboardHandoff.Tick += (_, _) => ClosePicker();
        keyboardHandoff.Start();
        mobilePickerHost.IsHitTestVisible = false;
        composerBox.Focus();
    }

    private void PrewarmPicker()
    {
        if (mediaPicker is not null || !this.IsAttachedToVisualTree() || Content is not Grid host) return;
        var padding = mobilePickerHost.Padding;
        double width = Math.Clamp((Bounds.Width > 0 ? Bounds.Width : 420) - padding.Left - padding.Right, 320, 560);
        var picker = CreateMediaPicker(width);
        picker.SetStickersAvailable(CanPickSticker());
        picker.SetViewport(width, 520);
        var warm = new Border
        {
            Width = width, Height = 520, Opacity = 0.01, IsHitTestVisible = false, ClipToBounds = true,
            HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(-2000, 0), Child = picker
        };
        host.Children.Insert(0, warm);
        pickerPrewarmHost = warm;
        mediaPicker = picker;
    }

    private void OpenMobilePicker()
    {
        if (emojiTarget is null || current?.Id != emojiTarget || !this.IsAttachedToVisualTree()) return;
        var padding = mobilePickerHost.Padding;
        if (mediaPicker is null)
        {
            mediaPicker = CreateMediaPicker(Bounds.Width - padding.Left - padding.Right);
        }
        else if (pickerPrewarmHost is not null)
        {
            pickerPrewarmHost.Child = null;
            if (Content is Grid prewarmGrid) prewarmGrid.Children.Remove(pickerPrewarmHost);
            pickerPrewarmHost = null;
        }
        mediaPicker.SetStickersAvailable(CanPickSticker());
        mobilePickerHost.Child = mediaPicker;
        mobilePickerHost.IsVisible = true;
        UpdateMobilePickerViewport();
        SetMobilePickerButton(true);
    }

    private void OpenMobileReactionPicker(MessageEntry message)
    {
        if (current is null || workspaceBusy || !CanReact(message)) return;
        mobileReactionTarget = message;
        emojiTarget = current.Id;
        pickerInputPane = TopLevel.GetTopLevel(this)?.InputPane;
        double keyboardHeight = pickerInputPane?.State == InputPaneState.Open ? pickerInputPane.OccludedRect.Height : 0;
        mobilePickerHeight = keyboardHeight;
        mobileFullHeight = Bounds.Height + keyboardHeight;
        if (pickerInputPane is not null) pickerInputPane.StateChanged += OnPickerImeStateChanged;
        var padding = mobilePickerHost.Padding;
        if (mobileReactionPicker is null)
        {
            mobileReactionPicker = new MediaPicker(ChooseMobileReaction, Bounds.Width - padding.Left - padding.Right, docked: true);
            mobileReactionPicker.SearchModeChanged += UpdateMobilePickerViewport;
        }
        keyboardHandoff?.Stop();
        keyboardHandoff = null;
        mobilePickerHost.Child = mobileReactionPicker;
        mobilePickerHost.IsVisible = true;
        UpdateMobilePickerViewport();
        SetMobilePickerButton(true);
    }

    private void ChooseMobileReaction(string glyph)
    {
        var message = mobileReactionTarget;
        ClosePicker();
        if (message is not null && CanReact(message) && current is { } chat)
            ReactionRequested?.Invoke(chat, message.Id, glyph == message.OwnReaction ? "" : glyph);
    }
    private void UpdateMobilePickerViewport()
    {
        var padding = mobilePickerHost.Padding;
        if (mediaPicker?.IsSearching == true || mobileReactionPicker?.IsSearching == true)
        {
            mobilePickerHost.MaxHeight = double.PositiveInfinity;
            return;
        }
        if (pickerInputPane?.State != InputPaneState.Open && keyboardHandoff is null)
            mobileFullHeight = Math.Max(mobileFullHeight, Bounds.Height);
        double preferred = Math.Min(mobilePickerHeight > 0 ? mobilePickerHeight : 296, mobileFullHeight * 0.55);
        double available = Math.Max(0, preferred - Math.Max(0, mobileFullHeight - Bounds.Height));
        if (available <= 1 && keyboardHandoff is not null && pickerInputPane?.State == InputPaneState.Open)
        {
            ClosePicker();
            return;
        }
        mobilePickerHost.MaxHeight = available + padding.Bottom;
        (mobilePickerHost.Child as MediaPicker)?.SetViewport(Bounds.Width - padding.Left - padding.Right, preferred);
    }

    private bool CanPickSticker() =>
        CanUseAttachments() && AccountAvailability.CanUseStickers && current is { StagedFiles.Count: 0 };

    private MediaPicker CreateMediaPicker(double width)
    {
        var picker = new MediaPicker(InsertEmoji, width, docked: OperatingSystem.IsAndroid(), offerStickers: true);
        UiTextScale.Apply(picker, textScale);
        if (OperatingSystem.IsAndroid()) picker.SearchModeChanged += UpdateMobilePickerViewport;
        picker.StickerLoader = ct => StickerEntryLoader?.Invoke(ct) ?? Task.FromResult<IReadOnlyList<StickerEntry>>([]);
        picker.StickerActionRequested += (action, id) => _ = HandleStickerPickerActionAsync(picker, action, id);
        return picker;
    }

    internal Task ReloadStickersAsync() =>
        mediaPicker is not null ? mediaPicker.ReloadStickersAsync() : Task.CompletedTask;

    private async Task HandleStickerPickerActionAsync(MediaPicker picker, StickerAction action, Guid id)
    {
        if (current is not { } chat || workspaceBusy || StickerActionHandler is not { } handler) return;
        if (action == StickerAction.Select && !CanPickSticker()) return;
        if (action == StickerAction.Select)
        {
            ClosePicker();
            JumpToLatest();
            await handler(chat.Id, action, id);
            return;
        }
        if (action == StickerAction.Create)
        {
            ClosePicker();
            await handler(chat.Id, action, id);
            if (mediaPicker is not null) await mediaPicker.ReloadStickersAsync();
            return;
        }
        await handler(chat.Id, action, id);
        if (picker.IsAttachedToVisualTree()) await picker.ReloadStickersAsync();
    }

    private void ClosePicker()
    {
        emojiTarget = null;
        emojiSelection = null;
        keyboardHandoff?.Stop();
        keyboardHandoff = null;
        if (pickerInputPane is { } input) input.StateChanged -= OnPickerImeStateChanged;
        pickerInputPane = null;
        emojiButton.Flyout?.Hide();
        bool wasOpen = mobilePickerHost.IsVisible;
        mobilePickerHost.IsVisible = false;
        if (wasOpen) SetMobilePickerButton(false);
        mobilePickerHost.IsHitTestVisible = true;
        mediaPicker?.EndTouchSearch(restoreFocus: false);
        mobileReactionPicker?.EndTouchSearch(restoreFocus: false);
        mobileReactionTarget = null;
        mobilePickerHost.Child = null;
    }

    private void SetMobilePickerButton(bool open)
    {
        emojiButton.Content = Icons.Stroke(open ? Icons.Keyboard : Icons.Smile, 19, SecondaryBrush);
        string name = open ? "Show keyboard" : "Insert emoji";
        AutomationProperties.SetName(emojiButton, name);
        ToolTip.SetTip(emojiButton, name);
        UpdatePickerSwitch();
    }

    private bool HasPickerSwitch => mobilePickerHost.IsVisible && mediaPicker is not null &&
        mobilePickerHost.Child == mediaPicker && CanUseAttachmentsForDisplay &&
        AccountAvailability.CanUseStickers && current is { StagedFiles.Count: 0 };

    private void UpdatePickerSwitch()
    {
        var (icon, name) = !HasPickerSwitch ? (Icons.Paperclip, "Attach file") :
            mediaPicker!.ShowingStickers ? (Icons.Smile, "Show emoji") : (Icons.Sticker, "Show stickers");
        if (AutomationProperties.GetName(attachButton) == name) return;
        attachButton.Content = Icons.Stroke(icon, 22, SecondaryBrush);
        AutomationProperties.SetName(attachButton, name);
        ToolTip.SetTip(attachButton, name);
    }

    private void InsertEmoji(string glyph)
    {
        if (emojiTarget is null || current?.Id != emojiTarget || workspaceBusy || composerBox.IsReadOnly) return;
        string text = composerBox.Text ?? "";
        // A caret move while the composer is focused is deliberate and wins.
        // When focus sits in the picker, the selection captured before the
        // flyout opened is the range to insert at, restored before inserting
        // so SelectedText replaces exactly that range.
        var (first, last) = composerBox.IsFocused
            ? CaptureTextSelection(composerBox)
            : emojiSelection ?? CaptureTextSelection(composerBox);
        first = Math.Clamp(first, 0, text.Length);
        last = Math.Clamp(last, first, text.Length);
        string next = text[..first] + glyph + text[last..];
        if (Encoding.UTF8.GetByteCount(next) > MaxUtf8Bytes)
        {
            mediaPicker?.ShowNotice("Message limit reached.");
            return;
        }
        if (!composerBox.IsFocused)
        {
            composerBox.SelectionStart = first;
            composerBox.SelectionEnd = last;
        }
        composerBox.SelectedText = glyph;
        mediaPicker?.RecordRecent(glyph);
        composerBox.CaretIndex = first + glyph.Length;
        composerBox.SelectionStart = composerBox.SelectionEnd = composerBox.CaretIndex;
        emojiSelection = (composerBox.CaretIndex, composerBox.CaretIndex);
        mediaPicker?.ShowNotice(null);
        if (!OperatingSystem.IsAndroid()) FocusEmojiInput(composerBox, emojiSelection);
    }

    private void RequestSend()
    {
        if (!sendButton.IsEnabled || current is null) return;
        // A text is stored at once and needs no free operation slot. Edits and files do.
        if (workspaceBusy && (editingMessage is not null || current.StagedFiles.Count > 0)) return;
        string text = MessageText.Normalize(composerBox.Text);
        if (editingMessage is { } editing && editingRevision is { } editRevision)
        {
            if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxUtf8Bytes) return;
            ClosePicker();
            EditSubmitRequested?.Invoke(current, editing, text, editRevision);
            return;
        }
        if (current.StagedFiles.Count > 0)
        {
            if (!CanUseAttachments() || replies.ContainsKey(current.Id)) return;
            var files = WithPendingCaptions(current.StagedFiles);
            if (files.Any(file => CaptionTooLong(file.Info.Caption)))
            {
                AttachmentError?.Invoke("That caption is too long.");
                return;
            }
            bool textFile = SpecialAttachment?.IsTextDraft == true;
            if (textFile && !string.Equals(reviewedText, text, StringComparison.Ordinal))
            {
                if (Encoding.UTF8.GetByteCount(text) is > MaxUtf8Bytes and <= AttachmentDraft.MaxFileBytes)
                    RequestTextReview(current, text);
                return;
            }
            if (textFile && string.IsNullOrEmpty(text)) return;
            ClosePicker();
            JumpToLatest();
            AttachmentSendRequested?.Invoke(current, files, textFile ? text : null,
                !textFile && !string.IsNullOrWhiteSpace(text));
            return;
        }
        if (string.IsNullOrWhiteSpace(text) || Encoding.UTF8.GetByteCount(text) > MaxUtf8Bytes) return;
        string? replyId = replies.GetValueOrDefault(current.Id);
        if (replyId is not null && !current.Messages.Any(m => m.Id == replyId && !m.IsWithdrawn))
        {
            UpdateReplyBar();
            return;
        }
        // A text send leaves the picker open with the caret in the input, so the next
        // message can start with an emoji the way it does in Telegram. Edits and files
        // change the composer surface and still close it.
        if (OperatingSystem.IsAndroid()) ClosePicker();
        // Scroll first, so the refresh that stores the message sees a reader at the end and follows it.
        JumpToLatest();
        SendRequested?.Invoke(current, text, replyId);
        if (!OperatingSystem.IsAndroid()) FocusEmojiInput(composerBox);
    }

    private bool? persistentDrafts;

    internal void SetDraftPersistence(bool available)
    {
        persistentDrafts = available;
        UpdateComposerHint();
        UpdateSendButtonState();
    }

    internal void ClearPrivateText()
    {
        CloseMediaLibrary(restoreFocus: false);
        CloseMobileAttachmentReview();
        headerAvatar.Child = avatarText;
        savedHeaderLayout = null;
        headerIdentityButton.IsHitTestVisible = true;
        headerIdentityButton.Focusable = true;
        headerGroupIcon.IsVisible = false;
        moreButton.IsVisible = true;
        editingMessage = null;
        editingRevision = null;
        draftBeforeEdit = null;
        editBar.IsVisible = false;
        expandedInfoMessageId = null;
        expandedMessageLengths.Clear();
        pendingUploadCard.IsVisible = false;
        pendingUploadThumb.Child = Icons.Stroke(AttachmentPresentation.Icon(AttachmentKind.File), 23, SecondaryBrush);
        ClearVoiceMetadata();
        SetVoiceComposer(null);
        ClearMessageSelection();
        CloseMenus();
        ResetHistoryPaging();
        current = null;
        reviewedId = null;
        reviewedText = null;
        pendingTextReview = null;
        pendingTextSends.Clear();
        attachmentProgress = null;
        transferFileName = null;
        UpdateAttachmentBar();
        sendButton.IsVisible = true;
        replies.Clear();
        UpdateReplyBar();
        emojiButton.IsEnabled = false;
        mediaPicker?.Reset();
        if (emojiButton.Flyout is Flyout picker) picker.Content = null;
        if (pickerPrewarmHost is not null)
        {
            pickerPrewarmHost.Child = null;
            if (Content is Grid prewarmGrid) prewarmGrid.Children.Remove(pickerPrewarmHost);
            pickerPrewarmHost = null;
        }
        mediaPicker = null;
        resizeAnchor = null;
        avatarText.Text = titleText.Text = subtitleText.Text = statusBannerText.Text = searchCountText.Text = "";
        moreButton.ContextMenu?.Close();
        composerBox.IsUndoEnabled = false;
        chatSearchBox.IsUndoEnabled = false;
        updatingComposer = true;
        composerBox.Text = "";
        updatingComposer = false;
        chatSearchBox.Text = "";
        searchTerm = "";
        historyRevision++;
        restorePending = false;
        lastMeasureSize = default;
        resizeAnchor = null;
        timelineRows.Clear();
        messageIndices.Clear();
        searchMatchTargets.Clear();
        emptyHistoryState.IsVisible = false;
    }

    internal void SetVoiceComposer(Control? controls)
    {
        SetVoiceRecordingOverlay(controls as VoiceNoteRecordingView);
        voiceComposer.Child = controls;
        voiceComposer.IsVisible = controls is not null;
        UpdateComposerSurface();
        string text = composerBox.Text ?? "";
        UpdateByteCounter(text, Encoding.UTF8.GetByteCount(text));
    }

    internal bool HasVoiceComposer => voiceComposer.IsVisible;

    private void UpdateComposerHint()
    {
        if (persistentDrafts == false)
        {
            composerHintText.IsVisible = true;
            composerHintText.Text = "Couldn't save the draft. Keep this window open.";
        }
        else if (messagingSessionExpired && current is { Trust: FriendTrustState.Verified or FriendTrustState.Pinned, PeerAccountId: not null })
        {
            composerHintText.IsVisible = true;
            composerHintText.Text = "Sign in to send";
        }
        else
        {
            composerHintText.IsVisible = false;
            composerHintText.Text = "";
        }
    }

    // Typing follows the same line-ending and blank-line rule as sending, but keeps
    // trailing spaces so the next word can be typed.
    private static string NormalizeComposerText(string text) => MessageText.WhileTyping(text);

    private void OnComposerKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && emojiButton.Flyout is Flyout { IsOpen: true } picker)
        {
            picker.Hide();
            e.Handled = true;
            return;
        }
        if (!e.Handled && !OperatingSystem.IsAndroid() && e.Key == Key.Up && e.KeyModifiers == KeyModifiers.None &&
            TryEditLastMessage())
        {
            e.Handled = true;
            return;
        }
        if (e.Handled || e.Key != Key.Enter || OperatingSystem.IsAndroid()) return;
        // The input method owns Enter while it is choosing a composition candidate.
        var presenter = composerBox.GetVisualDescendants().OfType<TextPresenter>().FirstOrDefault();
        if (!string.IsNullOrEmpty(presenter?.PreeditText)) return;
        bool sendCombo = (enterSends && e.KeyModifiers == KeyModifiers.None) || e.KeyModifiers == KeyModifiers.Control;
        if (sendCombo)
        {
            e.Handled = true;
            if (sendButton.IsEnabled) RequestSend();
        }
    }

    private void OpenHeaderMenu()
    {
        if (current is not { } chat || (chat.IsSelfConversation && !CanChangeWallpaper)) return;
        headerMenu?.Hide();
        var actions = BuildConversationActions(chat);
        if (OperatingSystem.IsAndroid())
        {
            var body = new StackPanel { Spacing = 2 };
            TouchActionList.AddButtons(body, actions, () => TouchActionsClosed?.Invoke());
            TouchActionsRequested?.Invoke(body);
            return;
        }

        var flyout = new MenuFlyout();
        foreach (var action in actions)
        {
            if (action.Destructive && flyout.Items.LastOrDefault() is MenuItem { Tag: false })
                flyout.Items.Add(new Separator());
            var item = new MenuItem { Header = action.Label, Icon = Icons.Stroke(action.Icon, 17, SecondaryBrush),
                IsEnabled = action.Available?.Invoke() != false, Tag = action.Destructive };
            item.Click += (_, _) => { if (action.Available?.Invoke() != false) action.Run(); };
            flyout.Items.Add(item);
        }
        headerMenu = flyout;
        flyout.ShowAt(moreButton);
    }

    private static Button IconActionButton(string iconData, string name, double iconSize)
    {
        bool android = OperatingSystem.IsAndroid();
        double buttonSize = android ? iconSize >= 16 ? 48 : 44 : 40;
        double renderedIcon = android && iconSize >= 16 ? iconSize + 4 : iconSize;
        var button = new Button
        {
            Width = buttonSize,
            Height = buttonSize,
            Content = Icons.Stroke(iconData, renderedIcon, SecondaryBrush)
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

        private bool IsMessagingEnabled() => previewMessagingAccess || messagingAccess;

}
