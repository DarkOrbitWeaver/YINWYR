using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;
using System.Security.Cryptography;

namespace Yinwyr.Views;

public sealed partial class AppShellView : UserControl
{
#if YINWYR_PERFORMANCE_TRACE
    private static bool dispatcherSamplePending;

    internal static void TraceDispatcherWait()
    {
        if (dispatcherSamplePending) return;
        dispatcherSamplePending = true;
        long started = PerformanceTrace.Timestamp();
        Dispatcher.UIThread.Post(() =>
        {
            dispatcherSamplePending = false;
            PerformanceTrace.Record("input-dispatcher-wait-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
        }, DispatcherPriority.Input);
    }
#endif
    private static readonly IBrush CanvasBrush = Palette.Canvas;
    private static readonly IBrush ChromeBrush = Palette.Chrome;
    private static readonly IBrush PanelBrush = Palette.Panel;
    private static readonly IBrush InsetBrush = Palette.Inset;
    private static readonly IBrush RaisedBrush = Palette.Raised;
    private static readonly IBrush SelectedBrush = Palette.Selected;
    private static readonly IBrush DividerBrush = Palette.Divider;
    private static readonly IBrush StrokeBrush = Palette.Stroke;
    private static readonly IBrush StrongBorderBrush = Palette.StrongBorder;
    private static readonly IBrush PrimaryBrush = Palette.Primary;
    private static readonly IBrush SecondaryBrush = Palette.Secondary;
    private static readonly IBrush MutedBrush = Palette.Meta;
    private static readonly IBrush WarningText = Palette.WarningText;

    private WorkspaceSnapshot snapshot = WorkspaceSnapshot.Empty;
    private readonly List<ConversationEntry> conversations = [];
    private readonly List<FriendEntry> friends = [];
    private readonly Dictionary<string, string> drafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> draftRevisions = new(StringComparer.Ordinal);
    private readonly Dictionary<string, ChatPane.HistoryPosition> scrolls = new(StringComparer.Ordinal);
    private long previewDraftRevision;

    private readonly Grid rootOverlayGrid = new();
    private readonly Border mediaViewer = new() { IsVisible = false };

    internal Control? ActiveViewer => mediaViewer.Child;

    internal async Task ShowViewerAsync(Control view, Func<CancellationToken, Task> waitForClose, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (closed || mediaViewer.Child is not null) throw new InvalidOperationException("Viewer unavailable.");
        var opener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        mediaViewer.Child = view;
        try
        {
            rootOverlayGrid.IsVisible = false;
            mediaViewer.IsVisible = true;
            await waitForClose(ct);
        }
        finally
        {
            mediaViewer.IsVisible = false;
            mediaViewer.Child = null;
            rootOverlayGrid.IsVisible = true;
            QueueVisibleRead();
            if (opener is not null && (!OperatingSystem.IsAndroid() || opener is not TextBox))
                Dispatcher.UIThread.Post(() => opener.Focus());
        }
    }

    private readonly Grid shellGrid = new();
    private readonly TextBlock statusBannerText = new();
    private readonly Border statusBanner;
    private readonly Border connectionBanner = new();
    private readonly Border connectionBannerDot = new();
    private readonly TextBlock connectionBannerText = new();
    private bool securityWarningActive;
    private DispatcherTimer? offlineBannerTimer;
    private static readonly TimeSpan OfflineBannerDelay = TimeSpan.FromSeconds(3.5);
    private bool serviceConnected = true;
    private bool serviceAtCapacity;
    private CancellationTokenSource? statusBannerHide;
    private readonly bool UseCompactCallBanner;
    private bool callBannerHidden;
    private readonly Grid workspaceGrid = new() { ClipToBounds = true };
    private readonly ColumnDefinition railCol = new(72, GridUnitType.Pixel);
    private readonly ColumnDefinition listCol = new(320, GridUnitType.Pixel);
    private readonly ColumnDefinition detailCol = new(1, GridUnitType.Star);
    private readonly Border railContainer;
    private readonly Border compactNavigation;
    private readonly Border listContainer;
    private readonly Grid listMediaHost = new();
    private readonly Border detailContainer;
    private readonly Border profileScrim;
    private readonly Border profileCard;
    private readonly Border sharedScrim;
    private readonly Border sharedCard;
    private readonly Border fullScreenOverlayScrim;
    private readonly Border fullScreenOverlayCard;
    private Action? fullScreenOverlayDismiss;
    private Control? profileOpener;
    private Control? sharedOpener;
    private Control? sheetOpener;

    private readonly Button railLockButton;
    private readonly Button railSignOutButton;
    // The background keeps touches on the pager while the incoming page ignores them.
    private readonly Grid pages = new() { ClipToBounds = true, Background = Brushes.Transparent };
    private sealed record RootPage(Grid View, ScrollViewer Scroll, ItemsControl Rows, AvaloniaList<ListRow> Items, TextBlock Heading,
        Button AddFriend, Button NewGroup, Button Lock, Grid SearchRow, TextBox Search, Button Clear)
    {
        public Dictionary<string, TextBlock> Drafts { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, (ListRow Row, int Index)> ChatRows { get; } = new(StringComparer.Ordinal);
        public IReadOnlyList<string> Names { get; set; } = [];
        public ListState? State { get; set; }
    }

    private RootPage page;
    private bool listSearchQueued;
    private int listSearchVersion;
    private TextBlock listHeading => page.Heading;
    private TextBox searchBox => page.Search;

    private readonly ChatPane chatPane = new();
    private readonly SettingsPane settingsPane = new();
    private readonly ContactInspectorView inspectorPane = new();
    private readonly Border emptyDetailPane;
    private readonly TextBlock emptyDetailTitle;
    private readonly TextBlock emptyDetailSubtitle;

    private readonly Border sheetScrim;
    private readonly Border sheetCard;
    private readonly TextBlock sheetTitle;
    private readonly StackPanel sheetBody;
    private readonly StackPanel sheetActions;
    private readonly Grid sheetLayout;
    private Control? sheetHeader;

    private readonly List<(Button Button, AppRoute Route, Control Icon, TextBlock Label, bool Vertical)> navItems = [];
    private readonly Dictionary<AppRoute, (Button Button, Control Icon, TextBlock Label, SolidColorBrush LabelBrush, SolidColorBrush IconBrush)> compactTabItems = [];
    private readonly TranslateTransform compactTabIndicatorOffset = new();
    private Grid? compactTabHost;
    private Border? compactTabIndicator;
    private double compactTabPosition;
    internal double TabIndicatorPosition => compactTabPosition;

    private AppRoute route = AppRoute.Messages;
    private SettingsSection? selectedSetting;
    private string? selectedConversationId;
    private string? selectedFriendId;
    private bool viewingArchived;
    private bool compactDetailOpen;
    private bool inspectorOpen;
    private bool updatingSearch;
    private double textScale = 1.0;
    private bool enterSends = true;
    private bool reduceMotion;
    private string theme = UiTheme.Obsidian;
    private bool platformReducedMotion;
    private CancellationTokenSource? routeMotion;
    private (Control View, TranslateTransform Offset)? touchListMotion;
    private (Control View, TranslateTransform Offset)? touchDetailMotion;
    private CancellationTokenSource? sheetMotion;

    public event Action? LockRequested;
    public event Action? SignInRequested;
    public event Action? SignOutRequested;
    public event Action? DeleteAccountRequested;
    public event Action? EraseDeviceRequested;
    internal event Action<bool>? CleanMediaMetadataRequested;
    internal event Action<bool>? ShowAccountNameOnLockScreenRequested;
    internal event Action<OnlineStatusVisibility>? OnlineStatusVisibilityRequested;
    internal event Action<bool>? TypingIndicatorsRequested;
    internal event Action<bool>? GroupTypingIndicatorsRequested;
    internal event Action<string, IReadOnlyList<string>>? NewGroupRequested;
    internal event Action<string, string>? RenameGroupRequested;
    internal event Action<string, string>? AddGroupMemberRequested;
    internal event Action<string, string>? RemoveGroupMemberRequested;
    internal event Action<string>? LeaveGroupRequested;
    internal event Action<string, bool>? TypingChanged;
    internal event Action<string?>? LocalProfileDisplayNameRequested;
    internal event Action? LocalProfileAvatarRequested;
    internal event Action? LocalProfileAvatarRemoveRequested;
    internal event Action? EditProfileRequested;
    public event Action? LinkDeviceRequested;
    public event Action? JoinOwnerGroupRequested;
    public event Action<string>? RevokeDeviceRequested;
    public event Action? RevokeAllDevicesRequested;
    public event Action<string>? ChatDevicesRequested;
    public event Action<string>? CompareCodesRequested;
    public event Action<string,string,string,string?,long>? SendTextRequested;
    internal event Action<string, string, string, string, string>? ForwardTextRequested;
    internal event Action<string, string, string, string, AttachmentInfo>? ForwardAttachmentRequested;
    internal event Action<ConversationEntry, MessageEntry>? SaveMessageToSavedRequested;
    public event Action<string,string,string,string>? SendReactionRequested;
    internal event Action<string, string?, string>? CancelPendingSendRequested;
    internal event Action<string, string?, string>? RetryPendingSendRequested;
    internal event Action<string, IReadOnlyList<IStorageFile>, IDisposable?>? AttachmentFilesSelected;
    internal event Action<string, Avalonia.Media.Imaging.Bitmap>? AttachmentClipboardImageSelected;
    internal event Action<string, bool>? AttachmentPickerRequested;
    internal event Action<string, IReadOnlyList<MediaLibrarySelection>, MediaLibraryAction>? MediaLibraryActionRequested;
    internal event Action<string, IReadOnlyList<Guid>>? AttachmentDraftsDiscardRequested;
    internal event Action<string>? AndroidClipboardRequested;
    internal event Action<string, IReadOnlyList<string>>? AttachmentDownloadRequested;
    internal event Action<string, string>? ExternalAttachmentOpenRequested;
    internal event Action<string, VoiceRecordingGesture?>? VoiceNoteRequested;
    internal event Action? VoiceComposerStopRequested;
    private Action? voiceNavigation;
    internal bool HasPendingVoiceNavigation => voiceNavigation is not null;
    internal bool MotionReduced => reduceMotion || platformReducedMotion;
    internal double TextScale => textScale;
    internal event Action<string, Guid>? VoiceDraftReviewRequested;
    internal event Action<string, Guid>? StickerDraftReviewRequested;
    internal Task ReloadStickersAsync() => chatPane.ReloadStickersAsync();

    internal Func<CancellationToken, Task<IReadOnlyList<StickerEntry>>>? StickerEntryLoader
    {
        get => chatPane.StickerEntryLoader;
        set => chatPane.StickerEntryLoader = value;
    }
    internal IMediaLibrary? MediaLibrary
    {
        get => chatPane.MediaLibrary;
        set => chatPane.MediaLibrary = value;
    }
    internal Func<string, StickerAction, Guid, Task>? StickerActionHandler
    {
        get => chatPane.StickerActionHandler;
        set => chatPane.StickerActionHandler = value;
    }
    internal event Action<string, string>? TextAttachmentReviewRequested;
    internal event Action<string, string>? PastedTextRequested;
    internal event Action<string, Guid>? PastedTextInsertRequested;
    internal event Action<string, Guid>? TextDraftPreviewRequested;
    internal event Action<string, string, IReadOnlyList<AttachmentDraft>, string?, long>? AttachmentSendRequested;
    internal event Action<string, AttachmentDraft>? AttachmentRemoveRequested;
    internal event Action<string, AttachmentDraft, string?>? AttachmentCaptionRequested;
    internal event Action? AttachmentTransferCancelRequested;
    internal event Action<string, string>? AttachmentPreviewRequested;
    internal event Action<string, IReadOnlyList<SharedAttachmentEntry>, int>? AttachmentGalleryRequested;

    internal event Action<string, AttachmentDraft>? MediaDraftReviewRequested;
    internal event Action<string, IReadOnlyList<AttachmentDraft>>? DraftThumbnailsRequested
    {
        add => chatPane.DraftThumbnailsRequested += value;
        remove => chatPane.DraftThumbnailsRequested -= value;
    }

    public event Action<string>? BlockContactRequested;
    public event Action<string>? UnblockContactRequested;
    private bool serviceAvailable;
    private bool serviceAuthenticated;
    private bool sessionExpired, signInNeeded;
    private bool workspaceBusy;

    // Synthetic preview hosts only; production hosts never call this.
    internal void SetPreviewMessagingAccess(bool enabled)
    {
        previewMessagingAccess = enabled;
        chatPane.SetPreviewMessagingAccess(enabled);
        settingsPane.SetNotificationsAvailable(enabled || AccountAvailability.CanSendMessages);
    }

    public void SetServiceAccess(bool available, bool authenticated, bool signInNeeded = false, bool deviceRemoved = false)
    {
        serviceAvailable=available;
        serviceAuthenticated=available && authenticated;
        sessionExpired = available && !authenticated;
        this.signInNeeded = available && signInNeeded;
        settingsPane.SetServiceAccess(available, authenticated, serviceConnected, this.signInNeeded, deviceRemoved);
        inspectorPane.SetServiceAccess(serviceAuthenticated);
        page.AddFriend.IsVisible = route == AppRoute.Friends && CanShowAddFriend;
        page.NewGroup.IsVisible = route == AppRoute.Messages && !viewingArchived;
        if (route == AppRoute.Friends) RefreshList();
        UpdateMessagingAccess();
    }
    internal void SetPeerPresence(string chatId, string? text) => chatPane.SetPeerPresence(chatId, text);
    internal void SetPeerAvatarSource(PeerAvatarCache cache, Func<string, (byte[] Bytes, long Revision)?> loader) => chatPane.SetPeerAvatarSource(cache, loader);
    internal void ShowNewGroupSheet()
    {
        _ = ShowProfileOverlayAsync<bool>((onDone, _) => new NewGroupView(friends, (title, ids) =>
        {
            onDone(true);
            NewGroupRequested?.Invoke(title, ids);
        }, () => onDone(false), () =>
        {
            onDone(false);
            Navigate(AppRoute.Friends);
        }));
    }

    internal void SetConnectionState(bool connected, bool immediate = false, bool atCapacity = false)
    {
        if (securityWarningActive) return;
        atCapacity = !connected && atCapacity;
        if (serviceConnected == connected && serviceAtCapacity == atCapacity &&
            (connected || !immediate || connectionBanner.IsVisible)) return;
        serviceConnected = connected;
        serviceAtCapacity = atCapacity;
        settingsPane.SetConnectionState(connected);
        if (connected)
        {
            offlineBannerTimer?.Stop();
            connectionBanner.IsVisible = false;
            connectionBannerText.Text = "";
            AutomationProperties.SetName(connectionBanner, "");
            return;
        }
        if (immediate || atCapacity || connectionBanner.IsVisible)
        {
            offlineBannerTimer?.Stop();
            ShowConnectionBanner();
            return;
        }
        if (offlineBannerTimer?.IsEnabled == true) return;
        offlineBannerTimer ??= CreateOfflineBannerTimer();
        offlineBannerTimer.Start();
    }

    private DispatcherTimer CreateOfflineBannerTimer()
    {
        var timer = new DispatcherTimer { Interval = OfflineBannerDelay };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            if (!serviceConnected) ShowConnectionBanner();
        };
        return timer;
    }

    private void ShowConnectionBanner()
    {
        if (securityWarningActive) return;
        connectionBanner.Background = Palette.WarningFill;
        connectionBanner.BorderBrush = Palette.WarningBorder;
        connectionBannerDot.Background = WarningText;
        connectionBannerText.Foreground = WarningText;
        connectionBannerText.TextWrapping = TextWrapping.NoWrap;
        connectionBanner.IsVisible = true;
        AutomationProperties.SetLiveSetting(connectionBannerText, AutomationLiveSetting.Polite);
        string status = serviceAtCapacity ? "Service busy" : "Offline";
        connectionBannerText.Text = status;
        AutomationProperties.SetName(connectionBanner, status);
    }

    internal void ShowSecurityWarning(string message)
    {
        securityWarningActive = true;
        offlineBannerTimer?.Stop();
        var solidRed = new SolidColorBrush(Color.Parse("#B3262E"));
        var white = new SolidColorBrush(Color.Parse("#FFFFFF"));
        connectionBanner.Background = solidRed;
        connectionBanner.BorderBrush = solidRed;
        connectionBannerDot.Background = white;
        connectionBannerText.Foreground = white;
        connectionBannerText.TextWrapping = TextWrapping.Wrap;
        AutomationProperties.SetLiveSetting(connectionBannerText, AutomationLiveSetting.Assertive);
        connectionBannerText.Text = message;
        connectionBanner.IsVisible = true;
        AutomationProperties.SetName(connectionBanner, message);
    }

    internal void SetWorkspaceBusy(bool busy)
    {
        workspaceBusy=busy;
        UpdateMessagingAccess();
    }

    // The session is renewed in the background. Until then a text or file waits, as it does when the connection drops.
    // Once the service refuses this device only a sign-in can send, so the chat asks for one.
    private bool CanMessage => serviceAvailable && AccountAvailability.CanSendMessages && !signInNeeded;

    private void UpdateMessagingAccess()
    {
        chatPane.SetMessagingAccess(serviceAuthenticated && AccountAvailability.CanSendMessages, workspaceBusy,
            AccountAvailability.CanSendAttachments, sessionExpired && signInNeeded, canQueue: CanMessage && sessionExpired);
    }

    internal void CompleteReply(string chatId, string? replyId) => chatPane.CompleteReply(chatId, replyId);
    internal void SetTextSendPending(string chatId, string text, bool pending) =>
        chatPane.SetTextSendPending(chatId, text, pending);
    internal void ShowAttachmentProgress(string chatId, AttachmentProgress progress, string? file = null, int number = 0, int count = 0)
    {
        if (workspaceBusy && selectedConversationId == chatId)
            chatPane.ShowAttachmentProgress(progress, file, number, count);
    }

    internal bool ShowVoiceComposer(string chatId, Control controls)
    {
        if (closed || selectedConversationId != chatId || route != AppRoute.Messages ||
            Compact && !compactDetailOpen) return false;
        chatPane.SetVoiceComposer(controls);
        return true;
    }

    internal void ClearVoiceComposer() => chatPane.SetVoiceComposer(null);

    // Something sent from outside the composer should still be in view when it lands.
    internal void FollowLatestMessage(string chatId)
    {
        if (selectedConversationId == chatId) chatPane.JumpToLatest();
    }

    internal bool SetFileThumbnail(string chatId, Guid id, Avalonia.Media.Imaging.WriteableBitmap bitmap) =>
        !closed && route == AppRoute.Messages && (!Compact || compactDetailOpen) && chatPane.SetFileThumbnail(chatId, id, bitmap);

    internal Task<bool> FlushDraftsAsync()=>draftSession?.FlushAsync()??Task.FromResult(false);

    private int workspaceRefreshGeneration;
    private Task workspaceRefresh = Task.CompletedTask;
    private string? snapshotActiveChatId;

    internal Task RefreshLocalWorkspaceAsync()
    {
        workspaceRefreshGeneration++;
        if (workspaceRefresh.IsCompleted) workspaceRefresh = RunWorkspaceRefreshAsync();
        return workspaceRefresh;
    }

    private async Task RunWorkspaceRefreshAsync()
    {
        // Let a burst of changes share one snapshot, then read again if work arrived during it.
        await Task.Yield();
        while (!closed)
        {
            int generation = workspaceRefreshGeneration;
            await RefreshLocalWorkspaceAsync(generation);
            if (generation == workspaceRefreshGeneration) return;
        }
    }

    private async Task RefreshLocalWorkspaceAsync(int generation)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        var session = draftSession;
        var vault = localVault;
        if (closed || session is null || vault is null) return;
        WorkspaceSnapshot next = WorkspaceSnapshot.Empty;
        MessageWindow? preservedRange = null;
        string? selectedBefore = null;
        bool reconciled = false;

        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (!await session.FlushAsync()) throw new IOException("Could not save current drafts.");
            if (closed || generation != workspaceRefreshGeneration || !ReferenceEquals(session, draftSession) ||
                !ReferenceEquals(vault, localVault)) return;
            selectedBefore = selectedConversationId;
            ChatPane.HistoryPosition? readingPosition = null;
            ConversationEntry? residentConversation = null;
            if (selectedBefore is not null)
            {
                readingPosition = chatPane.CaptureHistoryPosition();
                scrolls[selectedBefore] = readingPosition;
                residentConversation = conversations.FirstOrDefault(c => c.Id == selectedBefore);
            }
            MessageCursor? oldestCursor = null, newestCursor = null;
            if (selectedBefore is not null && readingPosition is { FollowLatest: false } &&
                residentConversation is { Messages.Count: > 0 })
            {
                oldestCursor = residentConversation.Messages[0].Cursor;
                newestCursor = residentConversation.Messages[^1].Cursor;
            }
            string chatAtStart = selectedBefore ?? "";
            bool online = serviceAuthenticated;
            bool preserveRange = oldestCursor is not null && newestCursor is not null;
            long nextDraftRevision = session.NextRevision;
            long previousRevision = snapshot.Revision;
            bool sameProjection = snapshotActiveChatId == selectedBefore && snapshot.IsOnline == online;
            var built = await Task.Run(() =>
            {
                if (sameProjection && previousRevision != 0 && vault.ReadWorkspaceRevision() == previousRevision)
                    return (snapshot: (WorkspaceSnapshot?)null, range: (MessageWindow?)null);
                var snapshot = vault.BuildWorkspaceSnapshot(online, hasMissingProof: true,
                    summariesOnly: true, activeChatId: selectedBefore);
                MessageWindow? range = null;
                if (preserveRange)
                {
                    try { range = vault.ReadConversationRange(chatAtStart, oldestCursor!, newestCursor!); }
                    catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                    {
                        System.Diagnostics.Trace.TraceWarning("Could not refresh the loaded history window.");
                    }
                }
                return (snapshot: (WorkspaceSnapshot?)snapshot, range);
            });
            if (closed || generation != workspaceRefreshGeneration || !ReferenceEquals(session, draftSession) ||
                !ReferenceEquals(vault, localVault)) return;
            if (built.snapshot is null)
            {
                if (selectedConversationId == selectedBefore) return;
                continue;
            }
            CancelHistoryOpen();
            // Text typed since the read began is stored first, then replaces the older draft in the snapshot.
            while (selectedConversationId == selectedBefore)
            {
                // The composer reports a keystroke a moment later, so ask for what it shows now.
                if (selectedBefore is not null && chatPane.CurrentConversationId == selectedBefore)
                    SaveDraft(selectedBefore, chatPane.CurrentDraft);
                if (session.Reconcile(built.snapshot, nextDraftRevision) is { } merged)
                {
                    next = merged;
                    preservedRange = built.range;
                    reconciled = true;
                    break;
                }
                if (!await session.FlushAsync()) throw new IOException("Could not save current drafts.");
                if (closed || generation != workspaceRefreshGeneration || !ReferenceEquals(session, draftSession) ||
                    !ReferenceEquals(vault, localVault)) return;
            }
            if (reconciled) break;
        }
        if (closed || generation != workspaceRefreshGeneration || !ReferenceEquals(session, draftSession) ||
            !ReferenceEquals(vault, localVault)) return;
        if (!reconciled) throw new IOException("The open chat kept changing during the refresh.");

        inactiveTabs.Clear();
        snapshot = next;
        snapshotActiveChatId = selectedBefore;
        ApplySavedSyncState(next);
        readInCurrentWindow.Clear();
        conversations.Clear();
        conversations.AddRange(next.Conversations);
        if (historyCache.Count > 0)
        {
            var currentIds = conversations.Select(chat => chat.Id).ToHashSet(StringComparer.Ordinal);
            foreach (string stale in historyCache.Keys.Where(key => !currentIds.Contains(key)).ToArray())
                historyCache.Remove(stale);
        }
        if (preservedRange is not null && selectedBefore is not null)
        {
            int selectedIndex = conversations.FindIndex(c => c.Id == selectedBefore);
            if (selectedIndex >= 0)
                conversations[selectedIndex] = conversations[selectedIndex] with
                {
                    Messages = preservedRange.Messages,
                    HasOlderMessages = preservedRange.HasOlder,
                    HasNewerMessages = preservedRange.HasNewer
                };
        }
        friends.Clear();
        friends.AddRange(next.Friends);
        drafts.Clear();
        draftRevisions.Clear();
        foreach (var chat in next.Conversations)
        {
            if (chat.Draft.Length > 0) drafts[chat.Id] = chat.Draft;
            draftRevisions[chat.Id] = chat.DraftRevision;
        }
        if (selectedConversationId is not null)
        {
            var selected = conversations.FirstOrDefault(c => c.Id == selectedConversationId);
            if (selected is null)
            {
                selectedConversationId = null;
                chatPane.ClearPrivateText();
            }
            else
            {
                // The list may have kept scrolling while the vault was read.
                scrolls[selected.Id] = chatPane.CaptureHistoryPosition();
                chatPane.LoadConversation(selected, selected.Draft, scrolls[selected.Id], Compact);
            }
        }
        if (selectedFriendId is not null && !friends.Any(f => f.Id == selectedFriendId)) selectedFriendId = null;

        if (inspectorOpen && selectedConversationId is { } inspId) RefreshInspectorIfOpen(inspId);
        RefreshList();
        ProjectLayout();
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("workspace-refresh-us",
            PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), conversations.Count);
#endif
    }
    internal void ShowOperationError(string text)=>ShowLocalError(text);
    internal void ShowOperationStatus(string text) => ShowLocalError(text);
    internal void ClearOperationStatus(string text)
    {
        if (statusBannerText.Text == text) HideStatusBanner();
    }

    private int accountSummaryGeneration;

    internal async void RefreshAccountSummary()
    {
        if (closed || localVault is not { } vault) return;
        int generation = ++accountSummaryGeneration;
        try
        {
            var next = await Task.Run(vault.ReadAccountSummary);
            if (closed || generation != accountSummaryGeneration || !ReferenceEquals(vault, localVault)) return;
            snapshot = snapshot with { AccountHandle = next.Handle, AccountDisplayName = next.DisplayName, Devices = next.Devices };
            if (route == AppRoute.Settings && selectedSetting is { } section)
                settingsPane.ShowSection(section, snapshot, Compact, textScale, enterSends, reduceMotion, theme);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed && ReferenceEquals(vault, localVault))
                ShowLocalError("Couldn't refresh account details.");
        }
    }

    public bool Compact { get; private set; }
    public AppRoute CurrentRoute => route;
    public bool ChatVisible => this.IsAttachedToVisualTree() && IsEffectivelyVisible &&
        !mediaViewer.IsVisible && !fullScreenOverlayScrim.IsVisible &&
        !mediaPlayerOverlay.IsVisible && !callSurface.IsVisible && detailContainer.IsVisible && detailContainer.Child == chatPane;
    public bool ListVisible => listContainer.IsVisible;
    public bool InspectorVisible => inspectorOpen && profileScrim.IsVisible;
    public bool SheetVisible => sheetScrim.IsVisible;
    public string Draft => chatPane.CurrentDraft;
    public IReadOnlyList<string> VisibleNames => page.Names;
    internal bool NotificationsEnabled { get; private set; }
    internal bool NotificationSoundEnabled { get; private set; } = true;
    internal bool NotificationShowPreview { get; private set; }
    internal bool CallRingtoneEnabled { get; private set; } = true;
    internal bool CallCuesEnabled { get; private set; } = true;
    internal bool ProtectScreenContent => privacyProtectScreens;
    internal string? SelectedConversationId => selectedConversationId;
    internal event Action<AppLockMode>? LockModeRequested;
    internal event Action? ChangePinRequested;
    internal event Action<bool>? ScreenProtectionRequested;
    internal event Action<bool>? FindableRequested;
    internal event Action<bool>? DownloadVerificationRequested;
    internal string ConversationDisplayName(string chatId) =>
        conversations.FirstOrDefault(c => c.Id == chatId)?.DisplayName ?? "Conversation";
    internal string? ConversationPeerAccountId(string chatId) =>
        conversations.FirstOrDefault(c => c.Id == chatId)?.PeerAccountId;

    private DraftSession? draftSession;
    private EncryptedVault? localVault;
    private Task<bool>? preferenceWrite;
    private TaskCompletionSource<bool>? appearanceWrite;
    private AppearancePreferences? pendingAppearance;
    private bool previewMessagingAccess;
    private bool closed;
    private AppLockMode privacyMode = AppLockMode.Normal;
    private bool privacyHasPin;
    private bool privacyProtectScreens;
    private bool notificationPermissionRequired;
    private bool notificationPermissionGranted = true;
    internal Func<Task<bool>>? RequestNotificationPermission { get; set; }
    internal Action? OpenNotificationSettings { get; set; }
    internal event Action? NotificationSettingsChanged;
    internal event Action? OwnerSyncQueued;

    public static async Task<AppShellView> OpenLocalWorkspaceAsync(EncryptedVault vault, CancellationToken ct = default)
    {
        var (appearance, notifications, privacy, sounds, session, state) = await Task.Run(() =>
        {
            var appearance = vault.ReadAppearance();
            var notifications = vault.ReadNotificationPreferences();
            var privacy = vault.ReadPrivacyPreferences();
            var sounds = vault.ReadSoundPreferences();
            ct.ThrowIfCancellationRequested();
            vault.MigrateLegacySavedMessages(ct);
            ct.ThrowIfCancellationRequested();
            var (session, state) = DraftSession.Open(vault);
            return (appearance, notifications, privacy, sounds, session, state);
        }, ct);
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        App.RecordStartup?.Invoke("workspace-data-ready");
#endif
        AppShellView? shell = null;
        LocalProfile localProfile = new(null, null);
        try
        {
            ct.ThrowIfCancellationRequested();
            UiTheme.Apply(appearance.Theme);
            shell = new AppShellView(state) { draftSession = session, localVault = vault };
            localProfile = await Task.Run(vault.ReadLocalProfile, ct);
            if (ct.IsCancellationRequested)
            {
                if (localProfile.AvatarImage is { } cancelledImage) CryptographicOperations.ZeroMemory(cancelledImage);
                localProfile = new(null, null);
                ct.ThrowIfCancellationRequested();
            }
            shell.SetLocalProfile(localProfile);
            localProfile = new(null, null);
            shell.chatPane.SetLocalWorkspace();
            shell.inspectorPane.SetLocalWorkspace();
            shell.settingsPane.SetLocalWorkspace();
            shell.chatPane.SetDraftPersistence(true);
            shell.chatPane.MessageDetailsReader = (chatId, eventId) => shell.ReadMessageDetails(chatId, eventId);
            shell.chatPane.CachedImageReader = (chatId, eventId, token) => ReadCachedAttachmentImageAsync(vault, chatId, eventId, token);
            shell.chatPane.CachedAudioReader = (chatId, eventId, token) => ReadCachedAudioPreviewAsync(vault, chatId, eventId, token);
            shell.chatPane.CachedVoiceReader = (chatId, eventId, token) => ReadCachedVoiceAttachmentAsync(vault, chatId, eventId, token);
            shell.SetPreferences(appearance.TextPercent / 100d, appearance.EnterToSend, appearance.ReduceMotion, appearance.Theme);
            if (!OperatingSystem.IsAndroid())
                await shell.LoadChatWallpaperAsync(vault, ct);
            shell.SetNotificationSettings(notifications.Enabled, notifications.Sound, notifications.ShowPreview);
            shell.SetSoundSettings(sounds.CallRingtone, sounds.CallCues);
            shell.SetPrivacyState(privacy, configurable: true, downloadVerificationAvailable: true);
            shell.ProjectLayout();
            return shell;
        }
        catch
        {
            if (localProfile.AvatarImage is { } leakedImage) CryptographicOperations.ZeroMemory(leakedImage);
            shell?.settingsPane.ClearPrivateText();
            shell?.ClearWallpaperPhoto();
            await session.DisposeAsync();
            throw;
        }
    }

    public async Task<bool> CloseLocalWorkspaceAsync()
    {
        var session = draftSession;
        if (session is null) return true;
        IsEnabled = false;
        IsVisible = false;
        closed = true;
        CancelWallpaperPicker();
        inactiveTabs.Clear();
        StopNavigationMotion();
        CancelHistorySearch();

        localVault = null;
        draftSession = null;
        var pending = preferenceWrite;
        preferenceWrite = null;
        var appearance = appearanceWrite?.Task;
        var wallpaper = wallpaperWrite;
        try
        {
            await session.DisposeAsync();
            bool preferencesSaved = pending is null || await pending;
            bool appearanceSaved = appearance is null || await appearance;
            bool wallpaperSaved = wallpaper is null || await wallpaper;
            bool draftsSaved = await session.FlushAsync();
            return preferencesSaved && appearanceSaved && wallpaperSaved && draftsSaved;
        }
        finally
        {
            NotificationsEnabled = false;
            NotificationSoundEnabled = false;
            NotificationShowPreview = false;
            privacyMode = AppLockMode.Normal;
            privacyHasPin = false;
            previewMessagingAccess = false;
            CloseSheet();
            HideStatusBanner();
            searchBox.Text = "";
            sheetTitle.Text = "";
            LoadSnapshot(WorkspaceSnapshot.Empty);
            chatPane.MessageDetailsReader = null;
            ClearWallpaperPhoto();
            chatPane.ClearPrivateText();
            inspectorPane.ClearPrivateText();
            settingsPane.ClearPrivateText();
        }
    }

    private async void SaveDraft(string id, string text)
    {
        text = MessageText.Normalize(text);
        if (closed || drafts.GetValueOrDefault(id, "") == text && draftRevisions.ContainsKey(id)) return;
        drafts[id] = text;
        UpdateDraftPreview(id, text);
        var session = draftSession;
        if (session is null)
        {
            draftRevisions[id] = ++previewDraftRevision;
            return;
        }
        if (!session.Queue(id, text, out long revision))
        {
            chatPane.SetDraftPersistence(false);
            return;
        }
        draftRevisions[id] = revision;
        bool saved = await session.FlushAsync();
        if (!saved && ReferenceEquals(session, draftSession))
            chatPane.SetDraftPersistence(false);
    }

    internal long CaptureDraftRevision(string chatId, string text)
    {
        if (!string.Equals(drafts.GetValueOrDefault(chatId, ""), text, StringComparison.Ordinal)) return 0;
        return draftRevisions.GetValueOrDefault(chatId);
    }

    public AppShellView(WorkspaceSnapshot? initial = null) : this(initial, null) { }

    internal AppShellView(WorkspaceSnapshot? initial, bool? compactCallBanner)
    {
        Background = CanvasBrush;
        UseCompactCallBanner = compactCallBanner ?? OperatingSystem.IsAndroid();
        callStrip = new CallStripView(UseCompactCallBanner);

        // Left navigation rail (wide desktop)
        var railMark = new WolfMark
        {
            Width = 30,
            Height = 30,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 16, 0, 14)
        };

        var railNavStack = new StackPanel
        {
            Spacing = 6,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        railNavStack.Children.Add(railMark);
        railNavStack.Children.Add(CreateNavButton(AppRoute.Messages, "Messages", Icons.Messages, vertical: true));
        railNavStack.Children.Add(CreateNavButton(AppRoute.Friends, "Friends", Icons.Friends, vertical: true));
        railNavStack.Children.Add(CreateNavButton(AppRoute.Settings, "Settings", Icons.Settings, vertical: true));

        railSignOutButton = new Button
        {
            Content = Icons.Stroke(Icons.SignOut, 18, SecondaryBrush),
            Width = 44,
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        railSignOutButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(railSignOutButton, "Sign out");
        ToolTip.SetTip(railSignOutButton, "Sign out");
        railSignOutButton.Click += (_, _) => SignOutRequested?.Invoke();

        railLockButton = new Button
        {
            Content = Icons.Stroke(Icons.Lock, 18, SecondaryBrush),
            Width = 44,
            Height = 44,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 0, 0, 2)
        };
        railLockButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(railLockButton, "Lock now");
        ToolTip.SetTip(railLockButton, "Lock now (Ctrl+Shift+L)");
        railLockButton.Click += (_, _) => LockRequested?.Invoke();

        var railFooter = new StackPanel
        {
            Spacing = 4,
            Margin = new Thickness(0, 0, 0, 12),
            Children = { railLockButton, railSignOutButton }
        };

        var railGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { railNavStack, railFooter }
        };
        Grid.SetRow(railFooter, 1);

        railContainer = new Border
        {
            Width = 72,
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            Child = railGrid
        };

        bool android = OperatingSystem.IsAndroid();
        var compactTabs = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*,*"),
            Height = android ? 66 : 46
        };
        compactTabs.Classes.Add("swipe-tabs");
        compactTabHost = compactTabs;
        compactTabIndicator = new Border
        {
            Background = SelectedBrush,
            CornerRadius = new CornerRadius(12),
            Height = android ? 52 : 34,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(8, 0, 0, 0),
            IsHitTestVisible = false,
            RenderTransform = compactTabIndicatorOffset
        };
        compactTabs.Children.Add(compactTabIndicator);
        compactTabs.SizeChanged += (_, _) => ApplyCompactTabState(route, null, 0);
        var msgTab = CreateNavButton(AppRoute.Messages, "Messages", Icons.Messages, vertical: false);
        var friendsTab = CreateNavButton(AppRoute.Friends, "Friends", Icons.Friends, vertical: false);
        var settingsTab = CreateNavButton(AppRoute.Settings, "Settings", Icons.Settings, vertical: false);
        compactTabs.Children.Add(msgTab);
        Grid.SetColumn(friendsTab, 1);
        compactTabs.Children.Add(friendsTab);
        Grid.SetColumn(settingsTab, 2);
        compactTabs.Children.Add(settingsTab);

        compactNavigation = new Border
        {
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = compactTabs
        };

        page = CreateRootPage(route);
        pages.Children.Add(page.View);
        var listGrid = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Children = { pages, listMediaHost } };
        Grid.SetRow(listMediaHost, 1);

        listContainer = new Border
        {
            Background = PanelBrush,
            BorderBrush = DividerBrush,
            BorderThickness = new Thickness(0, 0, 1, 0),
            ClipToBounds = OperatingSystem.IsAndroid(),
            Child = listGrid
        };
        if (OperatingSystem.IsAndroid())
            BindRootTabSwipe();

        // Empty detail surface
        emptyDetailTitle = new TextBlock
        {
            Text = "Choose a chat",
            FontSize = 17,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        emptyDetailSubtitle = new TextBlock
        {
            Text = "",
            FontSize = 13,
            Foreground = SecondaryBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            TextAlignment = TextAlignment.Center
        };
        emptyDetailPane = new Border
        {
            Background = CanvasBrush,
            Child = new StackPanel
            {
                Spacing = 10,
                MaxWidth = 320,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(24),
                Children =
                {
                    new WolfMark { Width = 64, Height = 64, Opacity = 0.6, HorizontalAlignment = HorizontalAlignment.Center },
                    emptyDetailTitle,
                    emptyDetailSubtitle
                }
            }
        };

        detailContainer = new Border
        {
            Background = CanvasBrush,
            ClipToBounds = OperatingSystem.IsAndroid(),
            Child = emptyDetailPane
        };
        if (OperatingSystem.IsAndroid()) BindChatSwipeBack();

        workspaceGrid.ColumnDefinitions.Add(railCol);
        workspaceGrid.ColumnDefinitions.Add(listCol);
        workspaceGrid.ColumnDefinitions.Add(detailCol);

        Grid.SetColumn(railContainer, 0);
        Grid.SetColumn(listContainer, 1);
        Grid.SetColumn(detailContainer, 2);

        workspaceGrid.Children.Add(railContainer);
        workspaceGrid.Children.Add(listContainer);
        workspaceGrid.Children.Add(detailContainer);

        connectionBannerText.FontSize = 11.5;
        connectionBannerText.Foreground = WarningText;
        connectionBannerText.VerticalAlignment = VerticalAlignment.Center;
        connectionBannerText.TextTrimming = TextTrimming.CharacterEllipsis;
        connectionBanner.Background = Palette.WarningFill;
        connectionBanner.BorderBrush = Palette.WarningBorder;
        connectionBanner.BorderThickness = new Thickness(0, 0, 0, 1);
        connectionBanner.Padding = new Thickness(12, 3);
        connectionBanner.IsVisible = false;
        connectionBannerDot.Width = 5;
        connectionBannerDot.Height = 5;
        connectionBannerDot.CornerRadius = new CornerRadius(2.5);
        connectionBannerDot.Background = WarningText;
        connectionBannerDot.VerticalAlignment = VerticalAlignment.Center;
        connectionBanner.Child = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Center,
            Children =
            {
                connectionBannerDot,
                connectionBannerText
            }
        };
        shellGrid.RowDefinitions = new RowDefinitions("Auto,Auto,*,Auto,Auto");
        Grid.SetRow(connectionBanner, 0);
        shellGrid.Children.Add(connectionBanner);
        Grid.SetRow(workspaceGrid, 2);
        shellGrid.Children.Add(workspaceGrid);
        Grid.SetRow(callStrip, UseCompactCallBanner ? 1 : 3);
        shellGrid.Children.Add(callStrip);
        Grid.SetRow(compactNavigation, 4);
        shellGrid.Children.Add(compactNavigation);

        // In-window modal sheet overlay
        sheetTitle = new TextBlock
        {
            FontSize = 19,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            TextWrapping = TextWrapping.Wrap
        };
        sheetBody = new StackPanel { Spacing = 10 };
        sheetActions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Spacing = 10,
            Margin = new Thickness(0, 6, 0, 0)
        };
        var bodyScroll = new ScrollViewer { Content = sheetBody, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        sheetLayout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto"), RowSpacing = 8,
            Children = { sheetTitle, bodyScroll, sheetActions } };
        Grid.SetRow(bodyScroll, 1);
        Grid.SetRow(sheetActions, 2);
        sheetCard = new Border
        {
            Background = InsetBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14),
            MaxWidth = 400,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(20),
            Padding = new Thickness(22, 20),
            Child = sheetLayout
        };
        sheetCard.PointerPressed += (_, e) => e.Handled = true;

        sheetScrim = new Border
        {
            IsVisible = false,
            Background = Palette.Scrim,
            Child = sheetCard
        };
        sheetScrim.PointerPressed += (_, _) => CloseSheet();

        profileCard = new Border
        {
            Background = OperatingSystem.IsAndroid() ? CanvasBrush : RaisedBrush,
            BorderBrush = OperatingSystem.IsAndroid() ? Brushes.Transparent : StrokeBrush,
            BorderThickness = OperatingSystem.IsAndroid() ? new Thickness(0) : new Thickness(1),
            CornerRadius = OperatingSystem.IsAndroid() ? new CornerRadius(0) : new CornerRadius(14),
            ClipToBounds = true,
            MaxWidth = OperatingSystem.IsAndroid() ? double.PositiveInfinity : 560,
            MaxHeight = OperatingSystem.IsAndroid() ? double.PositiveInfinity : 640,
            Margin = OperatingSystem.IsAndroid() ? new Thickness(0) : new Thickness(16, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = OperatingSystem.IsAndroid() ? VerticalAlignment.Stretch : VerticalAlignment.Center,
            Child = inspectorPane
        };
        profileCard.PointerPressed += (_, e) => e.Handled = true;
        profileScrim = new Border
        {
            IsVisible = false, Background = Palette.Scrim, Child = profileCard
        };
        profileScrim.PointerPressed += (_, _) => CloseProfile();
        if (OperatingSystem.IsAndroid()) BindProfileSwipeDismissal();

        sharedCard = new Border
        {
            Background = RaisedBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(14), ClipToBounds = true,
            MaxWidth = OperatingSystem.IsAndroid() ? double.PositiveInfinity : 560,
            MaxHeight = OperatingSystem.IsAndroid() ? double.PositiveInfinity : 640,
            Margin = OperatingSystem.IsAndroid() ? new Thickness(0) : new Thickness(16, 32),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = OperatingSystem.IsAndroid() ? VerticalAlignment.Stretch : VerticalAlignment.Center
        };
        sharedCard.PointerPressed += (_, e) => e.Handled = true;
        sharedScrim = new Border
        {
            IsVisible = false, Background = Palette.Scrim, Child = sharedCard
        };
        sharedScrim.PointerPressed += (_, _) => CloseSharedItems();
        KeyboardNavigation.SetTabNavigation(sharedCard, KeyboardNavigationMode.Cycle);

        bool isAndroidShell = OperatingSystem.IsAndroid();
        fullScreenOverlayCard = new Border
        {
            Background = isAndroidShell ? CanvasBrush : PanelBrush,
            BorderBrush = isAndroidShell ? Brushes.Transparent : StrokeBrush,
            BorderThickness = new Thickness(isAndroidShell ? 0 : 1),
            CornerRadius = new CornerRadius(isAndroidShell ? 0 : 16),
            ClipToBounds = true,
            Width = isAndroidShell ? double.NaN : 436,
            MaxWidth = isAndroidShell ? double.PositiveInfinity : 440,
            HorizontalAlignment = isAndroidShell ? HorizontalAlignment.Stretch : HorizontalAlignment.Center,
            VerticalAlignment = isAndroidShell ? VerticalAlignment.Stretch : VerticalAlignment.Center,
            Margin = isAndroidShell ? new Thickness(0) : new Thickness(24, 36)
        };
        fullScreenOverlayCard.PointerPressed += (_, e) => e.Handled = true;
        KeyboardNavigation.SetTabNavigation(fullScreenOverlayCard, KeyboardNavigationMode.Cycle);
        fullScreenOverlayScrim = new Border
        {
            IsVisible = false,
            Background = isAndroidShell ? CanvasBrush : Palette.Scrim,
            Child = fullScreenOverlayCard
        };
        fullScreenOverlayScrim.PointerPressed += (_, _) => fullScreenOverlayDismiss?.Invoke();

        InitializeCallUi();
        InitializeMediaBar();
        statusBanner = CreateStatusBanner();
        rootOverlayGrid.Children.Add(shellGrid);
        rootOverlayGrid.Children.Add(profileScrim);
        rootOverlayGrid.Children.Add(sharedScrim);
        rootOverlayGrid.Children.Add(mediaPlayerOverlay);
        rootOverlayGrid.Children.Add(sheetScrim);
        rootOverlayGrid.Children.Add(fullScreenOverlayScrim);
        rootOverlayGrid.Children.Add(statusBanner);
        rootOverlayGrid.Children.Add(callSurface);
        Content = new Grid { Children = { rootOverlayGrid, mediaViewer } };

        WireEvents();
        LoadSnapshot(initial ?? WorkspaceSnapshot.Empty);
        AttachedToVisualTree += (_, _) => { if (textScale != 1) UiTextScale.Apply(this, textScale); };
    }

    private void WireEvents()
    {
        SizeChanged += (_, _) => ProjectLayout();
        KeyDown += OnShellKeyDown;
        if (!OperatingSystem.IsAndroid()) AttachDesktopChatShortcuts();
        chatPane.LatestRequested += LoadLatestMessages;

        chatPane.BackRequested += () => Back();
        chatPane.TouchActionsRequested += ShowTouchActions;
        chatPane.TouchActionsClosed += CloseSheet;
        chatPane.DetailsRequested += () => OpenContactDetails();
        chatPane.TypingChanged += (chatId, isTyping) => TypingChanged?.Invoke(chatId, isTyping);
        chatPane.CallRequested += chat => { if (serviceAuthenticated) StartCallRequested?.Invoke(chat.Id); };
        chatPane.VideoCallRequested += chat => { if (serviceAuthenticated) StartVideoCallRequested?.Invoke(chat.Id); };
        inspectorPane.CallRequested += chatId => { if (serviceAuthenticated) StartCallRequested?.Invoke(chatId); };
        inspectorPane.VideoCallRequested += chatId => { if (serviceAuthenticated) StartVideoCallRequested?.Invoke(chatId); };
        chatPane.DraftChanged += text =>
        {
            if (selectedConversationId is not null)
            {
                SaveDraft(selectedConversationId, text);
            }
        };
        chatPane.SendRequested += (c, text, replyId) =>
        {
            if (c.PeerAccountId is null) return;
            string normalized = MessageText.Normalize(text);
            if (string.IsNullOrWhiteSpace(normalized) || System.Text.Encoding.UTF8.GetByteCount(normalized) > AuthenticatedAppEvent.MaxBodyUtf8Bytes) return;
            if (!string.Equals(drafts.GetValueOrDefault(c.Id, ""), text, StringComparison.Ordinal))
                SaveDraft(c.Id, text);
            SendTextRequested?.Invoke(c.PeerAccountId, c.Id, text, replyId, CaptureDraftRevision(c.Id, text));
        };
        chatPane.FilesSelected += (c, files, clipboardData) =>
        {
            if (AttachmentFilesSelected is { } request) request(c.Id, files, clipboardData);
            else
            {
                foreach (var file in files) file.Dispose();
                clipboardData?.Dispose();
            }
        };
        chatPane.ClipboardImageSelected += (c, bitmap) =>
        {
            if (AttachmentClipboardImageSelected is { } request) request(c.Id, bitmap);
            else bitmap.Dispose();
        };
        chatPane.FilePickerRequested += (c, mediaOnly) => AttachmentPickerRequested?.Invoke(c.Id, mediaOnly);
        chatPane.MediaLibraryActionRequested += (chatId, selections, action) => MediaLibraryActionRequested?.Invoke(chatId, selections, action);
        chatPane.AttachmentDraftsDiscardRequested += (chatId, ids) => AttachmentDraftsDiscardRequested?.Invoke(chatId, ids);
        chatPane.AndroidClipboardRequested += c => AndroidClipboardRequested?.Invoke(c.Id);
        chatPane.VoiceNoteRequested += (c, gesture) =>
        {
            if (VoiceNoteRequested is { } requested) requested(c.Id, gesture);
            else gesture?.Dispose();
        };
        chatPane.VoiceDraftReviewRequested += (c, draft) => VoiceDraftReviewRequested?.Invoke(c.Id, draft.Id);
        chatPane.StickerDraftReviewRequested += (c, draft) => StickerDraftReviewRequested?.Invoke(c.Id, draft.Id);
        chatPane.MediaDraftReviewRequested += (c, draft) => MediaDraftReviewRequested?.Invoke(c.Id, draft);
        chatPane.TextAttachmentReviewRequested += (c, text) => TextAttachmentReviewRequested?.Invoke(c.Id, text);
        chatPane.PastedTextRequested += (c, text) => PastedTextRequested?.Invoke(c.Id, text);
        chatPane.PastedTextInsertRequested += (c, id) => PastedTextInsertRequested?.Invoke(c.Id, id);
        chatPane.TextDraftPreviewRequested += (c, draft) => TextDraftPreviewRequested?.Invoke(c.Id, draft.Id);
        chatPane.AttachmentSendRequested += ReviewAttachmentSend;
        chatPane.AttachmentRemoveRequested += (c, draft) => AttachmentRemoveRequested?.Invoke(c.Id, draft);
        chatPane.AttachmentCaptionRequested += (c, draft, caption) => AttachmentCaptionRequested?.Invoke(c.Id, draft, caption);
        chatPane.AttachmentTransferCancelRequested += () => AttachmentTransferCancelRequested?.Invoke();
        chatPane.AttachmentOpenRequested += OpenChatAttachment;
        chatPane.ExternalAttachmentOpenRequested += (chatId, message) =>
        {
            if (message.Attachment is { } info) ReviewExternalAttachmentOpen(chatId, message.Id, info);
        };
        chatPane.VoiceSeekRequested += (eventId, position) =>
        {
            if (eventId == CurrentMediaEventId && !mediaLoading && !mediaFailed)
                MediaSeekRequested?.Invoke(position);
        };
        chatPane.AttachmentDownloadRequested += (chatId, message) => AttachmentDownloadRequested?.Invoke(chatId, [message.Id]);
        inspectorPane.SharedItemsRequested += OpenSharedItems;
        chatPane.AttachmentError += ShowOperationError;
        chatPane.ReactionRequested += (chat, id, glyph) =>
        {
            if (chat.PeerAccountId is not null) SendReactionRequested?.Invoke(chat.PeerAccountId, chat.Id, id, glyph);
        };
        chatPane.ManageMembershipRequested += c =>
        {
            if(serviceAuthenticated && AccountAvailability.CanInviteContacts && c.PeerAccountId is not null)
                ChatDevicesRequested?.Invoke(c.PeerAccountId);
        };
        chatPane.AddFriendRequested += c => AddFriend(c.ContactId);
        chatPane.PinToggled += c => TogglePin(c.Id);
        chatPane.MuteToggled += c => ToggleMute(c.Id);
        chatPane.ArchiveToggled += c => ToggleArchive(c.Id);
        chatPane.DeleteChatRequested += c => ConfirmDeleteChat(c);
        chatPane.CopyMessageRequested += msg => ConfirmCopyMessage(msg);

        chatPane.DeleteMessageRequested += msg => ConfirmDeleteMessage(msg);
        chatPane.DeleteMessagesRequested += ConfirmDeleteMessages;
        chatPane.ReviewLinksRequested += ShowLinkReview;
        chatPane.ForwardMessageRequested += ShowForwardMessage;
        chatPane.SaveMessageRequested += SaveMessageToSaved;
        chatPane.HistoryPageRequested += LoadHistoryPage;
        chatPane.TimelineViewportChanged += QueueVisibleRead;
        Window? readWindow = null;
        void WindowActivated(object? sender, EventArgs args) => QueueVisibleRead();
        AttachedToVisualTree += (_, _) =>
        {
            readWindow = TopLevel.GetTopLevel(this) as Window;
            if (readWindow is not null) readWindow.Activated += WindowActivated;
            QueueVisibleRead();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            StopNavigationMotion();
            offlineBannerTimer?.Stop();
            if (readWindow is not null) readWindow.Activated -= WindowActivated;
            readWindow = null;
            readInCurrentWindow.Clear();
        };
        chatPane.HistorySearchRequested += StartHistorySearch;
        chatPane.SearchTargetRequested += ShowHistoryTarget;
        chatPane.EditMessageRequested += ShowMessageEdit;
        chatPane.EditSubmitRequested += SubmitMessageEdit;
        chatPane.SelectTextRequested += ShowSelectableMessageText;
        chatPane.WithdrawMessageRequested += ShowMessageWithdrawal;
        chatPane.CancelPendingSendRequested += (chat, msg) => CancelPendingSendRequested?.Invoke(chat.Id, chat.PeerAccountId, msg.Id);
        chatPane.RetryPendingSendRequested += (chat, msg) => RetryPendingSendRequested?.Invoke(chat.Id, chat.PeerAccountId, msg.Id);
        chatPane.CompareCodesRequested += chat =>
        {
            if (chat.PeerAccountId is { Length: > 0 } id) CompareCodesRequested?.Invoke(id);
        };

        chatPane.DeleteUploadRequested += ShowDeleteUpload;

        inspectorPane.CloseRequested += CloseProfile;
        inspectorPane.OpenMessageRequested += friendId =>
        {
            CloseProfile();
            OpenChatForFriend(friendId, focusComposer: !OperatingSystem.IsAndroid());
        };
        inspectorPane.RemoveFriendRequested += ConfirmRemoveFriend;
        inspectorPane.AddFriendRequested += AddFriend;
        inspectorPane.CompareCodesRequested += friendId => CompareCodesRequested?.Invoke(friendId);
        inspectorPane.BlockRequested += ConfirmBlockContact;
        inspectorPane.UnblockRequested += ConfirmUnblockContact;
        inspectorPane.EditAliasRequested += ShowContactAlias;
        inspectorPane.RenameGroupRequested += (chatId, title) => RenameGroupRequested?.Invoke(chatId, title);
        inspectorPane.AddGroupMemberRequested += (chatId, memberId) => AddGroupMemberRequested?.Invoke(chatId, memberId);
        inspectorPane.RemoveGroupMemberRequested += (chatId, memberId) => RemoveGroupMemberRequested?.Invoke(chatId, memberId);
        inspectorPane.LeaveGroupRequested += chatId => { CloseProfile(); LeaveGroupRequested?.Invoke(chatId); };

        settingsPane.BackRequested += () => Back();
        settingsPane.LockRequested += () => LockRequested?.Invoke();
        settingsPane.SignInRequested += () => SignInRequested?.Invoke();
        settingsPane.SignOutRequested += () => SignOutRequested?.Invoke();
        settingsPane.DeleteAccountRequested += () => DeleteAccountRequested?.Invoke();
        settingsPane.EraseDeviceRequested += () => EraseDeviceRequested?.Invoke();
        settingsPane.LinkDeviceRequested += () => LinkDeviceRequested?.Invoke();
        settingsPane.JoinOwnerGroupRequested += () => JoinOwnerGroupRequested?.Invoke();
        settingsPane.RevokeDeviceRequested += id => RevokeDeviceRequested?.Invoke(id);
        settingsPane.RevokeAllDevicesRequested += () => RevokeAllDevicesRequested?.Invoke();
        settingsPane.UnblockContactRequested += ConfirmUnblockContact;
        settingsPane.PreferencesChanged += ApplyAppearance;
        settingsPane.ChatWallpaperRequested += ShowChatWallpaperPicker;
        chatPane.ChatWallpaperRequested += async id => await ShowConversationWallpaperPickerAsync(id);
        chatPane.AttachedToVisualTree += (_, _) => PresentChatWallpaper();
        settingsPane.NotificationSettingsChanged += ApplyNotificationSettings;
        settingsPane.SoundSettingsChanged += ApplySoundSettings;
        settingsPane.DesktopBehaviorChanged += (closeToTray, launchAtStartup) => DesktopBehaviorChanged?.Invoke(closeToTray, launchAtStartup);
        settingsPane.OpenNotificationSettingsRequested += () => OpenNotificationSettings?.Invoke();
        settingsPane.LockModeRequested += mode => LockModeRequested?.Invoke(mode);
        settingsPane.ChangePinRequested += () => ChangePinRequested?.Invoke();
        settingsPane.FindableReader = ReadFindable;
        settingsPane.FindableRequested += findable => FindableRequested?.Invoke(findable);
        settingsPane.ScreenProtectionRequested += enabled => ScreenProtectionRequested?.Invoke(enabled);
        settingsPane.CleanMediaMetadataRequested += enabled => CleanMediaMetadataRequested?.Invoke(enabled);
        settingsPane.ShowAccountNameOnLockScreenRequested += enabled => ShowAccountNameOnLockScreenRequested?.Invoke(enabled);
        settingsPane.OnlineStatusVisibilityRequested += v => OnlineStatusVisibilityRequested?.Invoke(v);
        settingsPane.TypingIndicatorsRequested += on => TypingIndicatorsRequested?.Invoke(on);
        settingsPane.GroupTypingIndicatorsRequested += on => GroupTypingIndicatorsRequested?.Invoke(on);
        settingsPane.EditProfileRequested += () => EditProfileRequested?.Invoke();
        settingsPane.LocalProfileDisplayNameRequested += name => LocalProfileDisplayNameRequested?.Invoke(name);
        settingsPane.LocalProfileAvatarRequested += () => LocalProfileAvatarRequested?.Invoke();
        settingsPane.LocalProfileAvatarRemoveRequested += () => LocalProfileAvatarRemoveRequested?.Invoke();
        settingsPane.DownloadVerificationRequested += enabled => DownloadVerificationRequested?.Invoke(enabled);
        settingsPane.SetNotificationsAvailable(AccountAvailability.CanSendMessages);
        settingsPane.ClearDownloadsRequested += ConfirmClearDownloads;
    }

    private void ApplySavedSyncState(WorkspaceSnapshot next)
    {
        int activeDevices = next.Devices.Count(d => !d.PendingRemoval && !d.AwaitingOwnerAdmission);
        bool currentAdmitted = !next.Devices.Any(d => d.IsCurrentDevice && d.AwaitingOwnerAdmission);
        chatPane.SetSavedSyncState(next.SyncEnabled && currentAdmitted, activeDevices);
    }

    public void LoadSnapshot(WorkspaceSnapshot next)
    {
        if (draftSession is not null) throw new InvalidOperationException("Close this workspace before changing accounts.");
        inactiveTabs.Clear();
        snapshot = next;
        ApplySavedSyncState(next);
        conversations.Clear();
        conversations.AddRange(next.Conversations);
        friends.Clear();
        friends.AddRange(next.Friends);

        selectedConversationId = null;
        selectedFriendId = null;
        selectedSetting = null;
        viewingArchived = false;
        compactDetailOpen = false;
        inspectorOpen = false;
        drafts.Clear();
        draftRevisions.Clear();
        foreach (var chat in conversations)
        {
            if (chat.Draft.Length > 0) drafts[chat.Id] = chat.Draft;
            draftRevisions[chat.Id] = chat.DraftRevision;
        }
        scrolls.Clear();
        CancelHistoryOpen();
        historyCache.Clear();

        RefreshList();
        ProjectLayout();
    }

    public void SetPreferences(double scale, bool enterToSend, bool motion, string? nextTheme = null)
    {
        if (scale != textScale || nextTheme is not null && theme != nextTheme) inactiveTabs.Clear();
        textScale = scale;
        enterSends = enterToSend;
        reduceMotion = motion;
        if (nextTheme is not null)
        {
            theme = UiTheme.Normalize(nextTheme);
            UiTheme.Apply(theme);
            ApplyCompactTabState(route, null, 0);
        }
        chatPane.ApplyPreferences(scale, enterToSend);
        UpdateMotionPreference();
        RefreshList();
        if (this.IsAttachedToVisualTree()) UiTextScale.Apply(this, scale);
        PresentChatWallpaper();
    }

    private async void ApplyAppearance(double scale, bool enterToSend, bool motion, string nextTheme)
    {
        if (closed) return;
        SetPreferences(scale, enterToSend, motion, nextTheme);
        if (localVault is not { } vault) return;

        pendingAppearance = new AppearancePreferences((int)Math.Round(scale * 100), enterToSend, motion, UiTheme.Normalize(nextTheme));
        if (appearanceWrite is not null) return;
        var write = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        appearanceWrite = write;
        bool saved = false;
        try
        {
            while (pendingAppearance is { } next)
            {
                pendingAppearance = null;
                try
                {
                    await Task.Run(() => vault.SaveAppearance(next));
                    saved = true;
                }
                catch (Exception e) when (e is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
                {
                    saved = false;
                }
            }
        }
        finally
        {
            appearanceWrite = null;
            write.TrySetResult(saved);
        }
        if (!saved && !closed) ShowLocalError("Couldn't save Appearance settings.");
    }

    private bool? ReadFindable()
    {
        var log = localVault?.LoadControlLog();
        return log is { Count: > 0 } ? ControlChainState.ReplayLog(log).DiscoveryMode == 0 : null;
    }

    internal void SetLocalWorkspace()
    {
        chatPane.SetLocalWorkspace();
        inspectorPane.SetLocalWorkspace();
        settingsPane.SetLocalWorkspace();
    }

    internal void RefreshPrivacy() => settingsPane.RefreshPrivacy();

    internal void SetPrivacyState(PrivacyPreferences privacy, bool configurable, bool downloadVerificationAvailable)
    {
        privacyMode = privacy.LockMode;
        privacyHasPin = privacy.HasPin;
        privacyProtectScreens = privacy.ProtectScreenContent;
        chatPane.SetCleanMediaMetadataPolicy(privacy.CleanMediaMetadata);
        settingsPane.SetPrivacyState(privacy, configurable, downloadVerificationAvailable);
        UpdateLockVisibility();
        if (route == AppRoute.Settings) RefreshList();
    }

    internal LocalProfile CurrentLocalProfile => settingsPane.CurrentLocalProfile;
    internal WorkspaceSnapshot CurrentSnapshot => snapshot;
    internal void SetLocalProfile(LocalProfile profile)
    {
        settingsPane.SetLocalProfile(profile);
        if (route == AppRoute.Settings) RefreshList();
    }
    internal void SetDeviceRemoved(bool removed) => settingsPane.SetDeviceRemoved(removed);

    // Shows Edit Profile or AvatarCropView as a dialog on PC or full-screen on Android.
    internal async Task<T> ShowProfileOverlayAsync<T>(Func<Action<T>, Action, Control> buildControl, Func<bool>? canDismiss = null)
    {
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var opener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        Control? previousChild = fullScreenOverlayScrim.IsVisible ? fullScreenOverlayCard.Child : null;
        Action? previousDismiss = fullScreenOverlayDismiss;
        bool completed = false;
        void Finish(T value)
        {
            if (completed) return;
            completed = true;
            fullScreenOverlayDismiss = previousDismiss;
            fullScreenOverlayCard.Child = previousChild;
            fullScreenOverlayScrim.IsVisible = previousChild is not null;
            ProjectLayout();
            if (opener is not null && (!OperatingSystem.IsAndroid() || opener is not TextBox))
                Dispatcher.UIThread.Post(() => opener.Focus(), DispatcherPriority.Loaded);
            tcs.TrySetResult(value);
        }
        T CancelValue() => typeof(T) == typeof(byte[]) ? (T)(object?)null!
            : typeof(T) == typeof(bool) ? (T)(object)false
            : default!;
        Control view = buildControl(result => Finish(result), () => Finish(CancelValue()));
        fullScreenOverlayCard.Child = view;
        fullScreenOverlayScrim.IsVisible = true;
        fullScreenOverlayDismiss = () =>
        {
            if (canDismiss?.Invoke() == false) return;
            Finish(CancelValue());
        };
        UiTextScale.Apply(view, textScale);
        ProjectLayout();
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(fullScreenOverlayCard.Child, view)) return;
            view.GetVisualDescendants().OfType<Control>().FirstOrDefault(control =>
                control is Button or TextBox or CheckBox && control.Focusable &&
                control.IsEffectivelyVisible && control.IsEffectivelyEnabled &&
                (!OperatingSystem.IsAndroid() || control is not TextBox))?.Focus();
        }, DispatcherPriority.Loaded);
        return await tcs.Task;
    }

    private bool AppLockEnabled => privacyMode == AppLockMode.Pin && privacyHasPin;

    private void UpdateLockVisibility()
    {
        railLockButton.IsVisible = AppLockEnabled;
        page.Lock.IsVisible = AppLockEnabled && route == AppRoute.Settings && !railContainer.IsVisible;
    }

    internal void SetNotificationSettings(bool enabled, bool sound, bool showPreview)
    {
        NotificationsEnabled = enabled;
        NotificationSoundEnabled = sound;
        NotificationShowPreview = showPreview;
        settingsPane.SetNotifications(enabled, sound, showPreview);
    }

    internal event Action<bool, bool>? DesktopBehaviorChanged;

    internal void SetDesktopBehavior(bool available, bool closeToTray, bool launchAtStartup) =>
        settingsPane.SetDesktopBehavior(available, closeToTray, launchAtStartup);

    internal void SetSoundSettings(bool callRingtone, bool callCues)
    {
        CallRingtoneEnabled = callRingtone;
        CallCuesEnabled = callCues;
        settingsPane.SetSoundSettings(callRingtone, callCues);
    }

    private void ApplySoundSettings(bool callRingtone, bool callCues)
    {
        if (closed) return;
        bool prevRing = CallRingtoneEnabled;
        bool prevCues = CallCuesEnabled;
        SetSoundSettings(callRingtone, callCues);
        if (localVault is not { } vault) return;
        try { vault.SaveSoundPreferences(new SoundPreferences(callRingtone, callCues)); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            SetSoundSettings(prevRing, prevCues);
            ShowLocalError("Couldn't save sound settings.");
        }
    }

    internal void SetNotificationPermissionState(bool required, bool granted)
    {
        notificationPermissionRequired = required;
        notificationPermissionGranted = granted;
        settingsPane.SetNotificationPermissionState(required, granted);
        if (route == AppRoute.Settings) RefreshList();
    }

    private async void ApplyNotificationSettings(bool enabled, bool sound, bool showPreview)
    {
        if (closed) return;
        bool previousEnabled = NotificationsEnabled;
        bool previousSound = NotificationSoundEnabled;
        bool previousPreview = NotificationShowPreview;
        if (enabled && !previousEnabled && notificationPermissionRequired && !notificationPermissionGranted &&
            RequestNotificationPermission is not null)
        {
            bool granted;
            try { granted = await RequestNotificationPermission(); }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or UnauthorizedAccessException)
            {
                granted = false;
            }
            if (closed) return;
            SetNotificationPermissionState(notificationPermissionRequired, granted);
            if (!granted)
            {
                SetNotificationSettings(previousEnabled, previousSound, previousPreview);
                if (route == AppRoute.Settings) RefreshList();
                ShowLocalError("Notifications need Android permission. Open system settings to allow them.");
                NotificationSettingsChanged?.Invoke();
                return;
            }
        }
        SetNotificationSettings(enabled, sound, showPreview);
        if (route == AppRoute.Settings) RefreshList();
        if (localVault is not { } vault)
        {
            NotificationSettingsChanged?.Invoke();
            return;
        }
        try { vault.SaveNotificationPreferences(new NotificationPreferences(enabled, sound, showPreview)); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            SetNotificationSettings(previousEnabled, previousSound, previousPreview);
            if (route == AppRoute.Settings) RefreshList();
            ShowLocalError("Couldn't save notification settings.");
        }
        NotificationSettingsChanged?.Invoke();
    }

    internal void SetPlatformMotionPreference(bool reduced)
    {
        platformReducedMotion = reduced;
        UpdateMotionPreference();
    }

    private void UpdateMotionPreference()
    {
        if (reduceMotion || platformReducedMotion)
        {
            StopNavigationMotion();
            sheetMotion?.Cancel();
        }
        chatPane.SetReducedMotion(reduceMotion || platformReducedMotion);
    }

    private void AnimateRoute(AppRoute previous, AppRoute next)
    {
        bool android = OperatingSystem.IsAndroid();
        double distance = android ? Math.Clamp(Bounds.Width * 0.06, 16, 32) : 0;
        double offset = (int)next > (int)previous ? distance : -distance;
        var duration = android ? MotionPrefs.TabSwap(MotionReduced) : MotionPrefs.RootSwap(MotionReduced);
        AnimateWorkspace(listContainer.IsVisible, detailContainer.IsVisible, offset, duration, android ? 1 : 0.92);
    }

    private void StopNavigationMotion()
    {
        chatSwipeBack?.Reset();
        ClearPageDrag();
        var motion = routeMotion;
        routeMotion = null;
        motion?.Cancel();
        ClearTouchMotion(ref touchListMotion);
        ClearTouchMotion(ref touchDetailMotion);
    }

    private static void ClearTouchMotion(ref (Control View, TranslateTransform Offset)? motion)
    {
        if (motion is not { } current) return;
        motion = null;
        current.Offset.Transitions = null;
        if (ReferenceEquals(current.View.RenderTransform, current.Offset)) current.View.RenderTransform = null;
    }

    private static void SettleTouchMotion(TranslateTransform offset, TimeSpan duration)
    {
        offset.Transitions = new Transitions
        {
            new DoubleTransition { Property = TranslateTransform.XProperty, Duration = duration, Easing = new CubicEaseOut() }
        };
        offset.X = 0;
    }

    private static void SlideTouchView(Control view, ref (Control View, TranslateTransform Offset)? motion,
        double offset, TimeSpan duration)
    {
        if (offset == 0) return;
        var transform = new TranslateTransform(offset, 0);
        view.RenderTransform = transform;
        motion = (view, transform);
        SettleTouchMotion(transform, duration);
    }

    private void AnimateWorkspace(bool list, bool detail, double offset, TimeSpan duration, double initialOpacity)
    {
        StopNavigationMotion();
        if (MotionReduced || closed || !this.IsAttachedToVisualTree() || duration == TimeSpan.Zero) return;

        if (OperatingSystem.IsAndroid())
        {
            if (list && listContainer.IsVisible && listContainer.Child is { } listView)
                SlideTouchView(listView, ref touchListMotion, offset, duration);
            if (detail && detailContainer.IsVisible && detailContainer.Child is { } detailView)
                SlideTouchView(detailView, ref touchDetailMotion, offset, duration);
            return;
        }

        AnimateDesktopWorkspace(list, detail, offset, duration, initialOpacity);
    }

    private async void AnimateDesktopWorkspace(bool list, bool detail, double offset, TimeSpan duration, double initialOpacity)
    {
        using var motion = new CancellationTokenSource();
        routeMotion = motion;
        try
        {
            await Task.WhenAll(
                list ? ViewMotion.EnterAsync(listContainer, duration, offset, initialOpacity: initialOpacity, cancellation: motion.Token) : Task.CompletedTask,
                detail ? ViewMotion.EnterAsync(detailContainer, duration, offset, initialOpacity: initialOpacity, cancellation: motion.Token) : Task.CompletedTask);
        }
        finally { if (ReferenceEquals(routeMotion, motion)) routeMotion = null; }
    }

    public void Navigate(AppRoute next) => Navigate(next, null);

    private void Navigate(AppRoute next, RootPage? incoming)
    {
        if (sheetScrim.IsVisible || route == next || ConfirmVoiceNavigation(() => Navigate(next)))
        {
            ClearPageDrag();
            return;
        }
        ClearChatSelection();
        ClearPageDrag(incoming);

        var previous = route;
        SaveCurrentChatState();
        if (incoming is not null)
        {
            pages.Children.Remove(page.View);
            RetainTab(previous, page);
            page = incoming;
        }
        route = next;
        viewingArchived = false;
        compactDetailOpen = false;
        inspectorOpen = false;
        selectedFriendId = null;
        if (next == AppRoute.Settings && selectedSetting is null && (Bounds.Width > 0 ? Bounds.Width : 1040) >= 760)
        {
            selectedSetting = SettingsSection.Account;
            settingsPane.ShowSection(selectedSetting.Value, snapshot, false, textScale, enterSends, reduceMotion, theme);
        }
        updatingSearch = true;
        searchBox.Text = "";
        page.Clear.IsVisible = false;
        updatingSearch = false;

        listHeading.Text = next switch
        {
            AppRoute.Messages => "Messages",
            AppRoute.Friends => "Friends",
            AppRoute.Settings => "Settings",
            _ => "Messages"
        };
        searchBox.PlaceholderText = next == AppRoute.Friends ? "Search friends" : "Search chats and friends";
        AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);

        RefreshList();
        ProjectLayout();
        if (incoming is null) AnimateRoute(previous, next);
    }

    public void Search(string query)
    {
        searchBox.Text = query;
        RefreshList();
    }

    public void WriteDraft(string text)
    {
        if (selectedConversationId is null) return;
        text = MessageText.Normalize(text);
        SaveDraft(selectedConversationId, text);
        var current = conversations.FirstOrDefault(c => c.Id == selectedConversationId);
        if (current is not null)
        {
            chatPane.LoadConversation(current, text, scrolls.GetValueOrDefault(current.Id), Compact);
            RefreshList();
        }
    }

    public void Select(string nameOrId) => SelectConversation(nameOrId);

    public void SelectConversation(string nameOrId, bool focusComposer = false)
    {
        var match = conversations.FirstOrDefault(c =>
            string.Equals(c.Id, nameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.DisplayName, nameOrId, StringComparison.OrdinalIgnoreCase));

        if (match is not null)
        {
            OpenConversation(match.Id, focusComposer);
            return;
        }

        var friend = friends.FirstOrDefault(f =>
            string.Equals(f.Id, nameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.DisplayName, nameOrId, StringComparison.OrdinalIgnoreCase));

        if (friend is not null)
        {
            OpenChatForFriend(friend.Id, focusComposer: false);
            return;
        }

        throw new ArgumentException($"No conversation or friend found for '{nameOrId}'.", nameof(nameOrId));
    }

    public void SelectFriend(string nameOrId)
    {
        var friend = friends.FirstOrDefault(f =>
            string.Equals(f.Id, nameOrId, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(f.DisplayName, nameOrId, StringComparison.OrdinalIgnoreCase))
            ?? throw new ArgumentException($"No friend found for '{nameOrId}'.", nameof(nameOrId));

        selectedFriendId = friend.Id;
        var chat = conversations.FirstOrDefault(c => c.ContactId == friend.Id);
        inspectorPane.ShowContact(friend, chat);
        OpenProfile();
    }

    public void SelectSettings(SettingsSection section)
    {
        bool entering = route == AppRoute.Settings && (selectedSetting != section || Compact && !compactDetailOpen);
        selectedSetting = section;
        compactDetailOpen = true;
        if (section == SettingsSection.Storage) RefreshStorageUsage();
        settingsPane.ShowSection(section, snapshot, Compact, textScale, enterSends, reduceMotion, theme);
        RefreshList();
        ProjectLayout();
        if (OperatingSystem.IsAndroid() && entering)
            AnimateWorkspace(list: false, detail: true, Compact ? 24 : 12, MotionPrefs.DialogIn(false), 1);
    }

    public void OpenContactDetails()
    {
        if (ConfirmVoiceNavigation(OpenContactDetails)) return;
        if (selectedConversationId is null) return;
        var conv = conversations.FirstOrDefault(c => c.Id == selectedConversationId);
        if (conv is null) return;

        ShowConversationDetails(conv);
        OpenProfile();
    }

    private void ShowConversationDetails(ConversationEntry conv)
    {
        if (conv.IsGroup)
        {
            selectedFriendId = null;
            inspectorPane.ShowGroup(conv, friends, CurrentSnapshot.AccountId);
            return;
        }
        var friend = friends.FirstOrDefault(f => f.Id == conv.ContactId)
            ?? new FriendEntry(conv.ContactId, conv.DisplayName, conv.Handle, conv.Initial, conv.Trust, "", null, true, IsNewPerson: conv.IsNewPerson);

        selectedFriendId = friend.Id;
        inspectorPane.ShowContact(friend, conv, friends.Any(f => f.Id == friend.Id), fromChat: true);
    }

    private void OpenProfile()
    {
        if (inspectorOpen) return;
        profileOpener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        inspectorOpen = true;
        ProjectLayout();
        Dispatcher.UIThread.Post(() =>
        {
            if (inspectorOpen && !sheetScrim.IsVisible) inspectorPane.FocusCloseButton();
        });
    }

    private void CloseProfile()
    {
        if (!inspectorOpen) return;
        inspectorOpen = false;
        profileDismissal?.Reset();
        ProjectLayout();
        if (route != AppRoute.Friends) selectedFriendId = null;
        var opener = profileOpener;
        profileOpener = null;
        if (opener is not null) Dispatcher.UIThread.Post(() => opener.Focus());
    }

    public void Back() => TryBack();

    public bool TryBack() => TryBack(fromChatSwipe: false);

    private bool TryBack(bool fromChatSwipe)
    {
        if (callSurface.IsVisible) { MinimizeCall(); return true; }
        if (fullScreenOverlayScrim.IsVisible) { fullScreenOverlayDismiss?.Invoke(); return true; }
        if (sheetScrim.IsVisible) { CloseSheet(); return true; }
        if (mediaPlayerOverlay.IsVisible)
        {
            if (fullMediaQueuePanel.IsVisible) CloseMediaQueue();
            else CloseMediaPlayer();
            return true;
        }
        if (sharedScrim.IsVisible) { CloseSharedItems(); return true; }
        if (inspectorOpen) { CloseProfile(); return true; }
        if (selectedChats.Count > 0) { ClearChatSelection(); return true; }
        if (route == AppRoute.Messages && chatPane.CloseTransientSearch()) return true;
        if (route == AppRoute.Messages && chatPane.IsEditingMessage) { chatPane.CancelMessageEdit(); return true; }
        // Escape drops a reply first on desktop. Android Back keeps leaving the chat.
        if (!OperatingSystem.IsAndroid() && ChatVisible && chatPane.CancelReply()) return true;

        if (Compact && compactDetailOpen)
        {
            if (ConfirmVoiceNavigation(Back)) return true;
            SaveCurrentChatState();
            compactDetailOpen = false;
            if (route == AppRoute.Friends) inspectorOpen = false;
            ProjectLayout();
            if (OperatingSystem.IsAndroid() && !fromChatSwipe)
                AnimateWorkspace(list: true, detail: false, -24, MotionPrefs.DialogIn(false), 1);
            return true;
        }

        if (route == AppRoute.Messages && viewingArchived)
        {
            viewingArchived = false;
            listHeading.Text = "Messages";
            RefreshList();
            return true;
        }

        if (route != AppRoute.Messages) { Navigate(AppRoute.Messages); return true; }
        return false;
    }

    public void CloseSheet()
    {
        chatPane.ClearTouchActionTarget();
        sheetMotion?.Cancel();

        sheetScrim.IsVisible = false;
        sheetCard.Width = double.NaN;
        sheetCard.Background = InsetBrush;
        sheetCard.BorderBrush = StrokeBrush;
        sheetCard.BorderThickness = new Thickness(1);
        sheetCard.CornerRadius = new CornerRadius(14);
        sheetCard.Padding = new Thickness(22, 20);
        sheetCard.HorizontalAlignment = HorizontalAlignment.Center;
        sheetCard.VerticalAlignment = VerticalAlignment.Center;
        sheetCard.Margin = new Thickness(20);
        sheetCard.MaxWidth = 400;
        sheetActions.HorizontalAlignment = HorizontalAlignment.Right;
        sheetActions.Orientation = Orientation.Horizontal;
        sheetActions.Margin = new Thickness(0, 6, 0, 0);
        RemoveSheetHeader();
        sheetLayout.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        UpdateOverlayInteractivity();
        sheetTitle.Text = "";
        sheetBody.Children.Clear();
        sheetActions.Children.Clear();
        var opener = sheetOpener;
        sheetOpener = null;
        if (opener is not null && (!OperatingSystem.IsAndroid() || opener is not TextBox))
            Dispatcher.UIThread.Post(() => opener.Focus());
        QueueVisibleRead();
    }

    private void OpenConversation(string id, bool focusComposer)
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        if (selectedConversationId != id && ConfirmVoiceNavigation(() => OpenConversation(id, focusComposer))) return;
        bool entering = selectedConversationId != id || route != AppRoute.Messages || Compact && !compactDetailOpen;
        bool refreshList = !OperatingSystem.IsAndroid() || route != AppRoute.Messages;
        SaveCurrentChatState();
        CancelHistoryOpen();
        readInCurrentWindow.Clear();
        if (selectedConversationId is { } previousId && previousId != id)
        {
            int previousIndex = conversations.FindIndex(c => c.Id == previousId);
            if (previousIndex >= 0)
            {
                var previous = conversations[previousIndex];
                if (previous.Messages.Count > 0 &&
                    historyCache.TryGetValue(previousId, out var priorCache) &&
                    WindowAroundAnchor(previous, scrolls.GetValueOrDefault(previousId)?.MessageId) is { } cachedWindow)
                    StoreHistoryCache(previousId, cachedWindow, priorCache.Latest, priorCache.Revision, priorCache.MutationStamp);
                if (previous.Messages.Count > 1)
                    conversations[previousIndex] = previous with { Messages = [previous.Messages[^1]] };
            }
        }
        int index = conversations.FindIndex(c => c.Id == id);
        if (closed || index < 0) return;
        bool loadFirstUnread = entering && !scrolls.ContainsKey(id) && conversations[index].UnreadCount > 0;
        var conv = conversations[index];
        HistoryCacheEntry? candidate = null;
        var savedPosition = scrolls.GetValueOrDefault(conv.Id);
        if (localVault is not null)
        {
            bool haveCache = historyCache.TryGetValue(id, out var cacheEntry);
            bool anchorCovered = savedPosition?.MessageId is not { } anchorId ||
                haveCache && cacheEntry!.Window.Messages.Any(message => message.Id == anchorId);
            if (!loadFirstUnread && haveCache && anchorCovered &&
                cacheEntry!.MutationStamp >= 0 && (cacheEntry.MutationStamp & 1) == 0 &&
                localVault.MutationStamp == cacheEntry.MutationStamp &&
                CacheMatchesLatest(cacheEntry, conv.Messages))
            {
                candidate = cacheEntry;
                conv = conv with
                {
                    Messages = cacheEntry.Window.Messages,
                    HasOlderMessages = cacheEntry.Window.HasOlder,
                    HasNewerMessages = cacheEntry.Window.HasNewer
                };
            }
            else
                conv = conv with { HasOlderMessages = false, HasNewerMessages = false };
            conversations[index] = conv;
        }
        selectedConversationId = conv.Id;
        compactDetailOpen = true;
        if (route != AppRoute.Messages)
        {
            route = AppRoute.Messages;
            listHeading.Text = viewingArchived ? "Archived" : "Messages";
            searchBox.PlaceholderText = "Search chats and friends";
            AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);
        }

        if (localVault is null && conv.UnreadCount > 0)
        {
            conversations[index] = conv with { UnreadCount = 0 };
            conv = conversations[index];
            refreshList = true;
        }

        string draft = drafts.GetValueOrDefault(conv.Id, "");
        var scroll = savedPosition;
        if (scroll is { MessageId: { } savedId } && !conv.Messages.Any(m => m.Id == savedId)) scroll = null;
        chatPane.LoadConversation(conv, draft, scroll, Compact);
        if (entering)
        {
            CancelWallpaperPicker();
            RefreshConversationWallpaper();
        }
        if (localVault is { } vault)
        {
            var cancellation = new CancellationTokenSource();
            historyOpenCancellation = cancellation;
            _ = LoadOpenedConversationAsync(vault, id, loadFirstUnread, savedPosition, cancellation, candidate);
        }
        if (inspectorOpen)
        {
            if (conv.IsSelfConversation) CloseProfile();
            else ShowConversationDetails(conv);
        }

        if (refreshList) RefreshList(selectionOnly: true);
        ProjectLayout();
        if (entering)
        {
            double offset = OperatingSystem.IsAndroid() ? 16 : 0;
            AnimateWorkspace(list: false, detail: true, offset, MotionPrefs.Focus(MotionReduced), 0.97);
        }

        if (focusComposer)
        {
            Dispatcher.UIThread.Post(() => chatPane.FocusComposer(), DispatcherPriority.Loaded);
        }
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("chat-switch-dispatch-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()));
        if (TopLevel.GetTopLevel(this) is { } top)
            top.RequestAnimationFrame(_ => PerformanceTrace.Record("chat-switch-frame-request-us",
                PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp())));
#endif
    }

    private bool reopeningChat;

    private async void OpenChatForFriend(string friendId, bool focusComposer)
    {
        if (reopeningChat) return;
        var friend = friends.FirstOrDefault(f => f.Id == friendId);
        if (closed || friend is null) return;
        var existing = conversations.FirstOrDefault(c => c.ContactId == friend.Id && !c.IsArchived);
        if(localVault is null) existing??=conversations.FirstOrDefault(c=>c.ContactId==friend.Id);
        if (existing is null && localVault is { } vault)
        {
            reopeningChat = true;
            try
            {
                byte[] peer = Convert.FromHexString(friend.Id);
                if (!vault.ReopenLocalConversationForPeer(peer)) vault.OpenDirectChat(peer, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                await RefreshLocalWorkspaceAsync();
                if (closed) return;
                existing = conversations.FirstOrDefault(c => c.ContactId == friend.Id && !c.IsArchived);
            }
            catch (Exception ex) when (ex is ArgumentException or FormatException or IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (!closed) ShowLocalError("Couldn't open this chat.");
                return;
            }
            finally { reopeningChat = false; }
            if (existing is null) return;
        }
        if (existing is null)
        {
            existing = new ConversationEntry(
                friend.Id, friend.DisplayName, friend.Handle, friend.Initial,
                "", "", 0, false, false, false, friend.Trust, null, [], PeerAccountId: friend.Id, IsNewPerson: friend.IsNewPerson);
            conversations.Add(existing);
        }
        inspectorOpen = false;
        OpenConversation(existing.Id, focusComposer);
    }

    private void SaveCurrentChatState()
    {
        chatPane.ClearFileThumbnails();
        if (selectedConversationId is null) return;
        SaveDraft(selectedConversationId, chatPane.CurrentDraft);
        scrolls[selectedConversationId] = chatPane.CaptureHistoryPosition();
    }

    private bool ConfirmVoiceNavigation(Action navigate)
    {
        if (!chatPane.HasVoiceComposer) return false;
        if (sheetScrim.IsVisible || voiceNavigation is not null) return true;

        var stay = new Button { Content = "Stay" };
        stay.Click += (_, _) => CloseSheet();
        var stop = new Button { Content = "Save draft and switch" };
        stop.Classes.Add("primary");
        stop.Click += (_, _) =>
        {
            CloseSheet();
            voiceNavigation = navigate;
            VoiceComposerStopRequested?.Invoke();
        };
        ShowSheet("Leave this recording?", new TextBlock
        {
            Text = "Stop recording and keep the voice note as a draft in this chat.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        }, stay, stop);
        return true;
    }

    internal void CompleteVoiceNavigation()
    {
        var navigate = voiceNavigation;
        voiceNavigation = null;
        if (navigate is null) return;
        ClearVoiceComposer();
        navigate();
    }

    internal void CancelVoiceNavigation() => voiceNavigation = null;

    private bool CanShowAddFriend => localVault is null || AccountAvailability.CanInviteContacts && serviceAuthenticated;

    // Says why the Add friend button is missing while the account cannot use it.
    private string? AddFriendNote => CanShowAddFriend || !AccountAvailability.CanInviteContacts ? null
        : sessionExpired && signInNeeded ? "Sign in to add friends." : "Adding friends needs a connection.";

    private RootPage CreateRootPage(AppRoute target)
    {
        var listHeading = new TextBlock
        {
            Text = target.ToString(), FontSize = 22, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center
        };
        var items = new AvaloniaList<ListRow>();
        var listRows = CreateRowList(items);
        Button HeaderAction(string label, string icon, bool visible)
        {
            var button = new Button
            {
                IsVisible = visible,
                Padding = new Thickness(11, 7),
                MinHeight = OperatingSystem.IsAndroid() ? 48 : 36,
                Content = new StackPanel
                {
                    Orientation = Orientation.Horizontal, Spacing = 6,
                    Children =
                    {
                        Icons.Stroke(icon, 15, PrimaryBrush),
                        new TextBlock
                        {
                            Text = label, FontSize = 13, FontWeight = FontWeight.Medium,
                            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center
                        }
                    }
                }
            };
            button.Classes.Add("secondary");
            AutomationProperties.SetName(button, label);
            return button;
        }

        var addFriendButton = HeaderAction("Add friend", Icons.UserPlus, false);
        addFriendButton.Click += (_, _) => ShowAddFriendSheet();


        var lockNowTopButton = new Button
        {
            IsVisible = false,
            Padding = new Thickness(11, 7),
            MinHeight = OperatingSystem.IsAndroid() ? 48 : 36,
            Content = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                Children =
                {
                    Icons.Stroke(Icons.Lock, 14, SecondaryBrush),
                    new TextBlock { Text = "Lock now", FontSize = 13, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center }
                }
            }
        };
        lockNowTopButton.Classes.Add("secondary");
        AutomationProperties.SetName(lockNowTopButton, "Lock now");
        ToolTip.SetTip(lockNowTopButton, "Lock now (Ctrl+Shift+L)");
        lockNowTopButton.Click += (_, _) => LockRequested?.Invoke();

        var listHeaderGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"),
            Margin = new Thickness(16, 16, 16, 10)
        };
        listHeaderGrid.Children.Add(listHeading);
        var newGroupButton = HeaderAction("New group", Icons.Friends, target == AppRoute.Messages);
        newGroupButton.Click += (_, _) => ShowNewGroupSheet();
        var headerActionHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Children = { newGroupButton, addFriendButton, lockNowTopButton } };
        Grid.SetColumn(headerActionHost, 1);
        listHeaderGrid.Children.Add(headerActionHost);

        // Obsidian search bar
        var searchBox = new TextBox
        {
            PlaceholderText = "Search chats and friends",
            VerticalContentAlignment = VerticalAlignment.Center
        };
        searchBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(searchBox, "Search chats and friends");

        searchBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape && !string.IsNullOrEmpty(searchBox.Text))
            {
                searchBox.Text = "";
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
            {
                if (listSearchQueued || page.State?.Term != searchBox.Text?.Trim()) RefreshList(searchOnly: true);
                e.Handled = FocusFirstRow();
            }
            else if (e.Key == Key.Enter && !OperatingSystem.IsAndroid() && !string.IsNullOrWhiteSpace(searchBox.Text))
                e.Handled = OpenFirstSearchResult();
        };

        var clearSearchButton = new Button
        {
            IsVisible = false,
            Width = OperatingSystem.IsAndroid() ? 44 : 26,
            Height = OperatingSystem.IsAndroid() ? 44 : 26,
            Content = Icons.Stroke(Icons.Close, 13, SecondaryBrush)
        };
        clearSearchButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(clearSearchButton, "Clear search");
        clearSearchButton.Click += (_, _) =>
        {
            searchBox.Text = "";
            searchBox.Focus();
        };

        var searchInner = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            ColumnSpacing = 8,
            Children =
            {
                Icons.Stroke(Icons.Search, 15, MutedBrush),
                searchBox,
                clearSearchButton
            }
        };
        Grid.SetColumn(searchBox, 1);
        Grid.SetColumn(clearSearchButton, 2);

        var searchFrame = new Border
        {
            Background = RaisedBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            MinHeight = 40,
            Padding = new Thickness(11, 4),
            Margin = new Thickness(0),
            Child = searchInner
        };
        var searchRow = new Grid
        {
            Margin = new Thickness(16, 0, 16, 8),
            Children = { searchFrame }
        };
        searchBox.TextChanged += (_, _) =>
        {
            clearSearchButton.IsVisible = !string.IsNullOrEmpty(searchBox.Text);
            if (!updatingSearch && searchBox == page.Search) QueueListSearch();
        };
        searchBox.GotFocus += (_, _) => searchFrame.BorderBrush = StrongBorderBrush;
        searchBox.LostFocus += (_, _) => searchFrame.BorderBrush = StrokeBrush;

        var listScroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = listRows
        };

        var listGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,Auto,*"),
            Children = { listHeaderGrid, searchRow, listScroll }
        };
        Grid.SetRow(searchRow, 1);
        Grid.SetRow(listScroll, 2);
        searchRow.IsVisible = target != AppRoute.Settings;
        addFriendButton.IsVisible = target == AppRoute.Friends && CanShowAddFriend;
        lockNowTopButton.IsVisible = target == AppRoute.Settings && AppLockEnabled && !railContainer.IsVisible;
        if (target == AppRoute.Friends) searchBox.PlaceholderText = "Search friends";
        AutomationProperties.SetName(searchBox, searchBox.PlaceholderText);
        return new RootPage(listGrid, listScroll, listRows, items, listHeading, addFriendButton, newGroupButton, lockNowTopButton, searchRow, searchBox, clearSearchButton);
    }

    private void QueueListSearch()
    {
        if (string.IsNullOrWhiteSpace(searchBox.Text))
        {
            RefreshList(searchOnly: true);
            return;
        }
        if (listSearchQueued) return;
        listSearchQueued = true;
        int version = listSearchVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (version != listSearchVersion) return;
            if (!closed) RefreshList(searchOnly: true);
            else listSearchQueued = false;
        }, DispatcherPriority.Background);
    }

    private void RefreshList(bool searchOnly = false, bool selectionOnly = false)
    {
        if (searchOnly && !changingChats) ClearChatSelection();
        listSearchQueued = false;
        listSearchVersion++;
        UpdateUnreadBadges();
        string term = route == AppRoute.Settings ? "" : searchBox.Text?.Trim() ?? "";
        if (selectionOnly && RefreshSelectedRows(term)) return;
        PopulatePage(page, route, term, searchOnly);
    }

    private bool RefreshSelectedRows(string term)
    {
        var state = page.State;
        if (route != AppRoute.Messages || state is null || state.Route != route || state.Term != term) return false;
        string? previous = state.Selected;
        string? selected = selectedConversationId;
        if (selected is null || !state.ChatIndex.ContainsKey(selected)) return false;
        if (previous is not null && !state.ChatIndex.ContainsKey(previous)) return false;
        if (conversations.Count != state.Chats.Length) return false;

        string?[] ids = previous == selected ? [selected] : [previous, selected];
        foreach (string? id in ids)
        {
            if (id is null) continue;
            int index = state.ChatIndex[id];
            if (conversations[index].Id != id || state.Chats[index].HasActivity != HasVisibleActivity(conversations[index])) return false;
        }
        foreach (string? id in ids)
        {
            if (id is null) continue;
            int index = state.ChatIndex[id];
            var chat = conversations[index];
            var entry = ReadChat(chat);
            state.Chats[index] = entry;
            if (!page.ChatRows.TryGetValue(id, out var current)) continue;
            var key = (entry, IsActiveChat(id), term.Length > 0);
            if (current.Row.Key.Equals(key)) continue;
            var target = page;
            var replacement = new ListRow(id, chat.DisplayName, key, () => CreateChatRow(target, chat, term.Length > 0));
            target.Items[current.Index] = replacement;
            target.ChatRows[id] = (replacement, current.Index);
        }
        page.State = state with { Selected = OperatingSystem.IsAndroid() ? null : selected };
        return true;
    }

    private void PopulatePage(RootPage target, AppRoute destination, string term, bool searchOnly = false)
    {
        var previous = target.State;
        var listState = searchOnly && previous?.Route == destination
            ? previous with { Term = term }
            : ReadListState(destination, term);
        if (previous is not null && listState.Matches(previous)) return;
        if (target == page && previous is not null && UpdateChangedChatRows(previous, listState)) return;
        target.State = listState;
        foreach (var row in RealizedRowButtons(target.Rows)) row.ContextMenu?.Close();
        string? focused = FocusedRowId(target);

        var rows = destination switch
        {
            AppRoute.Settings => SettingsRows(),
            AppRoute.Friends => FriendRows(listState),
            _ => MessageRows(target, listState)
        };
        SyncRows(target.Items, rows);
        target.ChatRows.Clear();
        for (int i = 0; i < target.Items.Count; i++)
        {
            var row = target.Items[i];
            if (row.Key is ValueTuple<ChatListEntry, bool, bool>) target.ChatRows[row.Id] = (row, i);
        }
        target.Names = rows.Where(row => row.Name is not null).Select(row => row.Name!).ToList();
        if (previous is not null && previous.Term != term) target.Scroll.Offset = default;
        if (focused is not null && target == page && FocusedRowId(target) != focused)
            FocusRow(rows.FindIndex(row => row.Id == focused));
    }

    private bool UpdateChangedChatRows(ListState previous, ListState next)
    {
        if (previous.Route != AppRoute.Messages || next.Route != AppRoute.Messages ||
            previous.Term.Length != 0 || next.Term.Length != 0 || previous.Archived != next.Archived ||
            previous.TextScale != next.TextScale || !previous.Friends.SequenceEqual(next.Friends) ||
            previous.Chats.Length != next.Chats.Length) return false;
        for (int i = 0; i < next.Chats.Length; i++)
        {
            var before = previous.Chats[i];
            var after = next.Chats[i];
            if (before.Id != after.Id || before.Pinned != after.Pinned || before.Archived != after.Archived ||
                before.HasActivity != after.HasActivity || before.IsSelf != after.IsSelf) return false;
        }
        for (int i = 0; i < next.Chats.Length; i++)
        {
            var chat = next.Chats[i];
            bool selectionChanged = previous.Selected != next.Selected &&
                (chat.Id == previous.Selected || chat.Id == next.Selected);
            if (previous.Chats[i] == chat && !selectionChanged) continue;
            if (!page.ChatRows.TryGetValue(chat.Id, out var row)) continue;
            var conversation = conversations[i];
            var replacement = new ListRow(chat.Id, chat.Name, (chat, IsActiveChat(chat.Id), false),
                () => CreateChatRow(page, conversation, false));
            page.Items[row.Index] = replacement;
            page.ChatRows[chat.Id] = (replacement, row.Index);
        }
        page.State = next;
        return true;
    }

    private sealed record ChatListEntry(string Id, string ContactId, string Name, string Handle, string Initial,
        string? ProfileName, string Time, string Preview, int Unread, FriendTrustState Trust,
        bool Pinned, bool Archived, bool Muted, bool HasActivity, bool HasDraft, bool IsSelf, bool IsGroup, bool IsNewPerson);

    private sealed record ListState(AppRoute Route, string Term, double TextScale, bool Archived, string? Selected,
        string? Account, string? Notifications, ChatListEntry[] Chats, FriendEntry[] Friends,
        bool HasFriends, string? AddFriendNote)
    {
        public Dictionary<string, int> ChatIndex { get; } = Chats
            .Select((chat, index) => (chat.Id, index))
            .ToDictionary(item => item.Id, item => item.index, StringComparer.Ordinal);
        public int[] ChatOrder { get; } = Enumerable.Range(0, Chats.Length)
            .OrderByDescending(index => Chats[index].IsSelf)
            .ThenByDescending(index => Chats[index].Pinned)
            .ToArray();

        public bool Matches(ListState other) =>
            Term == other.Term && Route == other.Route && TextScale == other.TextScale && Archived == other.Archived &&
            Selected == other.Selected && Account == other.Account && Notifications == other.Notifications &&
            HasFriends == other.HasFriends && Chats.SequenceEqual(other.Chats) &&
            Friends.SequenceEqual(other.Friends) && AddFriendNote == other.AddFriendNote;
    }

    private ListState ReadListState(AppRoute route, string term)
    {
        bool desktop = !OperatingSystem.IsAndroid();
        if (route == AppRoute.Settings)
        {
            return new ListState(route, term, textScale, false, desktop ? selectedSetting?.ToString() : null,
                snapshot.AccountHandle, NotificationSettingsStatus(), [], [], false, null);
        }
        if (route == AppRoute.Friends)
        {
            return new ListState(route, term, textScale, false, desktop ? selectedFriendId : null,
                null, null, [], [.. friends], friends.Count > 0, AddFriendNote);
        }

        return new ListState(route, term, textScale, viewingArchived, desktop ? selectedConversationId : null,
            null, null, [.. conversations.Select(ReadChat)], [.. friends], friends.Count > 0, null);
    }

    private ChatListEntry ReadChat(ConversationEntry chat)
    {
        string draft = drafts.GetValueOrDefault(chat.Id, "");
        bool hasDraft = draft.Length > 0 || chat.StagedFiles.Count > 0;
        return new ChatListEntry(chat.Id, chat.ContactId, chat.DisplayName, chat.Handle, chat.Initial,
            chat.ProfileName, chat.LastTime, ChatRowPreview(chat, draft), chat.UnreadCount, chat.Trust,
            chat.IsPinned, chat.IsArchived, chat.IsMuted, HasVisibleActivity(chat), hasDraft, chat.IsSelfConversation, chat.IsGroup,
            chat.IsNewPerson);
    }

    private bool HasVisibleActivity(ConversationEntry chat) =>
        chat.IsSelfConversation || chat.IsGroup || chat.Messages.Count > 0 || chat.StagedFiles.Count > 0 ||
        drafts.GetValueOrDefault(chat.Id, "").Length > 0;

    private List<ListRow> MessageRows(RootPage target, ListState state)
    {
        var rows = new List<ListRow>();
        string term = state.Term;
        bool searching = term.Length > 0;
        if (!searching)
        {
            int archivedCount = state.Chats.Count(c => c.Archived);
            if (viewingArchived)
                rows.Add(new ListRow("back", null, 0, () => CreateUtilityRow(Icons.ChevronLeft, "Back to Messages", null, () => ShowArchived(false))));
            else if (archivedCount > 0)
                rows.Add(new ListRow("archived", null, archivedCount,
                    () => CreateUtilityRow(Icons.Archive, "Archived", archivedCount.ToString(), () => ShowArchived(true))));
        }

        var chats = state.ChatOrder.Select(index => state.Chats[index])
            .Where(chat => searching ? NameMatches(term, chat.Name, chat.ProfileName, chat.Handle)
                : chat.Archived == state.Archived && chat.HasActivity)
            .ToList();
        if (searching && chats.Count > 0) rows.Add(new ListRow("chats", null, 0, () => GroupLabel("Chats")));
        foreach (var entry in chats)
        {
            var key = (entry, IsActiveChat(entry.Id), searching);
            if (target.ChatRows.TryGetValue(entry.Id, out var existing) && existing.Row.Key.Equals(key))
            {
                rows.Add(existing.Row);
                continue;
            }
            var chat = conversations[state.ChatIndex[entry.Id]];
            rows.Add(new ListRow(chat.Id, chat.DisplayName, key,
                () => CreateChatRow(target, chat, showArchivedTag: searching)));
        }

        if (searching)
        {
            var listed = chats.Select(chat => chat.ContactId).ToHashSet(StringComparer.Ordinal);
            var others = SortedFriends(term).Where(f => !listed.Contains(f.Id)).ToList();
            if (others.Count > 0) rows.Add(new ListRow("friends", null, 0, () => GroupLabel("Friends")));
            foreach (var friend in others) rows.Add(FriendRow(friend));
            if (chats.Count == 0 && others.Count == 0) rows.Add(EmptyRow("No results"));
        }
        else if (chats.Count == 0)
        {
            if (viewingArchived) rows.Add(EmptyRow("No archived chats"));
            else if (friends.Count > 0) rows.Add(EmptyRow("Start a conversation"));
            else rows.Add(new ListRow("empty", null, "No chats yet", () =>
            {
                var goFriends = new Button { Content = "Go to Friends", HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 6, 0, 0) };
                goFriends.Classes.Add("secondary");
                goFriends.Click += (_, _) => Navigate(AppRoute.Friends);
                return ListEmptyMessage("No chats yet", null, goFriends);
            }));
        }
        return rows;
    }

    private void ShowArchived(bool archived)
    {
        viewingArchived = archived;
        listHeading.Text = archived ? "Archived" : "Messages";
        if (route == AppRoute.Messages) page.NewGroup.IsVisible = !archived;
        RefreshList();
    }

    private bool IsActiveChat(string id) => !OperatingSystem.IsAndroid() && id == selectedConversationId;

    private bool IsActiveFriend(string id) => !OperatingSystem.IsAndroid() && route == AppRoute.Friends && id == selectedFriendId;

    private static ListRow EmptyRow(string title, string? subtitle = null) =>
        new("empty", null, (title, subtitle), () => ListEmptyMessage(title, subtitle));

    private ListRow FriendRow(FriendEntry friend) =>
        new(friend.Id, friend.DisplayName, (friend, IsActiveFriend(friend.Id)), () => CreateFriendRow(friend));

    private static bool NameMatches(string term, string name, string? profileName, string handle) =>
        name.Contains(term, StringComparison.OrdinalIgnoreCase) ||
        profileName?.Contains(term, StringComparison.OrdinalIgnoreCase) == true ||
        handle.Contains(term, StringComparison.OrdinalIgnoreCase);

    private IEnumerable<FriendEntry> SortedFriends(string term) => friends
        .Where(f => term.Length == 0 || NameMatches(term, f.DisplayName, f.ProfileName, f.Handle))
        .OrderBy(f => f.DisplayName, StringComparer.OrdinalIgnoreCase);

    private List<ListRow> FriendRows(ListState state)
    {
        var rows = SortedFriends(state.Term).Select(FriendRow).ToList();
        if (rows.Count == 0)
            rows.Add(state.Term.Length > 0 ? EmptyRow("No results") : EmptyRow("No friends yet", state.AddFriendNote));
        else if (state.Term.Length == 0 && state.AddFriendNote is { } note)
            rows.Insert(0, new ListRow("note", null, note, () => new TextBlock
            {
                Text = note, FontSize = 12.5, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(18, 4, 16, 8)
            }));
        return rows;
    }

    private string FormatAccountSidebarSubtitle()
    {
        if (string.IsNullOrWhiteSpace(snapshot.AccountHandle)) return "Not signed in";
        if (localVault is not null)
        {
            var lp = settingsPane.CurrentLocalProfile;
            if (lp.Visibility != Yinwyr.Core.Storage.ProfileVisibility.Nobody)
            {
                string name = string.IsNullOrWhiteSpace(lp.DisplayNameOverride)
                    ? (string.IsNullOrWhiteSpace(snapshot.AccountDisplayName) ? snapshot.AccountHandle : snapshot.AccountDisplayName)
                    : lp.DisplayNameOverride;
                return name;
            }
        }
        return snapshot.AccountHandle;
    }

    private List<ListRow> SettingsRows()
    {
        var sections = new List<(SettingsSection Section, string Icon, string Subtitle)>
        {
            (SettingsSection.Account, Icons.Key, FormatAccountSidebarSubtitle()),
            (SettingsSection.Privacy, Icons.ShieldCheck, ""),
            (SettingsSection.Devices, Icons.Devices, ""),
            (SettingsSection.Appearance, Icons.Sliders, ""),
            (SettingsSection.Storage, Icons.Storage, ""),
            (SettingsSection.About, Icons.Info, "")
        };
        if (NotificationSettingsStatus() is { } status)
            sections.Insert(2, (SettingsSection.Notifications, Icons.Bell, status));

        return sections.Select(item =>
        {
            bool active = !OperatingSystem.IsAndroid() && selectedSetting == item.Section;
            return new ListRow(item.Section.ToString(), SettingsPane.SectionTitle(item.Section), (item.Subtitle, active),
                () => CreateSettingsRow(item.Section, item.Icon, item.Subtitle, active));
        }).ToList();
    }

    private Button CreateSettingsRow(SettingsSection section, string icon, string subtitle, bool active)
    {
        bool touch = OperatingSystem.IsAndroid();
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(touch ? "Auto,*" : "3,Auto,*"),
            ColumnSpacing = 12,
            Margin = new Thickness(8, 8, 12, 8)
        };

        if (!touch) grid.Children.Add(new Border
        {
            Width = 3,
            Height = 20,
            CornerRadius = new CornerRadius(2),
            Background = active ? PrimaryBrush : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        });

        var iconView = Icons.Stroke(icon, 18, active ? PrimaryBrush : SecondaryBrush);
        Grid.SetColumn(iconView, touch ? 0 : 1);
        grid.Children.Add(iconView);

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = SettingsPane.SectionTitle(section), FontSize = 14.5, FontWeight = active ? FontWeight.SemiBold : FontWeight.Medium, Foreground = PrimaryBrush },
                new TextBlock { Text = subtitle, IsVisible = subtitle.Length > 0, FontSize = 12, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        Grid.SetColumn(textStack, touch ? 1 : 2);
        grid.Children.Add(textStack);

        var btn = new Button { Content = grid, MinHeight = 52, Margin = new Thickness(8, 1) };
        btn.Classes.Add("list-row");
        if (active) btn.Classes.Add("active");
        if (touch) btn.Classes.Add("touch-chat-row");
        AutomationProperties.SetName(btn, subtitle.Length == 0 ? SettingsPane.SectionTitle(section) : $"{SettingsPane.SectionTitle(section)}, {subtitle}");
        btn.Click += (_, _) => SelectSettings(section);
        AttachListRowKeyboard(btn, section.ToString());
        return btn;
    }

    private string? NotificationSettingsStatus()
    {
        if (!settingsPane.NotificationsAvailable) return null;
        if (!NotificationsEnabled) return "Off";
        if (notificationPermissionRequired && !notificationPermissionGranted) return "Blocked";
        return NotificationSoundEnabled ? "On · sound" : "On";
    }

    private void UpdateDraftPreview(string id, string text)
    {
        if (route != AppRoute.Messages || closed) return;
        var state = page.State;
        if (state is null || state.Route != AppRoute.Messages || !state.ChatIndex.TryGetValue(id, out int index) ||
            index >= conversations.Count || conversations[index].Id != id)
        {
            RefreshList();
            return;
        }
        var chat = conversations[index];
        var entry = ReadChat(chat);
        if (state.Chats[index].HasActivity != entry.HasActivity)
        {
            RefreshList();
            return;
        }
        state.Chats[index] = entry;
        if (page.ChatRows.TryGetValue(id, out var row)) row.Row.Key = (entry, IsActiveChat(id), state.Term.Length > 0);
        if (!page.Drafts.TryGetValue(id, out var preview)) return;
        SetDraftPreview(preview, chat, text);
    }

    private static void SetDraftPreview(TextBlock preview, ConversationEntry chat, string text)
    {
        preview.Text = ChatRowPreview(chat, text);
        preview.Foreground = text.Length > 0 || chat.StagedFiles.Count > 0 ? Palette.Draft
            : chat.Trust == FriendTrustState.IdentityChanged ? WarningText : SecondaryBrush;
    }

    // Says which previews are yours. Skipped when the loaded window doesn't reach the newest message.
    private static string OwnPreview(ConversationEntry chat) =>
        !chat.IsSelfConversation && !chat.HasNewerMessages && chat.Messages.Count > 0 &&
        chat.Messages[^1] is { IsOwn: true, IsWithdrawn: false }
            ? $"You: {chat.LastPreview}" : chat.LastPreview;

    private static string ChatRowPreview(ConversationEntry chat, string draft) =>
        draft.Length > 0 ? $"Draft: {ChatPane.TextExcerpt(draft)}" : chat.StagedFiles.Count switch
        {
            0 => string.IsNullOrEmpty(chat.LastPreview)
                ? chat.IsSelfConversation ? "Private notes and saved messages" : "No messages yet"
                : OwnPreview(chat),
            1 => "Draft · 1 attachment",
            _ => $"Draft · {chat.StagedFiles.Count} attachments"
        };

    private Button CreateChatRow(RootPage target, ConversationEntry c, bool showArchivedTag)
    {
        bool active = IsActiveChat(c.Id);
        string draft = drafts.GetValueOrDefault(c.Id, "");
        bool hasDraft = draft.Length > 0 || c.StagedFiles.Count > 0;

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions(OperatingSystem.IsAndroid() ? "3,46,*" : "3,40,*"),
            ColumnSpacing = 12,
            Margin = OperatingSystem.IsAndroid() ? new Thickness(4, 10, 12, 10) : new Thickness(4, 12, 12, 12)
        };

        grid.Children.Add(new Border
        {
            Width = 3,
            Height = 22,
            CornerRadius = new CornerRadius(2),
            Background = active ? PrimaryBrush : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        });

        var avatar = new Border
        {
            Width = OperatingSystem.IsAndroid() ? 46 : 40,
            Height = OperatingSystem.IsAndroid() ? 46 : 40,
            CornerRadius = new CornerRadius(OperatingSystem.IsAndroid() ? 23 : 20),
            Background = c.IsSelfConversation ? Palette.Avatar : AvatarVisual.Background(c.ContactId),
            BorderBrush = active ? Palette.SelectedBorder : Palette.AvatarBorder,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = c.IsSelfConversation
                ? Icons.Stroke(Icons.Bookmark, OperatingSystem.IsAndroid() ? 19 : 17, PrimaryBrush)
                : new TextBlock
                {
                    Text = c.Initial,
                    FontSize = OperatingSystem.IsAndroid() ? 16 : 15,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = AvatarVisual.Foreground(c.ContactId),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
        };
        Grid.SetColumn(avatar, 1);
        grid.Children.Add(avatar);

        var topRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (c.IsPinned && !c.IsSelfConversation) topRight.Children.Add(Icons.Stroke(Icons.Pin, 15, SecondaryBrush));
        if (c.IsNewPerson)
        {
            topRight.Children.Add(new Border
            {
                Background = PrimaryBrush,
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Child = new TextBlock { Text = "New", FontSize = 10.5, Foreground = CanvasBrush, FontWeight = FontWeight.SemiBold }
            });
        }
        if (c.IsArchived && showArchivedTag)
        {
            topRight.Children.Add(new Border
            {
                Background = InsetBrush,
                BorderBrush = StrokeBrush,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(5, 1),
                Child = new TextBlock { Text = "Archived", FontSize = 10.5, Foreground = SecondaryBrush }
            });
        }
        if (!string.IsNullOrEmpty(c.LastTime))
        {
            topRight.Children.Add(new TextBlock
            {
                Text = c.LastTime,
                FontSize = OperatingSystem.IsAndroid() ? 12.5 : 12,
                Foreground = c.UnreadCount > 0 ? PrimaryBrush : MutedBrush,
                VerticalAlignment = VerticalAlignment.Center
            });
        }

        var topLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        var name = new TextBlock
        {
            Text = c.DisplayName,
            FontSize = OperatingSystem.IsAndroid() ? 16 : 15,
            FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };
        if (c.IsGroup)
        {
            var groupIcon = Icons.Stroke(Icons.Friends, 15, SecondaryBrush);
            groupIcon.Name = "GroupRowIcon";
            groupIcon.IsHitTestVisible = false;
            Grid.SetColumn(name, 1);
            topLine.Children.Add(new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 5,
                Children = { groupIcon, name }
            });
        }
        else topLine.Children.Add(name);
        Grid.SetColumn(topRight, 1);
        topLine.Children.Add(topRight);

        var previewText = new TextBlock
        {
            Text = ChatRowPreview(c, draft),
            FontSize = OperatingSystem.IsAndroid() ? 13.5 : 13,
            Foreground = hasDraft ? Palette.Draft : (c.Trust == FriendTrustState.IdentityChanged ? WarningText : SecondaryBrush),
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center
        };

        previewText.AttachedToVisualTree += (_, _) =>
        {
            target.Drafts[c.Id] = previewText;
            SetDraftPreview(previewText, c, drafts.GetValueOrDefault(c.Id, ""));
        };
        previewText.DetachedFromVisualTree += (_, _) =>
        {
            if (target.Drafts.TryGetValue(c.Id, out var current) && ReferenceEquals(current, previewText))
                target.Drafts.Remove(c.Id);
        };
        var bottomRight = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
        if (c.IsMuted) bottomRight.Children.Add(Icons.Stroke(Icons.BellOff, 16, SecondaryBrush));
        if (c.UnreadCount > 0)
        {
            bottomRight.Children.Add(new Border
            {
                Background = c.IsMuted ? SelectedBrush : PrimaryBrush,
                CornerRadius = new CornerRadius(999),
                MinWidth = OperatingSystem.IsAndroid() ? 22 : 20,
                Height = OperatingSystem.IsAndroid() ? 22 : 20,
                Padding = new Thickness(6, 0),
                Child = new TextBlock
                {
                    Text = c.UnreadCount.ToString(),
                    FontSize = OperatingSystem.IsAndroid() ? 12 : 11,
                    FontWeight = FontWeight.Bold,
                    Foreground = c.IsMuted ? PrimaryBrush : CanvasBrush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }

        var bottomLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        bottomLine.Children.Add(previewText);
        Grid.SetColumn(bottomRight, 1);
        bottomLine.Children.Add(bottomRight);

        var textColumn = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center, Children = { topLine, bottomLine } };
        Grid.SetColumn(textColumn, 2);
        grid.Children.Add(textColumn);

        var btn = new Button { Content = grid, MinHeight = OperatingSystem.IsAndroid() ? 74 : 72, Margin = OperatingSystem.IsAndroid() ? new Thickness(8, 1) : new Thickness(8, 2) };
        btn.Classes.Add("list-row");
        if (active) btn.Classes.Add("active");
        string rowName = c.IsGroup ? $"{c.DisplayName}, group chat" : c.DisplayName;
        AutomationProperties.SetName(btn, c.UnreadCount > 0 ? $"{rowName}, {c.UnreadCount} unread" : rowName);
        btn.Click += (_, _) =>
        {
            if (selectedChats.Count != 0) ToggleChatSelection(c.Id);
            else OpenConversation(c.Id, focusComposer: false);
        };
        if (OperatingSystem.IsAndroid())
        {
            btn.Classes.Add("touch-chat-row");
            btn.Classes.Set("active", selectedChats.Contains(c.Id));
            if (!c.IsSelfConversation) BindChatRowActions(btn, c.Id);
            return btn;
        }
        AttachListRowKeyboard(btn, c.Id);
        if (c.IsSelfConversation) return btn;

        // Built lazily on first right-click/context request so large chat lists don't allocate menus per row.
        btn.ContextRequested += (_, _) => btn.ContextMenu ??= BuildChatRowMenu(c);

        return btn;
    }

    private ContextMenu BuildChatRowMenu(ConversationEntry c)
    {
        var menu = new ContextMenu();
        var pendingIcons = new List<(MenuItem Item, string Icon)>();
        MenuItem ActionItem(string header, string icon)
        {
            var item = new MenuItem { Header = header };
            pendingIcons.Add((item, icon));
            return item;
        }
        var pinItem = ActionItem(c.IsPinned ? "Unpin chat" : "Pin chat", c.IsPinned ? Icons.Unpin : Icons.Pin);
        pinItem.Click += (_, _) => TogglePin(c.Id);
        var muteItem = ActionItem(c.IsMuted ? "Unmute notifications" : "Mute notifications", c.IsMuted ? Icons.Bell : Icons.BellOff);
        muteItem.Click += (_, _) => ToggleMute(c.Id);
        var archiveItem = ActionItem(c.IsArchived ? "Unarchive chat" : "Archive chat", c.IsArchived ? Icons.Unarchive : Icons.Archive);
        archiveItem.Click += (_, _) => ToggleArchive(c.Id);
        var detailsItem = ActionItem(c.IsGroup ? "Group details" : "Contact details", Icons.User);
        detailsItem.Click += (_, _) => OpenConversationProfile(c.Id);
        var deleteItem = ActionItem(c.IsGroup ? "Clear history" : "Delete chat", Icons.Trash);
        deleteItem.Classes.Add("danger");
        deleteItem.Click += (_, _) => ConfirmDeleteChat(c);

        menu.Items.Add(pinItem);
        menu.Items.Add(muteItem);
        if (c.UnreadCount > 0)
        {
            var readItem = ActionItem("Mark as read", Icons.CheckDouble);
            readItem.Click += (_, _) => MarkChatRead(c.Id);
            menu.Items.Add(readItem);
        }
        menu.Items.Add(archiveItem);
        menu.Items.Add(detailsItem);
        menu.Items.Add(new Separator());
        menu.Items.Add(deleteItem);
        menu.Opening += (_, _) =>
        {
            foreach (var (item, icon) in pendingIcons)
                item.Icon ??= Icons.Stroke(icon, 17, SecondaryBrush);
        };
        return menu;
    }

    private Button CreateFriendRow(FriendEntry f)
    {
        bool active = IsActiveFriend(f.Id);
        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("3,38,*,Auto"),
            ColumnSpacing = 11,
            Margin = new Thickness(6, 9, 12, 9)
        };

        grid.Children.Add(new Border
        {
            Width = 3,
            Height = 20,
            CornerRadius = new CornerRadius(2),
            Background = active ? PrimaryBrush : Brushes.Transparent,
            VerticalAlignment = VerticalAlignment.Center
        });

        var avatar = new Border
        {
            Width = 38,
            Height = 38,
            CornerRadius = new CornerRadius(19),
            Background = AvatarVisual.Background(f.Id),
            BorderBrush = active ? Palette.SelectedBorder : Palette.AvatarBorder,
            BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = f.Initial,
                FontSize = 14.5,
                FontWeight = FontWeight.SemiBold,
                Foreground = AvatarVisual.Foreground(f.Id),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            }
        };
        Grid.SetColumn(avatar, 1);
        grid.Children.Add(avatar);

        var textStack = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = f.DisplayName, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = $"@{f.Handle}", FontSize = 12.5, Foreground = MutedBrush, TextTrimming = TextTrimming.CharacterEllipsis }
            }
        };
        Grid.SetColumn(textStack, 2);
        grid.Children.Add(textStack);

        Control statusGlyph = f.Trust switch
        {
            FriendTrustState.IdentityChanged => Icons.Stroke(Icons.ShieldAlert, 15, WarningText),
            FriendTrustState.Blocked => new TextBlock { Text = "Blocked", FontSize = 11.5, Foreground = MutedBrush, VerticalAlignment = VerticalAlignment.Center },
            _ => new Border { IsVisible = false }
        };
        Grid.SetColumn(statusGlyph, 3);
        grid.Children.Add(statusGlyph);

        var btn = new Button { Content = grid, MinHeight = 58, Margin = new Thickness(8, 2) };
        btn.Classes.Add("list-row");
        if (OperatingSystem.IsAndroid()) btn.Classes.Add("touch-chat-row");
        if (active) btn.Classes.Add("active");
        AutomationProperties.SetName(btn, $"{f.DisplayName}, @{f.Handle}");
        btn.Click += (_, _) =>
        {
            if (route == AppRoute.Messages) OpenChatForFriend(f.Id, focusComposer: !OperatingSystem.IsAndroid());
            else SelectFriend(f.Id);
        };
        AttachListRowKeyboard(btn, f.Id);
        return btn;
    }

    private static Button CreateUtilityRow(string iconData, string title, string? badge, Action onClick)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10, Margin = new Thickness(14, 10) };
        grid.Children.Add(Icons.Stroke(iconData, 16, SecondaryBrush));
        var label = new TextBlock { Text = title, FontSize = 14, FontWeight = FontWeight.Medium, Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);
        if (!string.IsNullOrEmpty(badge))
        {
            var badgePill = new Border
            {
                Background = RaisedBrush, BorderBrush = StrokeBrush, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999), Padding = new Thickness(8, 2),
                Child = new TextBlock { Text = badge, FontSize = 11.5, Foreground = SecondaryBrush }
            };
            Grid.SetColumn(badgePill, 2);
            grid.Children.Add(badgePill);
        }

        var btn = new Button { Content = grid, MinHeight = 38, Margin = new Thickness(8, 2, 8, 4) };
        btn.Classes.Add("list-row");
        AutomationProperties.SetName(btn, string.IsNullOrEmpty(badge) ? title : $"{title}, {badge}");
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private static TextBlock GroupLabel(string title) => new()
    {
        Text = title.ToUpperInvariant(), FontSize = 11, FontWeight = FontWeight.SemiBold,
        LetterSpacing = 0.9, Foreground = MutedBrush, Margin = new Thickness(18, 12, 16, 4)
    };

    private static StackPanel ListEmptyMessage(string title, string? subtitle, Control? action = null)
    {
        var stack = new StackPanel
        {
            Spacing = 6, Margin = new Thickness(24, 48, 24, 24), HorizontalAlignment = HorizontalAlignment.Center,
            Children = { new TextBlock { Text = title, FontSize = 14.5, FontWeight = FontWeight.Medium, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center } }
        };
        if (!string.IsNullOrWhiteSpace(subtitle))
        {
            stack.Children.Add(new TextBlock { Text = subtitle, FontSize = 12.5, LineHeight = 18, Foreground = MutedBrush, TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center });
        }
        if (action is not null) stack.Children.Add(action);
        return stack;
    }

    private async void TogglePin(string id) => await ChangeSettingsAsync(id, c => c with { IsPinned = !c.IsPinned, IsArchived = false });
    private async void ToggleMute(string id) => await ChangeSettingsAsync(id, c => c with { IsMuted = !c.IsMuted });
    private async void ToggleArchive(string id) => await ChangeSettingsAsync(id, c => c with { IsArchived = !c.IsArchived, IsPinned = false });

    public Task<bool> SetChatSettingsAsync(string id, bool pinned, bool muted, bool archived) =>
        ChangeSettingsAsync(id, c => c with { IsPinned = pinned && !archived, IsMuted = muted, IsArchived = archived });

    private async Task<bool> ChangeSettingsAsync(string id, Func<ConversationEntry, ConversationEntry> update)
    {
        if (closed || preferenceWrite is not null) return false;
        int idx = conversations.FindIndex(c => c.Id == id);
        if (idx < 0) return false;
        var previous = conversations[idx];
        var next = update(previous);
        if (next.IsArchived && next.IsPinned) next = next with { IsPinned = false };
        var vault = localVault;
        if (vault is not null)
        {
            preferenceWrite = Task.Run(() =>
            {
                try
                {
                    return previous.PeerAccountId is not null && vault.TryUpdateConversation(previous, next);
                }
                catch (Exception ex) when (ex is Microsoft.Data.Sqlite.SqliteException or IOException or InvalidOperationException)
                {
                    return false;
                }
            });
            bool saved = await preferenceWrite;
            preferenceWrite = null;
            if (closed || !ReferenceEquals(localVault, vault)) return false;
            if (!saved)
            {
                ShowLocalError("Couldn't save chat settings. Reopen YINWYR to check the current settings.");
                return false;
            }
            OwnerSyncQueued?.Invoke();
            idx = conversations.FindIndex(c => c.Id == id);
            if (idx < 0) return false;
        }
        conversations[idx] = conversations[idx] with
        {
            IsPinned = next.IsPinned, IsMuted = next.IsMuted, IsArchived = next.IsArchived
        };
        chatPane.RefreshConversationSettings(conversations[idx]);
        RefreshList();
        RefreshInspectorIfOpen(id);
        return true;
    }

    // Recoverable failures use a quiet inline banner instead of a modal sheet. It never takes
    // focus, is announced to screen readers, stays while hovered and hides on its own.
    // Confirmations and security warnings keep using ShowSheet.
    private void ShowLocalError(string message)
    {
        statusBannerText.Text = message;
        statusBanner.IsVisible = true;
        if (!reduceMotion && !platformReducedMotion)
            _ = ViewMotion.EnterAsync(statusBanner, MotionPrefs.DialogIn(false), y: 8);
        ScheduleStatusBannerHide(message);
    }

    private Border CreateStatusBanner()
    {
        var close = new Button
        {
            Width = OperatingSystem.IsAndroid() ? 44 : 32,
            Height = OperatingSystem.IsAndroid() ? 44 : 32,
            Content = Icons.Stroke(Icons.Close, 14, SecondaryBrush),
            VerticalAlignment = VerticalAlignment.Center
        };
        close.Classes.Add("icon-btn");
        AutomationProperties.SetName(close, "Dismiss");
        ToolTip.SetTip(close, "Dismiss");
        close.Click += (_, _) => HideStatusBanner();

        statusBannerText.TextWrapping = TextWrapping.Wrap;
        statusBannerText.FontSize = 13.5;
        statusBannerText.Foreground = PrimaryBrush;
        statusBannerText.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetLiveSetting(statusBannerText, AutomationLiveSetting.Polite);

        var layout = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 10 };
        // Neutral glyph: a few callers report success here too ("Nickname saved"), and the text
        // carries the meaning instead of colour.
        var icon = Icons.Stroke(Icons.Info, 16, SecondaryBrush);
        layout.Children.Add(icon);
        Grid.SetColumn(statusBannerText, 1);
        layout.Children.Add(statusBannerText);
        Grid.SetColumn(close, 2);
        layout.Children.Add(close);

        var banner = new Border
        {
            IsVisible = false,
            Background = RaisedBrush,
            BorderBrush = StrokeBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Padding = new Thickness(14, 6, 6, 6),
            MinHeight = 44,
            MaxWidth = 480,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            // Float above the composer and the bottom navigation instead of covering them.
            Margin = new Thickness(16, 0, 16, OperatingSystem.IsAndroid() ? 88 : 76),
            Child = layout
        };
        banner.PointerPressed += (_, e) => e.Handled = true;
        AutomationProperties.SetName(banner, "Status");
        return banner;
    }

    private async void ScheduleStatusBannerHide(string message)
    {
        statusBannerHide?.Cancel();
        using var hide = new CancellationTokenSource();
        statusBannerHide = hide;
        try
        {
            // Long enough to read: 5 s plus 60 ms per character, capped at 12 s.
            await Task.Delay(TimeSpan.FromMilliseconds(Math.Clamp(5000 + message.Length * 60, 5000, 12000)), hide.Token);
            while (statusBanner.IsPointerOver) await Task.Delay(500, hide.Token);
            statusBanner.IsVisible = false;
            statusBannerText.Text = "";
        }
        catch (OperationCanceledException) { }
        finally { if (ReferenceEquals(statusBannerHide, hide)) statusBannerHide = null; }
    }

    private void HideStatusBanner()
    {
        statusBannerHide?.Cancel();
        statusBanner.IsVisible = false;
        statusBannerText.Text = "";
    }

    private void RefreshInspectorIfOpen(string id)
    {
        if (!inspectorOpen) return;
        var conv = conversations.FirstOrDefault(c => c.Id == id);
        if (conv is null)
        {
            if (selectedConversationId == id) inspectorOpen = false;
            return;
        }
        if (conv.IsGroup)
        {
            if (selectedConversationId == id)
                inspectorPane.ShowGroup(conv, friends, CurrentSnapshot.AccountId);
            return;
        }
        if (selectedFriendId != conv.ContactId) return;
        var friend = friends.FirstOrDefault(f => f.Id == conv.ContactId);
        if (friend is not null) inspectorPane.ShowContact(friend, conv, fromChat: true);
    }

    private void ConfirmDeleteChat(ConversationEntry c) => ConfirmDeleteChats([c]);

    private void ConfirmDeleteChats(ConversationEntry[] chats)
    {
        if (chats.Length == 0 || chats.Any(c => c.IsSelfConversation)) return;
        int groups = chats.Count(c => c.IsGroup);
        int direct = chats.Length - groups;
        string delete = direct == 1 ? "1 chat" : $"{direct} chats";
        string clear = groups == 1 ? "1 group" : $"{groups} groups";
        string title = groups == 0 ? $"Delete {delete}?" : $"Clear history in {clear}?";
        if (direct > 0 && groups > 0) title = $"Delete {delete} and clear history in {clear}?";
        string detail = "Only on this device.";
        if (direct > 0) detail += " Direct chat drafts will be deleted.";
        if (groups > 0) detail += groups == 1 ? " You'll stay in the group." : " You'll stay in the groups.";
        var body = new TextBlock
        {
            Text = detail + " Queued messages may still be delivered.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        var confirm = new Button { Content = groups == 0 ? "Delete" : direct == 0 ? "Clear history" : "Delete and clear" };
        confirm.Classes.Add("danger");
        confirm.Click += async (_, _) =>
        {
            if (closed || workspaceBusy || !confirm.IsEnabled || chats.Any(c => !conversations.Any(x => x.Id == c.Id && x.Kind == c.Kind))) return;
            if (localVault is { } vault)
            {
                confirm.IsEnabled = false;
                cancel.IsEnabled = false;
                try
                {
                    bool flushed = await FlushDraftsAsync();
                    if (closed || !sheetBody.Children.Contains(body) || !ReferenceEquals(vault, localVault)) return;
                    var targets = chats.Select(c => (c.Id, c.Kind)).ToArray();
                    if (!flushed || !await Task.Run(() => vault.DeleteLocalChats(targets, DateTimeOffset.UtcNow.ToUnixTimeSeconds())))
                        throw new InvalidOperationException();
                    if (closed || !ReferenceEquals(vault, localVault)) return;
                    if (chats.Any(c => c.Id == selectedConversationId))
                    {
                        selectedConversationId = null;
                        chatPane.ClearPrivateText();
                        inspectorPane.ClearPrivateText();
                        inspectorOpen = false;
                        compactDetailOpen = false;
                    }
                    foreach (var chat in chats)
                    {
                        if (!chat.IsGroup) drafts.Remove(chat.Id);
                        scrolls.Remove(chat.Id);
                        historyCache.Remove(chat.Id);
                    }
                    ClearChatSelection();
                    CloseSheet();
                    await RefreshLocalWorkspaceAsync();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                {
                    if (!closed) ShowLocalError("Couldn't confirm that the chat was deleted. Check it before trying again.");
                }
                finally { confirm.IsEnabled = true; cancel.IsEnabled = true; }
                return;
            }
            foreach (var chat in chats)
            {
                if (chat.IsGroup)
                {
                    int index = conversations.FindIndex(x => x.Id == chat.Id);
                    conversations[index] = chat with { Messages = [], LastPreview = "", UnreadCount = 0 };
                }
                else
                {
                    conversations.RemoveAll(x => x.Id == chat.Id);
                    drafts.Remove(chat.Id);
                }
                scrolls.Remove(chat.Id);
                historyCache.Remove(chat.Id);
            }
            ClearChatSelection();
            if (chats.Any(c => c.Id == selectedConversationId))
            {
                selectedConversationId = null;
                chatPane.ClearPrivateText();
                inspectorPane.ClearPrivateText();
                inspectorOpen = false;
                compactDetailOpen = false;
            }
            CloseSheet();
            RefreshList();
            ProjectLayout();
        };
        ShowSheet(title, body, cancel, confirm);
        cancel.Focus();
    }

    private int storageUsageGeneration;

    private async void RefreshStorageUsage()
    {
        int generation = ++storageUsageGeneration;
        if (closed || localVault is not { } vault) return;
        try
        {
            var usage = await Task.Run(vault.ReadLocalStorageUsage);
            if (!closed && generation == storageUsageGeneration && ReferenceEquals(vault, localVault) &&
                route == AppRoute.Settings && selectedSetting == SettingsSection.Storage)
                settingsPane.SetStorageUsage(usage);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed && generation == storageUsageGeneration && ReferenceEquals(vault, localVault))
                settingsPane.SetStorageUsage(null);
        }
    }

    private async void ConfirmClearDownloads()
    {
        if (closed || workspaceBusy || localVault is not { } vault) return;
        LocalStorageUsage usage;
        try { usage = await Task.Run(vault.ReadLocalStorageUsage); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        { ShowLocalError("Couldn't read download usage."); return; }
        if (closed || workspaceBusy || !ReferenceEquals(vault, localVault) ||
            route != AppRoute.Settings || selectedSetting != SettingsSection.Storage) return;
        if (usage.DownloadCount == 0) { RefreshStorageUsage(); return; }
        var body = new TextBlock
        {
            Text = $"Remove cached files ({SettingsPane.FormatBytes(usage.DownloadBytes)}) from this device? " +
                "Messages and saved copies stay. Expired downloads may be unavailable later.",
            Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();
        var clear = new Button { Content = "Clear cached downloads" };
        clear.Classes.Add("danger");
        clear.Click += async (_, _) =>
        {
            if (closed || workspaceBusy || !ReferenceEquals(vault, localVault)) return;
            clear.IsEnabled = cancel.IsEnabled = false;
            try
            {
                if (!await Task.Run(() => vault.ClearDownloadedAttachments(usage.CacheRevision)))
                    throw new InvalidOperationException("Download list changed.");
                if (closed || !ReferenceEquals(vault, localVault)) return;
                if (sheetBody.Children.Contains(body)) CloseSheet();
                RefreshStorageUsage();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                RefreshStorageUsage();
                if (!closed) ShowLocalError("Couldn't clear downloads. Review the current list and try again.");
            }
            finally { clear.IsEnabled = cancel.IsEnabled = true; }
        };
        ShowSheet("Clear cached downloads?", body, cancel, clear);
    }

    private void SaveMessageToSaved(ConversationEntry chat, MessageEntry message)
    {
        if (closed || workspaceBusy || localVault is null || chat.IsSelfConversation || !message.CanSave) return;
        SaveMessageToSavedRequested?.Invoke(chat, message);
    }

    private void ShowForwardMessage(ConversationEntry source, MessageEntry message)
    {
        if (workspaceBusy || localVault is null || !message.CanForward) return;
        bool canSave = message.CanSave && !source.IsSelfConversation;
        var targets = conversations.Where(c => c.Id != source.Id && c.Kind == ConversationKind.Direct &&
                (c.Trust is FriendTrustState.Verified or FriendTrustState.Pinned) && c.PeerAccountId is not null)
            .OrderBy(c => c.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray();
        if (targets.Length == 0 && !canSave) { ShowLocalError("There is no other chat to forward to."); return; }

        const string savedDestinationId = "__saved_messages";
        bool android = OperatingSystem.IsAndroid();
        string title = targets.Length == 0 ? "Save message" : "Forward message";
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        Control previewContent = message.Attachment is { } attachment
            ? AttachmentPresentation.Row(attachment, PrimaryBrush, SecondaryBrush)
            : new TextBlock
            {
                Text = ChatPane.TextExcerpt(message.Body), FontSize = 15, LineHeight = 22, Foreground = PrimaryBrush,
                TextWrapping = TextWrapping.Wrap, MaxLines = 3, TextTrimming = TextTrimming.CharacterEllipsis
            };
        var previewRow = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10,
            Children =
            {
                new Border
                {
                    Width = 2.5, CornerRadius = new CornerRadius(1.5), Background = Palette.StrongBorder,
                    VerticalAlignment = VerticalAlignment.Stretch
                },
                previewContent
            }
        };
        Grid.SetColumn(previewContent, 1);
        var preview = new Border
        {
            Background = Palette.Inset, BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 9), IsHitTestVisible = false,
            Child = previewRow
        };
        var content = new StackPanel
        {
            Spacing = 10,
            Margin = android ? new Thickness(16, 0, 16, 12) : new Thickness(0)
        };
        content.Children.Add(preview);

        string? selectedDestinationId = null;
        var destinations = new AvaloniaList<ListRow>();
        var destinationList = CreateRowList(destinations);
        destinationList.Margin = new Thickness(0);
        var send = new Button { Content = "Forward", IsEnabled = false };
        send.Classes.Add("primary");
        void ShowSelection(Button row)
        {
            bool active = row.Tag is string id && id == selectedDestinationId;
            row.Classes.Set("active", active);
            if (row.Content is Grid { Children: [.., { } check] }) check.IsVisible = active;
        }
        void Select(string destinationId)
        {
            if (workspaceBusy) return;
            selectedDestinationId = destinationId;
            foreach (var row in RealizedRowButtons(destinationList)) ShowSelection(row);
            send.IsEnabled = true;
            if (destinationId == savedDestinationId)
            {
                send.Content = "Save to Saved messages";
                return;
            }
            // Keep the destination named action on one line even for long display names.
            string name = targets.First(destination => destination.Id == destinationId).DisplayName;
            send.Content = "Forward to " + (name.Length <= 24 ? name : string.Concat(name.AsSpan(0, 23), "…"));
        }
        ListRow DestinationRow(string destinationId, string name, string subtitle, string automationName, Func<Control> createAvatar) =>
            new(destinationId, name, (name, subtitle), () =>
            {
                var details = new StackPanel
                {
                    Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock { Text = name, FontSize = 15, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush,
                            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 },
                        new TextBlock { Text = subtitle, FontSize = 13, Foreground = SecondaryBrush,
                            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1 }
                    }
                };
                var check = Icons.Stroke(Icons.Check, 18, PrimaryBrush);
                Grid.SetColumn(details, 1);
                Grid.SetColumn(check, 2);
                var button = new Button
                {
                    Tag = destinationId, HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch, MinHeight = android ? 68 : 60,
                    Content = new Grid
                    {
                        ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12,
                        Margin = new Thickness(12, 10), Children = { createAvatar(), details, check }
                    }
                };
                button.Classes.Add("list-row");
                AutomationProperties.SetName(button, automationName);
                button.Click += (_, _) => Select(destinationId);
                ShowSelection(button);
                return button;
            });

        bool showSearch = targets.Length + (canSave ? 1 : 0) > 4;
        TextBox? filter = null;
        Button? clearFilter = null;
        if (showSearch)
        {
            filter = new TextBox
            {
                PlaceholderText = "Search contacts", Margin = new Thickness(0), IsUndoEnabled = false
            };
            filter.Classes.Add("obsidian-inner");
            AutomationProperties.SetName(filter, "Search contacts");
            TextInputOptions.SetShowSuggestions(filter, false);
            clearFilter = new Button
            {
                Width = 28, Height = 28, IsVisible = false,
                Content = Icons.Stroke(Icons.Close, 13, SecondaryBrush), Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), Padding = new Thickness(0)
            };
            clearFilter.Classes.Add("icon-btn");
            AutomationProperties.SetName(clearFilter, "Clear search");
            clearFilter.Click += (_, _) => { filter.Text = ""; filter.Focus(); };
            var filterGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8,
                Children = { Icons.Stroke(Icons.Search, 15, SecondaryBrush), filter, clearFilter }
            };
            Grid.SetColumn(filter, 1);
            Grid.SetColumn(clearFilter, 2);
            content.Children.Add(new Border
            {
                Background = Palette.Panel, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8), MinHeight = android ? 48 : 40, Padding = new Thickness(10, 5),
                Child = filterGrid
            });
        }

        content.Children.Add(destinationList);

        void RebuildDestinations()
        {
            string term = filter?.Text?.Trim() ?? "";
            bool Matches(string text) => text.Contains(term, StringComparison.OrdinalIgnoreCase);
            var rows = new List<ListRow>();
            if (canSave && Matches("Saved messages"))
                rows.Add(DestinationRow(savedDestinationId, "Saved messages", "Private conversation", "Saved messages destination", () => new Border
                {
                    Width = 40, Height = 40, CornerRadius = new CornerRadius(20),
                    Background = Palette.Inset, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                    Child = Icons.Stroke(Icons.Bookmark, 18, PrimaryBrush)
                }));
            var contacts = targets.Where(destination => Matches(destination.DisplayName) || Matches(destination.Handle)).ToArray();
            if (rows.Count > 0 && contacts.Length > 0)
                rows.Add(new("separator", null, "", () => new Border { Height = 1, Background = Palette.Divider, Margin = new Thickness(0, 4, 0, 2) }));
            if (targets.Length > 0) rows.Add(new("label", null, "", () => GroupLabel("Send to")));
            foreach (var destination in contacts)
                rows.Add(DestinationRow(destination.Id, destination.DisplayName, $"@{destination.Handle}", $"Forward to {destination.DisplayName}", () => new Border
                {
                    Width = 40, Height = 40, CornerRadius = new CornerRadius(20), Background = AvatarVisual.Background(destination.ContactId),
                    Child = new TextBlock
                    {
                        Text = destination.Initial, FontSize = 14, FontWeight = FontWeight.SemiBold,
                        Foreground = AvatarVisual.Foreground(destination.ContactId),
                        HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                    }
                }));
            if (targets.Length > 0 && contacts.Length == 0)
                rows.Add(new("empty", null, "", () => new TextBlock
                {
                    Text = "No contacts match this search.", FontSize = 13, Foreground = SecondaryBrush, Margin = new Thickness(12, 12)
                }));
            SyncRows(destinations, rows);
            if (clearFilter is not null) clearFilter.IsVisible = term.Length > 0;
        }
        if (filter is not null) filter.TextChanged += (_, _) => RebuildDestinations();
        RebuildDestinations();

        send.Click += (_, _) =>
        {
            if (closed || workspaceBusy || selectedDestinationId is null) return;
            if (selectedDestinationId == savedDestinationId)
            {
                CloseSheet();
                SaveMessageToSavedRequested?.Invoke(source, message);
                return;
            }
            var destination = targets.FirstOrDefault(chat => chat.Id == selectedDestinationId);
            if (destination?.PeerAccountId is null)
            {
                ShowLocalError("That chat is no longer available to forward to.");
                return;
            }
            CloseSheet();
            if (message.Attachment is { } forwardedAttachment)
                ForwardAttachmentRequested?.Invoke(destination.PeerAccountId, destination.Id, source.Id, message.Id, forwardedAttachment);
            else ForwardTextRequested?.Invoke(destination.PeerAccountId, destination.Id, source.Id, message.Id, message.Body);
        };

        if (!android)
        {
            ShowSheet(title, content, cancel, send);
            double width = Math.Clamp(Bounds.Width - 40, 360, 560);
            sheetCard.Width = width;
            sheetCard.MaxWidth = width;
            sheetCard.Background = Palette.Raised;
            sheetCard.Padding = new Thickness(24);
            return;
        }

        ShowFullSheet(title, content, send);
    }

    private void RemoveSheetHeader()
    {
        if (sheetHeader is null) return;
        sheetLayout.Children.Remove(sheetHeader);
        sheetHeader = null;
    }

    private void ShowLinkReview(IReadOnlyList<Uri> links)
    {
        if (links.Count is < 1 or > 8) return;
        var destination = new TextBlock { Text = links[0].AbsoluteUri, Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap };
        var body = new StackPanel { Spacing = 10 };
        if (links.Count > 1)
        {
            var choices = new ComboBox { ItemsSource = links.Select(u => u.AbsoluteUri).ToArray(), SelectedIndex = 0 };
            AutomationProperties.SetName(choices, "Link destination");
            choices.SelectionChanged += (_, _) =>
            {
                if (choices.SelectedIndex >= 0 && choices.SelectedIndex < links.Count)
                    destination.Text = links[choices.SelectedIndex].AbsoluteUri;
            };
            body.Children.Add(choices);
        }
        body.Children.Add(new ScrollViewer { MaxHeight = 160, Content = destination });
        body.Children.Add(new TextBlock
        {
            Text = "The app that opens this link and the website can see this visit.", Foreground = SecondaryBrush,
            TextWrapping = TextWrapping.Wrap
        });
        var error = new TextBlock { Foreground = Palette.ErrorText, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        AutomationProperties.SetLiveSetting(error, AutomationLiveSetting.Polite);
        body.Children.Add(error);
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();
        var open = new Button { Content = "Open link" };
        open.Classes.Add("primary");
        open.Click += async (_, _) =>
        {
            if (closed || !sheetBody.Children.Contains(body) || !MessageLinks.TryCreate(destination.Text ?? "", out var uri)) return;
            var launcher = TopLevel.GetTopLevel(this)?.Launcher;
            open.IsEnabled = false;
            error.IsVisible = false;
            bool launched = false;
            try { if (launcher is not null) launched = await launcher.LaunchUriAsync(uri); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or System.ComponentModel.Win32Exception) { }
            if (closed || !sheetBody.Children.Contains(body)) return;
            if (launched) CloseSheet();
            else
            {
                error.Text = "Couldn't open this link.";
                error.IsVisible = true;
                open.IsEnabled = true;
            }
        };
        ShowSheet("Review link", body, cancel, open);
        cancel.Focus();
    }

    private void ShowContactAlias(string friendId)
    {
        var friend = friends.FirstOrDefault(f => f.Id == friendId);
        if (friend is null || localVault is not { } vault || workspaceBusy) return;
        byte[] id;
        try { id = Convert.FromHexString(friendId); }
        catch (FormatException) { return; }
        var input = new TextBox
        {
            Text = friend.LocalAlias ?? "",
            MaxLength = 64,
            PlaceholderText = "Private nickname",
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Padding = new Thickness(12, 10, 4, 10),
            MinHeight = 42
        };
        AutomationProperties.SetName(input, "Private nickname");

        var saveCheck = new Button
        {
            Content = Icons.Stroke(Icons.Check, 17, Palette.Primary, 2.2),
            Width = 36,
            Height = 36,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 3, 0)
        };
        saveCheck.Classes.Add("icon-btn");
        AutomationProperties.SetName(saveCheck, "Save nickname");
        ToolTip.SetTip(saveCheck, "Save");

        var inputGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        inputGrid.Children.Add(input);
        Grid.SetColumn(saveCheck, 1);
        inputGrid.Children.Add(saveCheck);

        var inputFrame = new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Child = inputGrid
        };

        var help = new TextBlock
        {
            Text = "Only you see this nickname.",
            Foreground = MutedBrush,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap
        };
        var body = new StackPanel { Spacing = 8, Children = { inputFrame, help } };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();
        var reset = new Button { Content = "Remove nickname", IsVisible = friend.LocalAlias is not null };
        reset.Classes.Add("secondary");
        async Task SaveAlias(string? value)
        {
            if (closed || workspaceBusy || !ReferenceEquals(vault, localVault) || !EncryptedVault.TryNormalizeContactAlias(value, out _)) return;
            bool saved = false;
            try
            {
                saved = vault.SetContactAlias(id, value);
                if (!saved) throw new InvalidOperationException();
                CloseSheet();
                await RefreshLocalWorkspaceAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (!closed) ShowLocalError(saved ? "Nickname saved. Reopen YINWYR to refresh it." : "Couldn't save the private nickname.");
            }
        }
        input.TextChanged += (_, _) =>
        {
            saveCheck.IsEnabled = EncryptedVault.TryNormalizeContactAlias(input.Text, out _);
            help.Text = saveCheck.IsEnabled ? "Only you see this nickname."
                : "Use up to 64 characters without control characters.";
        };
        input.KeyDown += async (_, e) =>
        {
            if (e.Key == Avalonia.Input.Key.Enter && saveCheck.IsEnabled)
            {
                e.Handled = true;
                await SaveAlias(input.Text);
            }
        };
        saveCheck.Click += async (_, _) => await SaveAlias(input.Text);
        reset.Click += async (_, _) => await SaveAlias(null);
        ShowSheet("Private nickname", body, cancel, reset);
        input.Focus();
        input.CaretIndex = input.Text?.Length ?? 0;
    }

    private void ConfirmDeleteMessages(ConversationEntry chat, IReadOnlyList<string> ids)
    {
        if (localVault is not { } vault || selectedConversationId != chat.Id || ids.Count is < 1 or > 100) return;
        bool saved = chat.IsSelfConversation;
        var body = new TextBlock
        {
            Text = saved
                ? $"Removes {ids.Count} selected messages from Saved messages on this device."
                : $"Removes {ids.Count} selected messages from this device only. Messages already queued may still be delivered.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();
        var confirm = new Button { Content = saved ? "Delete" : "Delete for me" };
        confirm.Classes.Add("danger");
        confirm.Click += async (_, _) =>
        {
            if (closed || workspaceBusy || selectedConversationId != chat.Id || !ReferenceEquals(vault, localVault)) return;
            try
            {
                if (!vault.DeleteLocalMessages(chat.Id, ids, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                    throw new InvalidOperationException();
                chatPane.ClearMessageSelection();
                CloseSheet();
                await RefreshLocalWorkspaceAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (!closed) ShowLocalError("Couldn't confirm that the messages were deleted. Check the chat before trying again.");
            }
        };
        ShowSheet(saved ? "Delete saved messages?" : "Delete selected messages?", body, cancel, confirm);
        cancel.Focus();
    }

    private void ConfirmDeleteMessage(MessageEntry msg)
    {
        string? targetConversation = selectedConversationId;
        bool saved = conversations.FirstOrDefault(c => c.Id == targetConversation)?.IsSelfConversation == true;
        var body = new TextBlock
        {
            Text = saved
                ? "Removes this message from Saved messages on this device."
                : "Removes this message from this device only. A message already queued may still be delivered.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        var confirm = new Button { Content = "Delete" };
        confirm.Classes.Add("danger");
        confirm.Click += async (_, _) =>
        {
            if (!closed && !workspaceBusy && selectedConversationId == targetConversation && targetConversation is not null && localVault is { } vault)
            {
                try
                {
                    if (!vault.DeleteLocalMessage(targetConversation, msg.Id, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                        throw new InvalidOperationException();
                    CloseSheet();
                    await RefreshLocalWorkspaceAsync();
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
                {
                    if (!closed) ShowLocalError("Couldn't delete this message from this device.");
                }
                return;
            }
            if (!closed && localVault is null && selectedConversationId == targetConversation && targetConversation is not null)
            {
                int idx = conversations.FindIndex(c => c.Id == targetConversation && c.Messages.Contains(msg));
                if (idx >= 0)
                {
                    var old = conversations[idx];
                    var kept = old.Messages.Where(m => m.Id != msg.Id).ToList();
                    var last = kept.LastOrDefault();
                    conversations[idx] = old with { Messages = kept, LastPreview = last?.Body ?? "", LastTime = last?.Timestamp ?? "" };
                    chatPane.LoadConversation(conversations[idx], drafts.GetValueOrDefault(old.Id, ""), chatPane.CaptureHistoryPosition(), Compact);
                }
            }
            CloseSheet();
            RefreshList();
        };
        ShowSheet(saved ? "Delete saved message?" : "Delete message?", body, cancel, confirm);
        cancel.Focus();
    }

    private void ConfirmCopyMessage(MessageEntry msg)
    {
        if (msg.IsWithdrawn) return;
        var body = new TextBlock
        {
            Text = "Other apps and clipboard history on this device may keep text you copy.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        var copy = new Button { Content = "Copy" };
        copy.Classes.Add("primary");
        copy.Click += async (_, _) =>
        {
            if (closed || selectedConversationId is null ||
                !conversations.Any(c => c.Id == selectedConversationId && c.Messages.Contains(msg))) return;
            bool copied = await ClipboardText.TryCopyAsync(this, msg.Body);
            if (closed) return;
            CloseSheet();
            if (!copied) ShowLocalError(ClipboardText.Unavailable);
        };
        ShowSheet("Copy message?", body, cancel, copy);
    }


    private void ConfirmRemoveFriend(string friendId)
    {
        var friend = friends.FirstOrDefault(f => f.Id == friendId);
        if (friend is null) return;
        var body = new TextBlock
        {
            Text = "Removes them from your friends list on this device. Your chat stays and they can still message you.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        var remove = new Button { Content = "Remove" };
        remove.Classes.Add("danger");
        remove.Click += async (_, _) =>
        {
            if (localVault is not { } vault)
            {
                friends.RemoveAll(f => f.Id == friendId);
                if (selectedFriendId == friendId) { selectedFriendId = null; inspectorOpen = false; compactDetailOpen = false; }
                CloseSheet();
                RefreshList();
                ProjectLayout();
                return;
            }
            if (closed || workspaceBusy) return;
            byte[] id;
            try { id = Convert.FromHexString(friendId); }
            catch (FormatException) { return; }
            bool saved = false;
            try
            {
                saved = vault.SetContactFriend(id, false, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                if (!saved) throw new InvalidOperationException();
                CloseSheet();
                if (inspectorOpen && selectedFriendId == friendId) CloseProfile();
                await RefreshLocalWorkspaceAsync();
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            {
                if (!closed) ShowLocalError(saved ? "Friend removed. Reopen YINWYR to refresh it." : "Couldn't remove this friend.");
            }
        };
        ShowSheet($"Remove {friend.DisplayName}?", body, cancel, remove);
        cancel.Focus();
    }

    // Adding someone only changes the Friends list on this device, so it works offline and asks nothing.
    private async void AddFriend(string contactId)
    {
        if (closed || workspaceBusy || localVault is not { } vault) return;
        try
        {
            if (!vault.SetContactFriend(Convert.FromHexString(contactId), true, DateTimeOffset.UtcNow.ToUnixTimeSeconds()))
                throw new InvalidOperationException();
            await RefreshLocalWorkspaceAsync();
            if (conversations.FirstOrDefault(c => c.ContactId == contactId) is { } chat) RefreshInspectorIfOpen(chat.Id);
        }
        catch (Exception ex) when (ex is FormatException or IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed) ShowLocalError("Couldn't add this friend.");
        }
    }

    private void ConfirmBlockContact(string friendId)
    {
        if(localVault is not null && AccountAvailability.CanInviteContacts)
        {
            BlockContactRequested?.Invoke(friendId);return;
        }
        if (localVault is not null)
        {
            ShowLocalError("This action is not available yet.");
            return;
        }
        var friend = friends.FirstOrDefault(f => f.Id == friendId);
        if (friend is null) return;
        var body = new TextBlock
        {
            Text = "New messages and requests will be blocked on this device. Existing chats stay.",
            FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        };
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();

        var block = new Button { Content = "Block" };
        block.Classes.Add("danger");
        block.Click += (_, _) =>
        {
            int fi = friends.FindIndex(f => f.Id == friendId);
            if (fi >= 0) friends[fi] = friends[fi] with { Trust = FriendTrustState.Blocked };
            int ci = conversations.FindIndex(c => c.ContactId == friendId);
            if (ci >= 0) conversations[ci] = conversations[ci] with { Trust = FriendTrustState.Blocked };
            CloseSheet();
            RefreshList();
            if (ci >= 0 && selectedConversationId == conversations[ci].Id)
            {
                chatPane.LoadConversation(conversations[ci], drafts.GetValueOrDefault(conversations[ci].Id, ""), chatPane.CaptureHistoryPosition(), Compact);
            }
            if (ci >= 0) RefreshInspectorIfOpen(conversations[ci].Id);
        };
        ShowSheet($"Block {friend.DisplayName}?", body, cancel, block);
        cancel.Focus();
    }

    private void ConfirmUnblockContact(string friendId)
    {
        if (localVault is not null && serviceAuthenticated && AccountAvailability.CanInviteContacts)
        {
            UnblockContactRequested?.Invoke(friendId); return;
        }
        if (localVault is not null)
        {
            ShowLocalError("This action is not available yet.");
            return;
        }
        int fi = friends.FindIndex(f => f.Id == friendId);
        if (fi < 0) return;
        friends[fi] = friends[fi] with { Trust = FriendTrustState.Verified };
        int ci = conversations.FindIndex(c => c.ContactId == friendId);
        if (ci >= 0) conversations[ci] = conversations[ci] with { Trust = FriendTrustState.Verified };
        RefreshList();
        if (ci >= 0 && selectedConversationId == conversations[ci].Id)
        {
            chatPane.LoadConversation(conversations[ci], drafts.GetValueOrDefault(conversations[ci].Id, ""), chatPane.CaptureHistoryPosition(), Compact);
        }
        if (ci >= 0) RefreshInspectorIfOpen(conversations[ci].Id);
    }

    private void ShowTouchActions(Control body)
    {
        var handle = new Border
        {
            Height = 24, Background = Brushes.Transparent,
            Child = new Border { Width = 34, Height = 3, CornerRadius = new CornerRadius(2),
                Background = StrongBorderBrush, HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center }
        };
        BindTouchSheetDismissal(handle);
        var content = new StackPanel { Children = { handle, body } };
        ShowSheet("", content, bottom: true, []);
    }

    private void ShowSheet(string title, Control body, params Button[] buttons) =>
        ShowSheet(title, body, bottom: false, buttons);

    private void ShowSheet(string title, Control body, bool bottom, Button[] buttons)
    {
        if (!sheetScrim.IsVisible)
            sheetOpener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;

        sheetTitle.Text = title;
        sheetTitle.IsVisible = title.Length > 0;
        sheetCard.Height = double.NaN;
        sheetCard.MaxWidth = bottom ? double.PositiveInfinity : 400;
        SetSheetHeight(bottom);
        sheetCard.HorizontalAlignment = bottom ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
        sheetCard.VerticalAlignment = bottom ? VerticalAlignment.Bottom : VerticalAlignment.Center;
        sheetCard.Margin = bottom ? new Thickness(0) : new Thickness(20);
        sheetCard.Padding = bottom ? new Thickness(10, 0, 10, 6) : new Thickness(22, 20);
        sheetCard.CornerRadius = bottom ? new CornerRadius(16, 16, 0, 0) : new CornerRadius(14);
        sheetCard.Width = double.NaN;
        sheetCard.Background = InsetBrush;
        sheetCard.BorderBrush = StrokeBrush;
        sheetCard.BorderThickness = new Thickness(1);
        sheetActions.HorizontalAlignment = HorizontalAlignment.Right;
        sheetActions.Orientation = Orientation.Horizontal;
        sheetActions.Margin = new Thickness(0, 6, 0, 0);
        RemoveSheetHeader();
        sheetLayout.RowDefinitions = new RowDefinitions("Auto,Auto,Auto");
        sheetScrim.Background = bottom ? Brushes.Transparent : Palette.Scrim;
        sheetBody.Children.Clear();
        sheetBody.Children.Add(body);
        sheetActions.Children.Clear();
        sheetActions.IsVisible = buttons.Length > 0;
        foreach (var btn in buttons)
        {
            btn.MinHeight = 44;
            btn.VerticalAlignment = VerticalAlignment.Center;
            sheetActions.Children.Add(btn);
        }
        sheetScrim.IsVisible = true;
        UpdateOverlayInteractivity();
        if (buttons.Length > 0) buttons[0].Focus();
        else if (bottom)
        {
            sheetCard.Focusable = true;
            sheetCard.Focus();
        }
        UiTextScale.Apply(sheetCard, textScale);
        if (!reduceMotion && !platformReducedMotion) AnimateSheet(bottom);
    }

    private async void AnimateSheet(bool bottom)
    {
        sheetMotion?.Cancel();
        using var motion = new CancellationTokenSource();
        sheetMotion = motion;
        try { await ViewMotion.EnterAsync(sheetCard, MotionPrefs.DialogIn(false), y: bottom ? 28 : 4, cancellation: motion.Token); }
        finally { if (ReferenceEquals(sheetMotion, motion)) sheetMotion = null; }
    }

    private Button CreateNavButton(AppRoute targetRoute, string labelText, string iconData, bool vertical)
    {
        bool desktopTab = !vertical && !OperatingSystem.IsAndroid();
        bool compactTab = !vertical;
        SolidColorBrush? labelBrush = compactTab ? new SolidColorBrush(Palette.Secondary.Color) : null;
        SolidColorBrush? iconBrush = compactTab ? new SolidColorBrush(Palette.Secondary.Color) : null;
        var icon = Icons.Stroke(iconData, desktopTab ? 17 : 23, iconBrush ?? SecondaryBrush);
        var label = new TextBlock
        {
            Text = labelText, IsVisible = !vertical, FontSize = desktopTab ? 13 : 12, FontWeight = FontWeight.Medium,
            Foreground = labelBrush ?? SecondaryBrush, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        var stack = new StackPanel
        {
            Orientation = desktopTab ? Orientation.Horizontal : Orientation.Vertical,
            Spacing = desktopTab ? 7 : 3, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { targetRoute == AppRoute.Messages ? WithUnreadBadge(icon, desktopTab) : icon, label }
        };
        var btn = new Button
        {
            Content = stack,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Width = vertical ? 58 : double.NaN,
            Height = vertical ? 54 : desktopTab ? 34 : 52,
            Margin = vertical ? new Thickness(0) : new Thickness(8, desktopTab ? 5 : 4),
            VerticalAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4)
        };
        btn.Classes.Add("nav-btn");
        AutomationProperties.SetName(btn, labelText);
        ToolTip.SetTip(btn, labelText);
        btn.Click += (_, _) => SelectTab(targetRoute);
        if (targetRoute == AppRoute.Messages) messagesNavButtons.Add(btn);
        if (labelBrush is not null && iconBrush is not null)
            compactTabItems[targetRoute] = (btn, icon, label, labelBrush, iconBrush);
        navItems.Add((btn, targetRoute, icon, label, vertical));
        return btn;
    }

    private static int CompactTabIndex(AppRoute value) => value switch
    {
        AppRoute.Messages => 0,
        AppRoute.Friends => 1,
        AppRoute.Settings => 2,
        _ => 0
    };

    private static Color BlendColor(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(from.A + (to.A - from.A) * amount),
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    private void ApplyCompactTabState(AppRoute from, AppRoute? to, double progress)
    {
        if (compactTabHost is null || compactTabIndicator is null) return;
        double width = compactTabHost.Bounds.Width;
        if (width <= 0) width = Bounds.Width;
        double tabWidth = width / 3;
        if (tabWidth <= 0) return;
        double fromIndex = CompactTabIndex(from);
        double toIndex = to is { } next ? CompactTabIndex(next) : fromIndex;
        double position = fromIndex + (toIndex - fromIndex) * Math.Clamp(progress, 0, 1);
        compactTabPosition = position;
        compactTabIndicator.Width = Math.Max(0, tabWidth - 16);
        compactTabIndicatorOffset.X = position * tabWidth;
        Color idle = Palette.Secondary.Color;
        Color active = Palette.Primary.Color;
        foreach (var (tab, visual) in compactTabItems)
        {
            double weight = Math.Clamp(1 - Math.Abs(CompactTabIndex(tab) - position), 0, 1);
            var color = BlendColor(idle, active, weight);
            visual.LabelBrush.Color = color;
            visual.IconBrush.Color = color;
        }
    }

    private void OnShellKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled) return;
        if (e.Key == Key.Escape) { Back(); e.Handled = true; return; }
        if (e.KeyModifiers == KeyModifiers.Alt && e.Key == Key.Left) { Back(); e.Handled = true; return; }
        if (AppLockEnabled && e.Key == Key.L &&
            (e.KeyModifiers == KeyModifiers.Control || e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift)))
        {
            LockRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (callSurface.IsVisible || fullScreenOverlayScrim.IsVisible || mediaPlayerOverlay.IsVisible) return;
        if (sheetScrim.IsVisible || inspectorOpen || e.KeyModifiers != KeyModifiers.Control) return;

        switch (e.Key)
        {
            case Key.D1: Navigate(AppRoute.Messages); e.Handled = true; break;
            case Key.D2: Navigate(AppRoute.Friends); e.Handled = true; break;
            case Key.D3: Navigate(AppRoute.Settings); e.Handled = true; break;
            case Key.K:
                Navigate(AppRoute.Messages);
                compactDetailOpen = false;
                ProjectLayout();
                searchBox.Focus();
                e.Handled = true;
                break;
            case Key.F when route == AppRoute.Messages && selectedConversationId is not null:
                chatPane.ToggleSearch();
                e.Handled = true;
                break;
        }
    }

    private void UpdateOverlayInteractivity()
    {
        bool callOpen = callSurface.IsVisible;
        bool fullScreenOpen = fullScreenOverlayScrim.IsVisible;
        bool sheetOpen = sheetScrim.IsVisible;
        bool mediaOpen = mediaPlayerOverlay.IsVisible;
        bool blockedByMedia = callOpen || fullScreenOpen || sheetOpen || mediaOpen;

        fullScreenOverlayScrim.IsEnabled = !callOpen;
        sheetScrim.IsEnabled = !callOpen && !fullScreenOpen;
        mediaPlayerOverlay.IsEnabled = !callOpen && !fullScreenOpen && !sheetOpen;
        sharedScrim.IsEnabled = !blockedByMedia;
        profileScrim.IsEnabled = !blockedByMedia && !sharedScrim.IsVisible;
        shellGrid.IsEnabled = !callOpen && !fullScreenOpen && !mediaOpen;
        workspaceGrid.IsEnabled = !inspectorOpen && !sheetOpen;
        compactNavigation.IsEnabled = !inspectorOpen && !sheetOpen;
    }

    private void ProjectLayout()
    {
#if YINWYR_PERFORMANCE_TRACE
        TraceDispatcherWait();
        long started = PerformanceTrace.Timestamp();
#endif
        FitWallpaperOverlay();
        double width = Bounds.Width > 0 ? Bounds.Width : 1040;
        bool wasCompact = Compact;
        Compact = width < 760;
        if (wasCompact != Compact) StopNavigationMotion();
        if (sheetScrim.IsVisible) SetSheetHeight(sheetCard.VerticalAlignment == VerticalAlignment.Bottom);
        bool hasDetail = route switch
        {
            AppRoute.Messages => selectedConversationId is not null,
            AppRoute.Settings => selectedSetting is not null,
            _ => false
        };

        bool showDetailPane = (!Compact && hasDetail) || (Compact && compactDetailOpen && hasDetail);
        bool listBehindChat = revealChatList && Compact && showDetailPane && route == AppRoute.Messages;
        bool desktopRail = !OperatingSystem.IsAndroid() && !Compact;
        railContainer.IsVisible = desktopRail;
        compactNavigation.IsVisible = (Compact || OperatingSystem.IsAndroid()) && (!Compact || !showDetailPane);
        listContainer.IsVisible = !Compact || !showDetailPane || listBehindChat;
        listContainer.IsHitTestVisible = !listBehindChat;
        Grid.SetColumn(detailContainer, listBehindChat ? 1 : 2);
        detailContainer.IsVisible = !Compact || showDetailPane;
        profileScrim.IsVisible = inspectorOpen;
        if (!inspectorOpen && sharedScrim.IsVisible) ClearSharedItems();
        UpdateOverlayInteractivity();

        page.AddFriend.IsVisible = route == AppRoute.Friends && CanShowAddFriend;
        page.NewGroup.IsVisible = route == AppRoute.Messages && !viewingArchived;
        UpdateLockVisibility();
        page.SearchRow.IsVisible = route != AppRoute.Settings;

        if (!hasDetail)
        {
            if (!ReferenceEquals(detailContainer.Child, emptyDetailPane)) detailContainer.Child = emptyDetailPane;
            (emptyDetailTitle.Text, emptyDetailSubtitle.Text) = route switch
            {
                AppRoute.Friends => ("Select a contact", ""),
                AppRoute.Settings => ("Select a setting", ""),
                _ => ("Choose a chat", "")
            };
            emptyDetailSubtitle.IsVisible = emptyDetailSubtitle.Text.Length > 0;
        }
        else if (route == AppRoute.Messages)
        {
            if (!ReferenceEquals(detailContainer.Child, chatPane)) detailContainer.Child = chatPane;
            chatPane.SetCompactMode(Compact);
        }
        else if (route == AppRoute.Settings)
        {
            if (!ReferenceEquals(detailContainer.Child, settingsPane)) detailContainer.Child = settingsPane;
            settingsPane.SetCompactMode(Compact);
        }

        foreach (var (btn, itemRoute, icon, label, vertical) in navItems)
        {
            bool active = itemRoute == route;
            if (active && !btn.Classes.Contains("active")) btn.Classes.Add("active");
            else if (!active) btn.Classes.Remove("active");

            if (compactTabItems.ContainsKey(itemRoute)) continue;
            var brush = active ? PrimaryBrush : SecondaryBrush;
            label.Foreground = brush;
            if (icon is Viewbox vb && vb.Child is Avalonia.Controls.Shapes.Path path) path.Stroke = brush;
        }
        ApplyCompactTabState(route, null, 0);

        if (Compact)
        {
            railCol.Width = new GridLength(0);
            listCol.Width = showDetailPane && !listBehindChat ? new GridLength(0) : GridLength.Star;
            detailCol.Width = showDetailPane && !listBehindChat ? GridLength.Star : new GridLength(0);
        }
        else
        {
            double listWidth = width < 960 ? 288 : Math.Clamp(width * 0.31, 304, width >= 1160 ? 372 : 356);
            railCol.Width = new GridLength(desktopRail ? 72 : 0);
            listCol.Width = new GridLength(listWidth);
            detailCol.Width = GridLength.Star;
        }
        // Keep the mini player reachable on every root screen: under the chat header while a chat
        // is open, otherwise docked at the bottom of the list column (Messages, Friends, Settings).
        // Before, wide desktop windows hid it whenever no chat was open or another tab was active.
        bool chatPlayer = route == AppRoute.Messages && showDetailPane;
        Panel targetHost = chatPlayer ? chatMediaBarHost : listMediaHost;
        if (!ReferenceEquals(mediaBarHost, targetHost))
        {
            mediaBarHost?.Children.Remove(mediaBar);
            targetHost.Children.Add(mediaBar);
            mediaBarHost = targetHost;
        }
        mediaBar.BorderThickness = chatPlayer ? new Thickness(0, 0, 0, 1) : new Thickness(0, 1, 0, 0);
        QueueVisibleRead();
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("layout-projection-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()),
            (long)width);
#endif
    }

    private void SetSheetHeight(bool bottom) =>
        sheetCard.MaxHeight = Bounds.Height > 0 ? Math.Max(0, Bounds.Height - (bottom ? 24 : 40)) : 550;
}
