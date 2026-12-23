using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    internal AddFriendView.Actions? AddFriendActions { get; set; }

    public void ShowAddFriendSheet()
    {
        if (localVault is not null && !CanShowAddFriend) return;
        var close = new Button { Content = "Close" };
        close.Classes.Add("secondary");
        close.Click += (_, _) => CloseSheet();
        if (AddFriendActions is not { } actions)
        {
            ShowSheet("Add friend", new TextBlock
            {
                Text = "Adding friends isn't available in this preview.",
                FontSize = 13.5, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
            }, close);
            return;
        }
        ShowAddFriendSheet(new AddFriendView(actions), close, fullScreen: OperatingSystem.IsAndroid());
    }

    internal void ShowAddFriendSheet(AddFriendView view, Button close, bool fullScreen)
    {
        if (fullScreen)
        {
            view.Margin = new Thickness(16, 4, 16, 16);
            ShowFullSheet("Add friend", view);
        }
        else ShowSheet("Add friend", view, close);
        // The sheet focuses its first button; typing is what this one is for.
        Dispatcher.UIThread.Post(view.FocusInput, DispatcherPriority.Loaded);
    }

    // The phone form of a sheet: it fills the screen, has a Back button and closes when the title is pulled down.
    private void ShowFullSheet(string title, Control body, params Button[] buttons)
    {
        var back = new Button
        {
            Width = 48, Height = 48, Padding = new Thickness(0), Content = Icons.Stroke(Icons.ChevronLeft, 20, SecondaryBrush)
        };
        back.Classes.Add("icon-btn");
        AutomationProperties.SetName(back, "Back");
        ToolTip.SetTip(back, "Back");
        back.Click += (_, _) => CloseSheet();
        var heading = new TextBlock
        {
            Text = title, FontSize = 22, FontWeight = FontWeight.SemiBold, Foreground = PrimaryBrush,
            VerticalAlignment = VerticalAlignment.Center
        };
        Grid.SetColumn(heading, 1);
        var header = new Border
        {
            Background = Brushes.Transparent,
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 8,
                Height = 56, Margin = new Thickness(6, 4, 16, 4), Children = { back, heading }
            }
        };
        BindTouchSheetDismissal(header);

        ShowSheet("", body, buttons);
        sheetLayout.RowDefinitions = new RowDefinitions("Auto,*,Auto");
        sheetLayout.Children.Add(header);
        sheetHeader = header;
        sheetScrim.Background = Palette.Canvas;
        sheetCard.Background = Palette.Canvas;
        sheetCard.BorderThickness = new Thickness(0);
        sheetCard.CornerRadius = new CornerRadius(0);
        sheetCard.Margin = new Thickness(0);
        sheetCard.Padding = new Thickness(0);
        sheetCard.MaxWidth = double.PositiveInfinity;
        sheetCard.MaxHeight = double.PositiveInfinity;
        sheetCard.HorizontalAlignment = HorizontalAlignment.Stretch;
        sheetCard.VerticalAlignment = VerticalAlignment.Stretch;
        sheetActions.Orientation = Orientation.Vertical;
        sheetActions.HorizontalAlignment = HorizontalAlignment.Stretch;
        sheetActions.Margin = new Thickness(16, 8, 16, 16);
        foreach (var button in buttons)
        {
            button.HorizontalAlignment = HorizontalAlignment.Stretch;
            button.HorizontalContentAlignment = HorizontalAlignment.Center;
            button.MinHeight = 52;
        }
        UiTextScale.Apply(header, textScale);
        back.Focus();
    }
}
