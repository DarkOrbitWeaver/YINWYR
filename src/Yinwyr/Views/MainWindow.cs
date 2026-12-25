using Avalonia.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Chrome;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;

namespace Yinwyr.Views;

public sealed class MainWindow : Window
{
    private readonly Grid rootGrid;
    private readonly Border titleBarHost;
    private readonly Border titleBarDragArea;
    private readonly ContentControl bodyHost;

    public MainWindow()
    {
        Title = "YINWYR";
        Width = 1040;
        Height = 720;
        MinWidth = 390;
        MinHeight = 520;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Background = Palette.Canvas;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = 36;
        WindowDrawnDecorations.SetTitleBarDecorations(this, TitleBarDecorations.All & ~TitleBarDecorations.FullScreenButton);

        using (var iconStream = AssetLoader.Open(new Uri("avares://Yinwyr/Assets/app.ico")))
        {
            Icon = new WindowIcon(iconStream);
        }

        // Avalonia 12 WindowDrawnDecorations renders the window icon, title, and caption buttons.
        // Keep only the matching opaque header strip and drag surface underneath so nothing overlaps.
        titleBarDragArea = new Border
        {
            Height = 36,
            Background = Brushes.Transparent
        };
        WindowDecorationProperties.SetElementRole(titleBarDragArea, WindowDecorationsElementRole.TitleBar);
        AutomationProperties.SetAccessibilityView(titleBarDragArea, AccessibilityView.Raw);

        titleBarHost = new Border
        {
            Background = Palette.Canvas,
            BorderBrush = Palette.WindowBorder,
            BorderThickness = new Thickness(0, 0, 0, 1),
            Child = titleBarDragArea
        };

        bodyHost = new ContentControl
        {
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };

        rootGrid = new Grid
        {
            RowDefinitions = new RowDefinitions("Auto,*"),
            Children = { titleBarHost, bodyHost }
        };
        Grid.SetRow(bodyHost, 1);
        Content = rootGrid;

        this.GetObservable(WindowDecorationMarginProperty).Subscribe(new ActionObserver<Thickness>(_ => UpdateChromeMargins()));
        this.GetObservable(OffScreenMarginProperty).Subscribe(new ActionObserver<Thickness>(_ => UpdateChromeMargins()));
    }

    public event Action<Window>? ChildWindowOpened;

    public void NotifyChildWindowOpened(Window child) => ChildWindowOpened?.Invoke(child);

    public void SetView(Control view) => bodyHost.Content = view;

    private void UpdateChromeMargins()
    {
        rootGrid.Margin = OffScreenMargin;

        var dec = WindowDecorationMargin;
        bool extended = IsExtendedIntoWindowDecorations && dec.Top > 0;
        titleBarHost.IsVisible = extended;
        if (extended)
        {
            titleBarDragArea.Height = dec.Top;
            titleBarDragArea.Margin = new Thickness(dec.Left, 0, dec.Right, 0);
        }
    }

    private sealed class ActionObserver<T>(Action<T> onNext) : IObserver<T>
    {
        public void OnCompleted() { }
        public void OnError(Exception error) { }
        public void OnNext(T value) => onNext(value);
    }
}
