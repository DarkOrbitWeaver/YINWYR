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
    private enum Filter { All, Media, Files, Audio }
    private static readonly IBrush Primary = Brush.Parse("#F5F5F5");
    private static readonly IBrush Secondary = Brush.Parse("#AAAAAA");
    private readonly MessageEntry[] items;
    private readonly StackPanel rows = new() { Spacing = 4 };
    private readonly Dictionary<Filter, Button> filters = [];
    private Filter selected;
    private const int PageSize = 50;
    private int page;

    internal event Action<MessageEntry>? OpenRequested;

    internal SharedAttachmentsView(IReadOnlyList<MessageEntry> messages)
    {
        Spacing = 10;
        items = messages.Where(m => !m.IsWithdrawn && m.Attachment is not null).Reverse().ToArray();
        Children.Add(new TextBlock { Text = "Shared items", Foreground = Primary, FontWeight = FontWeight.SemiBold });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        foreach (Filter filter in Enum.GetValues<Filter>())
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
        var matching = items.Where(m => Matches(m.Attachment!.Kind, selected)).Skip(page * PageSize).Take(PageSize + 1).ToArray();
        if (matching.Length == 0)
            rows.Children.Add(new TextBlock { Text = "Nothing shared here yet.", Foreground = Secondary });
        foreach (var message in matching.Take(PageSize))
        {
            var button = new Button
            {
                Content = AttachmentPresentation.Row(message.Attachment!, Primary, Secondary,
                    $"{AttachmentPresentation.Size(message.Attachment!.Size)} · {message.Timestamp}"),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch
            };
            AutomationProperties.SetName(button, $"Open {message.Attachment!.Name}");
            button.Click += (_, _) => OpenRequested?.Invoke(message);
            rows.Children.Add(button);
        }
        if (page > 0 || matching.Length > PageSize)
        {
            var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            var previous = new Button { Content = "Previous", IsEnabled = page > 0 };
            previous.Click += (_, _) => { page--; Render(); };
            var next = new Button { Content = "Next", IsEnabled = matching.Length > PageSize };
            next.Click += (_, _) => { page++; Render(); };
            navigation.Children.Add(previous);
            navigation.Children.Add(next);
            rows.Children.Add(navigation);
        }
    }

    private static bool Matches(AttachmentKind kind, Filter filter) => filter switch
    {
        Filter.Media => kind is AttachmentKind.Image or AttachmentKind.Video,
        Filter.Files => kind is AttachmentKind.File or AttachmentKind.Text,
        Filter.Audio => kind is AttachmentKind.Audio or AttachmentKind.Voice,
        _ => true
    };
}
