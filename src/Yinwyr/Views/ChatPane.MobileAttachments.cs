using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    internal event Action<string, IReadOnlyList<AttachmentDraft>>? DraftThumbnailsRequested;
    private readonly Border mobileAttachmentReview = new() { IsVisible = false, Focusable = true, Background = Palette.Canvas };
    private bool HasMobileFiles => OperatingSystem.IsAndroid() && current is { StagedFiles.Count: > 0 } &&
        SpecialAttachment is null;
    private IReadOnlyList<AttachmentDraft> mobileReviewFiles = [];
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
        ClosePicker();
        mobileReviewSelection = current.StagedFiles[0].Id;
        mobileAttachmentReview.IsVisible = true;
        RefreshMobileAttachmentReview(force: true);
        chatSurface.IsEnabled = false;
        if (AccountAvailability.CanPreviewImages && !workspaceBusy)
        {
            var missing = current.StagedFiles.Where(d => !fileThumbnails.ContainsKey(d.Id) &&
                (d.Info.Kind == AttachmentKind.Video || AttachmentPresentation.IsPreviewableImage(d.Info))).ToArray();
            if (missing.Length > 0) DraftThumbnailsRequested?.Invoke(chatId, missing);
        }
        if (!reducedMotion)
            _ = ViewMotion.EnterAsync(mobileAttachmentReview, MotionPrefs.Panel(false), y: 22, initialOpacity: 0.85);
    }

    private bool CloseMobileAttachmentReview()
    {
        if (!mobileAttachmentReview.IsVisible) return false;
        mobileAttachmentReview.IsVisible = false;
        chatSurface.IsEnabled = true;
        mobileAttachmentReview.Child = null;
        mobileReviewFiles = [];
        mobileReviewSelection = null;
        mobileReviewSend = null;
        return true;
    }

    private void UpdateMobileReviewSend(bool enabled, string label)
    {
        if (mobileReviewSend is not { } send) return;
        if (send.IsEnabled == enabled && send.Content is not null && AutomationProperties.GetName(send) == label) return;
        send.IsEnabled = enabled;
        AutomationProperties.SetName(send, label);
        send.Content = Icons.Stroke(Icons.Send, 18, enabled ? Palette.Canvas : MutedBrush);
    }

    private void RefreshMobileAttachmentReview(bool force = false)
    {
        if (!mobileAttachmentReview.IsVisible) return;
        if (current is not { StagedFiles.Count: > 0 } chat) { CloseMobileAttachmentReview(); return; }
        mobileAttachmentReview.IsEnabled = !workspaceBusy;
        if (!force && mobileReviewFiles.SequenceEqual(chat.StagedFiles)) return;
        var previous = mobileReviewFiles;
        mobileReviewFiles = chat.StagedFiles;
        var selected = mobileReviewFiles.FirstOrDefault(d => d.Id == mobileReviewSelection);
        if (selected is null)
        {
            int position = Array.FindIndex(previous.ToArray(), d => d.Id == mobileReviewSelection);
            selected = mobileReviewFiles[Math.Clamp(position, 0, mobileReviewFiles.Count - 1)];
            mobileReviewSelection = selected.Id;
        }

        var close = IconActionButton(Icons.ChevronLeft, "Back to composer", 21);
        close.Click += (_, _) => CloseMobileAttachmentReview();
        var title = new TextBlock
        {
            Text = chat.DisplayName, FontSize = 16, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        var add = IconActionButton(Icons.Plus, "Add files", 21);
        add.IsVisible = chat.StagedFiles.Count < AttachmentDraft.MaxFiles && chat.StagedFiles.All(d => d.IsRegularFile);
        add.Click += (_, _) => ShowAttachmentSources();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 6,
            Margin = new Thickness(8, 4), Children = { close, title, add } };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(add, 2);

        Control stage = CreateMobileReviewStage(chat, selected);
        mobileReviewSend = IconActionButton(Icons.Send, "Send attachments", 18);
        mobileReviewSend.Focusable = false;
        mobileReviewSend.Classes.Remove("icon-btn");
        mobileReviewSend.Classes.Add("primary");
        mobileReviewSend.MinWidth = mobileReviewSend.MinHeight = 48;
        mobileReviewSend.Click += (_, _) =>
        {
            if (workspaceBusy || current?.Id != chat.Id || mobileReviewSend?.IsEnabled != true || !sendButton.IsEnabled) return;
            if (focusedCaptionBox is { } box) pendingCaptions[selected.Id] = box.Text ?? "";
            foreach (var file in WithPendingCaptions(current.StagedFiles))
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
        UpdateMobileReviewSend(sendButton.IsEnabled, $"Send {chat.StagedFiles.Count} to {chat.DisplayName}");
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

    private ScrollViewer CreateReviewStrip(ConversationEntry chat, AttachmentDraft selected)
    {
        var filmstrip = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5 };
        Button? active = null;
        foreach (var file in chat.StagedFiles)
        {
            var tile = new Button { Width = 52, Height = 52,
                Padding = new Thickness(0), ClipToBounds = true, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            tile.Classes.Add("secondary");
            if (file.Id == selected.Id)
            {
                active = tile;
                tile.Content = new Grid
                {
                    Children =
                    {
                        MobileReviewArt(file, Stretch.UniformToFill, 21),
                        new Border { Background = new SolidColorBrush(Color.FromArgb(155, 0, 0, 0)),
                            Child = Icons.Stroke(Icons.Trash, 21, Brushes.White) }
                    }
                };
                tile.BorderBrush = PrimaryBrush;
                tile.BorderThickness = new Thickness(2);
                AutomationProperties.SetName(tile, $"Remove {file.Info.Name}");
                tile.Click += (_, _) => RemoveFileTile(chat, file, tile);
            }
            else
            {
                tile.Content = MobileReviewArt(file, Stretch.UniformToFill, 21);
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

    private Control CreateMobileReviewStage(ConversationEntry chat, AttachmentDraft draft)
    {
        int position = Array.FindIndex(chat.StagedFiles.ToArray(), d => d.Id == draft.Id);
        string size = AttachmentPresentation.Size(draft.Info.Size);
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info);
        Control art;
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
            BindMobileReviewSwipe(poster, chat.StagedFiles, position);
            art = new Grid { Children = { poster, play } };
        }
        else if (image && fileThumbnails.TryGetValue(draft.Id, out var thumbnail))
        {
            var preview = new DraftImagePreview(thumbnail, position, chat.StagedFiles.Count, reducedMotion);
            preview.SwipeRequested += direction =>
            {
                if (!CanUseAttachments() || current?.Id != chat.Id || current.StagedFiles.Count != chat.StagedFiles.Count) return;
                int next = position + direction;
                if ((uint)next < chat.StagedFiles.Count)
                    SelectMobileReviewFile(chat.StagedFiles[next].Id);
            };
            art = new Border
            {
                Background = Brushes.Black, ClipToBounds = true, Child = preview
            };
        }
        else
        {
            var preview = MobileReviewArt(draft, Stretch.Uniform, 64);
            var surface = new Border
            {
                Background = preview is Image ? Brushes.Transparent : InsetBrush, CornerRadius = new CornerRadius(10),
                ClipToBounds = true, Child = preview, VerticalAlignment = VerticalAlignment.Center, MinHeight = 112
            };
            BindMobileReviewSwipe(surface, chat.StagedFiles, position);
            art = surface;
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
        var stage = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"),
            Children = { art, detailsPanel }
        };
        Grid.SetRow(detailsPanel, 1);
        return stage;
    }

    private void BindMobileReviewSwipe(Border art, IReadOnlyList<AttachmentDraft> files, int position)
    {
        IPointer? pointer = null;
        Point start = default;
        art.PointerPressed += (_, e) =>
        {
            if (pointer is not null || e.Pointer.Type != PointerType.Touch || files.Count <= 1) return;
            var point = e.GetPosition(this);
            if (point.X < 24 || point.X > Bounds.Width - 24) return;
            pointer = e.Pointer;
            start = point;
            pointer.Capture(art);
        };
        art.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer) return;
            pointer = null;
            e.Pointer.Capture(null);
            var delta = e.GetPosition(this) - start;
            if (Math.Abs(delta.X) < 56 || Math.Abs(delta.X) < 1.5 * Math.Abs(delta.Y)) return;
            int next = position + (delta.X < 0 ? 1 : -1);
            if ((uint)next < files.Count) SelectMobileReviewFile(files[next].Id);
        };
        art.PointerCaptureLost += (_, _) => pointer = null;
    }
}
