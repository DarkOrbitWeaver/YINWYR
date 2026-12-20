using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Presenters;
using Avalonia.Markup.Xaml;
using Avalonia.Media;
using Avalonia.Styling;
using Yinwyr.Controls;
using Yinwyr.Views;

namespace Yinwyr;

public sealed partial class App : Application
{
    public static Action<MainWindow, LoginView>? ConfigureDesktop { get; set; }
    public static Func<LoginView, Avalonia.Controls.Control>? ConfigureMobile { get; set; }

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
        if (OperatingSystem.IsAndroid())
            Styles.Add(new Style(x => x.OfType<Button>().Class(":pressed").Template().OfType<ContentPresenter>())
            {
                Setters = { new Setter(Visual.OpacityProperty, 0.82) }
            });
    }

    public override void OnFrameworkInitializationCompleted()
    {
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
                var login = new LoginView();
                return ConfigureMobile?.Invoke(login) ?? login;
            };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime single)
        {
            single.MainView = new LoginView();
        }

        UiTheme.Apply(UiTheme.Obsidian);
        base.OnFrameworkInitializationCompleted();
    }
}
