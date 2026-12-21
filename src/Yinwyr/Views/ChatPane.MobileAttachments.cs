using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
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
    private bool HasMobileFiles => OperatingSystem.IsAndroid() && current is { StagedFiles.Count: > 0 } &&
        SpecialAttachment is null;
    private IReadOnlyList<AttachmentDraft> mobileReviewFiles = [];
    private IReadOnlyList<Guid>? mobileReviewScope;
    private bool mobileReviewReturnToPicker;
    private Guid? mobileReviewSelection;
    private Button? mobileReviewSend;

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
        if (!OperatingSystem.IsAndroid() || current?.Id != chatId || current.StagedFiles.Count == 0) return;
        if (mobileAttachmentReview.IsVisible) return;
        mobileReviewReturnToPicker = false;
        mobileReviewScope = null;
        ShowMobileAttachmentReviewCore(chatId, current.StagedFiles[0].Id);
    }

    internal void ShowMobileAttachmentReviewFromPicker(string chatId, IReadOnlyList<Guid> orderedDraftIds, Guid activeDraftId)
    {
        if (!OperatingSystem.IsAndroid() || current?.Id != chatId || orderedDraftIds.Count == 0) return;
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
            (d.Info.Kind == AttachmentKind.Video || AttachmentPresentation.IsPreviewableImage(d.Info))).ToArray();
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
        if (returnToPicker && current is { } chat && mediaLibraryChatId == chat.Id)
            SyncMediaLibraryCaptionsFromReview(chat);
        mobileReviewFiles = [];
        mobileReviewScope = null;
        mobileReviewReturnToPicker = false;
        mobileReviewSelection = null;
        mobileReviewSend = null;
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
        if (mobileReviewSend is not { } send || current is not { } chat || !mobileAttachmentReview.IsVisible) return;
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
        mobileAttachmentReview.IsEnabled = !workspaceBusy && !mediaLibraryActionBusy;
        if (!force && mobileReviewFiles.SequenceEqual(files)) return;
        var previous = mobileReviewFiles;
        mobileReviewFiles = files;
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
            foreach (var file in WithPendingCaptions(mobileReviewFiles))
            {
                if (file.Info.Caption is not { } caption ||
                    System.Text.Encoding.UTF8.GetByteCount(caption) <= AttachmentDraft.MaxCaptionBytes) continue;
                SelectMobileReviewFile(file.Id);
                AttachmentError?.Invoke("That caption is too long.");
                return;
            }
            // The send transaction writes captions. Starting a separate save first would block the send.
            RequestSend(reviewed: true);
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
        if (force && chatSurface.IsEnabled) close.Focus();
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
                    Background = new SolidColorBrush(Color.FromArgb(150, 0, 0, 0)),
                    Child = Icons.Stroke(Icons.Trash, 21, Brushes.White)
                });
            }
            var rounded = new Border
            {
                CornerRadius = new CornerRadius(10), ClipToBounds = true, Background = Palette.Inset, Child = content
            };
            var tileContent = new Grid { Children = { rounded } };
            if (isActive)
            {
                tileContent.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(10), BorderBrush = PrimaryBrush,
                    BorderThickness = new Thickness(2), IsHitTestVisible = false
                });
            }
            var tile = new Button
            {
                Width = 52, Height = 52, Padding = new Thickness(0), ClipToBounds = true,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(10), Content = tileContent,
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
        if (draft.Info.Kind is AttachmentKind.Image or AttachmentKind.Video &&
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

    private static bool IsInteractiveReviewVisual(Visual source)
    {
        foreach (var ancestor in source.GetSelfAndVisualAncestors())
            if (ancestor is TextBox or Button or Slider or ScrollBar) return true;
        return false;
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
                Background = new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)),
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
        else if (image && fileThumbnails.TryGetValue(draft.Id, out var thumbnail))
        {
            var preview = new DraftImagePreview(thumbnail, Math.Max(0, position), mobileReviewFiles.Count, reducedMotion,
                index => index >= 0 && index < mobileReviewFiles.Count ? CreateMobileReviewPeek(mobileReviewFiles[index]) : null);
            preview.SwipeRequested += direction =>
            {
                if (!CanUseAttachments() || current?.Id != chat.Id) return;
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
        var detailsPanel = new StackPanel { Spacing = 6, Margin = new Thickness(12, 8, 12, 0) };
        if (!image && draft.Info.Kind != AttachmentKind.Video)
            detailsPanel.Children.Add(new TextBlock
            {
                Text = $"{draft.Info.Name} · {size}", Foreground = SecondaryBrush, FontSize = 13,
                TextTrimming = TextTrimming.CharacterEllipsis
            });
        if (actions.Children.Count > 0) detailsPanel.Children.Add(actions);
        if (CanCaption(draft))
        {
            var caption = CreateCaptionBox(chat, draft, touch: true);
            caption.Margin = new Thickness(0, 6, 0, 0);
            detailsPanel.Children.Add(caption);
        }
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
        _ = new HorizontalSwipePager(host, peekLayer, currentOffset, peekOffset, position, mobileReviewFiles.Count,
            () => !workspaceBusy && CanUseAttachments(),
            IsInteractiveReviewVisual,
            index => CreateMobileReviewPeek(mobileReviewFiles[index]),
            direction =>
            {
                int next = position + direction;
                if (!workspaceBusy && CanUseAttachments() && (uint)next < mobileReviewFiles.Count)
                    SelectMobileReviewFile(mobileReviewFiles[next].Id);
            },
            reducedMotion);
        return host;
    }
}
