using Avalonia;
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
#if DEBUG || YINWYR_PERFORMANCE_TRACE
    internal static Action<string>? RecordStartup { get; set; }
#endif

    // Our emoji font draws the emoji on both platforms, and the system emoji font sits
    // behind it, so a codepoint or joined sequence OpenMoji lacks still draws instead of
    // an empty box. Only the pictographic block is redirected: the dingbats and symbols
    // above it also appear inside ordinary words, and redirecting those breaks text.
    public static AppBuilder UseEmojiFallbacks(AppBuilder builder)
    {
        var emojiRange = new UnicodeRange([new UnicodeRangeSegment(0x1F000, 0x1FAFF)]);
        return builder.With(new FontManagerOptions
        {
            FontFallbacks =
            [
                new FontFallback { FontFamily = MediaPicker.EmojiFont, UnicodeRange = emojiRange },
                new FontFallback { FontFamily = new FontFamily(SystemEmojiFont), UnicodeRange = emojiRange }
            ]
        });
    }

    private static string SystemEmojiFont =>
        OperatingSystem.IsWindows() ? "Segoe UI Emoji" : "Noto Color Emoji";

    public override void Initialize()
    {
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        RecordStartup?.Invoke("framework-initialize-start");
#endif
        AvaloniaXamlLoader.Load(this);
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        RecordStartup?.Invoke("framework-initialize-end");
#endif
    }

    public override void OnFrameworkInitializationCompleted()
    {
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        RecordStartup?.Invoke("framework-ready-start");
#endif
        // Release builds have no Debug harness sink. Record the exception type
        // only: messages can carry user data and must not reach traces.
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            if (e.ExceptionObject is Exception error)
                System.Diagnostics.Trace.TraceWarning($"Unhandled exception ({error.GetType().Name}).");
        };
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            System.Diagnostics.Trace.TraceWarning($"Unobserved task exception ({e.Exception.GetType().Name}).");
            e.SetObserved();
        };
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var login = new LoginView();
            var window = new MainWindow();
            window.SetView(login);
            ConfigureDesktop?.Invoke(window, login);
            desktop.MainWindow = window;
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            activity.MainViewFactory = () =>
            {
#if DEBUG || YINWYR_PERFORMANCE_TRACE
                RecordStartup?.Invoke("entry-start");
#endif
                var login = new LoginView();
                var view = ConfigureMobile?.Invoke(login) ?? login;
#if DEBUG || YINWYR_PERFORMANCE_TRACE
                RecordStartup?.Invoke("entry-created");
#endif
                return view;
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = new LoginView();
        }

        UiTheme.Apply(UiTheme.Obsidian);
        base.OnFrameworkInitializationCompleted();
#if DEBUG || YINWYR_PERFORMANCE_TRACE
        RecordStartup?.Invoke("framework-ready-end");
#endif
    }
}
