using System.Text;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core.Messaging;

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
    void ShowMessage(string chatId, string? sender, int count, string? preview, bool playSound, Action open, Action<string>? reply = null);
    // callToken binds notification actions to the exact pending call.
    void ShowCall(string chatId, string? caller, bool playSound, Action open, Action? answer = null, Action? decline = null, string? callToken = null);
    void ClearCall();
    void ClearAll();
    // Local lock/background state for surfaces that outlive individual alerts,
    // such as Android call and media notifications.
    void SetContentHidden(bool hidden);
    void SetScreenProtected(bool protectedScreen) { }
    void SetReducedMotion(bool reduced) { }
    void PlaySoundCue(SoundCue cue) { }
    void StartRinging(SoundCue cue) { }
    void StopRinging() { }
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

public static class NotificationText
{
    public static string Clean(string? text, int maxLength = 180)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0) return "";
        var result = new StringBuilder(Math.Min(text.Length, maxLength));
        bool previousWasSpace = false;
        foreach (char raw in text.Trim())
        {
            char value = char.IsControl(raw) ? ' ' : raw;
            bool space = char.IsWhiteSpace(value);
            if (space && previousWasSpace) continue;
            if (result.Length >= maxLength)
            {
                result.Append('…');
                break;
            }
            result.Append(space ? ' ' : value);
            previousWasSpace = space;
        }
        return result.ToString().Trim();
    }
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
    internal string? Preview { get; }
    internal TextBox? ReplyBox { get; }
    internal bool HasCallActions { get; }
    internal event Action? Clicked;
    internal event Action<string>? ReplySubmitted;
    internal event Action? ReplyFocusRequested;
    internal event Action? AnswerRequested;
    internal event Action? DeclineRequested;

    public NotificationToastView(string? sender, int count, bool incomingCall = false, string? preview = null, bool showReply = false)
    {
        bool generic = string.IsNullOrWhiteSpace(sender);
        Sender = generic ? "YINWYR" : sender!;
        HasCallActions = incomingCall && !generic;
        string cleaned = NotificationText.Clean(preview);
        Preview = cleaned.Length == 0 ? null : cleaned;
        if (incomingCall) Summary = "Incoming call";
        else if (generic || count <= 0) Summary = "New message";
        else if (Preview is not null) Summary = Preview;
        else Summary = count == 1 ? "New message" : $"{count} new messages";

        var icon = Icons.Stroke(incomingCall ? Icons.Phone : Icons.Bell, 18, Palette.Primary);
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;
        var badge = new Border
        {
            Width = 38, Height = 38, CornerRadius = new CornerRadius(10), Background = Palette.Raised,
            BorderBrush = Palette.Stroke, BorderThickness = new Thickness(1),
            VerticalAlignment = VerticalAlignment.Center, Child = icon
        };
        var text = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var topLine = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8 };
        topLine.Children.Add(new TextBlock
        {
            Text = Sender, FontSize = 13.5, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = 1, VerticalAlignment = VerticalAlignment.Center
        });
        if (!incomingCall && count > 1 && !generic)
        {
            var countBadge = new Border
            {
                Background = Palette.Selected, CornerRadius = new CornerRadius(999), MinWidth = 20, Height = 20,
                Padding = new Thickness(6, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock
                {
                    Text = count.ToString(), FontSize = 11, FontWeight = FontWeight.Bold, Foreground = Palette.Primary,
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
                }
            };
            Grid.SetColumn(countBadge, 1);
            topLine.Children.Add(countBadge);
        }
        text.Children.Add(topLine);
        text.Children.Add(new TextBlock
        {
            Text = Summary, FontSize = 12.5, Foreground = Palette.Secondary,
            TextWrapping = Preview is not null ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = TextTrimming.CharacterEllipsis, MaxLines = Preview is not null ? 2 : 1
        });

        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10 };
        header.Children.Add(badge);
        Grid.SetColumn(text, 1);
        header.Children.Add(text);
        var openButton = new Button
        {
            Content = header, Background = Brushes.Transparent, BorderThickness = new Thickness(0),
            Padding = new Thickness(12, 10), HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Center
        };
        openButton.Classes.Add("link");
        openButton.Click += (_, _) => Clicked?.Invoke();
        AutomationProperties.SetName(openButton, generic ? Summary : $"{Sender}: {Summary}");

        Control content = openButton;
        bool hasReply = showReply && !incomingCall && !generic;
        if (hasReply)
        {
            var replyBox = new TextBox
            {
                PlaceholderText = "Reply", MaxLength = AuthenticatedAppEvent.MaxBodyUtf8Bytes,
                IsUndoEnabled = false, MinHeight = 32, Height = 32, FontSize = 12.5,
                Padding = new Thickness(10, 5), Margin = new Thickness(10, 0, 10, 10),
                VerticalAlignment = VerticalAlignment.Center
            };
            replyBox.Classes.Add("login");
            TextInputOptions.SetShowSuggestions(replyBox, false);
            TextInputOptions.SetAutoCapitalization(replyBox, false);
            replyBox.GotFocus += (_, _) => ReplyFocusRequested?.Invoke();
            replyBox.PointerPressed += (_, _) => ReplyFocusRequested?.Invoke();
            var send = new Button
            {
                Width = 32, Height = 32, MinWidth = 32, MinHeight = 32, Padding = new Thickness(0),
                CornerRadius = new CornerRadius(16), IsEnabled = false,
                Content = Icons.Stroke(Icons.Send, 15, Palette.Canvas),
                HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 10, 10)
            };
            send.Classes.Add("primary");
            AutomationProperties.SetName(send, "Send reply");
            replyBox.TextChanged += (_, _) => send.IsEnabled = !string.IsNullOrWhiteSpace(replyBox.Text);
            void SubmitReply()
            {
                string value = replyBox.Text?.Trim() ?? "";
                if (value.Length == 0) return;
                ReplySubmitted?.Invoke(value);
                replyBox.Text = "";
            }
            send.Click += (_, _) => SubmitReply();
            replyBox.KeyDown += (_, e) =>
            {
                if (e.Key != Key.Enter) return;
                SubmitReply();
                e.Handled = true;
            };
            var replyRow = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Margin = new Thickness(0, 0, 0, 0),
                Children = { replyBox, send }
            };
            Grid.SetColumn(send, 1);
            var stack = new StackPanel { Children = { openButton, replyRow } };
            content = stack;
            ReplyBox = replyBox;
        }
        if (HasCallActions)
        {
            var decline = new Button
            {
                Content = "Decline", Height = 36, MinHeight = 36, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            decline.Classes.Add("secondary");
            AutomationProperties.SetName(decline, "Decline call");
            decline.Click += (_, _) => DeclineRequested?.Invoke();
            var answer = new Button
            {
                Content = "Answer", Height = 36, MinHeight = 36, Padding = new Thickness(0),
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center
            };
            answer.Classes.Add("primary");
            AutomationProperties.SetName(answer, "Answer call");
            answer.Click += (_, _) => AnswerRequested?.Invoke();
            var actions = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 8,
                Margin = new Thickness(10, 0, 10, 10),
                Children = { decline, answer }
            };
            Grid.SetColumn(answer, 1);
            content = new StackPanel { Children = { openButton, actions } };
        }

        Content = new Border
        {
            Background = Palette.Panel, BorderBrush = Palette.StrongBorder, BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12), ClipToBounds = true, Child = content
        };
        AutomationProperties.SetName(this, generic ? Summary : $"{Sender}: {Summary}");
    }
}

public sealed class NotificationToastWindow : Window
{
    private readonly DispatcherTimer dismiss = new();
    private readonly NotificationToastView view;
    private readonly bool reduceMotion;
    private bool placed;
    private bool closing;
    private PixelPoint lastPosition;
    public event Action? OpenRequested;
    public event Action<string>? ReplyRequested;
    public event Action? AnswerRequested;
    public event Action? DeclineRequested;
    public bool IsCall { get; }

    public NotificationToastWindow(string? sender, int count, bool incomingCall = false, string? preview = null, bool showReply = false, bool reduceMotion = false)
    {
        this.reduceMotion = reduceMotion;
        IsCall = incomingCall;
        WindowDecorations = WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        CanResize = false;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Width = 380;
        bool hasReply = showReply && !incomingCall && !string.IsNullOrWhiteSpace(sender);
        bool hasPreview = !string.IsNullOrWhiteSpace(NotificationText.Clean(preview));
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Title = "YINWYR notification";
        view = new NotificationToastView(sender, count, incomingCall, preview, hasReply);
        Height = view.HasCallActions ? 116 : hasReply ? (hasPreview ? 124 : 98) : 84;
        view.Clicked += () =>
        {
            OpenRequested?.Invoke();
            CloseNow();
        };
        view.ReplySubmitted += text =>
        {
            ReplyRequested?.Invoke(text);
            CloseNow();
        };
        view.AnswerRequested += () => AnswerRequested?.Invoke();
        view.DeclineRequested += () => DeclineRequested?.Invoke();
        view.ReplyFocusRequested += () =>
        {
            dismiss.Stop();
            if (!IsActive) Activate();
            Dispatcher.UIThread.Post(() =>
            {
                if (view.ReplyBox is { IsFocused: false } box) box.Focus();
            });
        };
        Content = view;
        dismiss.Interval = TimeSpan.FromSeconds(6);
        dismiss.Tick += (_, _) => DismissAnimated();
        Opened += (_, _) => { lastPosition = Position; if (!IsCall) dismiss.Start(); };
        Closed += (_, _) => { dismiss.Stop(); closing = true; };
        PointerEntered += (_, _) => dismiss.Stop();
        PointerExited += (_, _) =>
        {
            if (!closing && !IsCall && view.ReplyBox is not { IsFocused: true })
                dismiss.Start();
        };
    }

    public void Place(PixelRect area, double scaling, int stackIndex, bool animate = true, int offsetFromBottom = -1)
    {
        int pixelWidth = (int)Math.Ceiling(Width * scaling);
        int pixelHeight = (int)Math.Ceiling(Height * scaling);
        int margin = (int)Math.Ceiling(16 * scaling);
        int gap = (int)Math.Ceiling(8 * scaling);
        int y = offsetFromBottom >= 0
            ? area.Bottom - margin - offsetFromBottom - pixelHeight
            : area.Bottom - pixelHeight - margin - stackIndex * (pixelHeight + gap);
        var target = new PixelPoint(area.Right - pixelWidth - margin, y);
        if (!placed)
        {
            Position = target;
            lastPosition = target;
            placed = true;
            if (!animate || Height <= 0) return;
            var enter = new TranslateTransform { Y = 10 };
            view.RenderTransform = enter;
            view.Opacity = 0;
            view.Transitions = MotionTransitions();
            Dispatcher.UIThread.Post(async () =>
            {
                await Task.Delay(16);
                enter.Y = 0;
                view.Opacity = 1;
            }, DispatcherPriority.Render);
            return;
        }
        if (Position == target) return;
        double shift = (lastPosition.Y - target.Y) / Math.Max(0.1, scaling);
        Position = target;
        lastPosition = target;
        if (!animate || Math.Abs(shift) < 0.5 || closing) return;
        var slide = new TranslateTransform { Y = shift };
        view.RenderTransform = slide;
        view.Opacity = 1;
        view.Transitions = new Transitions
        {
            new DoubleTransition
            {
                Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(180),
                Easing = new CubicEaseOut()
            }
        };
        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(16);
            slide.Y = 0;
        }, DispatcherPriority.Render);
    }

    public async void DismissAnimated()
    {
        if (closing) return;
        closing = true;
        dismiss.Stop();
        if (reduceMotion)
        {
            if (IsVisible) Close();
            return;
        }
        var exit = new TranslateTransform();
        view.RenderTransform = exit;
        view.Transitions = MotionTransitions();
        await Task.Delay(16);
        view.Opacity = 0;
        exit.Y = 8;
        await Task.Delay(180);
        if (IsVisible) Close();
    }

    private void CloseNow()
    {
        if (closing) return;
        closing = true;
        dismiss.Stop();
        Close();
    }

    private static Transitions MotionTransitions() =>
    [
        new DoubleTransition
        {
            Property = Visual.OpacityProperty, Duration = TimeSpan.FromMilliseconds(180),
            Easing = new CubicEaseOut()
        },
        new DoubleTransition
        {
            Property = TranslateTransform.YProperty, Duration = TimeSpan.FromMilliseconds(180),
            Easing = new CubicEaseOut()
        }
    ];
}
