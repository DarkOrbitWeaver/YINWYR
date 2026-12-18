using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Yinwyr.Core;

namespace Yinwyr.Controls;

// Load catalog metadata on demand; realize only visible emoji rows.
internal sealed class MediaPicker : UserControl
{
    private sealed record Emoji(string Glyph, string Name, string Group, string Keywords, bool Sendable);
    private static readonly Lazy<Emoji[]> Catalog = new(ReadCatalog);
    internal static readonly FontFamily EmojiFont = new("avares://Yinwyr/Assets/OpenMoji#OpenMoji");
    private static readonly Lazy<HashSet<string>> UnicodeGlyphs = new(() =>
        Catalog.Value.Where(e => e.Sendable).Select(e => e.Glyph).ToHashSet(StringComparer.Ordinal));
    private readonly Action<string> insert;
    private readonly double cellSize;
    private readonly double categorySize;
    private readonly bool docked;
    private readonly StackPanel browse = new() { Spacing = 6 };
    private readonly TextBlock sectionTitle = new() { FontSize = 12.5, FontWeight = FontWeight.Medium, Foreground = Views.Palette.Secondary };
    private readonly TextBlock notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBox search = new() { PlaceholderText = "Search emoji" };
    private readonly List<Emoji> recent = new();
    private readonly (Button Button, Border Indicator)[] categoryButtons;
    private int selectedCategory;
    private readonly ScrollViewer scroll;
    private readonly ItemsControl rows;
    private Grid? touchSearch;
    private ItemsControl? searchResults;
    private ScrollViewer? searchResultScroll;
    private Button? openSearchButton;
    private int columns;
    internal event Action? StickersRequested;
    internal event Action? SearchModeChanged;
    internal bool IsSearching => touchSearch?.IsVisible == true;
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

    internal MediaPicker(Action<string> insert, double availableWidth, bool docked = false)
    {
        this.insert = insert;
        this.docked = docked;
        cellSize = docked ? 44 : 42;
        double innerWidth = Math.Max(cellSize, availableWidth - (docked ? 8 : 34));
        categorySize = docked ? 42 : Math.Clamp(Math.Floor(innerWidth / Categories.Length), 32, 40);
        columns = ColumnCount(availableWidth);
        Width = Math.Max(cellSize + 24, availableWidth);
        Background = Views.Palette.Panel;
        Padding = docked ? new Thickness(4, 2) : new Thickness(12, 10);
        search.Classes.Add("obsidian-inner");
        search.Classes.Add("emoji-search");
        AutomationProperties.SetName(search, "Search emoji");
        var categories = new StackPanel { Orientation = Orientation.Horizontal, Spacing = docked ? 2 : 0 };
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
                MinWidth = categorySize, Width = docked ? categorySize : Math.Floor(innerWidth / Categories.Length),
                Height = categorySize, Padding = new Thickness(0),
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
        if (docked)
        {
            openSearchButton = TouchPickerButton(Icons.Search, "Search emoji");
            openSearchButton.Click += (_, _) => BeginTouchSearch();
            var toolbar = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Children = { openSearchButton, categoryStrip } };
            Grid.SetColumn(categoryStrip, 1);
            browse.Children.Add(toolbar);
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
            browse.Children.Add(categoryStrip);
            browse.Children.Add(searchBarFrame);
            browse.Children.Add(sectionTitle);
        }
        browse.Children.Add(scroll);
        if (AccountAvailability.CanUseStickers)
        {
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 4,
                HorizontalAlignment = HorizontalAlignment.Center
            };
            var emojiTab = new Button
            {
                Content = Icons.Stroke(Icons.Smile, 16, Views.Palette.Primary),
                MinHeight = 32,
                Padding = new Thickness(14, 4),
                CornerRadius = new CornerRadius(14),
                IsHitTestVisible = false
            };
            emojiTab.Classes.Add("picker-category");
            emojiTab.Classes.Add("active");
            var stickers = new Button
            {
                Content = "Stickers",
                FontSize = 12.5,
                MinHeight = 32,
                Padding = new Thickness(14, 4),
                CornerRadius = new CornerRadius(14)
            };
            stickers.Classes.Add("picker-category");
            stickers.Click += (_, _) => StickersRequested?.Invoke();
            footer.Children.Add(emojiTab);
            footer.Children.Add(stickers);
            var pill = new Border
            {
                Background = Views.Palette.Inset,
                BorderBrush = Views.Palette.Divider,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(16),
                Padding = new Thickness(3),
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(0, 4, 0, 0),
                Child = footer
            };
            browse.Children.Add(pill);
        }
        var layout = new StackPanel { Spacing = 4, Children = { browse, notice } };
        if (docked) layout.Children.Insert(1, BuildTouchSearch());
        Content = layout;
        Filter();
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
        recent.Clear();
        SelectCategory(1);
    }

    internal void SetViewport(double width, double height)
    {
        Width = Math.Max(cellSize + 24, width);
        double innerWidth = Math.Max(cellSize, width - (docked ? 8 : 34));
        if (!docked)
        {
            double tabWidth = Math.Floor(innerWidth / Categories.Length);
            foreach (var (button, _) in categoryButtons) button.Width = tabWidth;
        }
        int next = ColumnCount(width);
        if (columns != next)
        {
            columns = next;
            rows.ItemTemplate = new FuncDataTemplate<Emoji[]>((_, _) => CreateRow(), supportsRecycling: true);
            Filter();
        }
        double headerHeight = docked ? 48 : 88 + categorySize;
        double gridHeight = height - headerHeight;
        if (docked) gridHeight = Math.Floor(gridHeight / cellSize) * cellSize;
        scroll.Height = Math.Clamp(gridHeight, cellSize, 320);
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

    private Grid BuildTouchSearch()
    {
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
        touchSearch = new Grid { IsVisible = false, RowDefinitions = new RowDefinitions("Auto,Auto"), RowSpacing = 8, Children = { field, searchResultScroll } };
        Grid.SetRow(searchResultScroll, 1);
        return touchSearch;
    }

    private Button CreateSearchResultButton()
    {
        var button = TouchPickerButton(Icons.Smile, "Emoji");
        var glyph = new TextBlock
        {
            FontFamily = EmojiFont, FontSize = 25,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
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
        browse.IsVisible = false;
        touchSearch.IsVisible = true;
        SearchModeChanged?.Invoke();
        Filter();
        search.Focus();
    }

    internal bool EndTouchSearch(bool restoreFocus = true)
    {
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
            button.Classes.Set("active", active);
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
        string query = search.Text?.Trim() ?? "";
        string group = Categories[selectedCategory].Key;
        sectionTitle.Text = query.Length > 0 ? "Search results" : Categories[selectedCategory].Section;
        // A search spans every category, including variants and OpenMoji extras.
        var matches = Catalog.Value.Where(e => query.Length > 0
            ? e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Glyph == query
            : group.Length == 0 || e.Group == group);
        if (query.Length == 0 && group == "#recent") matches = recent;
        if (IsSearching && searchResults is { } results)
        {
            var visible = (query.Length == 0 ? recent.Concat(Catalog.Value.Where(e => e.Group == "smileys-emotion")).Distinct()
                : matches).Where(e => e.Sendable).ToArray();
            results.ItemsSource = visible;
            searchResultScroll!.Offset = default;
            ShowNotice(visible.Length == 0 ? "No emoji found" : null);
            return;
        }
        var matchingRows = matches.Chunk(columns).ToArray();
        rows.ItemsSource = matchingRows;
        if (matchingRows.Length == 0) ShowNotice(group == "#recent" && query.Length == 0 ? "No recent emoji yet" : "No results");
        else ShowNotice(null);
        scroll.Offset = default;
    }

    private Control CreateRow()
    {
        var grid = new UniformGrid { Columns = columns, Height = cellSize };
        for (int i = 0; i < columns; i++)
        {
            int index = i;
            var glyph = new TextBlock
            {
                FontFamily = EmojiFont, FontSize = docked ? 25 : 24,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            };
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
