using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Views;

namespace Yinwyr;

public sealed partial class App : Application
{
    public static Action<MainWindow, LoginView>? ConfigureDesktop { get; set; }
    public static Func<LoginView, Avalonia.Controls.Control>? ConfigureMobile { get; set; }
#if DEBUG
    internal static Action<string>? RecordStartup { get; set; }
#endif

    public static AppBuilder UseAndroidEmojiFont(AppBuilder builder) => builder.With(new FontManagerOptions
    {
        FontFallbacks =
        [
            new FontFallback
            {
                FontFamily = MediaPicker.EmojiFont,
                UnicodeRange = new UnicodeRange([new UnicodeRangeSegment(0x2600, 0x27BF), new UnicodeRangeSegment(0x1F000, 0x1FAFF)])
            }
        ]
    });

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var login = new LoginView();
            var window = new MainWindow();
            window.SetView(login);
            ConfigureDesktop?.Invoke(window, login);
            ScrollMomentum.Attach(window);
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            activity.MainViewFactory = () =>
            {
#if DEBUG
                RecordStartup?.Invoke("entry-start");
#endif
                var login = new LoginView();
                var view = ConfigureMobile?.Invoke(login) ?? login;
#if DEBUG
                RecordStartup?.Invoke("entry-created");
#endif
                view.AttachedToVisualTree += (_, _) =>
                {
                    if (TopLevel.GetTopLevel(view) is { } top) ScrollMomentum.Attach(top);
                };
                return view;
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            var view = new LoginView();
            view.AttachedToVisualTree += (_, _) =>
            {
                if (TopLevel.GetTopLevel(view) is { } top) ScrollMomentum.Attach(top);
            };
            single.MainView = view;
        }

        UiTheme.Apply(UiTheme.Obsidian);
        base.OnFrameworkInitializationCompleted();
    }
}
