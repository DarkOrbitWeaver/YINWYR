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
    private readonly Border mobileAttachmentReview = new() { IsVisible = false, Background = Palette.Canvas };
    private readonly Button mobileFileSummary = new();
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

    private void RefreshMobileFileSummary(IReadOnlyList<AttachmentDraft> files)
    {
        if (!OperatingSystem.IsAndroid()) return;
        var previews = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        foreach (var file in files.Take(3))
        {
            Control art = fileThumbnails.TryGetValue(file.Id, out var bitmap)
                ? new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
                : Icons.Stroke(AttachmentPresentation.Icon(file.Info.Kind), 18, SecondaryBrush);
            previews.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(5),
                Background = Palette.NestedSurface, ClipToBounds = true, Child = art });
        }
        var label = new TextBlock { Text = files.Count == 1 ? "1 attachment" : $"{files.Count} attachments",
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { previews, label, Icons.Stroke(Icons.ChevronRight, 16, SecondaryBrush) } };
        mobileFileSummary.Content = row;
        AutomationProperties.SetName(mobileFileSummary, files.Count == 1 ? "Review 1 attachment" : $"Review {files.Count} attachments");
    }

    internal void ShowMobileAttachmentReview(string chatId)
    {
        if (!OperatingSystem.IsAndroid() || current?.Id != chatId || current.StagedFiles.Count == 0) return;
        if (mobileAttachmentReview.IsVisible) return;
        ClosePicker();
        mobileReviewSelection = current.StagedFiles.Count == 1 ? current.StagedFiles[0].Id : null;
        mobileAttachmentReview.IsVisible = true;
        RefreshMobileAttachmentReview(force: true);
        chatSurface.IsEnabled = false;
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
        if (selected is null && mobileReviewSelection is { } removed)
        {
            int position = Array.FindIndex(previous.ToArray(), d => d.Id == removed);
            selected = mobileReviewFiles[Math.Clamp(position, 0, mobileReviewFiles.Count - 1)];
            mobileReviewSelection = selected.Id;
        }

        var close = IconActionButton(Icons.ChevronLeft, "Back to composer", 21);
        close.Click += (_, _) => CloseMobileAttachmentReview();
        var title = new TextBlock { Text = selected?.Info.Name ?? $"{chat.StagedFiles.Count} attachments", FontSize = 17, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var browse = IconActionButton(Icons.Grid, "Show all attachments", 19);
        browse.IsVisible = selected is not null && chat.StagedFiles.Count > 1;
        browse.Click += (_, _) => SelectMobileReviewFile(null);
        var add = new Button
        {
            Content = "Add files", MinHeight = 48, Padding = new Thickness(10, 4),
            VerticalContentAlignment = VerticalAlignment.Center
        };
        add.Classes.Add("link");
        add.IsEnabled = chat.StagedFiles.Count < AttachmentDraft.MaxFiles && chat.StagedFiles.All(d => d.IsRegularFile);
        add.Click += (_, _) => ShowAttachmentSources();
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 4,
            Margin = new Thickness(8, 4), Children = { close, title, browse, add } };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(browse, 2);
        Grid.SetColumn(add, 3);

        Control stage = selected is null ? CreateMobileReviewGrid(chat) : CreateMobileReviewStage(chat, selected);
        mobileReviewSend = IconActionButton(Icons.Send, "Send attachments", 18);
        mobileReviewSend.Classes.Remove("icon-btn");
        mobileReviewSend.Classes.Add("primary");
        mobileReviewSend.MinWidth = mobileReviewSend.MinHeight = 48;
        mobileReviewSend.Click += (_, _) =>
        {
            if (mobileReviewSend?.IsEnabled != true) return;
            if (focusedCaptionBox is not null && !CommitFocusedCaption()) return;
            if (!sendButton.IsEnabled) return;
            CloseMobileAttachmentReview();
            RequestSend();
        };
        UpdateMobileReviewSend(sendButton.IsEnabled, AutomationProperties.GetName(sendButton) ?? "Send attachments");
        Control summary = selected is not null && chat.StagedFiles.Count > 1
            ? CreateReviewStrip(chat, selected)
            : new TextBlock
            {
                Text = chat.DisplayName, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis
            };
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
            var tile = new Button { Content = MobileReviewArt(file, Stretch.UniformToFill, 21), Width = 52, Height = 52,
                Padding = new Thickness(0), ClipToBounds = true, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch };
            tile.Classes.Add("secondary");
            tile.Classes.Set("source-selected", file.Id == selected.Id);
            AutomationProperties.SetName(tile, file.Info.Name);
            if (file.Id == selected.Id) active = tile;
            tile.Click += (_, _) => SelectMobileReviewFile(file.Id);
            filmstrip.Children.Add(tile);
        }
        var stripScroll = new ScrollViewer { Content = filmstrip, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsScrollChainingEnabled = false };
        if (active is { } selectedTile)
            selectedTile.Loaded += (_, _) => selectedTile.BringIntoView();
        return stripScroll;
    }

    private void SelectMobileReviewFile(Guid? id)
    {
        if (mobileReviewSelection == id) return;
        mobileReviewSelection = id;
        RefreshMobileAttachmentReview(force: true);
    }

    private ScrollViewer CreateMobileReviewGrid(ConversationEntry chat)
    {
        var tiles = new WrapPanel { Margin = new Thickness(8) };
        foreach (var draft in chat.StagedFiles) tiles.Children.Add(CreateMobileReviewTile(chat, draft));
        void ResizeTiles(double width)
        {
            int columns = Math.Clamp((int)(width / 112), 2, 5);
            double size = Math.Max(80, (width - 16) / columns);
            tiles.ItemWidth = size;
            tiles.ItemHeight = size + 28;
        }
        var scroll = new ScrollViewer { Content = tiles, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, e) => ResizeTiles(e.NewSize.Width);
        ResizeTiles(Math.Max(240, Bounds.Width));
        return scroll;
    }

    private Control MobileReviewArt(AttachmentDraft draft, Stretch stretch, double size) =>
        fileThumbnails.TryGetValue(draft.Id, out var bitmap)
            ? new Image { Source = bitmap, Stretch = stretch }
            : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), size, SecondaryBrush);

    private Control CreateMobileReviewStage(ConversationEntry chat, AttachmentDraft draft)
    {
        int position = Array.FindIndex(chat.StagedFiles.ToArray(), d => d.Id == draft.Id);
        string size = AttachmentPresentation.Size(draft.Info.Size);
        var metadata = new TextBlock
        {
            Text = chat.StagedFiles.Count == 1 ? size : $"{position + 1} of {chat.StagedFiles.Count} · {size}",
            FontSize = 12, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center
        };
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info);
        Control art;
        if (image && fileThumbnails.TryGetValue(draft.Id, out var thumbnail))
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
                Background = Palette.DeepSurface, CornerRadius = new CornerRadius(16), ClipToBounds = true,
                Margin = new Thickness(0, 8, 0, 8), Child = preview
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
        var remove = IconActionButton(Icons.Trash, $"Remove {draft.Info.Name}", 18);
        remove.Click += (_, _) => RemoveFileTile(chat, draft, remove);
        actions.HorizontalAlignment = HorizontalAlignment.Right;
        var details = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8,
            Children = { metadata, actions, remove }
        };
        Grid.SetColumn(actions, 1);
        Grid.SetColumn(remove, 2);
        var detailsPanel = new StackPanel { Spacing = 6, Children = { details } };
        if (CanCaption(draft))
        {
            var caption = CreateCaptionBox(chat, draft, touch: true);
            caption.Margin = new Thickness(0, 6, 0, 0);
            detailsPanel.Children.Add(caption);
        }
        var stage = new Grid
        {
            RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(12, 0),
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

    private Control CreateMobileReviewTile(ConversationEntry chat, AttachmentDraft draft)
    {
        var preview = new Border { Background = InsetBrush, CornerRadius = new CornerRadius(8), ClipToBounds = true,
            Child = MobileReviewArt(draft, Stretch.UniformToFill, 30) };
        var open = new Button { Content = preview, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
        open.Classes.Add("link");
        AutomationProperties.SetName(open, $"Review {draft.Info.Name}");
        open.Click += (_, _) => SelectMobileReviewFile(draft.Id);
        var remove = new Button { Width = 48, Height = 48, Padding = new Thickness(0),
            Content = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = Palette.Overlay, Child = Icons.Stroke(Icons.Close, 14, PrimaryBrush) },
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        remove.Classes.Add("link");
        AutomationProperties.SetName(remove, $"Remove {draft.Info.Name}");
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Click += (_, _) => RemoveFileTile(chat, draft, remove);
        var imageArea = new Grid { Children = { open, remove } };
        var name = new TextBlock { Text = draft.IsPastedText ? "Pasted text" : draft.Info.Name, FontSize = 12,
            Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 4, 2, 0) };
        var tile = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(3), Children = { imageArea, name } };
        Grid.SetRow(name, 1);
        return tile;
    }
}
