using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed class SharedAttachmentsView : StackPanel
{
    private static readonly IBrush Primary = Palette.Primary;
    private static readonly IBrush Secondary = Palette.Secondary;
    private const int PageSize = 50;
    private readonly Func<SharedAttachmentFilter, int, int, CancellationToken, IReadOnlyList<SharedItem>> read;
    private readonly StackPanel rows = new() { Spacing = 4 };
    private readonly Dictionary<SharedAttachmentFilter, Button> filters = [];
    private SharedAttachmentFilter selected;
    private CancellationTokenSource? loading;
    private int page;

    internal event Action<SharedAttachmentEntry>? OpenRequested;
    internal event Action<SharedAttachmentEntry>? DownloadRequested;
    internal event Action<Uri>? LinkRequested;

    internal SharedAttachmentsView(
        Func<SharedAttachmentFilter, int, int, CancellationToken, IReadOnlyList<SharedItem>> read,
        bool showHeader = true)
    {
        Spacing = 10;
        this.read = read;
        if (showHeader)
            Children.Add(new TextBlock { Text = "Shared items", Foreground = Primary, FontWeight = FontWeight.SemiBold });
        var tabs = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4 };
        SharedAttachmentFilter[] order = [SharedAttachmentFilter.All, SharedAttachmentFilter.Media,
            SharedAttachmentFilter.Files, SharedAttachmentFilter.Links, SharedAttachmentFilter.Audio];
        foreach (var filter in order)
        {
            var button = new Button { Content = filter.ToString(), Padding = new Thickness(10, 5), MinHeight = 36 };
            AutomationProperties.SetName(button, $"{filter} shared items");
            button.Click += (_, _) => { selected = filter; page = 0; Render(); };
            filters.Add(filter, button);
            tabs.Children.Add(button);
        }
        Children.Add(new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = tabs
        });
        Children.Add(rows);
        DetachedFromVisualTree += (_, _) => { loading?.Cancel(); loading = null; };
        Render();
    }

    private void Render()
    {
        loading?.Cancel();
        var source = new CancellationTokenSource();
        loading = source;
        foreach (var (filter, button) in filters)
        {
            bool active = filter == selected;
            button.Classes.Set("primary", active);
            button.Classes.Set("secondary", !active);
        }
        rows.Children.Clear();
        rows.Children.Add(new TextBlock { Text = "Loading shared items…", Foreground = Secondary });
        _ = LoadPageAsync(selected, page, source);
    }

    private async Task LoadPageAsync(SharedAttachmentFilter filter, int requestedPage, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            var items = await Task.Run(() => read(filter, checked(requestedPage * PageSize), PageSize + 1, token), token);
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(loading, source) || token.IsCancellationRequested) return;
                ShowPage(items);
            });
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException or InvalidDataException)
        {
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!ReferenceEquals(loading, source) || token.IsCancellationRequested) return;
                rows.Children.Clear();
                var retry = new Button { Content = "Retry shared items" };
                retry.Click += (_, _) => Render();
                rows.Children.Add(retry);
            });
        }
        finally
        {
            if (ReferenceEquals(loading, source)) loading = null;
            source.Dispose();
        }
    }

    private void ShowPage(IReadOnlyList<SharedItem> items)
    {
        rows.Children.Clear();
        if (items.Count == 0)
            rows.Children.Add(new TextBlock { Text = "Nothing shared here yet.", Foreground = Secondary });

        var media = selected == SharedAttachmentFilter.Media ? new UniformGrid { Columns = 3 } : null;
        foreach (var item in items.Take(PageSize))
        {
            Button button;
            if (item is SharedLinkEntry link)
            {
                button = new Button
                {
                    Content = new TextBlock { Text = link.Link.AbsoluteUri, Foreground = Primary,
                        TextTrimming = TextTrimming.CharacterEllipsis },
                    HorizontalAlignment = HorizontalAlignment.Stretch
                };
                AutomationProperties.SetName(button, $"Review link {link.Link.AbsoluteUri}");
                button.Click += (_, _) => LinkRequested?.Invoke(link.Link);
            }
            else if (item is SharedAttachmentEntry attachment)
            {
                button = new Button
                {
                    Content = media is null
                        ? AttachmentPresentation.Row(attachment.Info, Primary, Secondary)
                        : MediaTile(attachment),
                    HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Margin = media is null ? new Thickness(0) : new Thickness(3)
                };
                if (attachment.Info.Kind == AttachmentKind.Video)
                {
                    AutomationProperties.SetName(button, $"Download {attachment.Info.Name}");
                    ToolTip.SetTip(button, "Download video");
                    button.Click += (_, _) => DownloadRequested?.Invoke(attachment);
                }
                else
                {
                    AutomationProperties.SetName(button, $"Open {attachment.Info.Name}");
                    button.Click += (_, _) => OpenRequested?.Invoke(attachment);
                }
            }
            else continue;

            if (media is null) rows.Children.Add(button);
            else media.Children.Add(button);
        }
        if (media is not null) rows.Children.Add(media);
        if (page == 0 && items.Count <= PageSize) return;
        var navigation = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        var previous = new Button { Content = "Previous", IsEnabled = page > 0 };
        previous.Click += (_, _) => { page--; Render(); };
        var next = new Button { Content = "Next", IsEnabled = items.Count > PageSize };
        next.Click += (_, _) => { page++; Render(); };
        navigation.Children.Add(previous);
        navigation.Children.Add(next);
        rows.Children.Add(navigation);
    }

    private static Control MediaTile(SharedAttachmentEntry attachment)
    {
        return new StackPanel
        {
            Height = 88, Spacing = 4, VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                Icons.Stroke(AttachmentPresentation.Icon(attachment.Info.Kind), 24, Secondary),
                new TextBlock { Text = attachment.Info.Name, Foreground = Primary, FontSize = 12,
                    TextTrimming = TextTrimming.CharacterEllipsis, HorizontalAlignment = HorizontalAlignment.Center }
            }
        };
    }
}
