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

namespace Yinwyr.Controls;

// Load catalog metadata on demand; realize only visible emoji rows.
internal sealed class MediaPicker : UserControl
{
    private const double CellSize = 48;
    private sealed record Emoji(string Glyph, string Name, string Group, string Keywords, bool Sendable);
    private static readonly Lazy<Emoji[]> Catalog = new(ReadCatalog);
    internal static readonly FontFamily EmojiFont = new("avares://Yinwyr/Assets/OpenMoji#OpenMoji");
    private static readonly Lazy<HashSet<string>> UnicodeGlyphs = new(() =>
        Catalog.Value.Where(e => e.Sendable).Select(e => e.Glyph).ToHashSet(StringComparer.Ordinal));
    private readonly Action<string> insert;
    private readonly StackPanel content = new() { Spacing = 8 };
    private readonly TextBlock notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly Button[] tabs;
    private readonly TextBox search = new() { PlaceholderText = "Search emoji" };
    private readonly UniformGrid categories;
    private readonly List<Emoji> recent = new();
    private readonly Button[] categoryButtons;
    private int selectedCategory;
    private readonly ScrollViewer scroll;
    private readonly ItemsControl rows;
    private int columns;
    private readonly Border unavailable = new() { Height = 232 };
    private int selectedTab;
    private static readonly (string Name, string Key, string Icon)[] Categories =
    [
        ("Recent", "#recent", "◷"), ("Smileys", "smileys-emotion", "😀"), ("People", "people-body", "👍"),
        ("Animals & nature", "animals-nature", "🐺"), ("Food & drink", "food-drink", "🍓"),
        ("Travel & places", "travel-places", "🚗"), ("Activities", "activities", "⚽"),
        ("Objects", "objects", "💡"), ("Symbols", "symbols", "❤️"), ("Flags", "flags", "🏁"),
        ("OpenMoji extras", "extras-openmoji", "✨"), ("Unicode extras", "extras-unicode", "☆"),
        ("Components", "component", "🎨"), ("All emoji", "", "⋯")
    ];

    internal MediaPicker(Action<string> insert, double availableWidth, bool previewMedia = false)
    {
        this.insert = insert;
        columns = ColumnCount(availableWidth);
        Width = Math.Max(CellSize, availableWidth);
        var tabBar = new UniformGrid { Columns = 3, IsVisible = previewMedia, ColumnSpacing = 4 };
        string[] names = previewMedia ? ["Emoji", "GIFs", "Stickers"] : [];
        tabs = names.Select((name, i) =>
        {
            var button = new Button { Content = name, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
            button.Classes.Add("picker-tab");
            button.Click += (_, _) => SelectTab(i);
            tabBar.Children.Add(button);
            return button;
        }).ToArray();
        search.Classes.Add("login");
        AutomationProperties.SetName(search, "Search emoji");
        categories = new UniformGrid { Columns = columns };
        categoryButtons = Categories.Select((category, i) =>
        {
            var button = new Button
            {
                Content = new TextBlock { Text = category.Icon, FontFamily = EmojiFont, FontSize = 21 },
                MinWidth = CellSize, Height = CellSize, Padding = new Thickness(0),
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("picker-category");
            AutomationProperties.SetName(button, category.Name);
            ToolTip.SetTip(button, category.Name);
            button.Click += (_, _) => SelectCategory(i);
            categories.Children.Add(button);
            return button;
        }).ToArray();
        selectedCategory = 1;
        categoryButtons[1].Classes.Add("active");
        rows = new ItemsControl
        {
            ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
            ItemTemplate = new FuncDataTemplate<Emoji[]>((items, _) => items is null ? null : CreateRow(items))
        };
        scroll = new ScrollViewer
        {
            Height = 232, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = rows
        };
        search.TextChanged += (_, _) => Filter();
        notice.Foreground = new SolidColorBrush(Color.Parse("#E6CF9E"));
        Content = new StackPanel { Spacing = 8, Children = { tabBar, content, notice } };
        SelectTab(0);
    }

    internal void ShowNotice(string? message)
    {
        notice.Text = message ?? "";
        notice.IsVisible = notice.Text.Length > 0;
    }

    internal void Reset()
    {
        ShowNotice(null);
        search.Text = "";
        recent.Clear();
        SelectCategory(1);
        SelectTab(0);
    }

    private void SelectTab(int index)
    {
        selectedTab = index;
        content.Children.Clear();
        ShowNotice(null);
        for (int i = 0; i < tabs.Length; i++)
        {
            if (i == index) tabs[i].Classes.Add("active");
            else tabs[i].Classes.Remove("active");
        }
        if (index == 0)
        {
            content.Children.Add(search);
            content.Children.Add(categories);
            content.Children.Add(scroll);
            Filter();
        }
        else
        {
            // Presentation placeholder only. No search, transfer or storage is simulated.
            unavailable.Height = scroll.Height + 104;
            unavailable.Child = new StackPanel
                {
                    Spacing = 10, VerticalAlignment = VerticalAlignment.Center,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Children =
                    {
                        Icons.Stroke(index == 1 ? Icons.Info : Icons.Smile, 32, new SolidColorBrush(Color.Parse("#888888"))),
                        new TextBlock { Text = index == 1 ? "GIFs aren’t available yet" : "Stickers aren’t available yet",
                            Foreground = new SolidColorBrush(Color.Parse("#AAAAAA")), TextAlignment = TextAlignment.Center }
                    }
                };
            content.Children.Add(unavailable);
        }
    }

    internal void SetViewport(double width, double height)
    {
        Width = Math.Max(CellSize, width);
        int next = ColumnCount(width);
        if (columns != next)
        {
            columns = next;
            categories.Columns = columns;
            Filter();
        }
        double categoryHeight = Math.Ceiling((double)Categories.Length / columns) * CellSize;
        double headerHeight = tabs.Length > 0 ? 110 : 58;
        scroll.Height = Math.Clamp(height - headerHeight - categoryHeight, CellSize, 336);
        unavailable.Height = scroll.Height + 104;
    }

    private static int ColumnCount(double width) => Math.Clamp((int)(width / CellSize), 1, 20);

    private void SelectCategory(int index)
    {
        selectedCategory = index;
        for (int i = 0; i < categoryButtons.Length; i++)
        {
            if (i == index) categoryButtons[i].Classes.Add("active");
            else categoryButtons[i].Classes.Remove("active");
        }
        search.Text = "";
        Filter();
    }

    private void Filter()
    {
        if (selectedTab != 0) return;
        string query = search.Text?.Trim() ?? "";
        string group = Categories[selectedCategory].Key;
        // A search spans every category, including variants and OpenMoji extras.
        var matches = Catalog.Value.Where(e => query.Length > 0
            ? e.Name.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Keywords.Contains(query, StringComparison.OrdinalIgnoreCase) || e.Glyph == query
            : group.Length == 0 || e.Group == group);
        if (query.Length == 0 && group == "#recent") matches = recent;
        var matchingRows = matches.Chunk(columns).ToArray();
        rows.ItemsSource = matchingRows;
        if (matchingRows.Length == 0) ShowNotice(group == "#recent" && query.Length == 0 ? "No recent emoji yet" : "No results");
        else ShowNotice(null);
        scroll.Offset = default;
    }

    private Control CreateRow(Emoji[] items)
    {
        var grid = new UniformGrid { Columns = columns, Height = CellSize };
        foreach (var emoji in items)
        {
            var button = new Button
            {
                Content = new TextBlock { Text = emoji.Glyph, FontFamily = EmojiFont, FontSize = 28 },
                MinWidth = CellSize, MinHeight = CellSize, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("picker-category");
            AutomationProperties.SetName(button, emoji.Name);
            ToolTip.SetTip(button, emoji.Name);
            button.Click += (_, _) =>
            {
                if (emoji.Sendable) insert(emoji.Glyph);
                else ShowNotice("This icon needs sticker support.");
            };
            grid.Children.Add(button);
        }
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
