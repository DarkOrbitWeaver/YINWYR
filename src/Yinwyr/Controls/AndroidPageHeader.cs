using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Views;

namespace Yinwyr.Controls;

internal sealed class AndroidPageHeader : Border
{
    internal AndroidPageHeader(string title, Action goBack)
    {
        var back = new Button
        {
            Width = 48,
            Height = 48,
            Padding = new Thickness(0),
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = Icons.Stroke(Icons.ChevronLeft, 20, Palette.Primary)
        };
        back.Classes.Add("icon-btn");
        AutomationProperties.SetName(back, "Back");
        ToolTip.SetTip(back, "Back");
        back.Click += (_, _) => goBack();

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 18,
            FontWeight = FontWeight.SemiBold,
            Foreground = Palette.Primary,
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis
        };
        Grid.SetColumn(heading, 1);
        Background = Palette.Chrome;
        BorderBrush = Palette.Divider;
        BorderThickness = new Thickness(0, 0, 0, 1);
        Child = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            ColumnSpacing = 8,
            Margin = new Thickness(8, 4, 16, 4),
            Children = { back, heading }
        };
    }
}
