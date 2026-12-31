using System.Runtime.CompilerServices;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.LogicalTree;
using Avalonia.VisualTree;

namespace Yinwyr.Views;

// Scales the app's rendered text from a stable base size. Controls are captured before
// they are changed so switching 100/115/130 does not compound the previous scale.
internal static class UiTextScale
{
    private sealed class BaseSize
    {
        public double FontSize;
        public double LineHeight;
    }

    private static readonly ConditionalWeakTable<Control, BaseSize> Bases = new();
    internal static double Current { get; private set; } = 1.0;

    internal static void Apply(Control root, double scale)
    {
        Current = Math.Clamp(scale, 1.0, 1.3);
        var targets = new List<Control>();
        var seen = new HashSet<Control>();
        void Visit(Control control)
        {
            if (!seen.Add(control)) return;
            if (AffectsText(control)) targets.Add(control);
        }
        Visit(root);
        foreach (var control in root.GetVisualDescendants().OfType<Control>()) Visit(control);
        foreach (var control in root.GetLogicalDescendants().OfType<Control>()) Visit(control);
        foreach (var control in targets)
        {
            if (!Bases.TryGetValue(control, out _))
            {
                double lineHeight = control is TextBlock tb ? tb.LineHeight : double.NaN;
                Bases.Add(control, new BaseSize
                {
                    FontSize = control.GetValue(TextElement.FontSizeProperty),
                    LineHeight = lineHeight
                });
            }
        }
        foreach (var control in targets)
        {
            if (!Bases.TryGetValue(control, out var basis)) continue;
            control.SetValue(TextElement.FontSizeProperty, basis.FontSize * Current);
            if (control is TextBlock tb && !double.IsNaN(basis.LineHeight) && basis.LineHeight > 0)
                tb.LineHeight = basis.LineHeight * Current;
        }
    }

    private static bool AffectsText(Control control) =>
        control is TextBlock or TextBox or Button or MenuItem or ComboBox or ComboBoxItem or
            Expander or TabItem or ListBoxItem;
}
