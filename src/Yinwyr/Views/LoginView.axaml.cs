using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Yinwyr.Views;

public sealed partial class LoginView : UserControl
{
    private bool? compact;
    private bool skipped;

    public event Action? CreateRequested;
    public event Action? UnlockRequested;
    public event Action? LinkRequested;
    public event Action? RecoveryRequested;

    public void SetAvailability(bool hasVault, bool canUnlock, bool canCreate, string message, bool canLink = false, bool canRecover = false)
    {
        AccessNotice.Text = message;
        UnlockButton.IsVisible = hasVault;
        UnlockButton.IsEnabled = hasVault && canUnlock;
        CreateButton.IsVisible = !hasVault;
        CreateButton.IsEnabled = !hasVault && canCreate;
        LinkButton.IsVisible = !hasVault && canLink;
        LinkButton.IsEnabled = LinkButton.IsVisible;
        RecoveryButton.IsVisible = !hasVault && canRecover;
        RecoveryButton.IsEnabled = RecoveryButton.IsVisible;
    }

    public LoginView()
    {
        InitializeComponent();
        CreateButton.Click += (_, _) => CreateRequested?.Invoke();
        UnlockButton.Click += (_, _) => UnlockRequested?.Invoke();
        LinkButton.Click += (_, _) => LinkRequested?.Invoke();
        RecoveryButton.Click += (_, _) => RecoveryRequested?.Invoke();
        SizeChanged += (_, e) => ArrangeLayout(e.NewSize);
        PointerPressed += (_, _) => Skip();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Skip();
            }
        };
    }

    private void Skip()
    {
        skipped = true;
        Mark.SkipReveal();
    }

    public void PlayReveal(bool reduceMotion = false) => Mark.PlayReveal(skipped || reduceMotion);

    private void ArrangeLayout(Size size)
    {
        var narrow = size.Width < 700;
        Layout.MinHeight = Math.Max(0, size.Height);
        Artwork.Height = narrow ? (size.Height < 580 ? 180 : 232) : Math.Max(500, size.Height);

        if (compact == narrow)
        {
            return;
        }

        compact = narrow;
        Layout.ColumnDefinitions = new ColumnDefinitions(narrow ? "*" : "*,*");
        Layout.RowDefinitions = new RowDefinitions(narrow ? "Auto,Auto" : "Auto");
        Grid.SetColumn(Form, narrow ? 0 : 1);
        Grid.SetRow(Form, narrow ? 1 : 0);
        Mark.IsVisible = !narrow;
        WideHero.IsVisible = !narrow;
        WideFade.IsVisible = !narrow;
        CompactHero.IsVisible = narrow;
        CompactFade.IsVisible = narrow;
        Form.Margin = narrow ? new Thickness(24, 18, 24, 36) : new Thickness(36, 44);
    }
}
