using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;

namespace Yinwyr.Views;

// Masked input with an inline reveal icon. Keeps the control height and
// automation name independent from the icon state.
internal sealed class PasswordInput : Grid
{
    private readonly TextBox box;
    private readonly Button reveal;
    private readonly string revealNoun;
    private bool passwordRevealed;

    public PasswordInput(string placeholder, int maxLength, string fieldName, string revealNoun,
        double fontSize = 15, double minHeight = 46, bool centered = false)
    {
        this.revealNoun = revealNoun;
        box = new TextBox
        {
            PlaceholderText = placeholder,
            PasswordChar = '●',
            MaxLength = maxLength,
            IsUndoEnabled = false,
            FontSize = fontSize,
            MinHeight = minHeight,
            Padding = new Thickness(centered ? 46 : 14, 12, 46, 12),
            HorizontalAlignment = HorizontalAlignment.Stretch
        };
        if (centered)
        {
            box.TextAlignment = TextAlignment.Center;
            box.VerticalContentAlignment = VerticalAlignment.Center;
        }
        box.Classes.Add("login");
        TextInputOptions.SetIsSensitive(box, true);
        TextInputOptions.SetShowSuggestions(box, false);
        TextInputOptions.SetAutoCapitalization(box, false);
        AutomationProperties.SetName(box, fieldName);

        box.LostFocus += (_, _) => { if (passwordRevealed) SetRevealed(false); };
        reveal = new Button
        {
            Focusable = false,
            Content = Icon(false),
            Classes = { "icon-btn" },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        UpdateRevealVisual();
        reveal.Click += (_, _) =>
        {
            SetRevealed(!passwordRevealed);
            box.Focus();
        };

        Children.Add(box);
        Children.Add(reveal);
    }

    public string Placeholder
    {
        get => box.PlaceholderText ?? "";
        set => box.PlaceholderText = value;
    }

    public string Text
    {
        get => box.Text ?? "";
        set => box.Text = value;
    }

    public void FocusInput() => box.Focus();

    public void OnKeyDown(Key key, Action action) => box.KeyDown += (_, e) =>
    {
        if (e.Key != key) return;
        action();
        e.Handled = true;
    };

    public void SetEnabled(bool enabled)
    {
        box.IsEnabled = enabled;
        reveal.IsEnabled = enabled;
    }

    public void Clear()
    {
        box.Text = "";
        SetRevealed(false);
    }

    private static Control Icon(bool revealed) =>
        Icons.Stroke(revealed ? Icons.EyeOff : Icons.Eye, 18, Palette.Secondary);

    private void SetRevealed(bool revealed)
    {
        passwordRevealed = revealed;
        box.RevealPassword = revealed;
        UpdateRevealVisual();
    }

    private void UpdateRevealVisual()
    {
        reveal.Content = Icon(passwordRevealed);
        string label = (passwordRevealed ? "Hide " : "Show ") + revealNoun;
        AutomationProperties.SetName(reveal, label);
        ToolTip.SetTip(reveal, label);
    }
}