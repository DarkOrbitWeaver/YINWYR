using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Yinwyr.Controls;

namespace Yinwyr.Views;

internal sealed record TouchAction(string Label, string Icon, Action Run, Func<bool>? Available = null, bool Destructive = false);

internal static class TouchActionList
{
    internal static void AddButtons(StackPanel body, IEnumerable<TouchAction> actions, Action close)
    {
        foreach (var action in actions)
        {
            if (action.Available?.Invoke() == false) continue;
            var color = action.Destructive ? Palette.ErrorText : Palette.Primary;
            var label = new TextBlock { Text = action.Label, Foreground = color, VerticalAlignment = VerticalAlignment.Center };
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 12,
                Children = { Icons.Stroke(action.Icon, 19, color), label } };
            var button = new Button { Content = row, MinHeight = 48, Padding = new Thickness(12, 0),
                HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left,
                VerticalContentAlignment = VerticalAlignment.Center };
            button.Classes.Add("list-row");
            AutomationProperties.SetName(button, action.Label);
            button.Click += (_, _) =>
            {
                close();
                if (action.Available?.Invoke() != false) action.Run();
            };
            body.Children.Add(button);
        }
    }
}
