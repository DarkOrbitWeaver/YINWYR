using System.Text;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;

namespace Yinwyr.Views;

public static class CallNotificationActions
{
    public const string Accept = "yinwyr.call.accept";
    public const string Decline = "yinwyr.call.decline";
    public const string ToggleMute = "yinwyr.call.toggle_mute";
    public const string End = "yinwyr.call.end";
    public const string Show = "yinwyr.call.show";
}

public interface INotificationPresenter
{
    void ShowMessage(string chatId, string? sender, int count, bool playSound, Action open);
    void ShowCall(string chatId, string? caller, bool playSound, Action open);
    void ClearCall();
    void ClearAll();
}

// Platform-owned background sync and permission hook. Windows leaves this null;
// Android keeps a local foreground service alive without any third-party push.
public interface IBackgroundDelivery
{
    bool RequiresNotificationPermission { get; }
    bool HasNotificationPermission { get; }
    Task<bool> RequestNotificationPermissionAsync(CancellationToken ct);
    void OpenNotificationSettings();
    void UpdateBackgroundDelivery(bool sessionActive, bool notificationsEnabled, bool keepSyncingWhenLocked);
}

public static class NotificationChime
{
    public const double PeakFraction = 0.038;

    // A short two-note chime as 44.1 kHz mono PCM. The low peak stays quiet even at high headphone volume.
    public static byte[] CreateWav()
    {
        const int rate = 44100;
        double[] notes = [587.33, 783.99];
        int noteSamples = rate * 85 / 1000;
        int gapSamples = rate * 18 / 1000;
        int total = noteSamples * notes.Length + gapSamples;
        var samples = new short[total];
        int cursor = 0;
        for (int n = 0; n < notes.Length; n++)
        {
            double frequency = notes[n];
            int fade = rate * 9 / 1000;
            for (int i = 0; i < noteSamples; i++)
            {
                double t = i / (double)rate;
                double envelope = i < fade ? i / (double)fade :
                    i > noteSamples - fade ? (noteSamples - i) / (double)fade : 1.0;
                double decay = Math.Exp(-t * 7.5);
                double tone = Math.Sin(2 * Math.PI * frequency * t) +
                    0.16 * Math.Sin(4 * Math.PI * frequency * t);
                double value = PeakFraction * envelope * decay * tone;
                samples[cursor++] = (short)Math.Clamp(Math.Round(value * short.MaxValue), short.MinValue, short.MaxValue);
            }
            if (n < notes.Length - 1) cursor += gapSamples;
        }

        using var stream = new MemoryStream(44 + samples.Length * 2);
        using var writer = new BinaryWriter(stream, Encoding.ASCII, leaveOpen: true);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + samples.Length * 2);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(16);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(rate);
        writer.Write(rate * 2);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(samples.Length * 2);
        foreach (short sample in samples) writer.Write(sample);
        writer.Flush();
        return stream.ToArray();
    }
}

public sealed class NotificationToastView : UserControl
{
    internal string Sender { get; }
    internal string Summary { get; }
    internal event Action? Clicked;

    public NotificationToastView(string? sender, int count, bool incomingCall = false)
    {
        Sender = string.IsNullOrWhiteSpace(sender) ? "YINWYR" : sender;
        if (incomingCall) Summary = "Incoming call";
        else if (string.IsNullOrWhiteSpace(sender) || count <= 0) Summary = "New message";
        else if (count == 1) Summary = "New message";
        else Summary = $"{count} new messages";
        var icon = Icons.Stroke(incomingCall ? Icons.Phone : Icons.Bell, 18, Palette.Primary);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(10), Background = Palette.Raised,
            BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Child = icon
        };
        var text = new StackPanel { Spacing = 1, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(new TextBlock
        {
            Text = Sender, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1
        });
        text.Children.Add(new TextBlock { Text = Summary, FontSize = 12.5, Foreground = Palette.Secondary });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        grid.Children.Add(badge);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);

        var button = new Button
        {
            Content = grid, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 10), HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center, Focusable = false
        };
        button.Classes.Add("link");
        button.Click += (_, _) => Clicked?.Invoke();
        AutomationProperties.SetName(button, string.IsNullOrWhiteSpace(sender) ? Summary : $"{Sender}: {Summary}");

        Content = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.StrongBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = button
        };
        AutomationProperties.SetName(this, string.IsNullOrWhiteSpace(sender) ? Summary : $"{Sender}: {Summary}");
    }
}

public sealed class NotificationToastWindow : Window
{
    private readonly DispatcherTimer dismiss = new() { Interval = TimeSpan.FromSeconds(6) };
    public event Action? OpenRequested;
    public bool IsCall { get; }

    public NotificationToastWindow(string? sender, int count, bool incomingCall = false)
    {
        IsCall = incomingCall;
        WindowDecorations = WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 360;
        Height = 86;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Title = "YINWYR notification";
        var view = new NotificationToastView(sender, count, incomingCall);
        view.Clicked += () => { OpenRequested?.Invoke(); Close(); };
        Content = view;
        dismiss.Tick += (_, _) => { dismiss.Stop(); Close(); };
        Opened += (_, _) => dismiss.Start();
        Closed += (_, _) => dismiss.Stop();
    }

    public void Place(PixelRect area, double scaling, int stackIndex)
    {
        int pixelWidth = (int)Math.Ceiling(Width * scaling);
        int pixelHeight = (int)Math.Ceiling(Height * scaling);
        int margin = (int)Math.Ceiling(16 * scaling);
        int gap = (int)Math.Ceiling(8 * scaling);
        Position = new PixelPoint(area.Right - pixelWidth - margin,
            area.Bottom - pixelHeight - margin - stackIndex * (pixelHeight + gap));
    }
}
