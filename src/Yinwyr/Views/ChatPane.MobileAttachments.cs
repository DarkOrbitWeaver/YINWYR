using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    internal event Action<string, IReadOnlyList<AttachmentDraft>>? DraftThumbnailsRequested;
    internal event Action<string, IReadOnlyList<Guid>>? AttachmentDraftsDiscardRequested;
    private readonly Border mobileAttachmentReview = new() { IsVisible = false, Focusable = true, Background = Palette.Canvas, ZIndex = 2 };
    private bool HasMobileFiles => IsMobileFilesPlatform() && current is { StagedFiles.Count: > 0 } &&
        SpecialAttachment is null;

#if DEBUG
    private bool debugForceMobileFiles;

    private bool IsMobileFilesPlatform() => OperatingSystem.IsAndroid() || debugForceMobileFiles;
#else
    private bool IsMobileFilesPlatform() => OperatingSystem.IsAndroid();
#endif
    private IReadOnlyList<AttachmentDraft> mobileReviewFiles = [];
    private IReadOnlyList<Guid>? mobileReviewScope;
    private bool mobileReviewReturnToPicker;
    private Guid? mobileReviewSelection;
    private Button? mobileReviewSend;
    private Button? mobileReviewAddButton;
    private Button? mobileReviewDiscardButton;
    private Button? mobileReviewAudioToggle;
    private ContentControl? mobileReviewAudioIcon;
    private TextBlock? mobileReviewAudioStatus;
    private string? mobileReviewAudioEvent;
    private string? mobileReviewAudioIdleStatus;
    private Button? desktopAudioPreviewButton;
    private string? desktopAudioPreviewEvent;
    private DraftImagePreview? mobileReviewImagePreview;
    private HorizontalSwipePager? mobileReviewPager;
    private bool mobileReviewRefreshPending;
    private readonly List<WriteableBitmap> deferredThumbnailDisposals = [];

    internal static string DraftAudioEventId(Guid id) => "draft:" + id.ToString("N");

    internal static bool TryDraftAudioEventId(string? eventId, out Guid id)
    {
        id = Guid.Empty;
        return eventId is not null && eventId.StartsWith("draft:", StringComparison.Ordinal) &&
            Guid.TryParseExact(eventId.AsSpan(6), "N", out id);
    }

    internal static bool IsDraftAudioEventId(string? eventId) => TryDraftAudioEventId(eventId, out _);

    internal void ShowAttachmentSources()
    {
        if (!CanAddFiles() || current is not { } chat) return;
        Button Source(string label, string icon, bool mediaOnly)
        {
            var button = new Button
            {
                MinHeight = 104, Padding = new Thickness(8, 14), CornerRadius = new CornerRadius(14),
                Background = Palette.Inset, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Content = new StackPanel
                {
                    Spacing = 10,
                    Children =
                    {
                        Icons.Stroke(icon, 26, PrimaryBrush),
                        new TextBlock { Text = label, Foreground = PrimaryBrush, TextAlignment = TextAlignment.Center,
                            TextWrapping = TextWrapping.Wrap, FontWeight = FontWeight.Medium }
                    }
                }
            };
            AutomationProperties.SetName(button, label);
            button.Click += (_, _) =>
            {
                TouchActionsClosed?.Invoke();
                if (current?.Id != chat.Id || !CanAddFiles()) return;
                if (mediaOnly && MediaLibrary is not null)
                    _ = OpenMediaLibraryAsync(chat.Id);
                else
                    FilePickerRequested?.Invoke(current, mediaOnly);
            };
            return button;
        }
        var media = Source("Photos and videos", Icons.Image, true);
        var files = Source("Files", Icons.File, false);
        var choices = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 10,
            Margin = new Thickness(6, 4, 6, 14), Children = { media, files }
        };
        Grid.SetColumn(files, 1);
        TouchActionsRequested?.Invoke(choices);
    }

    internal void ShowMobileAttachmentReview(string chatId)
    {
        if (!IsMobileFilesPlatform() || current?.Id != chatId || current.StagedFiles.Count == 0) return;
        if (mobileAttachmentReview.IsVisible) return;
        mobileReviewReturnToPicker = false;
        mobileReviewScope = null;
        ShowMobileAttachmentReviewCore(chatId, current.StagedFiles[0].Id);
    }

#if DEBUG
    internal void ShowMobileAttachmentReviewForPreview(string chatId)
    {
        if (current?.Id != chatId || current.StagedFiles.Count == 0 || mobileAttachmentReview.IsVisible) return;
        mobileReviewReturnToPicker = false;
        mobileReviewScope = null;
        ShowMobileAttachmentReviewCore(chatId, current.StagedFiles[0].Id);
    }
#endif

    internal void ShowMobileAttachmentReviewFromPicker(string chatId, IReadOnlyList<Guid> orderedDraftIds, Guid activeDraftId)
    {
        if (!IsMobileFilesPlatform()) return;
        ShowMobileAttachmentReviewFromPickerCore(chatId, orderedDraftIds, activeDraftId);
    }

#if DEBUG
    internal void ShowMobileAttachmentReviewFromPickerForPreview(string chatId, IReadOnlyList<Guid> orderedDraftIds, Guid activeDraftId) =>
        ShowMobileAttachmentReviewFromPickerCore(chatId, orderedDraftIds, activeDraftId);
#endif

    private void ShowMobileAttachmentReviewFromPickerCore(string chatId, IReadOnlyList<Guid> orderedDraftIds, Guid activeDraftId)
    {
        if (current?.Id != chatId || orderedDraftIds.Count == 0) return;
        mobileReviewReturnToPicker = true;
        mobileReviewScope = orderedDraftIds.ToArray();
        ShowMobileAttachmentReviewCore(chatId, activeDraftId);
        mediaLibraryLayer.IsEnabled = false;
    }

    private void ShowMobileAttachmentReviewCore(string chatId, Guid selectedId)
    {
        if (current?.Id != chatId || current.StagedFiles.Count == 0) return;
        ClosePicker();
        mobileReviewSelection = selectedId;
        mobileAttachmentReview.IsVisible = true;
        RefreshMobileAttachmentReview(force: true);
        chatSurface.IsEnabled = false;
        RequestMobileReviewThumbnails(chatId, mobileReviewFiles);
        if (!reducedMotion)
            _ = ViewMotion.EnterAsync(mobileAttachmentReview, MotionPrefs.Panel(false), y: 22, initialOpacity: 0.85);
    }

    private void RequestMobileReviewThumbnails(string chatId, IReadOnlyList<AttachmentDraft> files)
    {
        if (!AccountAvailability.CanPreviewImages || workspaceBusy) return;
        var missing = files.Where(d => !fileThumbnails.ContainsKey(d.Id) &&
            (d.Info.Kind is AttachmentKind.Video or AttachmentKind.Audio ||
             AttachmentPresentation.IsPreviewableImage(d.Info))).ToArray();
        if (missing.Length > 0) DraftThumbnailsRequested?.Invoke(chatId, missing);
    }

    private IReadOnlyList<AttachmentDraft> MobileReviewFiles(ConversationEntry chat)
    {
        if (mobileReviewScope is null) return chat.StagedFiles;
        var byId = chat.StagedFiles.ToDictionary(d => d.Id);
        return mobileReviewScope.Where(byId.ContainsKey).Select(id => byId[id]).ToArray();
    }

    private bool CloseMobileAttachmentReview()
    {
        if (!mobileAttachmentReview.IsVisible) return false;
        bool returnToPicker = mobileReviewReturnToPicker && mediaLibraryLayer.IsVisible;
        mobileAttachmentReview.IsVisible = false;
        mobileAttachmentReview.Child = null;
        mobileReviewImagePreview = null;
        mobileReviewPager = null;
        mobileReviewRefreshPending = false;
        DisposeDeferredThumbnails();
        if (returnToPicker && current is { } chat && mediaLibraryChatId == chat.Id)
            SyncMediaLibraryCaptionsFromReview(chat);
        mobileReviewFiles = [];
        mobileReviewScope = null;
        mobileReviewReturnToPicker = false;
        mobileReviewSelection = null;
        mobileReviewSend = null;
        mobileReviewAddButton = null;
        mobileReviewDiscardButton = null;
        mobileReviewAudioToggle = null;
        mobileReviewAudioIcon = null;
        mobileReviewAudioStatus = null;
        mobileReviewAudioEvent = null;
        mobileReviewAudioIdleStatus = null;
        mobileAttachmentReview.IsEnabled = true;
        if (returnToPicker)
        {
            mediaLibraryLayer.IsEnabled = true;
            chatSurface.IsEnabled = false;
            UpdateMediaLibraryFooter();
            Dispatcher.UIThread.Post(() => mediaLibraryPreviewButton?.Focus());
        }
        else
        {
            chatSurface.IsEnabled = true;
        }
        return true;
    }

    internal void UpdateMobileReviewBusy()
    {
        if (!mobileAttachmentReview.IsVisible) return;
        bool available = !workspaceBusy && !mediaLibraryActionBusy;
        if (mobileReviewAddButton is { } add) add.IsEnabled = available;
        if (mobileReviewDiscardButton is { } discard) discard.IsEnabled = available;
        if (mobileReviewSend is not { } send || current is not { } chat) return;
        bool enabled = sendButton.IsEnabled && !workspaceBusy && !mediaLibraryActionBusy && mobileReviewFiles.Count > 0;
        string label = $"Send {mobileReviewFiles.Count} to {chat.DisplayName}";
        if (send.IsEnabled == enabled && AutomationProperties.GetName(send) == label) return;
        send.IsEnabled = enabled;
        AutomationProperties.SetName(send, label);
        send.Content = Icons.Stroke(Icons.Send, 18, enabled ? Palette.Canvas : MutedBrush);
    }

    private void UpdateMobileReviewSend(bool enabled, string label)
    {
        if (mobileReviewSend is not { } send) return;
        enabled = enabled && !workspaceBusy && !mediaLibraryActionBusy;
        if (send.IsEnabled == enabled && send.Content is not null && AutomationProperties.GetName(send) == label) return;
        send.IsEnabled = enabled;
        AutomationProperties.SetName(send, label);
        send.Content = Icons.Stroke(Icons.Send, 18, enabled ? Palette.Canvas : MutedBrush);
    }

    private void RefreshMobileAttachmentReview(bool force = false)
    {
        if (!mobileAttachmentReview.IsVisible) return;
        if (current is not { } chat) { CloseMobileAttachmentReview(); return; }
        var files = MobileReviewFiles(chat);
        if (files.Count == 0)
        {
            CloseMobileAttachmentReview();
            return;
        }
        bool sameFiles = mobileReviewFiles.SequenceEqual(files);
        if ((force || !sameFiles) && IsMobileReviewInteracting())
        {
            mobileReviewRefreshPending = true;
            return;
        }
        if (!force && sameFiles) return;
        mobileReviewImagePreview = null;
        mobileReviewPager = null;
        mobileReviewRefreshPending = false;
        var previous = mobileReviewFiles;
        mobileReviewFiles = files;
        mobileReviewAddButton = null;
        mobileReviewDiscardButton = null;
        mobileReviewAudioToggle = null;
        mobileReviewAudioIcon = null;
        mobileReviewAudioStatus = null;
        mobileReviewAudioEvent = null;
        mobileReviewAudioIdleStatus = null;
        var selected = mobileReviewFiles.FirstOrDefault(d => d.Id == mobileReviewSelection);
        if (selected is null)
        {
            int position = Array.FindIndex(previous.ToArray(), d => d.Id == mobileReviewSelection);
            if (position < 0) position = 0;
            selected = mobileReviewFiles[Math.Clamp(position, 0, mobileReviewFiles.Count - 1)];
            mobileReviewSelection = selected.Id;
        }

        var close = IconActionButton(Icons.ChevronLeft, "Back", 21);
        close.Click += (_, _) =>
        {
            CommitFocusedCaption();
            CloseMobileAttachmentReview();
        };
        var title = new TextBlock
        {
            Text = chat.DisplayName, FontSize = 16, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var add = IconActionButton(Icons.Plus, "Add files", 21);
        add.IsVisible = !mobileReviewReturnToPicker && chat.StagedFiles.Count < AttachmentDraft.MaxFiles &&
            chat.StagedFiles.All(d => d.IsRegularFile);
        add.Click += (_, _) => ShowAttachmentSources();
        var discard = IconActionButton(Icons.Trash, "Discard selection", 19);
        discard.Click += (_, _) =>
        {
            CommitFocusedCaption();
            DiscardMobileAttachmentReview();
        };
        mobileReviewAddButton = add;
        mobileReviewDiscardButton = discard;
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 6,
            Margin = new Thickness(8, 4), Children = { close, title, add, discard } };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(add, 2);
        Grid.SetColumn(discard, 3);

        Control stage = CreateMobileReviewStage(chat, selected);
        mobileReviewSend = IconActionButton(Icons.Send, "Send attachments", 18);
        mobileReviewSend.Focusable = false;
        mobileReviewSend.Classes.Remove("icon-btn");
        mobileReviewSend.Classes.Add("primary");
        mobileReviewSend.MinWidth = mobileReviewSend.MinHeight = 48;
        mobileReviewSend.Click += (_, _) =>
        {
            if (workspaceBusy || mediaLibraryActionBusy || current?.Id != chat.Id || mobileReviewSend?.IsEnabled != true ||
                !sendButton.IsEnabled) return;
            if (focusedCaptionBox is { } box) pendingCaptions[selected.Id] = box.Text ?? "";
            if (mobileReviewReturnToPicker)
            {
                SyncMediaLibraryCaptionsFromReview(chat);
                StartMediaLibraryAction(MediaLibraryAction.Send);
                return;
            }
            if (WithPendingCaptions(mobileReviewFiles).FirstOrDefault(file => CaptionTooLong(file.Info.Caption)) is { } overlong)
            {
                SelectMobileReviewFile(overlong.Id);
                AttachmentError?.Invoke("That caption is too long.");
                return;
            }
            // The send transaction writes captions. Starting a separate save first would block the send.
            RequestSend();
            CloseMobileAttachmentReview();
        };
        UpdateMobileReviewSend(sendButton.IsEnabled, $"Send {mobileReviewFiles.Count} to {chat.DisplayName}");
        Control summary = CreateReviewStrip(chat, selected);
        var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 10,
            Margin = new Thickness(16, 8), Children = { summary, mobileReviewSend } };
        Grid.SetColumn(mobileReviewSend, 1);
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { header, stage, footer } };
        Grid.SetRow(stage, 1);
        Grid.SetRow(footer, 2);
        mobileAttachmentReview.Child = layout;
        DisposeDeferredThumbnails();
        UpdateMobileReviewBusy();
        if (force && chatSurface.IsEnabled) close.Focus();
    }

    private bool IsMobileReviewInteracting() =>
        mobileReviewImagePreview?.IsInteracting == true || mobileReviewPager?.IsInteracting == true;

    private void OnMobileReviewInteractionEnded()
    {
        if (!mobileReviewRefreshPending || !mobileAttachmentReview.IsVisible) return;
        mobileReviewRefreshPending = false;
        RefreshMobileAttachmentReview(force: true);
    }

    private void DisposeDeferredThumbnails()
    {
        foreach (var bitmap in deferredThumbnailDisposals)
            AttachmentBitmap.ClearAndDispose(bitmap);
        deferredThumbnailDisposals.Clear();
    }

    private void DiscardMobileAttachmentReview()
    {
        if (mobileReviewReturnToPicker)
        {
            DiscardMediaLibrarySessionAndClose();
            return;
        }
        if (current is not { } chat || mobileReviewFiles.Count == 0) return;
        var ids = mobileReviewFiles.Select(file => file.Id).ToArray();
        CloseMobileAttachmentReview();
        AttachmentDraftsDiscardRequested?.Invoke(chat.Id, ids);
        if (OperatingSystem.IsAndroid()) composerBox.Focus();
    }

    private ScrollViewer CreateReviewStrip(ConversationEntry chat, AttachmentDraft selected)
    {
        var filmstrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        Button? active = null;
        foreach (var file in mobileReviewFiles)
        {
            bool isActive = file.Id == selected.Id;
            Control artwork = MobileReviewArt(file, Stretch.UniformToFill, 21);
            var content = new Grid { ClipToBounds = true, Children = { artwork } };
            if (isActive)
            {
                content.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10),
                    Background = new SolidColorBrush(Color.FromArgb(142, 0, 0, 0)),
                    Child = new Border
                    {
                        Width = 26, Height = 26, CornerRadius = new CornerRadius(13),
                        Background = Palette.VoicePlayScrim,
                        HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = Icons.Stroke(Icons.Trash, 15, Brushes.White, 1.8)
                    }
                });
            }
            var rounded = new Border
            {
                CornerRadius = new CornerRadius(10), ClipToBounds = true, Background = Palette.Inset, Child = content
            };
            var tile = new Button
            {
                Width = 52, Height = 52, Padding = new Thickness(0), ClipToBounds = true,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10), Content = rounded,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            tile.Classes.Add("link");
            tile.Classes.Add("media-card");
            if (isActive)
            {
                active = tile;
                AutomationProperties.SetName(tile, $"Remove {file.Info.Name}");
                tile.Click += (_, _) => RemoveFileTile(chat, file, tile);
            }
            else
            {
                AutomationProperties.SetName(tile, file.Info.Name);
                tile.Click += (_, _) => SelectMobileReviewFile(file.Id);
            }
            filmstrip.Children.Add(tile);
        }
        var stripScroll = new ScrollViewer { Content = filmstrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsScrollChainingEnabled = false };
        if (active is { } selectedTile)
            selectedTile.Loaded += (_, _) => selectedTile.BringIntoView();
        return stripScroll;
    }

    private void SelectMobileReviewFile(Guid id)
    {
        if (mobileReviewSelection == id) return;
        mobileReviewSelection = id;
        RefreshMobileAttachmentReview(force: true);
    }

    private Control MobileReviewArt(AttachmentDraft draft, Stretch stretch, double size) =>
        fileThumbnails.TryGetValue(draft.Id, out var bitmap)
            ? new Image { Source = bitmap, Stretch = stretch }
            : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), size, SecondaryBrush);

    private Control CreateMobileReviewPeek(AttachmentDraft draft)
    {
        var stack = new StackPanel
        {
            Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(16)
        };
        if (draft.Info.Kind == AttachmentKind.Audio)
        {
            Control cover = fileThumbnails.TryGetValue(draft.Id, out var art)
                ? new Image { Source = art, Stretch = Stretch.UniformToFill }
                : Icons.Stroke(Icons.Music, 52, SecondaryBrush, 1.8);
            stack.Children.Add(new Border
            {
                Width = 200, Height = 200, CornerRadius = new CornerRadius(18), ClipToBounds = true,
                Background = Palette.Inset, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                Child = cover
            });
        }
        else if (draft.Info.Kind is AttachmentKind.Image or AttachmentKind.Video &&
            fileThumbnails.TryGetValue(draft.Id, out var frame))
        {
            stack.Children.Add(new Border
            {
                MaxWidth = 520, MaxHeight = 520, CornerRadius = new CornerRadius(14), ClipToBounds = true,
                Background = Palette.DeepSurface, Child = new Image { Source = frame, Stretch = Stretch.Uniform }
            });
        }
        else
        {
            stack.Children.Add(new Border
            {
                Width = 240, MinHeight = 132, CornerRadius = new CornerRadius(16), Background = Palette.Inset,
                BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                Child = Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 42, SecondaryBrush)
            });
        }
        stack.Children.Add(new TextBlock
        {
            Text = draft.Info.Name, Foreground = PrimaryBrush, FontSize = 14, FontWeight = FontWeight.Medium,
            HorizontalAlignment = HorizontalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 280
        });
        return new Border { Background = Palette.Canvas, Child = stack };
    }

    // A swipe may start on a button, such as the play button on audio and video pages.
    // The pager takes the pointer from it once the drag turns sideways.
    private static bool CanStartReviewSwipeFrom(Visual source)
    {
        foreach (var ancestor in source.GetSelfAndVisualAncestors())
            if (ancestor is TextBox or Slider or ScrollBar) return false;
        return true;
    }

    private Control CreateMobileReviewStage(ConversationEntry chat, AttachmentDraft draft)
    {
        int position = Array.FindIndex(mobileReviewFiles.ToArray(), d => d.Id == draft.Id);
        string size = AttachmentPresentation.Size(draft.Info.Size);
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info);
        Control art;
        bool imageSwipe = false;
        if (draft.Info.Kind == AttachmentKind.Video)
        {
            var play = new Button
            {
                Width = 64, Height = 64, CornerRadius = new CornerRadius(32),
                Background = Palette.VoicePlayScrim,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
                Content = Icons.Stroke(Icons.Play, 28, Brushes.White)
            };
            AutomationProperties.SetName(play, "Preview video");
            play.Click += (_, _) => MediaDraftReviewRequested?.Invoke(chat, draft);
            var poster = new Border { Background = Brushes.Black };
            if (fileThumbnails.TryGetValue(draft.Id, out var frame))
                poster.Child = new Image { Source = frame, Stretch = Stretch.Uniform };
            art = new Grid { Children = { poster, play } };
        }
        else if (draft.Info.Kind == AttachmentKind.Audio)
        {
            string draftEvent = DraftAudioEventId(draft.Id);
            bool active = audioPlaybackEventId == draftEvent;
            bool playing = active && audioPlaybackPlaying;
            var icon = new ContentControl
            {
                Content = Icons.Stroke(playing ? Icons.Pause : Icons.Play, 28, Palette.VoicePlayInk, 2),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center
            };
            var toggle = new Button
            {
                Width = 64, Height = 64, MinWidth = 64, MinHeight = 64, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(32), Background = Palette.VoicePlaySurface,
                BorderBrush = Palette.VoicePlayBorder, BorderThickness = new Thickness(1.5),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center, Content = icon
            };
            AutomationProperties.SetName(toggle, playing ? "Pause audio preview" : active ? "Resume audio preview" : "Play audio preview");
            toggle.Click += (_, _) =>
            {
                if (current?.Id == chat.Id && mobileReviewFiles.Any(d => d.Id == draft.Id))
                    MediaDraftReviewRequested?.Invoke(chat, draft);
            };
            mobileReviewAudioToggle = toggle;
            mobileReviewAudioIcon = icon;
            mobileReviewAudioEvent = draftEvent;
            Control cover = fileThumbnails.TryGetValue(draft.Id, out var artwork)
                ? new Image { Source = artwork, Stretch = Stretch.UniformToFill }
                : new ContentControl
                {
                    Content = Icons.Stroke(Icons.Music, 64, SecondaryBrush, 1.8),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    IsHitTestVisible = false
                };
            var square = new Border
            {
                Width = 240, Height = 240, CornerRadius = new CornerRadius(20), ClipToBounds = true,
                Background = Palette.Inset, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(16), Child = new Grid { Children = { cover, toggle } }
            };
            art = new Grid { Children = { square } };
        }
        else if (image && fileThumbnails.TryGetValue(draft.Id, out var thumbnail))
        {
            var preview = new DraftImagePreview(thumbnail, Math.Max(0, position), mobileReviewFiles.Count, reducedMotion,
                index => index >= 0 && index < mobileReviewFiles.Count ? CreateMobileReviewPeek(mobileReviewFiles[index]) : null);
            mobileReviewImagePreview = preview;
            preview.InteractionEnded += () =>
            {
                if (ReferenceEquals(mobileReviewImagePreview, preview))
                    OnMobileReviewInteractionEnded();
            };
            preview.SwipeRequested += direction =>
            {
                // Browsing the review is local UI navigation and must keep working
                // while a session is expired or thumbnails are still loading.
                if (current?.Id != chat.Id) return;
                int next = position + direction;
                if ((uint)next < mobileReviewFiles.Count)
                    SelectMobileReviewFile(mobileReviewFiles[next].Id);
            };
            art = new Border { Background = Brushes.Black, ClipToBounds = true, Child = preview };
            imageSwipe = true;
        }
        else
        {
            var preview = MobileReviewArt(draft, Stretch.Uniform, 64);
            art = new Border
            {
                Background = preview is Image ? Brushes.Transparent : InsetBrush, CornerRadius = new CornerRadius(10),
                ClipToBounds = true, Child = preview, VerticalAlignment = VerticalAlignment.Center, MinHeight = 112,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
        }
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, ItemHeight = 48 };
        if (draft.Info.Kind == AttachmentKind.Text)
        {
            var open = new Button { Content = "Preview text" };
            open.Classes.Add("link");
            open.Click += (_, _) =>
            {
                if (!CanUseAttachments() || current?.Id != chat.Id || !current.StagedFiles.Contains(draft)) return;
                TextDraftPreviewRequested?.Invoke(current, draft);
            };
            actions.Children.Add(open);
        }
        if (CanInsertPastedText(draft))
        {
            var insert = new Button { Content = "Show in text field" };
            insert.Classes.Add("link");
            insert.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && CanInsertPastedText(draft))
                    PastedTextInsertRequested?.Invoke(current, draft.Id);
            };
            actions.Children.Add(insert);
        }
        var detailsPanel = new StackPanel { Spacing = 6, Margin = new Thickness(16, 8, 16, 0) };
        if (draft.Info.Kind == AttachmentKind.Audio)
        {
            detailsPanel.Children.Add(new TextBlock
            {
                Text = draft.Info.Name, Foreground = SecondaryBrush, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
            bool active = audioPlaybackEventId == mobileReviewAudioEvent;
            string status = active && audioPlaybackDuration > TimeSpan.Zero
                ? $"{FormatAudioTime(audioPlaybackPosition)} / {FormatAudioTime(audioPlaybackDuration)}"
                : size + " · Tap play to preview";
            mobileReviewAudioIdleStatus = size + " · Tap play to preview";
            mobileReviewAudioStatus = new TextBlock
            {
                Text = status, Foreground = SecondaryBrush, FontSize = 12.5,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
            detailsPanel.Children.Add(mobileReviewAudioStatus);
        }
        else if (!image && draft.Info.Kind != AttachmentKind.Video)
            detailsPanel.Children.Add(new TextBlock
            {
                Text = $"{draft.Info.Name} · {size}", Foreground = SecondaryBrush, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        if (actions.Children.Count > 0) detailsPanel.Children.Add(actions);
        if (CanCaption(draft))
        {
            var caption = CreateCaptionBox(chat, draft, touch: true,
                placeholder: mobileReviewFiles.Count > 1 ? $"Add a caption for {draft.Info.Name}" : null);
            caption.Margin = new Thickness(0, 6, 0, 0);
            detailsPanel.Children.Add(caption);
        }
        if (AttachmentPresentation.MetadataNote(draft.Info) is { } metadataNote)
            detailsPanel.Children.Add(new TextBlock
            {
                Text = metadataNote, Foreground = SecondaryBrush, FontSize = 11.5, TextWrapping = TextWrapping.Wrap
            });
        var page = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { art, detailsPanel }
        };
        Grid.SetRow(detailsPanel, 1);
        if (imageSwipe || mobileReviewFiles.Count <= 1 || position < 0) return page;
        var currentOffset = new TranslateTransform();
        page.RenderTransform = currentOffset;
        var peekOffset = new TranslateTransform();
        var peekLayer = new Border
        {
            IsHitTestVisible = false, IsVisible = false, ClipToBounds = true,
            Background = Palette.Canvas, RenderTransform = peekOffset
        };
        var host = new Grid
        {
            ClipToBounds = true, Background = Brushes.Transparent,
            Children = { peekLayer, page }
        };
        AutomationProperties.SetHelpText(host, "Swipe sideways to switch attachments.");
        mobileReviewPager = new HorizontalSwipePager(host, peekLayer, currentOffset, peekOffset, position,
            mobileReviewFiles.Count,
            () => current?.Id == chat.Id && mobileAttachmentReview.IsVisible,
            CanStartReviewSwipeFrom,
            index => CreateMobileReviewPeek(mobileReviewFiles[index]),
            direction =>
            {
                int next = position + direction;
                if (current?.Id == chat.Id && (uint)next < mobileReviewFiles.Count)
                    SelectMobileReviewFile(mobileReviewFiles[next].Id);
            },
            reducedMotion, onSettled: OnMobileReviewInteractionEnded);
        return host;
    }

    private void UpdateMobileReviewAudioState(string? eventId, TimeSpan position, TimeSpan duration, bool playing)
    {
        if (mobileReviewAudioToggle is { } button && mobileReviewAudioEvent is { } previewEvent)
        {
            bool active = eventId == previewEvent;
            bool playingNow = active && playing;
            if (mobileReviewAudioIcon is { } icon)
                icon.Content = Icons.Stroke(playingNow ? Icons.Pause : Icons.Play, 28, Palette.VoicePlayInk, 2);
            string label = playingNow ? "Pause audio preview" : active ? "Resume audio preview" : "Play audio preview";
            if (AutomationProperties.GetName(button) != label) AutomationProperties.SetName(button, label);
            if (mobileReviewAudioStatus is { } status)
            {
                string text = active && duration > TimeSpan.Zero
                    ? $"{FormatAudioTime(position)} / {FormatAudioTime(duration)}"
                    : active ? "Paused" : mobileReviewAudioIdleStatus ?? "";
                if (!string.Equals(status.Text, text, StringComparison.Ordinal)) status.Text = text;
            }
        }
        if (desktopAudioPreviewButton is { } desktop && desktopAudioPreviewEvent is { } desktopEvent)
        {
            bool active = eventId == desktopEvent;
            string label = active && playing ? "Pause audio" : active ? "Resume audio" : "Preview audio";
            if (!Equals(desktop.Content, label))
            {
                desktop.Content = label;
                AutomationProperties.SetName(desktop, label);
            }
        }
    }
}
