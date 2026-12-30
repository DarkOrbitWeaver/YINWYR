using System.Collections.ObjectModel;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

internal enum MediaLibraryAction { Preview, Send }
internal sealed record MediaLibrarySelection(MediaLibraryItem Item, Guid? DraftId, string? Caption);
internal sealed record MediaLibraryStagedItem(string ItemId, Guid? DraftId, bool Sent = false);

internal sealed partial class ChatPane
{
    private const int MediaLibraryPageSize = 60;
    private int mediaLibraryColumns = 4;
    private const int MediaLibraryThumbLimit = 48;
    private const int MediaLibraryThumbConcurrency = 3;

    private sealed class MediaCell(Button button, Image image, Border placeholder, Border selectionOutline,
        Border check, TextBlock checkText, Border duration, TextBlock durationText)
    {
        public Button Button { get; } = button;
        public Image Image { get; } = image;
        public Border Placeholder { get; } = placeholder;
        public Border SelectionOutline { get; } = selectionOutline;
        public Border Check { get; } = check;
        public TextBlock CheckText { get; } = checkText;
        public Border Duration { get; } = duration;
        public TextBlock DurationText { get; } = durationText;
    }

    internal IMediaLibrary? MediaLibrary { get; set; }
    internal event Action<string, IReadOnlyList<MediaLibrarySelection>, MediaLibraryAction>? MediaLibraryActionRequested;

    private readonly Grid mediaLibraryLayer = new()
    {
        IsVisible = false, Background = Palette.Canvas, ZIndex = 1,
        RowDefinitions = new RowDefinitions("Auto,*,Auto")
    };
    private readonly ObservableCollection<MediaLibraryItem[]> mediaLibraryRows = [];
    private readonly Dictionary<string, WriteableBitmap> mediaLibraryThumbs = new(StringComparer.Ordinal);
    private readonly List<string> mediaLibraryThumbOrder = [];
    private readonly HashSet<string> mediaLibraryThumbLoading = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim mediaLibraryThumbGate = new(MediaLibraryThumbConcurrency, MediaLibraryThumbConcurrency);
    private readonly Dictionary<string, MediaCell> mediaLibraryCells = new(StringComparer.Ordinal);
    private readonly HashSet<string> mediaLibrarySeenIds = new(StringComparer.Ordinal);
    private readonly HashSet<string> mediaLibrarySelection = new(StringComparer.Ordinal);
    private readonly List<string> mediaLibrarySelectionOrder = [];
    private readonly Dictionary<string, Guid> mediaLibraryItemDrafts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> mediaLibraryItemCaptions = new(StringComparer.Ordinal);
    private readonly HashSet<Guid> mediaLibrarySessionDrafts = [];
    private readonly List<MediaLibraryItem> mediaLibraryItems = [];
    private readonly ObservableCollection<MediaLibraryAlbum> mediaLibraryAlbums = [];
    // Every item loaded this picker session, by id. Selections made in one album
    // must still be sendable after switching to another album.
    private readonly Dictionary<string, MediaLibraryItem> mediaLibraryKnownItems = new(StringComparer.Ordinal);
    private readonly Dictionary<string, double> mediaLibraryAlbumScroll = new(StringComparer.Ordinal);
    private ComboBox? mediaLibraryAlbumBox;
    private AttachmentImageView? libraryPhotoPreview;
    private ItemsControl? mediaLibraryRowsView;
    private ScrollViewer? mediaLibraryScroll;
    private TextBlock? mediaLibraryStatus;
    private Border? mediaLibraryStatusFrame;
    private Button? mediaLibraryBackButton;
    private Border? mediaLibraryLimitedBar;
    private Button? mediaLibraryPreviewButton;
    private Button? mediaLibrarySendButton;
    private TextBox? mediaLibraryCaptionBox;
    private TextBlock? mediaLibraryCaptionLimitNote;
    private TextBlock? mediaLibraryMetadataNote;
    private Control? mediaLibraryReturnFocus;
    private CancellationTokenSource? mediaLibraryLoad;
    private string? mediaLibraryChatId;
    private string? mediaLibraryCurrentAlbumId;
    private double? mediaLibraryPendingScroll;
    private int mediaLibraryGeneration, mediaLibraryOffset;
    private int mediaLibraryCapacity = AttachmentDraft.MaxFiles;
    private double mediaLibraryTileSize = 96;
    private bool mediaLibraryLoading, mediaLibraryAtEnd, mediaLibraryBuilt, mediaLibraryReady;
    private bool mediaLibraryActionBusy, mediaLibraryLoadingAlbums;
    private string mediaLibraryGeneralCaption = "";
    private bool mediaLibraryMixedCaptions;

    private async Task OpenMediaLibraryAsync(string chatId)
    {
        if (MediaLibrary is not { } library)
        {
            FilePickerRequested?.Invoke(current!, true);
            return;
        }
        if (current?.Id != chatId || !CanAddFiles()) return;
        int capacity = AttachmentDraft.MaxFiles - current.StagedFiles.Count;
        if (capacity <= 0) return;
        ClosePicker();
        CloseMenus(closeComposer: false);
        EnsureMediaLibraryUi();
        mediaLibraryChatId = chatId;
        mediaLibraryCapacity = capacity;
        mediaLibraryReturnFocus = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        ResetMediaLibraryContents(library.IsLimitedAccess);
        mediaLibraryLayer.IsVisible = true;
        chatSurface.IsEnabled = false;
        UpdateMediaLibraryTileSize(mediaLibraryLayer.Bounds.Width);
        if (!reducedMotion)
            _ = ViewMotion.EnterAsync(mediaLibraryLayer, MotionPrefs.Panel(false), y: 16, initialOpacity: 0.92);
        mediaLibraryBackButton?.Focus();
        int generation = mediaLibraryGeneration;
        var load = mediaLibraryLoad!;
        bool allowed;
        try { allowed = await library.EnsureAccessAsync(load.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            allowed = false;
        }
        if (generation != mediaLibraryGeneration || !mediaLibraryLayer.IsVisible) return;
        if (!allowed)
        {
            CloseMediaLibrary();
            if (current?.Id == chatId) FilePickerRequested?.Invoke(current, true);
            return;
        }
        UpdateMediaLibraryLimitedBar(library.IsLimitedAccess);
        mediaLibraryReady = true;
        _ = LoadMediaLibraryAlbumsAsync(generation);
        await LoadMediaLibraryPageAsync(generation);
    }

    private void ResetMediaLibraryContents(bool limitedAccess)
    {
        CloseLibraryPhotoPreview();
        mediaLibraryGeneration++;
        mediaLibraryLoad?.Cancel();
        mediaLibraryLoad?.Dispose();
        mediaLibraryLoad = new CancellationTokenSource();
        mediaLibraryOffset = 0;
        mediaLibraryAtEnd = false;
        ClearMediaLibraryContents();
        UpdateMediaLibraryLimitedBar(limitedAccess);
        UpdateMediaLibraryFooter();
        SetMediaLibraryStatus("Loading photos and videos…", true);
    }

    private async Task SelectMoreMediaLibraryAsync()
    {
        if (MediaLibrary is not { } library || mediaLibraryLoad is not { } load) return;
        if (mediaLibraryActionBusy) return;
        int generation = mediaLibraryGeneration;
        bool allowed;
        try { allowed = await library.RequestMoreAccessAsync(load.Token); }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            allowed = false;
        }
        if (generation != mediaLibraryGeneration || !mediaLibraryLayer.IsVisible) return;
        if (!allowed)
        {
            SetMediaLibraryStatus("Couldn't change photo access. Use Files instead.", true);
            return;
        }
        string? chatId = mediaLibraryChatId;
        Guid[] draftIds = DiscardSessionDrafts();
        ResetMediaLibraryContents(library.IsLimitedAccess);
        UpdateMediaLibraryLimitedBar(library.IsLimitedAccess);
        mediaLibraryReady = true;
        if (chatId is not null && draftIds.Length > 0)
            AttachmentDraftsDiscardRequested?.Invoke(chatId, draftIds);
        _ = LoadMediaLibraryAlbumsAsync(mediaLibraryGeneration);
        await LoadMediaLibraryPageAsync(mediaLibraryGeneration);
    }

    private void UpdateMediaLibraryLimitedBar(bool limitedAccess)
    {
        if (mediaLibraryLimitedBar is not null) mediaLibraryLimitedBar.IsVisible = limitedAccess;
    }

    private async Task LoadMediaLibraryAlbumsAsync(int generation)
    {
        if (MediaLibrary is not { } library || mediaLibraryLoad is not { } load || mediaLibraryLoadingAlbums) return;
        mediaLibraryLoadingAlbums = true;
        try
        {
            var albums = await library.ListAlbumsAsync(load.Token);
            if (generation != mediaLibraryGeneration || load.Token.IsCancellationRequested || !mediaLibraryLayer.IsVisible)
                return;
            mediaLibraryAlbums.Clear();
            foreach (var album in albums) mediaLibraryAlbums.Add(album);
            if (albums.Count == 0) return;

            // First loaded page used Recents, and the first album is Recents.
            mediaLibraryCurrentAlbumId = albums[0].Id;
            if (mediaLibraryAlbumBox is not null) mediaLibraryAlbumBox.SelectedItem = albums[0];
            UpdateMediaLibraryAlbumBox();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (generation == mediaLibraryGeneration)
            {
                // No albums is fine: the picker just stays on the flat Recents grid.
                mediaLibraryAlbums.Clear();
                UpdateMediaLibraryAlbumBox();
                System.Diagnostics.Trace.TraceWarning("Couldn't load the media albums.");
            }
        }
        finally
        {
            if (generation == mediaLibraryGeneration) mediaLibraryLoadingAlbums = false;
        }
    }

    private void UpdateMediaLibraryAlbumBox()
    {
        if (mediaLibraryAlbumBox is null) return;
        mediaLibraryAlbumBox.IsVisible = mediaLibraryAlbums.Count > 1;
        mediaLibraryAlbumBox.IsEnabled = !mediaLibraryActionBusy;
    }

    // Switching albums resets paging and the grid only. The selection,
    // drafts and captions are session state keyed by item id and stay put.
    private void SwitchMediaLibraryAlbum(MediaLibraryAlbum album)
    {
        if (mediaLibraryActionBusy || libraryPhotoPreview is not null || !mediaLibraryReady ||
            !mediaLibraryLayer.IsVisible || mediaLibraryLoad is null) return;
        if (string.Equals(album.Id, mediaLibraryCurrentAlbumId, StringComparison.Ordinal)) return;

        string fromKey = mediaLibraryCurrentAlbumId ?? "";
        if (mediaLibraryScroll is not null) mediaLibraryAlbumScroll[fromKey] = mediaLibraryScroll.Offset.Y;

        mediaLibraryGeneration++;
        int generation = mediaLibraryGeneration;
        mediaLibraryLoad.Cancel();
        mediaLibraryLoad.Dispose();
        mediaLibraryLoad = new CancellationTokenSource();
        mediaLibraryCurrentAlbumId = album.Id;
        mediaLibraryPendingScroll = mediaLibraryAlbumScroll.TryGetValue(album.Id ?? "", out double savedY) ? savedY : null;
        mediaLibraryOffset = 0;
        mediaLibraryAtEnd = false;
        mediaLibraryLoading = false;
        mediaLibraryLoadingAlbums = false;
        mediaLibraryReady = false;
        mediaLibraryItems.Clear();
        mediaLibraryRows.Clear();
        mediaLibrarySeenIds.Clear();

        // Keep the thumbnail cache (keyed by item id, trimmed to a limit already);
        // just unbind the cells. Loads still in flight get dropped by their guards.
        foreach (var cell in mediaLibraryCells.Values)
        {
            cell.Image.Source = null;
            cell.Placeholder.IsVisible = true;
        }
        mediaLibraryCells.Clear();
        mediaLibraryThumbLoading.Clear();
        if (mediaLibraryScroll is not null) mediaLibraryScroll.Offset = new Vector(0, 0);
        SetMediaLibraryStatus("Loading photos and videos…", true);
        mediaLibraryReady = true;
        _ = LoadMediaLibraryPageAsync(generation);
    }

    private void EnsureMediaLibraryUi()
    {
        if (mediaLibraryBuilt) return;
        mediaLibraryBuilt = true;
        var back = IconActionButton(Icons.ChevronLeft, "Back", 21);
        back.Click += (_, _) => CancelMediaLibrary();
        mediaLibraryBackButton = back;
        var title = new TextBlock
        {
            Text = "Photos & videos", FontSize = 17, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        var more = new Button
        {
            Content = "Select more", MinHeight = 48, Padding = new Thickness(8, 0),
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        more.Classes.Add("link");
        AutomationProperties.SetName(more, "Select more photos and videos");
        more.Click += (_, _) => _ = SelectMoreMediaLibraryAsync();
        var files = new Button
        {
            Content = "Files", MinHeight = 48, MinWidth = 48, Padding = new Thickness(8, 0),
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        files.Classes.Add("link");
        AutomationProperties.SetName(files, "Browse files");
        files.Click += (_, _) =>
        {
            string? chatId = mediaLibraryChatId;
            // The system picker starts its own workspace operation; leave any staged
            // review drafts recoverable instead of racing a cleanup operation.
            _ = DiscardSessionDrafts();
            CloseMediaLibrary(restoreFocus: false);
            if (chatId is not null && current?.Id == chatId) FilePickerRequested?.Invoke(current, false);
        };
        var density = new Button
        {
            MinWidth = 44, MinHeight = 48, Padding = new Thickness(4, 0),
            VerticalContentAlignment = VerticalAlignment.Center, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        density.Classes.Add("link");
        void UpdateDensityLabel()
        {
            density.Content = $"{mediaLibraryColumns}×";
            AutomationProperties.SetName(density, $"Grid size, {mediaLibraryColumns} columns");
        }
        UpdateDensityLabel();
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"), ColumnSpacing = 4,
            Margin = new Thickness(8, 4, 8, 4), Children = { back, title, density, files }
        };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(density, 2);
        Grid.SetColumn(files, 3);
        var limitedText = new TextBlock
        {
            Text = "Only items you selected are shown", FontSize = 12.5, Foreground = SecondaryBrush,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var limitedGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8,
            Children = { limitedText, more }
        };
        Grid.SetColumn(more, 1);
        mediaLibraryLimitedBar = new Border
        {
            Background = Palette.Inset, CornerRadius = new CornerRadius(10), Padding = new Thickness(12, 2),
            Margin = new Thickness(12, 0, 12, 6), IsVisible = false, Child = limitedGrid
        };
        mediaLibraryAlbumBox = new ComboBox
        {
            MinHeight = 48, Margin = new Thickness(12, 0, 12, 6),
            HorizontalAlignment = HorizontalAlignment.Stretch, IsVisible = false
        };
        AutomationProperties.SetName(mediaLibraryAlbumBox, "Photo album");
        ToolTip.SetTip(mediaLibraryAlbumBox, "Photo album");
        mediaLibraryAlbumBox.ItemTemplate = new FuncDataTemplate<MediaLibraryAlbum>((album, _) =>
        {
            // The selection box builds this with no selection while albums clear.
            if (album is null) return new TextBlock { FontSize = 14 };
            string count = album.Count == 1 ? "1 item" : album.Count + " items";
            return new TextBlock
            {
                Text = album.Name + " · " + count, FontSize = 14,
                VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
            };
        });
        mediaLibraryAlbumBox.ItemsSource = mediaLibraryAlbums;
        mediaLibraryAlbumBox.SelectionChanged += (_, _) =>
        {
            if (mediaLibraryAlbumBox?.SelectedItem is MediaLibraryAlbum album)
                SwitchMediaLibraryAlbum(album);
        };
        var headerHost = new StackPanel { Children = { header, mediaLibraryAlbumBox, mediaLibraryLimitedBar } };

        mediaLibraryRowsView = new ItemsControl
        {
            ItemsSource = mediaLibraryRows,
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<MediaLibraryItem[]>((_, _) => CreateMediaLibraryRow(), supportsRecycling: true),
            Margin = new Thickness(4, 6, 4, 6)
        };
        mediaLibraryScroll = new ScrollViewer
        {
            Content = mediaLibraryRowsView,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Hidden,
            IsScrollChainingEnabled = false
        };
        void ChangeColumns(int count, Point anchor)
        {
            if (count == mediaLibraryColumns || mediaLibraryActionBusy || !mediaLibraryReady) return;
            var scroll = mediaLibraryScroll;
            double pitch = mediaLibraryTileSize + 4;
            double position = Math.Max(0, scroll.Offset.Y + anchor.Y - 6) / pitch;
            int row = (int)position;
            int index = row * mediaLibraryColumns + Math.Clamp((int)((anchor.X - 4) / pitch), 0, mediaLibraryColumns - 1);
            index = Math.Clamp(index, 0, Math.Max(0, mediaLibraryItems.Count - 1));
            mediaLibraryColumns = count;
            UpdateDensityLabel();
            mediaLibraryCells.Clear();
            mediaLibraryRows.Clear();
            UpdateMediaLibraryTileSize(mediaLibraryLayer.Bounds.Width);
            // Recycled rows have a fixed number of cells.
            mediaLibraryRowsView.ItemTemplate = new FuncDataTemplate<MediaLibraryItem[]>((_, _) => CreateMediaLibraryRow(), supportsRecycling: true);
            SyncMediaLibraryRows(0);
            scroll.UpdateLayout();
            scroll.Offset = new Vector(0, Math.Max(0, (index / count + position - row) * (mediaLibraryTileSize + 4) + 6 - anchor.Y));
        }
        density.Click += (_, _) => ChangeColumns(mediaLibraryColumns == 2 ? 4 : mediaLibraryColumns - 1,
            new Point(mediaLibraryScroll.Bounds.Width / 2, mediaLibraryScroll.Bounds.Height / 2));
        bool resized = false;
        mediaLibraryScroll.GestureRecognizers.Add(new PinchGestureRecognizer());
        mediaLibraryScroll.AddHandler(InputElement.PinchEvent, (_, e) =>
        {
            if (!resized && (e.Scale > 1.2 || e.Scale < 0.82))
            {
                resized = true;
                ChangeColumns(Math.Clamp(mediaLibraryColumns + (e.Scale > 1 ? -1 : 1), 2, 4), e.ScaleOrigin);
            }
            e.Handled = true;
        });
        mediaLibraryScroll.AddHandler(InputElement.PinchEndedEvent, (_, _) => resized = false);
        var handle = CreateLibraryScrollHandle(mediaLibraryScroll);
        mediaLibraryScroll.ScrollChanged += (_, _) =>
        {
            if (!mediaLibraryLayer.IsVisible || !mediaLibraryReady || mediaLibraryLoading || mediaLibraryAtEnd ||
                mediaLibraryScroll is null) return;
            double remaining = mediaLibraryScroll.Extent.Height - mediaLibraryScroll.Viewport.Height - mediaLibraryScroll.Offset.Y;
            if (remaining <= Math.Max(240, mediaLibraryScroll.Viewport.Height * 1.1))
                _ = LoadMediaLibraryPageAsync(mediaLibraryGeneration);
        };
        mediaLibraryStatus = new TextBlock
        {
            FontSize = 13.5, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap,
            TextAlignment = TextAlignment.Center, MaxWidth = 300
        };
        mediaLibraryStatusFrame = new Border
        {
            Background = Palette.Overlay, CornerRadius = new CornerRadius(12), Padding = new Thickness(14, 8),
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false, IsHitTestVisible = false, Child = mediaLibraryStatus
        };
        var body = new Grid { Children = { mediaLibraryScroll, handle, mediaLibraryStatusFrame } };
        mediaLibraryLayer.SizeChanged += (_, e) => UpdateMediaLibraryTileSize(e.NewSize.Width);

        mediaLibraryPreviewButton = new Button
        {
            Width = 48, Height = 48, MinWidth = 48, MinHeight = 48, Padding = new Thickness(0),
            VerticalAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(12), Background = Palette.Inset,
            BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1), IsEnabled = false,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch,
            Content = Icons.Stroke(Icons.Image, 20, SecondaryBrush)
        };
        mediaLibraryPreviewButton.Classes.Add("link");
        mediaLibraryPreviewButton.Classes.Add("media-card");
        AutomationProperties.SetName(mediaLibraryPreviewButton, "Review selected media");
        ToolTip.SetTip(mediaLibraryPreviewButton, "Review selected media");
        mediaLibraryPreviewButton.Click += (_, _) => StartMediaLibraryAction(MediaLibraryAction.Preview);
        mediaLibraryCaptionBox = new TextBox
        {
            PlaceholderText = "Add a caption", MinHeight = 48, FontSize = MessageFontSize,
            Padding = new Thickness(10, 8), BorderThickness = new Thickness(0),
            Background = Brushes.Transparent, IsEnabled = false,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        mediaLibraryCaptionBox.Classes.Add("obsidian-inner");
        AutomationProperties.SetName(mediaLibraryCaptionBox, "Caption for selected media");
        mediaLibraryCaptionBox.TextChanged += (_, _) =>
        {
            string text = mediaLibraryCaptionBox.Text ?? "";
            string expected = mediaLibraryMixedCaptions ? "" : mediaLibraryGeneralCaption;
            if (!string.Equals(text, expected, StringComparison.Ordinal))
                ApplyMediaLibraryCaptionToSelection();
            UpdateMediaLibraryCaptionLimitNote();
        };
        var captionFrame = new Border
        {
            Background = Palette.Inset, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), Child = mediaLibraryCaptionBox
        };
        mediaLibraryCaptionLimitNote = CreateCaptionLimitNote();
        mediaLibraryCaptionLimitNote.Margin = new Thickness(4, 2, 0, 0);
        mediaLibraryMetadataNote = new TextBlock
        {
            FontSize = 11.5, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        var captionColumn = new StackPanel
        {
            Children = { captionFrame, mediaLibraryCaptionLimitNote, mediaLibraryMetadataNote }
        };
        mediaLibrarySendButton = new Button
        {
            Height = 48, VerticalAlignment = VerticalAlignment.Center,
            MinHeight = 48, MinWidth = 64, Padding = new Thickness(12, 0), IsEnabled = false,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = Icons.Stroke(Icons.Send, 18, MutedBrush)
        };
        mediaLibrarySendButton.Classes.Add("primary");
        AutomationProperties.SetName(mediaLibrarySendButton, "Send selected media");
        ToolTip.SetTip(mediaLibrarySendButton, "Send selected media");
        mediaLibrarySendButton.Click += (_, _) => StartMediaLibraryAction(MediaLibraryAction.Send);
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8,
            Children = { mediaLibraryPreviewButton, captionColumn, mediaLibrarySendButton }
        };
        Grid.SetColumn(captionColumn, 1);
        Grid.SetColumn(mediaLibrarySendButton, 2);
        var footerFrame = new Border
        {
            Background = PanelBrush, BorderBrush = DividerBrush, BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(12, 8), Child = footer
        };
        mediaLibraryLayer.Children.Add(headerHost);
        Grid.SetRow(body, 1);
        mediaLibraryLayer.Children.Add(body);
        Grid.SetRow(footerFrame, 2);
        mediaLibraryLayer.Children.Add(footerFrame);
    }

    private static Control CreateLibraryScrollHandle(ScrollViewer scroll)
    {
        const double height = 56;
        var offset = new TranslateTransform();
        var grip = new Border
        {
            Width = 10, Height = 40, CornerRadius = new CornerRadius(5), Background = Brushes.White,
            BorderBrush = Brushes.Black, BorderThickness = new Thickness(2),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 5, 0)
        };
        var handle = new Border
        {
            Width = 36, Height = height, Background = Brushes.Transparent, Child = grip,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = offset, IsVisible = false
        };
        AutomationProperties.SetName(handle, "Scroll through photos and videos");
        IPointer? pointer = null;
        double grab = 0;
        double Track() => Math.Max(1, scroll.Bounds.Height - height);
        double Range() => Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height);
        void Position()
        {
            handle.IsVisible = Range() > 0 && scroll.Bounds.Height > height;
            if (pointer is null && handle.IsVisible)
                offset.Y = Track() * Math.Clamp(scroll.Offset.Y / Range(), 0, 1);
        }
        scroll.ScrollChanged += (_, _) => Position();
        scroll.SizeChanged += (_, _) => Position();
        handle.PointerPressed += (_, e) =>
        {
            if (pointer is not null) return;
            pointer = e.Pointer;
            grab = e.GetPosition(scroll).Y - offset.Y;
            pointer.Capture(handle);
            grip.Width = 16;
            e.Handled = true;
        };
        handle.PointerMoved += (_, e) =>
        {
            if (e.Pointer != pointer) return;
            offset.Y = Math.Clamp(e.GetPosition(scroll).Y - grab, 0, Track());
            scroll.Offset = new Vector(0, Range() * offset.Y / Track());
            e.Handled = true;
        };
        handle.PointerReleased += (_, e) =>
        {
            if (pointer != e.Pointer) return;
            e.Pointer.Capture(null);
            e.Handled = true;
        };
        handle.PointerCaptureLost += (_, _) =>
        {
            pointer = null;
            grip.Width = 10;
            Position();
        };
        return handle;
    }

    private async Task LoadMediaLibraryPageAsync(int generation)
    {
        if (!mediaLibraryReady || mediaLibraryLoading || mediaLibraryAtEnd ||
            MediaLibrary is not { } library || mediaLibraryLoad is not { } load)
            return;
        mediaLibraryLoading = true;
        var token = load.Token;
        try
        {
            int previousCount = mediaLibraryItems.Count;
            const int maxDuplicatePages = 4;
            for (int attempt = 0; attempt < maxDuplicatePages; attempt++)
            {
                var page = await library.ListAsync(mediaLibraryOffset, MediaLibraryPageSize, mediaLibraryCurrentAlbumId, token);
                if (generation != mediaLibraryGeneration || token.IsCancellationRequested || !mediaLibraryLayer.IsVisible)
                    return;
                mediaLibraryOffset += page.Count;
                if (page.Count < MediaLibraryPageSize) mediaLibraryAtEnd = true;
                int before = mediaLibraryItems.Count;
                foreach (var item in page)
                {
                    mediaLibraryKnownItems.TryAdd(item.Id, item);
                    if (mediaLibrarySeenIds.Add(item.Id))
                        mediaLibraryItems.Add(item);
                }
                if (mediaLibraryItems.Count > before || page.Count < MediaLibraryPageSize) break;
            }
            if (mediaLibraryItems.Count > previousCount)
                SyncMediaLibraryRows(previousCount);
            if (mediaLibraryPendingScroll is { } restoreY && mediaLibraryItems.Count > 0)
            {
                mediaLibraryPendingScroll = null;
                double y = Math.Max(0, restoreY);
                Avalonia.Threading.Dispatcher.UIThread.Post(() =>
                {
                    if (generation == mediaLibraryGeneration && mediaLibraryScroll is not null)
                        mediaLibraryScroll.Offset = new Vector(0, y);
                });
            }
            if (mediaLibraryItems.Count == 0)
            {
                if (mediaLibraryCurrentAlbumId is null)
                    SetMediaLibraryStatus("No photos or videos yet", true);
                else
                {
                    string albumName = "this album";
                    foreach (var album in mediaLibraryAlbums)
                    {
                        if (album.Id == mediaLibraryCurrentAlbumId)
                        {
                            albumName = album.Name;
                            break;
                        }
                    }
                    SetMediaLibraryStatus("No photos or videos in " + albumName, true);
                }
            }
            else
                SetMediaLibraryStatus("", false);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (generation == mediaLibraryGeneration)
            {
                if (mediaLibraryItems.Count == 0)
                    SetMediaLibraryStatus("Couldn't load your library. Use Files instead.", true);
                else
                {
                    mediaLibraryAtEnd = true;
                    System.Diagnostics.Trace.TraceWarning("Couldn't load the next media library page.");
                }
            }
        }
        finally
        {
            if (generation == mediaLibraryGeneration) mediaLibraryLoading = false;
        }
    }

    private void SyncMediaLibraryRows(int previousItemCount)
    {
        int firstChangedRow = previousItemCount / mediaLibraryColumns;
        int rowCount = (mediaLibraryItems.Count + mediaLibraryColumns - 1) / mediaLibraryColumns;
        for (int rowIndex = firstChangedRow; rowIndex < rowCount; rowIndex++)
        {
            var row = new MediaLibraryItem[mediaLibraryColumns];
            for (int column = 0; column < mediaLibraryColumns; column++)
            {
                int itemIndex = rowIndex * mediaLibraryColumns + column;
                if (itemIndex < mediaLibraryItems.Count) row[column] = mediaLibraryItems[itemIndex];
            }
            if (rowIndex < mediaLibraryRows.Count) mediaLibraryRows[rowIndex] = row;
            else mediaLibraryRows.Add(row);
        }
    }

    private Control CreateMediaLibraryRow()
    {
        var grid = new UniformGrid { Columns = mediaLibraryColumns, Rows = 1, Height = mediaLibraryTileSize + 4 };
        var cells = new MediaCell[mediaLibraryColumns];
        for (int i = 0; i < mediaLibraryColumns; i++)
        {
            var image = new Image { Stretch = Stretch.UniformToFill };
            var placeholder = new Border
            {
                Background = InsetBrush, Child = Icons.Stroke(Icons.Image, 22, SecondaryBrush)
            };
            var selectionOutline = new Border
            {
                Background = Palette.SelectionVeil, BorderBrush = PrimaryBrush, BorderThickness = new Thickness(2),
                CornerRadius = new CornerRadius(9), IsVisible = false, IsHitTestVisible = false
            };
            var checkText = new TextBlock
            {
                FontSize = 11.5, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
            var check = new Border
            {
                Width = 26, Height = 26, CornerRadius = new CornerRadius(13), Background = Palette.Overlay,
                BorderBrush = PrimaryBrush, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(6), IsVisible = false, Child = checkText
            };
            var durationText = new TextBlock
            {
                FontSize = 11, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush
            };
            var duration = new Border
            {
                Background = Palette.Overlay, CornerRadius = new CornerRadius(4),
                Padding = new Thickness(4, 2), HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom, Margin = new Thickness(5), IsVisible = false,
                Child = durationText
            };
            var content = new Grid { ClipToBounds = true, Children = { placeholder, image, selectionOutline, check, duration } };
            var tileFrame = new Border
            {
                CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = content
            };
            var button = new Button
            {
                Content = tileFrame, Padding = new Thickness(0), MinWidth = 0, MinHeight = 0,
                Background = Brushes.Transparent, BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(10),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Margin = new Thickness(2)
            };
            button.Classes.Add("media-card");
            AutomationProperties.SetName(button, "Media item");
            MediaCell cell = new(button, image, placeholder, selectionOutline, check, checkText, duration, durationText);
            cells[i] = cell;
            button.SetValue(InputElement.IsHoldingEnabledProperty, true);
            button.Holding += (_, e) =>
            {
                if (e.Handled || e.HoldingState != HoldingState.Started ||
                    button.Tag is not MediaLibraryItem { IsVideo: false } item) return;
                e.Handled = true;
                _ = PreviewLibraryPhotoAsync(item);
            };
            button.Click += (_, _) =>
            {
                if (libraryPhotoPreview is null && !workspaceBusy && !mediaLibraryActionBusy &&
                    button.Tag is MediaLibraryItem item)
                    ToggleMediaLibrarySelection(item);
            };
            grid.Children.Add(button);
        }
        grid.DataContextChanged += (_, _) =>
        {
            var row = grid.DataContext as MediaLibraryItem[];
            for (int i = 0; i < cells.Length; i++)
                BindMediaLibraryCell(cells[i], row is not null && i < row.Length ? row[i] : null);
        };
        return grid;
    }

    private async Task PreviewLibraryPhotoAsync(MediaLibraryItem item)
    {
        if (!mediaLibraryLayer.IsVisible || libraryPhotoPreview is not null ||
            MediaLibrary is not { } library || mediaLibraryLoad is not { } load) return;

        var token = load.Token;
        using var view = new AttachmentImageView([new AttachmentGalleryItem(item.Id, item.Name, null)], 0,
            async (_, ct) =>
            {
                var photo = await library.LoadThumbnailAsync(item, 1600, ct);
                return photo is null ? null : new DecodedAttachmentImage(photo.Width, photo.Height, photo.Pixels);
            });
        libraryPhotoPreview = view;
        Grid.SetRowSpan(view, 3);
        mediaLibraryLayer.Children.Add(view);
        try { await view.WaitForCloseAsync(token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        finally
        {
            mediaLibraryLayer.Children.Remove(view);
            if (libraryPhotoPreview == view)
            {
                libraryPhotoPreview = null;
                if (mediaLibraryLayer.IsVisible && mediaLibraryCells.TryGetValue(item.Id, out var cell))
                    cell.Button.Focus();
            }
        }
    }

    private bool CloseLibraryPhotoPreview()
    {
        if (libraryPhotoPreview is not { } preview) return false;
        preview.Close();
        return true;
    }

    private void UpdateMediaLibraryTileSize(double width)
    {
        if (width <= 0 || mediaLibraryRowsView is null) return;
        double size = Math.Max(72, Math.Floor((width - mediaLibraryColumns * 4 - 8) / mediaLibraryColumns));
        if (Math.Abs(size - mediaLibraryTileSize) < 0.5) return;
        mediaLibraryTileSize = size;
        foreach (var row in mediaLibraryRowsView.GetVisualDescendants().OfType<UniformGrid>())
            row.Height = size + 4;
    }

    private void BindMediaLibraryCell(MediaCell cell, MediaLibraryItem? item)
    {
        if (cell.Button.Tag is MediaLibraryItem previous &&
            mediaLibraryCells.TryGetValue(previous.Id, out var mapped) && ReferenceEquals(mapped, cell))
            mediaLibraryCells.Remove(previous.Id);
        if (cell.Image.Tag is string previousImageId &&
            mediaLibraryThumbs.TryGetValue(previousImageId, out var previousBitmap))
        {
            if (ReferenceEquals(cell.Image.Source, previousBitmap)) cell.Image.Source = null;
        }
        cell.Button.Tag = item;
        cell.Button.IsVisible = item is not null;
        if (item is null)
        {
            cell.SelectionOutline.IsVisible = false;
            cell.Check.IsVisible = false;
            cell.Duration.IsVisible = false;
            cell.Image.Source = null;
            cell.Image.Tag = null;
            cell.Placeholder.IsVisible = true;
            AutomationProperties.SetHelpText(cell.Button, "");
            AutomationProperties.SetName(cell.Button, "Media item");
            return;
        }
        mediaLibraryCells[item.Id] = cell;
        cell.Image.Tag = item.Id;
        cell.Duration.IsVisible = item.IsVideo;
        cell.DurationText.Text = item.IsVideo ? FormatMediaDuration(item.DurationMilliseconds) : "";
        if (mediaLibraryThumbs.TryGetValue(item.Id, out var bitmap))
        {
            TouchMediaLibraryThumb(item.Id);
            cell.Placeholder.IsVisible = false;
            cell.Image.Source = bitmap;
        }
        else
        {
            cell.Placeholder.IsVisible = true;
            cell.Image.Source = null;
            _ = LoadMediaLibraryThumbnailAsync(item);
        }
        ApplyMediaCellSelection(cell, item);
    }

    private async Task LoadMediaLibraryThumbnailAsync(MediaLibraryItem item)
    {
        if (MediaLibrary is not { } library || mediaLibraryLoad is not { } load ||
            mediaLibraryThumbs.ContainsKey(item.Id) || !mediaLibraryThumbLoading.Add(item.Id))
            return;
        var token = load.Token;
        try
        {
            await mediaLibraryThumbGate.WaitAsync(token);
            try
            {
                if (token.IsCancellationRequested || !ReferenceEquals(mediaLibraryLoad, load) ||
                    !mediaLibraryLayer.IsVisible || mediaLibraryThumbs.ContainsKey(item.Id))
                    return;
                if (!mediaLibraryCells.TryGetValue(item.Id, out var bound) || bound.Image.Tag as string != item.Id)
                    return;
                var thumbnail = await library.LoadThumbnailAsync(item, 220, token);
                if (thumbnail is null) return;
                using var decoded = new DecodedAttachmentImage(thumbnail.Width, thumbnail.Height, thumbnail.Pixels);
                if (token.IsCancellationRequested || !ReferenceEquals(mediaLibraryLoad, load) ||
                    !mediaLibraryLayer.IsVisible || mediaLibraryThumbs.ContainsKey(item.Id) ||
                    !mediaLibraryCells.ContainsKey(item.Id))
                    return;
                var bitmap = AttachmentBitmap.Create(decoded);
                if (token.IsCancellationRequested || !ReferenceEquals(mediaLibraryLoad, load) || !mediaLibraryLayer.IsVisible)
                {
                    AttachmentBitmap.ClearAndDispose(bitmap);
                    return;
                }
                mediaLibraryThumbs[item.Id] = bitmap;
                mediaLibraryThumbOrder.Add(item.Id);
                if (mediaLibraryCells.TryGetValue(item.Id, out var cell) && cell.Image.Tag as string == item.Id)
                {
                    cell.Placeholder.IsVisible = false;
                    cell.Image.Source = bitmap;
                }
                TrimMediaLibraryThumbnails();
                if (mediaLibrarySelectionOrder.Count > 0 && mediaLibrarySelectionOrder[0] == item.Id)
                    UpdateMediaLibraryFooter();
            }
            finally { mediaLibraryThumbGate.Release(); }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            System.Diagnostics.Trace.TraceWarning("Couldn't load a media thumbnail.");
        }
        finally { if (ReferenceEquals(mediaLibraryLoad, load)) mediaLibraryThumbLoading.Remove(item.Id); }
    }

    private void TouchMediaLibraryThumb(string id)
    {
        int index = mediaLibraryThumbOrder.IndexOf(id);
        if (index < 0) return;
        mediaLibraryThumbOrder.RemoveAt(index);
        mediaLibraryThumbOrder.Add(id);
    }

    private void TrimMediaLibraryThumbnails()
    {
        int examined = 0;
        while (mediaLibraryThumbs.Count > MediaLibraryThumbLimit && examined < mediaLibraryThumbOrder.Count)
        {
            string oldest = mediaLibraryThumbOrder[0];
            mediaLibraryThumbOrder.RemoveAt(0);
            examined++;
            if (mediaLibraryCells.ContainsKey(oldest))
            {
                mediaLibraryThumbOrder.Add(oldest);
                continue;
            }
            if (mediaLibraryThumbs.Remove(oldest, out var bitmap)) AttachmentBitmap.ClearAndDispose(bitmap);
        }
    }

    private void ToggleMediaLibrarySelection(MediaLibraryItem item)
    {
        if (mediaLibrarySelection.Remove(item.Id))
        {
            mediaLibrarySelectionOrder.Remove(item.Id);
            mediaLibraryItemCaptions.Remove(item.Id);
            if (mediaLibraryItemDrafts.Remove(item.Id, out var draftId))
            {
                mediaLibrarySessionDrafts.Remove(draftId);
                if (mediaLibraryChatId is { } chatId)
                    AttachmentDraftsDiscardRequested?.Invoke(chatId, [draftId]);
            }
        }
        else
        {
            if (mediaLibrarySelectionOrder.Count >= mediaLibraryCapacity)
            {
                SetMediaLibraryStatus(mediaLibraryCapacity == 1
                    ? "Choose up to 1 item."
                    : $"Choose up to {mediaLibraryCapacity} items.", true);
                return;
            }
            mediaLibrarySelection.Add(item.Id);
            mediaLibrarySelectionOrder.Add(item.Id);
        }
        RecomputeMediaLibraryCaptionSummary();
        if (mediaLibrarySelectionOrder.Count > 0)
            SetMediaLibraryStatus("", false);
        foreach (var cell in mediaLibraryCells.Values)
            if (cell.Button.Tag is MediaLibraryItem cellItem)
                ApplyMediaCellSelection(cell, cellItem);
        UpdateMediaLibraryFooter();
    }

    private void ApplyMediaCellSelection(MediaCell cell, MediaLibraryItem item)
    {
        int position = mediaLibrarySelectionOrder.IndexOf(item.Id);
        bool selected = position >= 0;
        AutomationProperties.SetHelpText(cell.Button, item.IsVideo ? "" : "Hold to preview and zoom");
        cell.SelectionOutline.IsVisible = selected;
        cell.Check.IsVisible = selected;
        cell.CheckText.Text = selected ? (position + 1).ToString() : "";
        AutomationProperties.SetName(cell.Button,
            selected ? $"{item.Name}, selected {position + 1}" : item.Name);
    }

    private void UpdateMediaLibraryFooter()
    {
        int count = mediaLibrarySelectionOrder.Count;
        bool enabled = count > 0 && !mediaLibraryActionBusy && !workspaceBusy;
        if (mediaLibraryPreviewButton is not null)
        {
            mediaLibraryPreviewButton.IsEnabled = enabled;
            mediaLibraryPreviewButton.Content = BuildMediaLibraryPreviewContent(count);
            AutomationProperties.SetName(mediaLibraryPreviewButton,
                count > 0 ? $"Review {count} selected media" : "Review selected media");
            ToolTip.SetTip(mediaLibraryPreviewButton, count > 0 ? $"Review {count} selected media" : "Review selected media");
        }
        if (mediaLibraryCaptionBox is not null)
        {
            mediaLibraryCaptionBox.IsEnabled = enabled;
            UpdateMediaLibraryCaptionHint();
        }
        if (mediaLibrarySendButton is not null)
        {
            mediaLibrarySendButton.IsEnabled = enabled;
            mediaLibrarySendButton.Content = BuildMediaLibrarySendContent(count, enabled);
            string name = count > 0 ? $"Send {count} selected media" : "Send selected media";
            AutomationProperties.SetName(mediaLibrarySendButton, name);
            ToolTip.SetTip(mediaLibrarySendButton, name);
        }
        if (mediaLibraryAlbumBox is not null)
            mediaLibraryAlbumBox.IsEnabled = !mediaLibraryActionBusy;
        UpdateMediaLibraryMetadataNote();
    }

    private void UpdateMediaLibraryMetadataNote()
    {
        if (mediaLibraryMetadataNote is not { } note) return;
        var selected = mediaLibrarySelectionOrder
            .Where(mediaLibraryKnownItems.ContainsKey)
            .Select(id => mediaLibraryKnownItems[id])
            .ToArray();
        if (selected.Length == 0)
        {
            note.Text = "";
            note.IsVisible = false;
            AutomationProperties.SetName(note, null);
            return;
        }

        bool cleanablePhotosOnly = selected.All(item =>
            !item.IsVideo && AttachmentMetadataCleaner.Supports(item.Name));
        note.Text = !cleanMediaMetadata
            ? AttachmentMediaBudget.OriginalMetadataPolicy
            : cleanablePhotosOnly
                ? AttachmentMetadataCleaner.CleanedPhotoPolicy
                : "Photos stripped · video metadata kept";
        note.IsVisible = true;
        AutomationProperties.SetName(note, note.Text);
    }

    // Mixed per-item captions have no text in the shared field, so the note
    // reports the largest excess among them. Review shows which item it is.
    private void UpdateMediaLibraryCaptionLimitNote()
    {
        if (mediaLibraryCaptionLimitNote is not { } note) return;
        if (!mediaLibraryMixedCaptions)
        {
            UpdateCaptionLimitNote(note, mediaLibraryCaptionBox?.Text);
            return;
        }
        int over = 0;
        foreach (string id in mediaLibrarySelectionOrder)
            if (mediaLibraryItemCaptions.TryGetValue(id, out string? caption))
                over = Math.Max(over, CaptionOverageBytes(caption));
        note.IsVisible = over > 0;
        note.Text = over > 0 ? FormatCaptionOverage(over) : "";
        AutomationProperties.SetName(note, over > 0 ? note.Text : null);
    }

    private void UpdateMediaLibraryCaptionHint()
    {
        if (mediaLibraryCaptionBox is null) return;
        int count = mediaLibrarySelectionOrder.Count;
        mediaLibraryCaptionBox.PlaceholderText = count == 0
            ? "Add a caption"
            : mediaLibraryMixedCaptions
                ? "Captions differ. Type to replace all."
                : count > 1 ? "Caption for all selected" : "Add a caption";
    }

    private Control BuildMediaLibraryPreviewContent(int count)
    {
        if (count == 0 || mediaLibrarySelectionOrder.Count == 0) return Icons.Stroke(Icons.Image, 20, SecondaryBrush);
        string firstId = mediaLibrarySelectionOrder[0];
        if (!mediaLibraryThumbs.TryGetValue(firstId, out var bitmap))
            return Icons.Stroke(Icons.Image, 20, PrimaryBrush);
        var content = new Grid { ClipToBounds = true, Children = { new Image { Source = bitmap, Stretch = Stretch.UniformToFill } } };
        if (count > 1)
        {
            content.Children.Add(new Border
            {
                Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = Palette.Overlay,
                BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(2),
                Child = new TextBlock
                {
                    Text = count.ToString(), FontSize = 10.5, FontWeight = FontWeight.SemiBold,
                    Foreground = PrimaryBrush, HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center
                }
            });
        }
        return new Border { CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = content };
    }

    private static Control BuildMediaLibrarySendContent(int count, bool enabled)
    {
        IBrush ink = enabled ? Palette.Canvas : MutedBrush;
        var icon = Icons.Stroke(Icons.Send, 18, ink);
        if (count == 0) return icon;
        return new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4,
            Children =
            {
                icon,
                new TextBlock { Text = count.ToString(), FontSize = 13, FontWeight = FontWeight.SemiBold,
                    Foreground = ink, VerticalAlignment = VerticalAlignment.Center }
            }
        };
    }

    private void SetMediaLibraryCaptionText(string text)
    {
        if (mediaLibraryCaptionBox is null ||
            string.Equals(mediaLibraryCaptionBox.Text ?? "", text, StringComparison.Ordinal)) return;
        mediaLibraryCaptionBox.Text = text;
    }

    private void ApplyMediaLibraryCaptionToSelection()
    {
        string text = mediaLibraryCaptionBox?.Text ?? "";
        mediaLibraryGeneralCaption = text;
        mediaLibraryMixedCaptions = false;
        mediaLibraryItemCaptions.Clear();
        string normalized = NormalizeCaption(text) ?? "";
        foreach (string id in mediaLibrarySelectionOrder)
            if (mediaLibraryItemDrafts.TryGetValue(id, out var draftId)) pendingCaptions[draftId] = normalized;
        UpdateMediaLibraryCaptionHint();
    }

    private void RecomputeMediaLibraryCaptionSummary()
    {
        if (mediaLibrarySelectionOrder.Count == 0)
        {
            mediaLibraryGeneralCaption = "";
            mediaLibraryMixedCaptions = false;
            if ((mediaLibraryCaptionBox?.Text ?? "").Length > 0) SetMediaLibraryCaptionText("");
            UpdateMediaLibraryCaptionLimitNote();
            UpdateMediaLibraryCaptionHint();
            return;
        }
        bool first = true;
        bool same = true;
        string common = "";
        foreach (string id in mediaLibrarySelectionOrder)
        {
            string caption = mediaLibraryItemCaptions.TryGetValue(id, out var item)
                ? item
                : mediaLibraryGeneralCaption;
            if (first)
            {
                common = caption;
                first = false;
            }
            else if (!string.Equals(common, caption, StringComparison.Ordinal))
            {
                same = false;
            }
        }
        if (same)
        {
            mediaLibraryGeneralCaption = common;
            mediaLibraryMixedCaptions = false;
            mediaLibraryItemCaptions.Clear();
            if (!string.Equals(mediaLibraryCaptionBox?.Text ?? "", common, StringComparison.Ordinal))
                SetMediaLibraryCaptionText(common);
        }
        else
        {
            // Keep per-item captions intact. Typing in the shared field replaces all of them.
            foreach (string id in mediaLibrarySelectionOrder)
                if (!mediaLibraryItemCaptions.ContainsKey(id))
                    mediaLibraryItemCaptions[id] = mediaLibraryGeneralCaption;
            mediaLibraryGeneralCaption = "";
            mediaLibraryMixedCaptions = true;
            if ((mediaLibraryCaptionBox?.Text ?? "").Length > 0) SetMediaLibraryCaptionText("");
        }
        UpdateMediaLibraryCaptionLimitNote();
        UpdateMediaLibraryCaptionHint();
    }

    private void SyncMediaLibraryCaptionsFromReview(ConversationEntry chat)
    {
        if (mediaLibraryChatId != chat.Id) return;
        mediaLibraryItemCaptions.Clear();
        foreach (string itemId in mediaLibrarySelectionOrder)
        {
            if (!mediaLibraryItemDrafts.TryGetValue(itemId, out Guid draftId)) continue;
            if (pendingCaptions.TryGetValue(draftId, out string? pending))
            {
                mediaLibraryItemCaptions[itemId] = NormalizeCaption(pending) ?? "";
                continue;
            }
            var draft = chat.StagedFiles.FirstOrDefault(d => d.Id == draftId);
            mediaLibraryItemCaptions[itemId] = draft?.Info.Caption ?? "";
        }
        RecomputeMediaLibraryCaptionSummary();
    }

    private void RemoveMediaLibraryItemForDraft(Guid draftId)
    {
        string? itemId = mediaLibraryItemDrafts.Where(pair => pair.Value == draftId).Select(pair => pair.Key).FirstOrDefault();
        if (itemId is null) return;
        mediaLibraryItemDrafts.Remove(itemId);
        mediaLibraryItemCaptions.Remove(itemId);
        mediaLibrarySelection.Remove(itemId);
        mediaLibrarySelectionOrder.Remove(itemId);
        mediaLibrarySessionDrafts.Remove(draftId);
        RecomputeMediaLibraryCaptionSummary();
        UpdateMediaLibraryFooter();
        UpdateMobileReviewBusy();
    }

    private void StartMediaLibraryAction(MediaLibraryAction action)
    {
        if (mediaLibraryActionBusy || workspaceBusy || mediaLibraryChatId is not { } chatId ||
            current?.Id != chatId || mediaLibrarySelectionOrder.Count == 0 || !CanUseAttachmentsForDisplay)
            return;
        // Known items, not the current album page: a selection made in another
        // album must still resolve here.
        var byId = new Dictionary<string, MediaLibraryItem>(StringComparer.Ordinal);
        foreach (var item in mediaLibraryKnownItems.Values) byId.TryAdd(item.Id, item);
        string pickerCaption = mediaLibraryGeneralCaption;
        if (mediaLibraryMixedCaptions) pickerCaption = "";
        var selections = new List<MediaLibrarySelection>(mediaLibrarySelectionOrder.Count);
        foreach (string id in mediaLibrarySelectionOrder)
        {
            if (!byId.TryGetValue(id, out var item)) continue;
            string? caption = mediaLibraryItemCaptions.TryGetValue(id, out string? saved) ? saved : pickerCaption;
            Guid? draftId = mediaLibraryItemDrafts.TryGetValue(id, out var mapped) ? mapped : null;
            selections.Add(new MediaLibrarySelection(item, draftId, NormalizeCaption(caption)));
        }
        if (selections.Count == 0) return;
        if (selections.Any(selection => CaptionTooLong(selection.Caption)))
        {
            AttachmentError?.Invoke("That caption is too long.");
            return;
        }
        mediaLibraryActionBusy = true;
        UpdateMediaLibraryFooter();
        UpdateMobileReviewBusy();
        MediaLibraryActionRequested?.Invoke(chatId, selections, action);
    }

    internal void CompleteMediaLibraryAction(string chatId, IReadOnlyList<MediaLibraryStagedItem> staged,
        MediaLibraryAction action, bool accepted)
    {
        if (mediaLibraryChatId != chatId) return;
        mediaLibraryActionBusy = false;
        if (action == MediaLibraryAction.Send)
        {
            if (!accepted)
            {
                foreach (var entry in staged)
                {
                    if (entry.DraftId is not { } draftId || !mediaLibrarySelectionOrder.Contains(entry.ItemId)) continue;
                    mediaLibraryItemDrafts[entry.ItemId] = draftId;
                    mediaLibrarySessionDrafts.Add(draftId);
                }
                UpdateMediaLibraryFooter();
                UpdateMobileReviewBusy();
                return;
            }
            foreach (var entry in staged)
            {
                if (!entry.Sent) continue;
                mediaLibrarySelection.Remove(entry.ItemId);
                mediaLibrarySelectionOrder.Remove(entry.ItemId);
                mediaLibraryItemCaptions.Remove(entry.ItemId);
                if (mediaLibraryItemDrafts.Remove(entry.ItemId, out var draftId))
                    mediaLibrarySessionDrafts.Remove(draftId);
                if (entry.DraftId is { } sentId) mediaLibrarySessionDrafts.Remove(sentId);
            }
            RecomputeMediaLibraryCaptionSummary();
            foreach (var entry in staged)
            {
                if (entry.Sent || entry.DraftId is not { } draftId || !mediaLibrarySelectionOrder.Contains(entry.ItemId)) continue;
                mediaLibraryItemDrafts[entry.ItemId] = draftId;
                mediaLibrarySessionDrafts.Add(draftId);
            }
            if (mobileAttachmentReview.IsVisible && mobileReviewReturnToPicker)
            {
                var remaining = new List<Guid>();
                foreach (string itemId in mediaLibrarySelectionOrder)
                    if (mediaLibraryItemDrafts.TryGetValue(itemId, out var id) &&
                        current?.StagedFiles.Any(draft => draft.Id == id) == true)
                        remaining.Add(id);
                mobileReviewScope = remaining;
                if (remaining.Count == 0)
                {
                    mobileReviewReturnToPicker = false;
                    CloseMobileAttachmentReview();
                }
                else
                {
                    if (mobileReviewSelection is not { } active || !remaining.Contains(active))
                        mobileReviewSelection = remaining[0];
                    RefreshMobileAttachmentReview(force: true);
                }
            }
            if (mediaLibrarySelectionOrder.Count == 0)
            {
                ClearMediaLibrarySelectionState();
                CloseMediaLibrary(restoreFocus: true);
                if (OperatingSystem.IsAndroid()) composerBox.Focus();
                return;
            }
            UpdateMediaLibraryFooter();
            UpdateMobileReviewBusy();
            return;
        }
        foreach (var entry in staged)
        {
            if (entry.DraftId is not { } draftId || !mediaLibrarySelectionOrder.Contains(entry.ItemId)) continue;
            mediaLibraryItemDrafts[entry.ItemId] = draftId;
            mediaLibrarySessionDrafts.Add(draftId);
            string? caption;
            if (pendingCaptions.TryGetValue(draftId, out string? pending))
                caption = NormalizeCaption(pending) ?? "";
            else if (mediaLibraryItemCaptions.TryGetValue(entry.ItemId, out string? existing))
                caption = existing;
            else
                caption = current?.StagedFiles.FirstOrDefault(d => d.Id == draftId)?.Info.Caption;
            mediaLibraryItemCaptions[entry.ItemId] = caption ?? "";
        }
        RecomputeMediaLibraryCaptionSummary();
        if (accepted && action == MediaLibraryAction.Preview)
        {
            var ordered = new List<Guid>();
            foreach (string itemId in mediaLibrarySelectionOrder)
                if (mediaLibraryItemDrafts.TryGetValue(itemId, out var id) &&
                    current?.StagedFiles.Any(draft => draft.Id == id) == true)
                    ordered.Add(id);
            if (ordered.Count > 0)
            {
                UpdateMediaLibraryFooter();
                ShowMobileAttachmentReviewFromPicker(chatId, ordered, ordered[0]);
                Avalonia.Threading.Dispatcher.UIThread.Post(() => RequestMobileReviewThumbnails(chatId, mobileReviewFiles));
                return;
            }
        }
        UpdateMediaLibraryFooter();
        UpdateMobileReviewBusy();
    }

    private void ClearMediaLibraryContents()
    {
        mediaLibraryLoading = false;
        mediaLibraryReady = false;
        ClearMediaLibraryThumbnails();
        mediaLibraryRows.Clear();
        mediaLibraryItems.Clear();
        mediaLibrarySeenIds.Clear();
        mediaLibraryKnownItems.Clear();
        mediaLibraryAlbums.Clear();
        mediaLibraryAlbumScroll.Clear();
        mediaLibraryCurrentAlbumId = null;
        mediaLibraryPendingScroll = null;
        mediaLibraryLoadingAlbums = false;
        if (mediaLibraryAlbumBox is not null)
        {
            mediaLibraryAlbumBox.SelectedItem = null;
            mediaLibraryAlbumBox.IsVisible = false;
        }
        ClearMediaLibrarySelection();
    }

    private void ClearMediaLibrarySelection()
    {
        mediaLibrarySelection.Clear();
        mediaLibrarySelectionOrder.Clear();
        mediaLibraryItemDrafts.Clear();
        mediaLibraryItemCaptions.Clear();
        mediaLibrarySessionDrafts.Clear();
        mediaLibraryActionBusy = false;
        mediaLibraryGeneralCaption = "";
        mediaLibraryMixedCaptions = false;
        SetMediaLibraryCaptionText("");
    }

    private void ClearMediaLibrarySelectionState()
    {
        ClearMediaLibrarySelection();
        UpdateMediaLibraryFooter();
        UpdateMobileReviewBusy();
    }

    private Guid[] DiscardSessionDrafts()
    {
        Guid[] ids = mediaLibrarySessionDrafts.ToArray();
        mediaLibrarySessionDrafts.Clear();
        mediaLibraryItemDrafts.Clear();
        return ids;
    }

    private void DiscardMediaLibrarySessionAndClose()
    {
        string? chatId = mediaLibraryChatId;
        Guid[] draftIds = DiscardSessionDrafts();
        if (mobileAttachmentReview.IsVisible)
        {
            mobileReviewReturnToPicker = false;
            CloseMobileAttachmentReview();
        }
        ClearMediaLibrarySelectionState();
        CloseMediaLibrary(restoreFocus: false);
        chatSurface.IsEnabled = true;
        if (OperatingSystem.IsAndroid()) composerBox.Focus(); else attachButton.Focus();
        if (chatId is not null && draftIds.Length > 0)
            AttachmentDraftsDiscardRequested?.Invoke(chatId, draftIds);
    }

    private void CancelMediaLibrary()
    {
        if (!mediaLibraryLayer.IsVisible || mediaLibraryActionBusy) return;
        string? chatId = mediaLibraryChatId;
        Guid[] draftIds = DiscardSessionDrafts();
        ClearMediaLibrarySelectionState();
        CloseMediaLibrary(restoreFocus: true);
        if (chatId is not null && draftIds.Length > 0)
            AttachmentDraftsDiscardRequested?.Invoke(chatId, draftIds);
    }

    private void SetMediaLibraryStatus(string text, bool visible)
    {
        if (mediaLibraryStatus is null || mediaLibraryStatusFrame is null) return;
        mediaLibraryStatus.Text = text;
        mediaLibraryStatusFrame.IsVisible = visible && text.Length > 0;
    }

    private void ClearMediaLibraryThumbnails()
    {
        foreach (var cell in mediaLibraryCells.Values)
        {
            cell.Image.Source = null;
            cell.Placeholder.IsVisible = true;
        }
        mediaLibraryCells.Clear();
        foreach (var bitmap in mediaLibraryThumbs.Values) AttachmentBitmap.ClearAndDispose(bitmap);
        mediaLibraryThumbs.Clear();
        mediaLibraryThumbOrder.Clear();
        mediaLibraryThumbLoading.Clear();
    }

    internal void CloseMediaLibrary(bool restoreFocus = true)
    {
        if (!mediaLibraryLayer.IsVisible && mediaLibraryLoad is null) return;
        mediaLibraryGeneration++;
        mediaLibraryLoad?.Cancel();
        mediaLibraryLoad?.Dispose();
        mediaLibraryLoad = null;
        mediaLibraryLayer.IsVisible = false;
        chatSurface.IsEnabled = !mobileAttachmentReview.IsVisible;
        ClearMediaLibraryContents();
        mediaLibraryChatId = null;
        var previousFocus = mediaLibraryReturnFocus;
        mediaLibraryReturnFocus = null;
        if (restoreFocus && previousFocus is { IsEffectivelyVisible: true, IsEffectivelyEnabled: true } &&
            previousFocus.IsAttachedToVisualTree())
            previousFocus.Focus();
        else if (restoreFocus && chatSurface.IsEnabled)
            attachButton.Focus();
    }

    internal void ClearMediaLibraryPreviews() => CloseMediaLibrary(restoreFocus: false);

    private static string FormatMediaDuration(long milliseconds)
    {
        var duration = TimeSpan.FromMilliseconds(Math.Max(0, milliseconds));
        return duration.TotalHours >= 1
            ? $"{(int)duration.TotalHours}:{duration.Minutes:00}:{duration.Seconds:00}"
            : $"{duration.Minutes}:{duration.Seconds:00}";
    }
}
