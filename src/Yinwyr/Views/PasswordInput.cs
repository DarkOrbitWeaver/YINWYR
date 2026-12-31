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
    private string placeholderText;

    public PasswordInput(string placeholder, int maxLength, string fieldName, string revealNoun,
        double fontSize = 15, double minHeight = 46, bool centered = false, bool showLabel = false)
    {
        this.revealNoun = revealNoun;
        placeholderText = showLabel ? "" : placeholder;
        box = new TextBox
        {
            PlaceholderText = placeholderText,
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

        box.LostFocus += (_, _) => box.RevealPassword = false;
        // The caret sits where the placeholder starts while the box is focused
        // and empty, striking through it. Hide the placeholder while focused.
        box.GotFocus += (_, _) => box.PlaceholderText = null;
        box.LostFocus += (_, _) => box.PlaceholderText = placeholderText;
        reveal = new Button
        {
            Focusable = false,
            Classes = { "icon-btn" },
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 4, 0)
        };
        UpdateRevealVisual();
        box.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBox.RevealPasswordProperty) UpdateRevealVisual();
        };
        box.TextChanged += (_, _) => TextChanged?.Invoke();
        reveal.Click += (_, _) =>
        {
            if (box.IsFocused || box.Focus()) box.RevealPassword = !box.RevealPassword;
        };

        if (showLabel)
        {
            RowDefinitions = new RowDefinitions("Auto,Auto");
            Children.Add(new TextBlock { Text = fieldName, Foreground = Palette.Secondary, Margin = new Thickness(0, 0, 0, 6) });
            SetRow(box, 1);
            SetRow(reveal, 1);
        }
        Children.Add(box);
        Children.Add(reveal);
    }

    public string Placeholder
    {
        get => placeholderText;
        set
        {
            placeholderText = value;
            if (!box.IsFocused) box.PlaceholderText = value;
        }
    }

    public event Action? TextChanged;

    public string Text
    {
        get => box.Text ?? "";
        set => box.Text = value;
    }

    public void FocusInput() => box.Focus();

    public void SetFieldName(string name) => AutomationProperties.SetName(box, name);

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
        box.RevealPassword = false;
    }

    private void UpdateRevealVisual()
    {
        bool revealed = box.RevealPassword;
        reveal.Content = Icons.Stroke(revealed ? Icons.EyeOff : Icons.Eye, 18, Palette.Secondary);
        string label = (revealed ? "Hide " : "Show ") + revealNoun;
        AutomationProperties.SetName(reveal, label);
        ToolTip.SetTip(reveal, label);
    }
}
