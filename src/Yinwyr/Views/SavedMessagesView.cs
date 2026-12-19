using System.Globalization;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

// Saved messages live in the main conversation surface, not in a modal or the Friends tab.
// The list is still read from this device's encrypted vault; no network claim is made here.
internal sealed class SavedMessagesView : UserControl
{
    private readonly Button backButton;
    private readonly StackPanel rows = new() { Spacing = 4 };
    private readonly TextBlock emptyTitle;
    private readonly TextBlock emptyDetail;
    private readonly StackPanel emptyPanel;
    private readonly ScrollViewer scroll;
    private readonly Button moreButton;
    private EncryptedVault? vault;
    private int offset;

    internal event Action<SavedMessageEntry>? OpenRequested;
    internal event Action<SavedMessageEntry>? RemoveRequested;
    internal event Action? BackRequested;

    internal SavedMessagesView()
    {
        Background = Palette.Canvas;
        backButton = new Button
        {
            Content = Icons.Stroke(Icons.ChevronLeft, 18, Palette.Secondary),
            IsVisible = false
        };
        backButton.Classes.Add("icon-btn");
        AutomationProperties.SetName(backButton, "Back");
        ToolTip.SetTip(backButton, "Back");
        backButton.Click += (_, _) => BackRequested?.Invoke();

        var mark = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(19),
            Background = Palette.Raised, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
            Child = Icons.Stroke(Icons.Bookmark, 18, Palette.Primary)
        };
        var title = new TextBlock
        {
            Text = "Saved messages", FontSize = 16, FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary, VerticalAlignment = VerticalAlignment.Center
        };
        var headerText = new StackPanel
        {
            Spacing = 1, VerticalAlignment = VerticalAlignment.Center,
            Children = { title }
        };
        var headerGrid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto,*"), ColumnSpacing = 10,
            Margin = new Thickness(12, 10)
        };
        headerGrid.Children.Add(backButton);
        Grid.SetColumn(mark, 1);
        headerGrid.Children.Add(mark);
        Grid.SetColumn(headerText, 2);
        headerGrid.Children.Add(headerText);
        var header = new Border
        {
            Background = Palette.Chrome, BorderBrush = Palette.Divider, BorderThickness = new Thickness(0, 0, 0, 1),
            MinHeight = 58, Child = headerGrid
        };

        emptyTitle = new TextBlock
        {
            Text = "No saved messages", FontSize = 16, FontWeight = FontWeight.Medium,
            Foreground = Palette.Primary, HorizontalAlignment = HorizontalAlignment.Center
        };
        emptyDetail = new TextBlock
        {
            Text = "Bookmark a message to keep it here.", FontSize = 13, Foreground = Palette.Secondary,
            HorizontalAlignment = HorizontalAlignment.Center, TextAlignment = TextAlignment.Center,
            TextWrapping = TextWrapping.Wrap
        };
        emptyPanel = new StackPanel
        {
            Spacing = 8, HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(24),
            Children =
            {
                new Border
                {
                    Width = 56, Height = 56, CornerRadius = new CornerRadius(28),
                    Background = Palette.Raised, BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Child = Icons.Stroke(Icons.Bookmark, 24, Palette.Secondary)
                },
                emptyTitle, emptyDetail
            }
        };
        moreButton = new Button { Content = "Show older", HorizontalAlignment = HorizontalAlignment.Center };
        moreButton.Classes.Add("secondary");
        moreButton.Click += (_, _) => LoadPage(offset + 50, append: true);

        rows.Children.Add(moreButton);
        moreButton.Margin = new Thickness(0, 12, 0, 24);
        moreButton.HorizontalAlignment = HorizontalAlignment.Center;
        var summary = new StackPanel { Spacing = 4, Margin = new Thickness(16, 12) };
        summary.Children.Add(rows);
        scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = summary
        };
        var scrollHost = new Grid { Children = { scroll, emptyPanel } };
        var body = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
        body.Children.Add(header);
        body.Children.Add(scrollHost);
        Grid.SetRow(scrollHost, 1);
        Content = body;
        AttachedToVisualTree += (_, _) => UiTextScale.Apply(this, UiTextScale.Current);
    }

    internal void SetCompactMode(bool value)
    {
        backButton.IsVisible = value || OperatingSystem.IsAndroid();
    }

    internal void Load(EncryptedVault? source)
    {
        vault = source;
        offset = 0;
        rows.Children.Clear();
        if (vault is null)
        {
            emptyPanel.IsVisible = true;
            scroll.IsVisible = false;
            moreButton.IsVisible = false;
            return;
        }
        LoadPage(0, append: false);
    }

    internal void ClearPrivateText()
    {
        vault = null;
        rows.Children.Clear();
        emptyTitle.Text = "No saved messages";
        emptyDetail.Text = "Bookmark a message to keep it here.";
        emptyPanel.IsVisible = true;
        scroll.IsVisible = false;
        moreButton.IsVisible = false;
    }

    private void LoadPage(int startOffset, bool append)
    {
        if (vault is null || startOffset < 0 || startOffset >= 1000) return;
        IReadOnlyList<SavedMessageEntry> page;
        try { page = vault.ReadSavedMessages(startOffset, 50); }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            emptyTitle.Text = "Saved messages unavailable";
            emptyDetail.Text = "This device could not read the saved list.";
            emptyPanel.IsVisible = true;
            moreButton.IsVisible = false;
            return;
        }
        if (!append)
        {
            rows.Children.Clear();
            offset = 0;
        }
        else rows.Children.Remove(moreButton);
        offset = startOffset + page.Count;
        foreach (var entry in page)
        {
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), Margin = new Thickness(0, 1) };
            var title = new TextBlock
            {
                Text = entry.ChatName, FontSize = 13, FontWeight = FontWeight.SemiBold,
                Foreground = Palette.Primary, TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
            };
            var preview = new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(entry.Preview) ? "Saved message" : entry.Preview,
                FontSize = 13, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap,
                MaxLines = 2, TextTrimming = TextTrimming.CharacterEllipsis
            };
            var when = DateTimeOffset.FromUnixTimeSeconds(entry.SavedAt).ToLocalTime();
            var dateText = new TextBlock
            {
                Text = when.Date == DateTimeOffset.Now.Date ? when.ToString("HH:mm", CultureInfo.InvariantCulture)
                    : when.ToString("MMM d", CultureInfo.InvariantCulture),
                FontSize = 11.5, Foreground = Palette.Muted
            };
            var text = new StackPanel
            {
                Spacing = 2, Margin = new Thickness(12, 10),
                Children = { title, preview, dateText }
            };
            var open = new Button
            {
                Content = text, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, Padding = new Thickness(0),
                Background = Brushes.Transparent, BorderThickness = new Thickness(0)
            };
            open.Classes.Add("list-row");
            AutomationProperties.SetName(open, $"Open saved message from {entry.ChatName}");
            open.Click += (_, _) => OpenRequested?.Invoke(entry);
            row.Children.Add(open);

            var remove = new Button
            {
                Content = Icons.Stroke(Icons.Close, 14, Palette.Secondary),
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(4, 0, 8, 0)
            };
            remove.Classes.Add("icon-btn");
            AutomationProperties.SetName(remove, $"Remove saved message from {entry.ChatName}");
            ToolTip.SetTip(remove, "Remove from saved");
            remove.Click += (_, _) => RemoveRequested?.Invoke(entry);
            Grid.SetColumn(remove, 1);
            row.Children.Add(remove);
            rows.Children.Add(row);
        }
        emptyPanel.IsVisible = offset == 0;
        scroll.IsVisible = offset > 0;
        if (page.Count == 50 && offset < 1000)
        {
            moreButton.IsVisible = true;
            rows.Children.Add(moreButton);
        }
        else moreButton.IsVisible = false;
        if (this.IsAttachedToVisualTree()) UiTextScale.Apply(this, UiTextScale.Current);
    }
}
