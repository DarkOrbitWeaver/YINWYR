using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Styling;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace Yinwyr.Controls;

public sealed class WolfMark : UserControl
{
    private const string CrescentPathData =
        "M28 167C29 93 85 39 160 35C239 31 306 86 316 152C326 209 283 266 222 269C272 254 305 210 305 161C305 95 247 42 180 40C101 33 42 91 28 167Z";

    private const string WolfPathData =
        "M167 81L176 108L195 127L170 127L141 91L150 109L157 114L105 128L141 131L113 140L145 137C108 141 73 151 49 173C69 158 85 156 101 164L119 160C83 172 42 196 41 239C50 216 76 199 96 191C75 210 60 238 70 262C69 249 72 240 77 232C75 262 96 283 113 292C96 274 87 251 98 234C110 219 134 208 152 199C137 218 129 239 135 263C139 276 146 285 156 291C140 283 132 267 129 250C130 278 145 298 175 305C207 309 241 298 269 277C232 300 197 292 177 278C159 265 152 246 157 227C164 200 185 183 220 172L251 175L265 165L273 152L240 139L231 126L201 112Z M207 130L224 132L232 140L224 139Z M183 144C172 146 160 151 155 158L135 156L169 144Z M156 173C137 181 118 190 103 204C113 188 135 174 156 173Z M193 175L170 183L161 179L181 167L174 177Z";

    private static readonly Geometry CrescentGeometry = Geometry.Parse(CrescentPathData);
    private static readonly Geometry WolfGeometry = BuildWolfGeometry();

    public static readonly StyledProperty<IBrush> MarkBrushProperty =
        AvaloniaProperty.Register<WolfMark, IBrush>(nameof(MarkBrush), new SolidColorBrush(Color.Parse("#F5F5F5")));

    public static readonly StyledProperty<bool> ShowBadgeProperty =
        AvaloniaProperty.Register<WolfMark, bool>(nameof(ShowBadge), false);

    private readonly PathShape crescentPath;
    private readonly PathShape wolfPath;
    private readonly Border badge;
    private CancellationTokenSource? revealCts;

    public IBrush MarkBrush
    {
        get => GetValue(MarkBrushProperty);
        set => SetValue(MarkBrushProperty, value);
    }

    public bool ShowBadge
    {
        get => GetValue(ShowBadgeProperty);
        set => SetValue(ShowBadgeProperty, value);
    }

    public WolfMark()
    {
        AutomationProperties.SetAccessibilityView(this, AccessibilityView.Raw);
        IsHitTestVisible = false;

        crescentPath = new PathShape
        {
            Data = CrescentGeometry,
            Fill = MarkBrush,
            UseLayoutRounding = false
        };

        wolfPath = new PathShape
        {
            Data = WolfGeometry,
            Fill = MarkBrush,
            UseLayoutRounding = false
        };

        var canvas = new Canvas
        {
            Width = 340,
            Height = 340,
            Children = { crescentPath, wolfPath }
        };

        var viewbox = new Viewbox
        {
            Stretch = Stretch.Uniform,
            Child = canvas
        };

        badge = new Border
        {
            Background = Brushes.Transparent,
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            Padding = new Thickness(0),
            Child = viewbox
        };

        Content = badge;
        UpdateBadge();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == MarkBrushProperty)
        {
            crescentPath.Fill = MarkBrush;
            wolfPath.Fill = MarkBrush;
        }
        else if (change.Property == ShowBadgeProperty)
        {
            UpdateBadge();
        }
    }

    public void SkipReveal()
    {
        revealCts?.Cancel();
        revealCts?.Dispose();
        revealCts = null;
        crescentPath.Opacity = 1;
        wolfPath.Opacity = 1;
    }

    public async void PlayReveal(bool reduceMotion)
    {
        SkipReveal();
        if (reduceMotion)
        {
            return;
        }

        var cts = new CancellationTokenSource();
        revealCts = cts;
        crescentPath.Opacity = 0;
        wolfPath.Opacity = 0;

        try
        {
            var crescentAnim = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(280),
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } }
                }
            };
            var wolfAnim = new Animation
            {
                Duration = TimeSpan.FromMilliseconds(280),
                Easing = new CubicEaseOut(),
                FillMode = FillMode.Forward,
                Children =
                {
                    new KeyFrame { Cue = new Cue(0), Setters = { new Setter(OpacityProperty, 0d) } },
                    new KeyFrame { Cue = new Cue(1), Setters = { new Setter(OpacityProperty, 1d) } }
                }
            };

            var t1 = crescentAnim.RunAsync(crescentPath, cts.Token);
            await Task.Delay(160, cts.Token);
            var t2 = wolfAnim.RunAsync(wolfPath, cts.Token);
            await Task.WhenAll(t1, t2);
        }
        catch (OperationCanceledException)
        {
            crescentPath.Opacity = 1;
            wolfPath.Opacity = 1;
        }
    }

    private void UpdateBadge()
    {
        if (ShowBadge)
        {
            badge.Background = new SolidColorBrush(Color.Parse("#0D0D0D"));
            badge.BorderBrush = new SolidColorBrush(Color.Parse("#2B2B2B"));
            badge.BorderThickness = new Thickness(1);
            badge.CornerRadius = new CornerRadius(5);
            badge.Padding = new Thickness(2);
        }
        else
        {
            badge.Background = Brushes.Transparent;
            badge.BorderBrush = Brushes.Transparent;
            badge.BorderThickness = new Thickness(0);
            badge.CornerRadius = new CornerRadius(0);
            badge.Padding = new Thickness(0);
        }
    }

    private static Geometry BuildWolfGeometry()
    {
        var geometry = PathGeometry.Parse(WolfPathData);
        geometry.FillRule = FillRule.EvenOdd;
        return geometry;
    }
}

