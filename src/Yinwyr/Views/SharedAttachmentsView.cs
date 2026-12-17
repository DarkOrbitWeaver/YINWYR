using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed class SharedAttachmentsView : StackPanel
{
    private static readonly IBrush Primary = Brush.Parse("#F5F5F5");
    private static readonly IBrush Secondary = Brush.Parse("#AAAAAA");
    private readonly Func<SharedAttachmentFilter, int, int, IReadOnlyList<SharedAttachmentEntry>> read;
    private readonly StackPanel rows = new() { Spacing = 4 };
    private readonly Dictionary<SharedAttachmentFilter, Button> filters = [];
    private SharedAttachmentFilter selected;
    private const int PageSize = 50;
    private int page;

    internal event Action<SharedAttachmentEntry>? OpenRequested;

    internal SharedAttachmentsView(Func<SharedAttachmentFilter, int, int, IReadOnlyList<SharedAttachmentEntry>> read)
    {
        Spacing = 10;
        this.read = read;
        Children.Add(new TextBlock { Text = "Shared items", Foreground = Primary, FontWeight = FontWeight.SemiBold });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (SharedAttachmentFilter filter in Enum.GetValues<SharedAttachmentFilter>())
        {
            var button = new Button { Content = filter.ToString(), Padding = new Thickness(8, 5), MinHeight = 36 };
            AutomationProperties.SetName(button, $"{filter} shared items");
            button.Click += (_, _) => { selected = filter; page = 0; Render(); };
            filters.Add(filter, button);
            tabs.Children.Add(button);
        }
        Children.Add(tabs);
        Children.Add(rows);
        Render();
    }

    private void Render()
    {
        foreach (var (filter, button) in filters) button.Classes.Set("primary", filter == selected);
        rows.Children.Clear();
        IReadOnlyList<SharedAttachmentEntry> matching;
        try { matching = read(selected, checked(page * PageSize), PageSize + 1); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            var retry = new Button { Content = "Retry shared items" };
            retry.Click += (_, _) => Render();
            rows.Children.Add(retry);
            return;
        }
        if (matching.Count == 0)
            rows.Children.Add(new TextBlock { Text = "Nothing shared here yet.", Foreground = Secondary });
        foreach (var message in matching.Take(PageSize))
        {
            var button = new Button
            {
                Content = AttachmentPresentation.Row(message.Info, Primary, Secondary,
                    AttachmentPresentation.Size(message.Info.Size)),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, $"Open {message.Info.Name}");
            button.Click += (_, _) => OpenRequested?.Invoke(message);
            rows.Children.Add(button);
        }
        if (page > 0 || matching.Count > PageSize)
        {
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previous = new Button { Content = "Previous", IsEnabled = page > 0 };
            previous.Click += (_, _) => { page--; Render(); };
            var next = new Button { Content = "Next", IsEnabled = matching.Count > PageSize };
            next.Click += (_, _) => { page++; Render(); };
            navigation.Children.Add(previous);
            navigation.Children.Add(next);
            rows.Children.Add(navigation);
        }
    }

}
