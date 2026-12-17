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
    private const double CellSize = 48;
    private sealed record Emoji(string Glyph, string Name, string Group, string Keywords, bool Sendable);
    private static readonly Lazy<Emoji[]> Catalog = new(ReadCatalog);
    internal static readonly FontFamily EmojiFont = new("avares://Yinwyr/Assets/OpenMoji#OpenMoji");
    private static readonly Lazy<HashSet<string>> UnicodeGlyphs = new(() =>
        Catalog.Value.Where(e => e.Sendable).Select(e => e.Glyph).ToHashSet(StringComparer.Ordinal));
    private readonly Action<string> insert;
    private readonly StackPanel content = new() { Spacing = 8 };
    private readonly TextBlock notice = new() { FontSize = 12, TextWrapping = TextWrapping.Wrap, IsVisible = false };
    private readonly TextBox search = new() { PlaceholderText = "Search emoji" };
    private readonly List<Emoji> recent = new();
    private readonly Button[] categoryButtons;
    private int selectedCategory;
    private readonly ScrollViewer scroll;
    private readonly ItemsControl rows;
    private int columns;
    internal event Action? StickersRequested;
    private static readonly (string Name, string Key, string Icon)[] Categories =
    [
        ("Recent", "#recent", "◷"), ("Smileys", "smileys-emotion", "😀"), ("People", "people-body", "👍"),
        ("Animals & nature", "animals-nature", "🐺"), ("Food & drink", "food-drink", "🍓"),
        ("Travel & places", "travel-places", "🚗"), ("Activities", "activities", "⚽"),
        ("Objects", "objects", "💡"), ("Symbols", "symbols", "❤️"), ("Flags", "flags", "🏁"),
        ("OpenMoji extras", "extras-openmoji", "✨"), ("Unicode extras", "extras-unicode", "☆"),
        ("Components", "component", "🎨"), ("All emoji", "", "⋯")
    ];

    internal MediaPicker(Action<string> insert, double availableWidth)
    {
        this.insert = insert;
        columns = ColumnCount(availableWidth);
        Width = Math.Max(CellSize, availableWidth);
        search.Classes.Add("login");
        AutomationProperties.SetName(search, "Search emoji");
        var categories = new StackPanel { Orientation = Orientation.Horizontal };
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
            ItemTemplate = new FuncDataTemplate<Emoji[]>((_, _) => CreateRow(), supportsRecycling: true)
        };
        scroll = new ScrollViewer
        {
            Height = 232, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            VerticalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto,
            BringIntoViewOnFocusChange = !OperatingSystem.IsAndroid(),
            IsScrollChainingEnabled = false, Content = rows
        };
        search.TextChanged += (_, _) => Filter();
        notice.Foreground = new SolidColorBrush(Color.Parse("#E6CF9E"));
        content.Children.Add(search);
        content.Children.Add(new ScrollViewer
        {
            Content = categories, HorizontalScrollBarVisibility = OperatingSystem.IsAndroid() ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled, IsScrollChainingEnabled = false
        });
        content.Children.Add(scroll);
        if (AccountAvailability.CanUseStickers)
        {
            var stickers = new Button { Content = "Stickers", MinHeight = 44 };
            stickers.Classes.Add("secondary");
            stickers.Click += (_, _) => StickersRequested?.Invoke();
            content.Children.Insert(0, stickers);
        }
        Content = new StackPanel { Spacing = 8, Children = { content, notice } };
        Filter();
    }

    internal void ShowNotice(string? message)
    {
        notice.Text = message ?? "";
        notice.IsVisible = notice.Text.Length > 0;
    }

    internal void Reset()
    {
        ShowNotice(null);
        recent.Clear();
        SelectCategory(1);
    }

    internal void SetViewport(double width, double height)
    {
        Width = Math.Max(CellSize, width);
        int next = ColumnCount(width);
        if (columns != next)
        {
            columns = next;
            rows.ItemTemplate = new FuncDataTemplate<Emoji[]>((_, _) => CreateRow(), supportsRecycling: true);
            Filter();
        }
        const double headerHeight = 58;
        scroll.Height = Math.Clamp(height - headerHeight - CellSize, CellSize, 336);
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
        if (string.IsNullOrEmpty(search.Text)) Filter();
        else search.Text = "";
    }

    private void Filter()
    {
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

    private Control CreateRow()
    {
        var grid = new UniformGrid { Columns = columns, Height = CellSize };
        for (int i = 0; i < columns; i++)
        {
            int index = i;
            var glyph = new TextBlock { FontFamily = EmojiFont, FontSize = 28 };
            var button = new Button
            {
                Content = glyph, Focusable = !OperatingSystem.IsAndroid(),
                MinWidth = CellSize, MinHeight = CellSize, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center
            };
            button.Classes.Add("picker-category");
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
