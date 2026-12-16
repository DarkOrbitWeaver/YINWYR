using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;

namespace Yinwyr.Views;

// UX-08/09/10/11: isolated layout fixture, not an RTC implementation.
// No microphone, camera, screen capture, remote session or signaling access.
internal sealed class CallLayoutPreview : UserControl
{
    private static readonly IBrush White = Brush("#F5F5F5");
    private static readonly IBrush Muted = Brush("#AAAAAA");
    private static readonly IBrush PanelBrush = Brush("#191919");
    private readonly string name;
    private readonly bool group;
    private readonly StackPanel stage = new() { Spacing = 16, Margin = new Thickness(20, 16) };
    private readonly TextBlock status = new() { Foreground = Muted, FontSize = 13, TextAlignment = TextAlignment.Center };
    private readonly Button microphone;
    private readonly Button audio;
    private readonly Button share;
    private bool muted;
    private bool deafened;
    private bool sharePreview;
    private bool choosingSource;
    private bool choosingAudio;
    private string source = "Window";
    private string quality = "Balanced";
    private string suppression = "Automatic";
    private double lastWidth;

    internal event Action? CloseRequested;
    internal event Action? MinimizeRequested;
    internal string LeaveLabel => group ? "Leave" : "End";
    internal string Title => group ? $"{name} · Group call" : name;
    internal bool TryBack()
    {
        if (!choosingAudio && !choosingSource) return false;
        choosingAudio = choosingSource = false;
        Render();
        return true;
    }

    internal CallLayoutPreview(string name, bool group)
    {
        this.name = name;
        this.group = group;
        Background = Brush("#101010");

        var back = ActionButton(Icons.ChevronLeft, "Return to chat", () => { if (!TryBack()) MinimizeRequested?.Invoke(); });
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 12, Margin = new Thickness(12, 8) };
        header.Children.Add(back);
        var heading = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center,
            Children = { Text(Title, 17, true), Text("Layout preview · No live media", 12, false, Muted) } };
        Grid.SetColumn(heading, 1);
        header.Children.Add(heading);
        var settings = ActionButton(Icons.Sliders, "Audio settings", () =>
        {
            choosingAudio = !choosingAudio;
            choosingSource = false;
            Render();
        });
        Grid.SetColumn(settings, 2);
        header.Children.Add(settings);

        microphone = ActionButton(Icons.Mic, "Mute", () =>
        {
            muted = !muted;
            UpdateControls();
        });
        audio = ActionButton(Icons.Headphones, "Deafen", () =>
        {
            deafened = !deafened;
            UpdateControls();
        });
        share = ActionButton(Icons.Monitor, "Share screen", () =>
        {
            if (sharePreview) { sharePreview = false; choosingSource = false; }
            else choosingSource = !choosingSource;
            choosingAudio = false;
            Render();
        });
        var leave = new Button { Content = LeaveLabel, MinHeight = 48, MinWidth = 76 };
        leave.Classes.Add("call-end");
        leave.Click += (_, _) => CloseRequested?.Invoke();

        var controls = new WrapPanel
        {
            Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Center,
            Children = { microphone, audio, share, leave }
        };
        foreach (Control child in controls.Children) child.Margin = new Thickness(4);
        var footer = new Border
        {
            Background = PanelBrush, Padding = new Thickness(10, 8),
            Child = new StackPanel { Spacing = 7, Children = { status, controls } }
        };
        var scroll = new ScrollViewer { Content = stage, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled, VerticalContentAlignment = VerticalAlignment.Center };
        var grid = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto") };
        grid.Children.Add(header);
        Grid.SetRow(scroll, 1);
        grid.Children.Add(scroll);
        Grid.SetRow(footer, 2);
        grid.Children.Add(footer);
        Content = grid;
        SizeChanged += (_, e) =>
        {
            double width = e.NewSize.Width;
            if ((lastWidth < 640) != (width < 640) || lastWidth == 0)
            {
                lastWidth = width;
                Render();
            }
        };
        Render();
    }

    private void Render()
    {
        stage.Children.Clear();
        stage.MaxWidth = choosingAudio || choosingSource ? 440 : double.PositiveInfinity;
        stage.VerticalAlignment = choosingAudio || choosingSource || sharePreview ? VerticalAlignment.Top : VerticalAlignment.Center;
        if (choosingAudio)
        {
            stage.Children.Add(Text("Audio", 24, true));
            stage.Children.Add(Text("Noise suppression", 15, true));
            var modes = new ComboBox { ItemsSource = new[] { "Off", "Automatic", "High quality" }, SelectedItem = suppression,
                HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
            AutomationProperties.SetName(modes, "Preview noise suppression mode");
            modes.SelectionChanged += (_, _) => suppression = modes.SelectedItem as string ?? "Automatic";
            stage.Children.Add(modes);
            stage.Children.Add(Text("Preview only. No audio device is opened.", 13, false, Muted));
            stage.Children.Add(Choice("Done", () => { choosingAudio = false; Render(); }));
        }
        else if (choosingSource)
        {
            stage.Children.Add(Text("Share your screen", 24, true));
            stage.Children.Add(Text("Choose a source", 14, true));
            var sources = new ComboBox { ItemsSource = new[] { "Window", "Display" },
                SelectedItem = source, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
            AutomationProperties.SetName(sources, "Sample capture source");
            sources.SelectionChanged += (_, _) => source = sources.SelectedItem as string ?? "Window";
            stage.Children.Add(sources);
            stage.Children.Add(Text("Quality", 14, true));
            var modes = new ComboBox { ItemsSource = new[] { "Balanced", "Sharper", "Smoother" },
                SelectedItem = quality, HorizontalAlignment = HorizontalAlignment.Stretch, MinHeight = 44 };
            AutomationProperties.SetName(modes, "Preview share quality");
            modes.SelectionChanged += (_, _) => quality = modes.SelectedItem as string ?? "Balanced";
            stage.Children.Add(modes);
            stage.Children.Add(Text("Sample sources only. No screen will be captured.", 13, false, Muted));
            stage.Children.Add(Choice("Preview layout", () => { choosingSource = false; sharePreview = true; Render(); }));
            stage.Children.Add(Choice("Cancel", () => { choosingSource = false; Render(); }));
        }
        else
        {
            if (sharePreview)
            {
                stage.Children.Add(new Border
                {
                    CornerRadius = new CornerRadius(12), Background = PanelBrush, MinHeight = lastWidth < 640 ? 200 : 300,
                    Child = new StackPanel { Spacing = 10, HorizontalAlignment = HorizontalAlignment.Center,
                        VerticalAlignment = VerticalAlignment.Center, Children =
                        {
                            Icons.Stroke(Icons.Monitor, 44, Muted),
                            Text("Screen viewer preview", 16, true),
                            Text(source + " · " + quality, 13, false, Muted)
                        } }
                });
            }
            var people = new UniformGrid { Columns = group ? (sharePreview && lastWidth >= 640 ? 4 : 2) : 1, MaxWidth = sharePreview ? 850 : group ? 780 : 440 };
            if (group)
            {
                foreach (string person in new[] { "You", "Mira", "Ren", "Aya" }) people.Children.Add(Person(person, true, sharePreview));
            }
            else people.Children.Add(Person(name, false, sharePreview));
            stage.Children.Add(people);
        }
        UpdateControls();
    }

    private Border Person(string person, bool tile, bool compact)
    {
        var avatar = new Border
        {
            Width = compact ? 36 : tile ? 64 : 120, Height = compact ? 36 : tile ? 64 : 120, CornerRadius = new CornerRadius(60),
            HorizontalAlignment = HorizontalAlignment.Center, Background = Brush("#303030"),
            Child = new TextBlock { Text = person.Length == 0 ? "?" : person[..1], FontSize = compact ? 16 : tile ? 26 : 44,
                FontWeight = FontWeight.Medium, Foreground = White, VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center }
        };
        return new Border
        {
            Background = tile ? PanelBrush : Brushes.Transparent, CornerRadius = new CornerRadius(12),
            Margin = new Thickness(4), MinHeight = compact ? 88 : tile ? 176 : 260, Padding = new Thickness(10),
            Child = new StackPanel { Spacing = 10, VerticalAlignment = VerticalAlignment.Center, Children =
            {
                avatar,
                new TextBlock { Text = person, Foreground = White, FontSize = tile ? 14 : 24,
                    FontWeight = FontWeight.Medium, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap }
            } }
        };
    }

    private void UpdateControls()
    {
        SetToggle(microphone, muted, muted ? Icons.MicOff : Icons.Mic, muted ? "Unmute" : "Mute");
        SetToggle(audio, deafened, Icons.Headphones, deafened ? "Undeafen" : "Deafen");
        SetToggle(share, sharePreview, Icons.Monitor, sharePreview ? "Close share preview" : "Share screen");
        status.Text = sharePreview ? "Screen viewer preview" : muted ? "Microphone muted · Preview" : deafened ? "Audio muted · Preview" : "";
        status.IsVisible = status.Text.Length > 0;
    }

    private static void SetToggle(Button button, bool on, string icon, string label)
    {
        button.Content = Icons.Stroke(icon, 21, on ? Brush("#171717") : White);
        if (on) button.Classes.Add("call-selected"); else button.Classes.Remove("call-selected");
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
    }

    private static Button ActionButton(string icon, string label, Action action)
    {
        var button = new Button { Content = Icons.Stroke(icon, 21, White), Width = 48, Height = 48,
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        button.Classes.Add("call-control");
        button.Click += (_, _) => action();
        AutomationProperties.SetName(button, label);
        ToolTip.SetTip(button, label);
        return button;
    }

    private static Button Choice(string label, Action action)
    {
        var button = new Button { Content = label, MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Stretch };
        button.Classes.Add("secondary");
        button.Click += (_, _) => action();
        return button;
    }

    private static TextBlock Text(string value, double size, bool strong, IBrush? color = null) => new()
    {
        Text = value, FontSize = size, FontWeight = strong ? FontWeight.SemiBold : FontWeight.Normal,
        Foreground = color ?? White, TextWrapping = TextWrapping.Wrap
    };

    private static IBrush Brush(string hex) => new SolidColorBrush(Color.Parse(hex));
}
