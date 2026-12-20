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
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Platform;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private const int MediaLibraryPageSize = 60;
    private const int MediaLibraryColumns = 4;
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
    internal event Action<string, IReadOnlyList<MediaLibraryItem>>? MediaLibrarySelectionRequested;

    private readonly Grid mediaLibraryLayer = new()
    {
        IsVisible = false, Background = Palette.Canvas,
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
    private readonly List<MediaLibraryItem> mediaLibraryItems = [];
    private AttachmentImageView? libraryPhotoPreview;
    private ItemsControl? mediaLibraryRowsView;
    private ScrollViewer? mediaLibraryScroll;
    private TextBlock? mediaLibraryStatus;
    private Border? mediaLibraryStatusFrame;
    private Button? mediaLibraryBackButton;
    private Border? mediaLibraryLimitedBar;
    private Button? mediaLibraryAddButton;
    private TextBlock? mediaLibraryCountText;
    private Control? mediaLibraryReturnFocus;
    private CancellationTokenSource? mediaLibraryLoad;
    private string? mediaLibraryChatId;
    private int mediaLibraryGeneration, mediaLibraryOffset;
    private int mediaLibraryCapacity = AttachmentDraft.MaxFiles;
    private double mediaLibraryTileSize = 96;
    private bool mediaLibraryLoading, mediaLibraryAtEnd, mediaLibraryBuilt, mediaLibraryReady;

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
        mediaLibraryLoading = false;
        mediaLibraryReady = false;
        mediaLibraryItems.Clear();
        mediaLibraryRows.Clear();
        mediaLibrarySeenIds.Clear();
        mediaLibrarySelection.Clear();
        mediaLibrarySelectionOrder.Clear();
        ClearMediaLibraryThumbnails();
        UpdateMediaLibraryLimitedBar(limitedAccess);
        UpdateMediaLibraryFooter();
        SetMediaLibraryStatus("Loading photos and videos…", true);
    }

    private async Task SelectMoreMediaLibraryAsync()
    {
        if (MediaLibrary is not { } library || mediaLibraryLoad is not { } load) return;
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
        ResetMediaLibraryContents(library.IsLimitedAccess);
        UpdateMediaLibraryLimitedBar(library.IsLimitedAccess);
        mediaLibraryReady = true;
        await LoadMediaLibraryPageAsync(mediaLibraryGeneration);
    }

    private void UpdateMediaLibraryLimitedBar(bool limitedAccess)
    {
        if (mediaLibraryLimitedBar is not null) mediaLibraryLimitedBar.IsVisible = limitedAccess;
    }

    private void EnsureMediaLibraryUi()
    {
        if (mediaLibraryBuilt) return;
        mediaLibraryBuilt = true;
        var back = IconActionButton(Icons.ChevronLeft, "Back", 21);
        back.Click += (_, _) => CloseMediaLibrary();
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
            CloseMediaLibrary();
            if (chatId is not null && current?.Id == chatId) FilePickerRequested?.Invoke(current, false);
        };
        var titleLayer = new Grid { IsHitTestVisible = false, Children = { title } };
        Grid.SetColumnSpan(titleLayer, 3);
        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 4,
            Margin = new Thickness(8, 4, 8, 4), Children = { titleLayer, back, files }
        };
        Grid.SetColumn(files, 2);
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
        var headerHost = new StackPanel { Children = { header, mediaLibraryLimitedBar } };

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

        mediaLibraryCountText = new TextBlock
        {
            FontSize = 13, Foreground = SecondaryBrush, VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        mediaLibraryAddButton = new Button
        {
            MinHeight = 48, MinWidth = 112, Padding = new Thickness(18, 8), Content = "Add",
            IsEnabled = false, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        mediaLibraryAddButton.Classes.Add("primary");
        AutomationProperties.SetName(mediaLibraryAddButton, "Add selected media");
        mediaLibraryAddButton.Click += (_, _) => ConfirmMediaLibrarySelection();
        var footer = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 12,
            Children = { mediaLibraryCountText, mediaLibraryAddButton }
        };
        Grid.SetColumn(mediaLibraryAddButton, 1);
        var footerFrame = new Border
        {
            Background = PanelBrush, BorderBrush = DividerBrush, BorderThickness = new Thickness(0, 1, 0, 0),
            Padding = new Thickness(16, 8), Child = footer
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
                var page = await library.ListAsync(mediaLibraryOffset, MediaLibraryPageSize, token);
                if (generation != mediaLibraryGeneration || token.IsCancellationRequested || !mediaLibraryLayer.IsVisible)
                    return;
                mediaLibraryOffset += page.Count;
                if (page.Count < MediaLibraryPageSize) mediaLibraryAtEnd = true;
                int before = mediaLibraryItems.Count;
                foreach (var item in page)
                    if (mediaLibrarySeenIds.Add(item.Id))
                        mediaLibraryItems.Add(item);
                if (mediaLibraryItems.Count > before || page.Count < MediaLibraryPageSize) break;
            }
            if (mediaLibraryItems.Count > previousCount)
                SyncMediaLibraryRows(previousCount);
            if (mediaLibraryItems.Count == 0)
                SetMediaLibraryStatus("No photos or videos yet", true);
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
        int firstChangedRow = previousItemCount / MediaLibraryColumns;
        int rowCount = (mediaLibraryItems.Count + MediaLibraryColumns - 1) / MediaLibraryColumns;
        for (int rowIndex = firstChangedRow; rowIndex < rowCount; rowIndex++)
        {
            var row = new MediaLibraryItem[MediaLibraryColumns];
            for (int column = 0; column < MediaLibraryColumns; column++)
            {
                int itemIndex = rowIndex * MediaLibraryColumns + column;
                if (itemIndex < mediaLibraryItems.Count) row[column] = mediaLibraryItems[itemIndex];
            }
            if (rowIndex < mediaLibraryRows.Count) mediaLibraryRows[rowIndex] = row;
            else mediaLibraryRows.Add(row);
        }
    }

    private Control CreateMediaLibraryRow()
    {
        var grid = new UniformGrid { Columns = MediaLibraryColumns, Rows = 1, Height = mediaLibraryTileSize + 4 };
        var cells = new MediaCell[MediaLibraryColumns];
        for (int i = 0; i < MediaLibraryColumns; i++)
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
                if (libraryPhotoPreview is null && button.Tag is MediaLibraryItem item)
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
        double size = Math.Max(72, Math.Floor((width - MediaLibraryColumns * 4 - 8) / MediaLibraryColumns));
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
        if (mediaLibraryCountText is not null)
            mediaLibraryCountText.Text = count == 0
                ? "Hold a photo to preview"
                : $"{count} of {mediaLibraryCapacity} selected";
        if (mediaLibraryAddButton is not null)
        {
            mediaLibraryAddButton.Content = count == 0 ? "Add" : $"Add {count}";
            mediaLibraryAddButton.IsEnabled = count > 0;
        }
    }

    private void ConfirmMediaLibrarySelection()
    {
        if (mediaLibraryChatId is not { } chatId || mediaLibrarySelectionOrder.Count == 0) return;
        var byId = new Dictionary<string, MediaLibraryItem>(StringComparer.Ordinal);
        foreach (var item in mediaLibraryItems) byId.TryAdd(item.Id, item);
        var chosen = new List<MediaLibraryItem>(mediaLibrarySelectionOrder.Count);
        foreach (var id in mediaLibrarySelectionOrder)
            if (byId.TryGetValue(id, out var item)) chosen.Add(item);
        if (chosen.Count == 0) return;
        if (current?.Id != chatId || !CanAddFiles(chosen.Count))
        {
            int capacity = current?.Id == chatId ? Math.Max(0, AttachmentDraft.MaxFiles - current.StagedFiles.Count) : 0;
            SetMediaLibraryStatus(capacity == 1 ? "Choose up to 1 item." : $"Choose up to {capacity} items.", true);
            return;
        }
        CloseMediaLibrary();
        MediaLibrarySelectionRequested?.Invoke(chatId, chosen);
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
        mediaLibraryLoading = false;
        mediaLibraryReady = false;
        ClearMediaLibraryThumbnails();
        mediaLibraryRows.Clear();
        mediaLibraryItems.Clear();
        mediaLibrarySeenIds.Clear();
        mediaLibrarySelection.Clear();
        mediaLibrarySelectionOrder.Clear();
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
