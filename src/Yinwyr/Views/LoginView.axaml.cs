using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;

namespace Yinwyr.Views;

public sealed partial class LoginView : UserControl
{
    private bool? compact;
    private CancellationTokenSource? checking;
    private bool skipped;

    public LoginView()
    {
        InitializeComponent();
        SizeChanged += (_, e) => ArrangeLayout(e.NewSize);
        PointerPressed += (_, _) => Skip();
        DetachedFromVisualTree += (_, _) => CancelCheck();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                Skip();
                CancelCheck();
            }
        };
    }

    private void Skip()
    {
        skipped = true;
        Mark.SkipReveal();
    }

    public void PlayReveal(bool reduceMotion = false) => Mark.PlayReveal(skipped || reduceMotion);

    public void CancelCheck()
    {
        checking?.Cancel();
    }

    public void ConfigureProtectionCheck(Func<CancellationToken, Task<string>> check)
    {
        CheckProtection.IsVisible = true;
        CheckProtection.Click += async (_, _) =>
        {
            if (checking is not null) return;
            using var request = new CancellationTokenSource();
            checking = request;
            CheckProtection.IsEnabled = false;
            AccessStatus.Text = "Checking device protection…";
            try
            {
                var status = await check(request.Token);
                request.Token.ThrowIfCancellationRequested();
                AccessStatus.Text = status;
            }
            catch (OperationCanceledException)
            {
                AccessStatus.Text = "Check cancelled. Account access remains disabled.";
            }
            catch (Exception)
            {
                AccessStatus.Text = "Couldn’t verify device protection. Account access remains disabled.";
            }
            finally
            {
                checking = null;
                CheckProtection.IsEnabled = true;
                CheckProtection.Content = "Check again";
            }
        };
    }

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

