using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Views;

namespace Yinwyr.Controls;

// Load catalog metadata on demand; realize only visible emoji rows.
internal sealed class MediaPicker : UserControl
{
    private sealed record Emoji(string Glyph, string Name, string Group, string Keywords, bool Sendable);
    private static readonly Lazy<Emoji[]> Catalog = new(ReadCatalog);
    internal static readonly FontFamily EmojiFont = new("avares://Yinwyr/Assets/OpenMoji#OpenMoji");

    // Parsing the local catalog is cheap but should not happen on the first tap.
    internal static void PrewarmCatalog() => _ = Task.Run(() => _ = Catalog.Value);
    private static readonly Lazy<HashSet<string>> UnicodeGlyphs = new(() =>
        Catalog.Value.Where(e => e.Sendable).Select(e => e.Glyph).ToHashSet(StringComparer.Ordinal));
    private readonly Action<string> insert;
    private readonly double cellSize;
    private readonly bool docked;
    private readonly StackPanel browse = new() { Spacing = 6 };
    private readonly TextBlock sectionTitle = new() { FontSize = 12.5, FontWeight = FontWeight.Medium, Foreground = Views.Palette.Secondary };
    private readonly TextBlock notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBox search = new() { PlaceholderText = "Search emoji" };
    private readonly List<Emoji> recent = new();
    private readonly (Button Button, Border Indicator)[] categoryButtons;
    private int selectedCategory;
    private readonly Dictionary<int, Emoji[][]> categoryRows = new();
    internal bool ShowingStickers => stickerMode;
    private readonly ScrollViewer scroll;
    private readonly ItemsControl rows;
    private readonly Border? stickerTabs;
    private readonly StackPanel? emojiHost;
    private readonly Grid stickerHost = new() { IsVisible = false };
    private StackPanel? stickerPage;
    private Border? stickerSearchHost;
    private StackPanel? stickerTools;
    private Grid? stickerBody;
    private Grid? stickerEmptyHost;
    private double stickerBodyHeight = 180;
    private readonly TextBox stickerSearch = new() { PlaceholderText = "Search stickers", MaxLength = 48 };
    private readonly UniformGrid stickerGrid = new() { RowSpacing = 6, ColumnSpacing = 6, VerticalAlignment = VerticalAlignment.Top };
    private readonly ScrollViewer stickerScroll;
    private readonly TextBlock stickerStatus = new()
    {
        FontSize = 12, Foreground = Views.Palette.Secondary, TextWrapping = TextWrapping.Wrap,
        HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center
    };
    private Button? stickerAdd;
    private Button? stickerFavorites;
    private Button? stickerManage;
    private readonly Button? emojiTab;
    private readonly Button? stickerTab;
    private readonly DispatcherTimer stickerSearchTimer = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private readonly List<StickerTile> stickerTiles = [];
    private readonly List<Image> stickerImages = [];
    private bool stickerMode, stickerLoading, stickerFavoritesOnly, stickerManaging;
    private Guid? confirmingStickerDelete;
    private int stickerLoadGeneration;
    private CancellationTokenSource? stickerLoadCancellation;
    private Grid? touchSearch;
    private ItemsControl? searchResults;
    private ScrollViewer? searchResultScroll;
    private Button? openSearchButton;
    private int columns;
    private sealed record StickerTile(StickerEntry Entry, WriteableBitmap? Bitmap);
    internal Func<CancellationToken, Task<IReadOnlyList<StickerEntry>>>? StickerLoader { get; set; }
    internal event Action<StickerAction, Guid>? StickerActionRequested;
    internal event Action? SearchModeChanged;
    internal bool IsSearching => touchSearch?.IsVisible == true || docked && stickerMode && stickerSearch.IsFocused;
#if YINWYR_PERFORMANCE_TRACE
    private readonly long traceStarted = PerformanceTrace.Timestamp();
    private int measurePasses;
    private int arrangePasses;
    private bool firstGlyphLaidOut;
#endif
    private static readonly (string Name, string Section, string Key, string Icon)[] Categories =
    [
        ("Recent", "Recent", "#recent", Icons.Clock),
        ("Smileys", "Smileys & Emotion", "smileys-emotion", Icons.Smile),
        ("People", "People & Body", "people-body", Icons.User),
        ("Animals & nature", "Animals & Nature", "animals-nature", Icons.Paw),
        ("Food & drink", "Food & Drink", "food-drink", Icons.Cup),
        ("Activities", "Activities", "activities", Icons.Ball),
        ("Travel & places", "Travel & Places", "travel-places", Icons.Car),
        ("Objects", "Objects", "objects", Icons.Bulb),
        ("Symbols", "Symbols", "symbols", Icons.Heart),
        ("Flags", "Flags", "flags", Icons.Flag),
        ("All emoji", "All emoji", "", Icons.Grid)
    ];

    internal MediaPicker(Action<string> insert, double availableWidth, bool docked = false, bool offerStickers = false)
    {
        this.insert = insert;
        this.docked = docked;
        Focusable = docked;
        cellSize = docked ? 48 : 42;
        columns = ColumnCount(availableWidth);
        Width = Math.Max(cellSize + 24, availableWidth);
        Background = docked ? Views.Palette.Panel : Brushes.Transparent;
        Padding = docked ? new Thickness(4, 2) : new Thickness(12, 10);
        search.Classes.Add("obsidian-inner");
        search.Classes.Add("emoji-search");
        AutomationProperties.SetName(search, "Search emoji");
        Panel categories = docked
            ? new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2 }
            : new UniformGrid { Columns = Categories.Length };
        categoryButtons = Categories.Select((category, i) =>
        {
            var icon = Icons.Stroke(category.Icon, docked ? 19 : 18, Views.Palette.Secondary);
            var indicator = new Border
            {
                Height = 2,
                CornerRadius = new CornerRadius(1),
                Background = Brushes.Transparent,
                Margin = new Thickness(6, 0)
            };
            var content = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"),
                Children = { icon, indicator }
            };
            Grid.SetRow(indicator, 1);
            var button = new Button
            {
                Content = content,
                MinWidth = 0, Width = docked ? 44 : double.NaN,
                Height = docked ? 44 : 36, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            button.Classes.Add("picker-tab");
            if (OperatingSystem.IsAndroid()) button.Classes.Add("touch-emoji");
            AutomationProperties.SetName(button, category.Name);
            if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(button, category.Name);
            button.Click += (_, _) => SelectCategory(i);
            categories.Children.Add(button);
            return (button, indicator);
        }).ToArray();
        selectedCategory = 1;
        ApplyCategorySelection();
        rows = new ItemsControl
        {
            Margin = docked ? default : new Thickness(0, 0, 10, 0),
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<Emoji[]>((_, _) => CreateRow(), supportsRecycling: true)
        };
        scroll = new ScrollViewer
        {
            Height = 240, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto,
            BringIntoViewOnFocusChange = !OperatingSystem.IsAndroid(),
            IsScrollChainingEnabled = false, Content = rows
        };
        search.TextChanged += (_, _) => Filter();
        notice.Foreground = Views.Palette.WarningText;
        var categoryStrip = new ScrollViewer
        {
            Content = categories, HorizontalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsScrollChainingEnabled = false
        };
        var emojiStack = new StackPanel { Spacing = 6 };
        if (docked)
        {
            openSearchButton = TouchPickerButton(Icons.Search, "Search emoji");
            openSearchButton.Click += (_, _) => BeginTouchSearch();
            var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { openSearchButton, categoryStrip } };
            Grid.SetColumn(categoryStrip, 1);
            emojiStack.Children.Add(toolbar);
        }
        else
        {
            var searchInner = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8,
                Margin = new Thickness(12, 0, 10, 0),
                Children = { Icons.Stroke(Icons.Search, 15, Views.Palette.Muted), search }
            };
            Grid.SetColumn(search, 1);
            var searchBarFrame = new Border
            {
                Background = Views.Palette.Inset,
                BorderBrush = Views.Palette.Stroke,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(18),
                Height = 36,
                Margin = new Thickness(0, 2, 0, 2),
                Child = searchInner
            };
            emojiStack.Children.Add(categoryStrip);
            emojiStack.Children.Add(searchBarFrame);
            emojiStack.Children.Add(sectionTitle);
        }
        emojiStack.Children.Add(scroll);
        browse.Children.Add(emojiStack);
        emojiHost = emojiStack;
        stickerScroll = new ScrollViewer
        {
            Content = stickerGrid,
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto,
            IsScrollChainingEnabled = false
        };
        if (offerStickers)
        {
            browse.Children.Add(stickerHost);
            if (!docked)
            {
                emojiTab = StickerTabButton(Icons.Smile, "Emoji", first: true);
                emojiTab.Click += (_, _) => SwitchToEmoji();
                stickerTab = StickerTabButton(Icons.Sticker, "Stickers", first: false);
                stickerTab.Click += (_, _) => SwitchToStickers();
                var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("44,44"), Children = { emojiTab, stickerTab } };
                Grid.SetColumn(stickerTab, 1);
                stickerTabs = new Border
                {
                    IsVisible = false,
                    Background = Views.Palette.Inset,
                    BorderBrush = Views.Palette.Divider,
                    BorderThickness = new Thickness(1),
                    CornerRadius = new CornerRadius(10),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Margin = new Thickness(0, 4, 0, 0),
                    Child = footer
                };
                browse.Children.Add(stickerTabs);
            }
            UpdateStickerTabVisuals();
        }
        var layout = new StackPanel { Spacing = 4, Children = { browse, notice } };
        if (docked)
        {
            touchSearch = new Grid { IsVisible = false };
            layout.Children.Insert(1, touchSearch);
        }
        Content = layout;
        Filter();
    }

    internal void SetStickersAvailable(bool available)
    {
        if (stickerTabs is not null) stickerTabs.IsVisible = available;
        if (!available && stickerMode) SwitchToEmoji();
    }

#if YINWYR_PERFORMANCE_TRACE
    protected override Size MeasureOverride(Size availableSize)
    {
        long started = PerformanceTrace.Timestamp();
        Size size = base.MeasureOverride(availableSize);
        PerformanceTrace.Record("picker-measure-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), ++measurePasses);
        return size;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        long started = PerformanceTrace.Timestamp();
        Size size = base.ArrangeOverride(finalSize);
        PerformanceTrace.Record("picker-arrange-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), ++arrangePasses);
        return size;
    }

    private void TraceGlyphLayout(TextBlock glyph)
    {
        glyph.LayoutUpdated += OnLayout;
        void OnLayout(object? sender, EventArgs args)
        {
            if (string.IsNullOrEmpty(glyph.Text)) return;
            glyph.LayoutUpdated -= OnLayout;
            if (firstGlyphLaidOut) return;
            firstGlyphLaidOut = true;
            PerformanceTrace.Record("picker-first-glyph-layout-us", PerformanceTrace.Microseconds(traceStarted, PerformanceTrace.Timestamp()));
        }
    }
#endif

    internal async Task ReloadStickersAsync()
    {
        // A newer reload abandons the previous load instead of stacking work.
        stickerLoadCancellation?.Cancel();
        stickerLoadCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        stickerLoadCancellation = cancellation;
        int generation = ++stickerLoadGeneration;
        stickerLoading = true;
        RenderStickers();
        try
        {
            IReadOnlyList<StickerEntry> loaded = StickerLoader is null
                ? []
                : await StickerLoader(cancellation.Token);
            if (generation == stickerLoadGeneration) ReplaceStickerEntries(loaded);
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or CryptographicException or InvalidOperationException or InvalidDataException)
        {
            if (generation == stickerLoadGeneration)
            {
                ReplaceStickerEntries([]);
                ShowNotice("Couldn't load stickers.");
            }
        }
        finally
        {
            if (generation == stickerLoadGeneration)
            {
                stickerLoading = false;
                RenderStickers();
            }
            cancellation.Dispose();
            if (ReferenceEquals(stickerLoadCancellation, cancellation)) stickerLoadCancellation = null;
        }
    }

    private StackPanel BuildStickerPage()
    {
        stickerSearch.Classes.Add("obsidian-inner");
        stickerSearch.Classes.Add("emoji-search");
        AutomationProperties.SetName(stickerSearch, "Search stickers");
        if (docked)
        {
            stickerSearch.GotFocus += (_, _) => SearchModeChanged?.Invoke();
            stickerSearch.LostFocus += (_, _) => SearchModeChanged?.Invoke();
        }
        stickerSearch.TextChanged += (_, _) =>
        {
            confirmingStickerDelete = null;
            stickerSearchTimer.Stop();
            stickerSearchTimer.Start();
        };
        stickerSearchTimer.Tick += (_, _) => { stickerSearchTimer.Stop(); RenderStickers(); };
        stickerSearchHost = new Border
        {
            Background = Views.Palette.Inset,
            BorderBrush = Views.Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(18),
            Height = 36,
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"),
                ColumnSpacing = 8,
                Margin = new Thickness(12, 0, 10, 0),
                Children = { Icons.Stroke(Icons.Search, 15, Views.Palette.Muted), stickerSearch }
            }
        };
        Grid.SetColumn(stickerSearch, 1);
        var add = StickerToolButton(Icons.Plus, "Add sticker", () => StickerActionRequested?.Invoke(StickerAction.Create, Guid.Empty));
        var favorites = StickerToolButton(Icons.Heart, "Show favorite stickers", () =>
        {
            stickerFavoritesOnly = !stickerFavoritesOnly;
            RenderStickers();
        });
        var manage = StickerToolButton(Icons.Edit, "Manage stickers", () =>
        {
            stickerManaging = !stickerManaging;
            confirmingStickerDelete = null;
            RenderStickers();
        });
        stickerAdd = add;
        stickerFavorites = favorites;
        stickerManage = manage;
        stickerTools = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 4, HorizontalAlignment = HorizontalAlignment.Right,
            Children = { add, favorites, manage }
        };

        stickerBody = new Grid { Height = stickerBodyHeight };
        stickerBody.Children.Add(stickerScroll);
        var emptyAdd = new Button
        {
            Width = 58, Height = 58, Padding = new Thickness(0), CornerRadius = new CornerRadius(29),
            Background = Views.Palette.Inset, BorderBrush = Views.Palette.Stroke, BorderThickness = new Thickness(1),
            Content = Icons.Stroke(Icons.Plus, 25, Views.Palette.Primary),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        emptyAdd.Classes.Add("icon-btn");
        AutomationProperties.SetName(emptyAdd, "Add sticker");
        if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(emptyAdd, "Add sticker");
        emptyAdd.Click += (_, _) => StickerActionRequested?.Invoke(StickerAction.Create, Guid.Empty);
        var emptyStack = new StackPanel
        {
            Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                emptyAdd,
                new TextBlock { Text = "No stickers yet", FontSize = 13, Foreground = Views.Palette.Secondary,
                    HorizontalAlignment = HorizontalAlignment.Center }
            }
        };
        stickerEmptyHost = new Grid { Children = { emptyStack } };
        stickerBody.Children.Add(stickerEmptyHost);
        return new StackPanel { Spacing = 6, Children = { stickerSearchHost, stickerTools, stickerBody, stickerStatus } };
    }
    private Button StickerTabButton(string icon, string name, bool first)
    {
        var button = new Button
        {
            Content = Icons.Stroke(icon, 17, Views.Palette.Primary),
            MinHeight = 34,
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = first ? new CornerRadius(9, 0, 0, 9) : new CornerRadius(0, 9, 9, 0)
        };
        button.Classes.Add("picker-category");
        AutomationProperties.SetName(button, name);
        ToolTip.SetTip(button, name);
        return button;
    }

    private Button StickerToolButton(string icon, string name, Action click)
    {
        var button = new Button
        {
            Width = docked ? 46 : 38, Height = docked ? 46 : 38, Padding = new Thickness(0),
            Content = Icons.Stroke(icon, docked ? 20 : 18, Views.Palette.Primary),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(9)
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    private Button StickerMiniButton(string name, string icon, bool destructive, Action click)
    {
        var button = new Button
        {
            Width = docked ? 36 : 30, Height = docked ? 36 : 30, Padding = new Thickness(0),
            Content = Icons.Stroke(icon, docked ? 17 : 15, destructive ? Views.Palette.ErrorText : Views.Palette.Secondary),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = new CornerRadius(8)
        };
        button.Classes.Add("icon-btn");
        AutomationProperties.SetName(button, name);
        if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(button, name);
        button.Click += (_, _) => click();
        return button;
    }

    internal void ToggleStickerPage()
    {
        EndTouchSearch(restoreFocus: false);
        if (stickerMode) SwitchToEmoji();
        else SwitchToStickers();
    }

    private void SwitchToStickers()
    {
        if (stickerMode) return;
        if (stickerPage is null)
        {
            stickerPage = BuildStickerPage();
            stickerHost.Children.Clear();
            stickerHost.Children.Add(stickerPage);
        }
        stickerMode = true;
        if (emojiHost is not null) emojiHost.IsVisible = false;
        stickerHost.IsVisible = true;
        UpdateStickerTabVisuals();
        _ = ReloadStickersAsync();
    }

    private void SwitchToEmoji()
    {
        if (!stickerMode) return;
        stickerMode = false;
        stickerSearchTimer.Stop();
        if (emojiHost is not null) emojiHost.IsVisible = true;
        stickerHost.IsVisible = false;
        UpdateStickerTabVisuals();
    }

    private void UpdateStickerTabVisuals()
    {
        if (emojiTab is null || stickerTab is null) return;
        emojiTab.Classes.Set("active", !stickerMode);
        stickerTab.Classes.Set("active", stickerMode);
        AutomationProperties.SetName(emojiTab, stickerMode ? "Emoji" : "Emoji selected");
        AutomationProperties.SetName(stickerTab, stickerMode ? "Stickers selected" : "Stickers");
    }

    private void ReplaceStickerEntries(IReadOnlyList<StickerEntry> entries)
    {
        ClearStickerTiles();
        foreach (var entry in entries)
        {
            WriteableBitmap? bitmap = null;
            try
            {
                using var decoded = AttachmentImageDecoder.Decode(entry.Png);
                bitmap = AttachmentBitmap.Create(decoded);
            }
            catch (InvalidDataException) { }
            CryptographicOperations.ZeroMemory(entry.Png);
            stickerTiles.Add(new StickerTile(entry, bitmap));
        }
    }

    private void ClearStickerTiles()
    {
        stickerGrid.Children.Clear();
        foreach (var image in stickerImages) image.Source = null;
        stickerImages.Clear();
        foreach (var tile in stickerTiles)
            if (tile.Bitmap is not null) AttachmentBitmap.ClearAndDispose(tile.Bitmap);
        stickerTiles.Clear();
    }

    private void RenderStickers()
    {
        stickerGrid.Children.Clear();
        stickerImages.Clear();
        bool empty = !stickerLoading && stickerTiles.Count == 0;
        if (stickerSearchHost is not null) stickerSearchHost.IsVisible = !empty && !stickerLoading;
        if (stickerTools is not null) stickerTools.IsVisible = !empty && !stickerLoading;
        if (stickerBody is not null) stickerBody.IsVisible = !stickerLoading;
        if (stickerEmptyHost is not null) stickerEmptyHost.IsVisible = empty;
        stickerScroll.IsVisible = !empty;
        if (stickerFavorites is not null)
        {
            stickerFavorites.IsVisible = !empty;
            stickerFavorites.Classes.Set("active", stickerFavoritesOnly);
            AutomationProperties.SetName(stickerFavorites, stickerFavoritesOnly ? "Show all stickers" : "Show favorite stickers");
        }
        if (stickerManage is not null)
        {
            stickerManage.IsVisible = !empty;
            stickerManage.Classes.Set("active", stickerManaging);
            AutomationProperties.SetName(stickerManage, stickerManaging ? "Done managing stickers" : "Manage stickers");
        }
        if (stickerLoading)
        {
            stickerStatus.Text = "Loading stickers…";
            stickerStatus.IsVisible = true;
            return;
        }
        string query = (stickerSearch.Text ?? "").Trim();
        StickerTile[] matches = stickerTiles.Where(tile =>
            (!stickerFavoritesOnly || tile.Entry.Sticker.Favorite) &&
            (query.Length == 0 || tile.Entry.Sticker.Name.Contains(query, StringComparison.OrdinalIgnoreCase))).ToArray();
        double available = Math.Max(140, Bounds.Width > 0 ? Bounds.Width : Width);
        stickerGrid.Columns = Math.Clamp((int)((available - 16) / (docked ? 68 : 78)), 3, 10);
        stickerStatus.Text = empty ? "" : matches.Length == 0 ? "No stickers found." : "";
        stickerStatus.IsVisible = stickerStatus.Text.Length > 0;
        foreach (var tile in matches) stickerGrid.Children.Add(CreateStickerTile(tile));
    }

    private Control CreateStickerTile(StickerTile tile)
    {
        var sticker = tile.Entry.Sticker;
        Control picture;
        if (tile.Bitmap is not null)
        {
            double size = docked ? 58 : 66;
            var image = new Image { Source = tile.Bitmap, Width = size, Height = size, Stretch = Stretch.Uniform };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.HighQuality);
            stickerImages.Add(image);
            picture = image;
        }
        else
        {
            picture = new TextBlock
            {
                Text = "Preview unavailable", FontSize = 11, Foreground = Views.Palette.Secondary,
                TextWrapping = TextWrapping.Wrap, TextAlignment = TextAlignment.Center
            };
        }
        if (!stickerManaging)
        {
            var select = new Button
            {
                Content = picture, Padding = new Thickness(4), Background = Brushes.Transparent,
                BorderThickness = new Thickness(0), CornerRadius = new CornerRadius(10),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center,
                IsEnabled = tile.Bitmap is not null
            };
            select.Classes.Add("picker-category");
            AutomationProperties.SetName(select, $"Send sticker {sticker.Name}");
            if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(select, sticker.Name);
            select.Click += (_, _) => StickerActionRequested?.Invoke(StickerAction.Select, sticker.Id);
            return select;
        }
        var stack = new StackPanel { Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center, Children = { picture } };
        stack.Children.Add(new TextBlock
        {
            Text = sticker.Name, FontSize = 11, Foreground = Views.Palette.Secondary,
            TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center,
            MaxWidth = docked ? 62 : 72
        });
        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, HorizontalAlignment = HorizontalAlignment.Center };
        if (confirmingStickerDelete == sticker.Id)
        {
            actions.Children.Add(StickerMiniButton("Confirm delete", Icons.Check, destructive: true,
                () => StickerActionRequested?.Invoke(StickerAction.Delete, sticker.Id)));
            actions.Children.Add(StickerMiniButton("Cancel delete", Icons.Close, destructive: false,
                () => { confirmingStickerDelete = null; RenderStickers(); }));
        }
        else
        {
            var favorite = StickerMiniButton(sticker.Favorite ? "Unfavorite sticker" : "Favorite sticker", Icons.Heart, false,
                () => StickerActionRequested?.Invoke(StickerAction.Favorite, sticker.Id));
            if (sticker.Favorite) favorite.Classes.Add("active");
            actions.Children.Add(favorite);
            actions.Children.Add(StickerMiniButton("Delete sticker", Icons.Trash, destructive: true,
                () => { confirmingStickerDelete = sticker.Id; RenderStickers(); }));
        }
        stack.Children.Add(actions);
        return stack;
    }

    internal void ShowNotice(string? message)
    {
        notice.Text = message ?? "";
        notice.IsVisible = notice.Text.Length > 0;
    }

    internal void Reset()
    {
        EndTouchSearch(restoreFocus: false);
        ShowNotice(null);
        if (stickerMode) SwitchToEmoji();
        stickerSearch.Text = "";
        confirmingStickerDelete = null;
        recent.Clear();
        SelectCategory(1);
    }

    internal void SetViewport(double width, double height)
    {
        Width = Math.Max(cellSize + 24, width);
        int next = ColumnCount(width);
        if (columns != next)
        {
            columns = next;
            categoryRows.Clear();
            rows.ItemTemplate = new FuncDataTemplate<Emoji[]>((_, _) => CreateRow(), supportsRecycling: true);
            Filter();
        }
        bool tabBar = stickerTabs?.IsVisible == true;
        double chromeHeight = docked
            ? 48
            : 124 + (tabBar ? 50 : 0);
        double gridHeight = height - chromeHeight;
        if (docked) gridHeight = Math.Floor(gridHeight / cellSize) * cellSize;
        scroll.Height = Math.Clamp(gridHeight, cellSize, 320);
        stickerBodyHeight = Math.Clamp(height - (docked ? 124 : 152), docked ? 88 : 140, 320);
        stickerScroll.Height = stickerBodyHeight;
        if (stickerBody is not null) stickerBody.Height = stickerBodyHeight;
        if (stickerMode) RenderStickers();
    }

    private int ColumnCount(double width)
    {
        double usable = Math.Max(cellSize, width - (docked ? 8 : 34));
        return Math.Clamp((int)(usable / cellSize), 1, 14);
    }

    private static Button TouchPickerButton(string icon, string name)
    {
        var button = new Button
        {
            Width = 44, Height = 44, Padding = new Thickness(0), Content = Icons.Stroke(icon, 18),
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
        };
        button.Classes.Add("picker-category");
        button.Classes.Add("touch-emoji");
        AutomationProperties.SetName(button, name);
        return button;
    }

    private void BuildTouchSearch()
    {
        if (touchSearch is null || touchSearch.Children.Count > 0) return;
        search.Classes.Remove("login");
        search.Classes.Add("obsidian-inner");
        search.Classes.Add("emoji-search");
        search.BorderThickness = new Thickness(0);
        search.Background = Brushes.Transparent;
        search.VerticalAlignment = VerticalAlignment.Center;
        var back = TouchPickerButton(Icons.ChevronLeft, "Back to emoji");
        back.Click += (_, _) => EndTouchSearch();
        searchResults = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel { Orientation = Orientation.Horizontal }),
            ItemTemplate = new FuncDataTemplate<Emoji>((_, _) => CreateSearchResultButton(), supportsRecycling: true)
        };
        searchResultScroll = new ScrollViewer
        {
            Content = searchResults, Height = cellSize, HorizontalScrollBarVisibility = ScrollBarVisibility.Hidden,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsScrollChainingEnabled = false
        };
        var searchFrame = new Border { Child = search, Background = Views.Palette.Raised, BorderBrush = Views.Palette.Stroke,
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(18), MinHeight = 44 };
        var field = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { back, searchFrame } };
        Grid.SetColumn(searchFrame, 1);
        touchSearch.RowDefinitions = new RowDefinitions("Auto,Auto");
        touchSearch.RowSpacing = 8;
        touchSearch.Children.Add(field);
        touchSearch.Children.Add(searchResultScroll);
        Grid.SetRow(searchResultScroll, 1);
    }
    private Button CreateSearchResultButton()
    {
        var button = TouchPickerButton(Icons.Smile, "Emoji");
        var glyph = new TextBlock
        {
            FontFamily = EmojiFont, FontSize = 25,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
#if YINWYR_PERFORMANCE_TRACE
        TraceGlyphLayout(glyph);
#endif
        button.Content = glyph;
        button.Focusable = false;
        button.DataContextChanged += (_, _) =>
        {
            var emoji = button.DataContext as Emoji;
            glyph.Text = emoji?.Glyph;
            AutomationProperties.SetName(button, emoji?.Name);
        };
        button.Click += (_, _) => { if (button.DataContext is Emoji emoji) insert(emoji.Glyph); };
        return button;
    }

    private void BeginTouchSearch()
    {
        if (touchSearch is null) return;
        BuildTouchSearch();
        browse.IsVisible = false;
        touchSearch.IsVisible = true;
        SearchModeChanged?.Invoke();
        Filter();
        search.Focus();
    }

    internal bool EndTouchSearch(bool restoreFocus = true)
    {
        if (docked && stickerMode && stickerSearch.IsFocused)
        {
            Focus();
            return true;
        }
        if (touchSearch?.IsVisible != true) return false;
        touchSearch.IsVisible = false;
        browse.IsVisible = true;
        SearchModeChanged?.Invoke();
        if (restoreFocus) openSearchButton?.Focus();
        if (string.IsNullOrEmpty(search.Text)) Filter();
        else search.Text = "";
        return true;
    }

    private void ApplyCategorySelection()
    {
        for (int i = 0; i < categoryButtons.Length; i++)
        {
            bool active = i == selectedCategory;
            var (button, indicator) = categoryButtons[i];
            indicator.Background = active ? Views.Palette.Primary : Brushes.Transparent;
            if (button.Content is Grid grid && grid.Children[0] is Viewbox vb && vb.Child is Avalonia.Controls.Shapes.Path path)
                path.Stroke = active ? Views.Palette.Primary : Views.Palette.Secondary;
        }
    }

    private void SelectCategory(int index)
    {
        selectedCategory = index;
        ApplyCategorySelection();
        if (string.IsNullOrEmpty(search.Text)) Filter();
        else search.Text = "";
    }

    private void Filter()
    {
#if YINWYR_PERFORMANCE_TRACE
        long started = PerformanceTrace.Timestamp();
#endif
        string query = search.Text?.Trim() ?? "";
        string group = Categories[selectedCategory].Key;
        sectionTitle.Text = query.Length > 0 ? "Search results" : Categories[selectedCategory].Section;
        // A search spans every category, including variants and OpenMoji extras.
        var matches = Catalog.Value.Where(e => query.Length > 0
            ? e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Glyph == query
            : group.Length == 0 || e.Group == group);
        if (query.Length == 0 && group == "#recent") matches = recent;
        if (touchSearch?.IsVisible == true && searchResults is { } results)
        {
            var visible = (query.Length == 0 ? recent.Concat(Catalog.Value.Where(e => e.Group == "smileys-emotion")).Distinct()
                : matches).Where(e => e.Sendable).ToArray();
            results.ItemsSource = visible;
            searchResultScroll!.Offset = default;
            ShowNotice(visible.Length == 0 ? "No emoji found" : null);
#if YINWYR_PERFORMANCE_TRACE
            PerformanceTrace.Record("emoji-filter-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), visible.Length);
#endif
            return;
        }
        // Search results and recents change. Other rows depend only on category and column count.
        bool cacheable = query.Length == 0 && group != "#recent";
        if (!cacheable || !categoryRows.TryGetValue(selectedCategory, out var matchingRows))
        {
            matchingRows = matches.Chunk(columns).ToArray();
            if (cacheable) categoryRows[selectedCategory] = matchingRows;
        }
        rows.ItemsSource = matchingRows;
        if (matchingRows.Length == 0) ShowNotice(group == "#recent" && query.Length == 0 ? "No recent emoji yet" : "No results");
        else ShowNotice(null);
        scroll.Offset = default;
#if YINWYR_PERFORMANCE_TRACE
        PerformanceTrace.Record("emoji-filter-us", PerformanceTrace.Microseconds(started, PerformanceTrace.Timestamp()), matchingRows.Length);
#endif
    }

    private Control CreateRow()
    {
        var grid = new UniformGrid { Columns = columns, Height = cellSize };
        for (int i = 0; i < columns; i++)
        {
            int index = i;
            var glyph = new TextBlock
            {
                FontFamily = EmojiFont, FontSize = docked ? 27 : 24,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
#if YINWYR_PERFORMANCE_TRACE
            TraceGlyphLayout(glyph);
#endif
            var button = new Button
            {
                Content = glyph, Focusable = !OperatingSystem.IsAndroid(),
                MinWidth = cellSize, MinHeight = cellSize, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("picker-category");
            if (OperatingSystem.IsAndroid()) button.Classes.Add("touch-emoji");
            button.Click += (_, _) =>
            {
                if (grid.DataContext is not Emoji[] items || index >= items.Length) return;
                var emoji = items[index];
                if (emoji.Sendable) insert(emoji.Glyph);
                else ShowNotice("This icon needs sticker support.");
            };
            grid.Children.Add(button);
        }
        grid.DataContextChanged += (_, _) =>
        {
            var items = grid.DataContext as Emoji[];
            for (int i = 0; i < grid.Children.Count; i++)
            {
                var button = (Button)grid.Children[i];
                var glyph = (TextBlock)button.Content!;
                var emoji = items is not null && i < items.Length ? items[i] : null;
                button.IsVisible = emoji is not null;
                glyph.Text = emoji?.Glyph;
                AutomationProperties.SetName(button, emoji?.Name);
                if (!OperatingSystem.IsAndroid()) ToolTip.SetTip(button, emoji?.Name);
            }
        };
        return grid;
    }

    internal void RecordRecent(string glyph)
    {
        var emoji = Catalog.Value.FirstOrDefault(e => e.Sendable && e.Glyph == glyph);
        if (emoji is null) return;
        recent.RemoveAll(e => e.Glyph == glyph);
        recent.Insert(0, emoji);
        if (recent.Count > 28) recent.RemoveAt(recent.Count - 1);
        if (selectedCategory == 0) Filter();
    }

    private static Emoji[] ReadCatalog()
    {
        using var stream = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/OpenMoji/catalog.tsv"));
        using var reader = new StreamReader(stream);
        var result = new List<Emoji>(4500);
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length != 5 || fields[2].Length == 0) continue;
            var points = fields[0].Split('-').Select(p => Convert.ToInt32(p, 16)).ToArray();
            string glyph = string.Concat(points.Select(char.ConvertFromUtf32));
            bool sendable = fields[4] == "1" && !points.Any(p => p is >= 0xE000 and <= 0xF8FF or >= 0xF0000 and <= 0x10FFFF);
            string name = char.ToUpperInvariant(fields[2][0]) + fields[2][1..];
            result.Add(new Emoji(glyph, name, fields[1], fields[3], sendable));
        }
        return result.ToArray();
    }

    internal static int CatalogCount => Catalog.Value.Length;

    internal static IEnumerable<(string Text, bool Emoji)> TextRuns(string text)
    {
        // The ordinary ASCII path never opens the catalog or font.
        if (!text.Any(c => c is >= '\u2000' and <= '\u2BFF' or >= '\uD800' and <= '\uDFFF' or '\uFE0F' or '\u00A9' or '\u00AE'))
        {
            yield return (text, false);
            yield break;
        }

        var parts = StringInfo.GetTextElementEnumerator(text);
        var plain = new StringBuilder();
        while (parts.MoveNext())
        {
            var part = parts.GetTextElement();
            bool emoji = part.Any(c => c >= '\u2000' || c is '\u00A9' or '\u00AE') &&
                (UnicodeGlyphs.Value.Contains(part) || UnicodeGlyphs.Value.Contains(part.Replace("\uFE0F", "", StringComparison.Ordinal)));
            if (!emoji)
            {
                plain.Append(part);
                continue;
            }
            if (plain.Length > 0)
            {
                yield return (plain.ToString(), false);
                plain.Clear();
            }
            yield return (part, true);
        }
        if (plain.Length > 0) yield return (plain.ToString(), false);
    }
}
