using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Controls;

namespace Yinwyr.Views;

internal sealed record TouchAction(string Label, string Icon, Action Run, Func<bool>? Available = null, bool Destructive = false);

internal static class TouchActionList
{
    internal static void AddButtons(StackPanel body, IEnumerable<TouchAction> actions, Action close)
    {
        foreach (var action in actions)
        {
            if (IsAvailable(action)) body.Children.Add(CreateActionButton(action, close));
        }
    }

    internal static void AddMessageButtons(StackPanel body, IReadOnlyList<TouchAction> actions, Func<bool> isCurrent, Action close)
    {
        const int commonActionCount = 3;
        var available = actions.Where(IsAvailable).ToList();
        if (available.Count <= commonActionCount)
        {
            AddButtons(body, available, close);
            return;
        }

        // Leave destructive actions in More when the message has a longer action list.
        var common = new List<TouchAction>();
        foreach (var icon in new[] { Icons.Reply, Icons.Download, Icons.Edit, Icons.Copy })
        {
            var action = available.FirstOrDefault(item => !item.Destructive && item.Icon == icon);
            if (action is not null) common.Add(action);
            if (common.Count == commonActionCount) break;
        }
        foreach (var action in available)
        {
            if (common.Count == commonActionCount) break;
            if (!action.Destructive && !common.Contains(action)) common.Add(action);
        }
        AddButtons(body, common, close);

        var more = CreateButton("More actions", Icons.More, Palette.Primary);
        more.Click += (_, _) =>
        {
            if (!body.Children.Contains(more) || !more.IsAttachedToVisualTree()) return;
            if (!isCurrent())
            {
                close();
                return;
            }

            body.Children.Remove(more);
            Button? first = null;
            bool destructiveDividerAdded = false;
            foreach (var action in actions.OrderBy(action => action.Destructive))
            {
                if (common.Contains(action) || !IsAvailable(action)) continue;
                if (action.Destructive && !destructiveDividerAdded)
                {
                    destructiveDividerAdded = true;
                    if (body.Children.OfType<Button>().Any())
                        body.Children.Add(new Border
                        {
                            Height = 1, Background = Palette.Divider, Margin = new Thickness(12, 4, 12, 6),
                            IsHitTestVisible = false
                        });
                }
                var button = CreateActionButton(action, close);
                first ??= button;
                body.Children.Add(button);
            }

            UiTextScale.Apply(body, UiTextScale.Current);
            var focus = first ?? body.Children.OfType<Button>().LastOrDefault();
            if (focus is not null)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (!focus.IsAttachedToVisualTree()) return;
                    focus.Focus();
                    focus.BringIntoView();
                }, DispatcherPriority.Loaded);
            }
        };
        body.Children.Add(more);
    }

    private static bool IsAvailable(TouchAction action) => action.Available?.Invoke() != false;

    private static Button CreateActionButton(TouchAction action, Action close)
    {
        var color = action.Destructive ? Palette.ErrorText : Palette.Primary;
        var button = CreateButton(action.Label, action.Icon, color);
        button.Click += (_, _) =>
        {
            close();
            if (IsAvailable(action)) action.Run();
        };
        return button;
    }

    private static Button CreateButton(string text, string icon, IBrush color)
    {
        var label = new TextBlock { Text = text, Foreground = color, TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12,
            Children = { Icons.Stroke(icon, 19, color), label } };
        Grid.SetColumn(label, 1);
        var button = new Button { Content = row, MinHeight = 48, Padding = new Thickness(12, 0),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add("list-row");
        AutomationProperties.SetName(button, text);
        return button;
    }
}
