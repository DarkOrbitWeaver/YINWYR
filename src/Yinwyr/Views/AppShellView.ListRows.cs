using Avalonia.Collections;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Templates;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    // Key holds everything the row draws. A row with the same ID and key keeps its control.
    private sealed class ListRow(string id, string? name, object key, Func<Control> create) : IEquatable<ListRow>
    {
        public string Id { get; } = id;
        // Labels, utility rows and empty states have no name and are skipped by the arrow keys.
        public string? Name { get; } = name;
        public object Key { get; set; } = key;
        public Control Create() => create();

        public bool Equals(ListRow? other) => other is not null && Id == other.Id && Name == other.Name && Key.Equals(other.Key);
        public override bool Equals(object? obj) => Equals(obj as ListRow);
        // Key can change in place, so it stays out of the hash.
        public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
    }

    private ItemsControl CreateRowList(AvaloniaList<ListRow> rows) => new()
    {
        Margin = new Avalonia.Thickness(0, 6, 0, 10),
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel()),
        ItemTemplate = new FuncDataTemplate<ListRow>((row, _) => CreateListRow(row), supportsRecycling: false),
        ItemsSource = rows
    };

    private Control CreateListRow(ListRow? row)
    {
        if (row is null) return new Panel();
        var view = row.Create();
        var margin = view.Margin;
        // The virtualizing panel has no spacing of its own.
        view.Margin = new Avalonia.Thickness(margin.Left, margin.Top, margin.Right, margin.Bottom + 2);
        view.AttachedToVisualTree += (_, _) => { if (textScale != 1) UiTextScale.Apply(view, textScale); };
        return view;
    }

    // Changes only the rows that differ, so the others keep their controls and the scroll position holds.
    private static void SyncRows(AvaloniaList<ListRow> current, List<ListRow> next)
    {
        var wanted = next.ToHashSet();
        for (int end = current.Count; end > 0;)
        {
            int start = end;
            while (start > 0 && !wanted.Contains(current[start - 1])) start--;
            if (start < end) current.RemoveRange(start, end - start);
            end = start - 1;
        }

        var kept = current.ToHashSet();
        for (int i = 0; i < next.Count; i++)
        {
            if (i < current.Count && current[i].Equals(next[i])) continue;
            if (kept.Contains(next[i]))
            {
                current.Move(current.IndexOf(next[i]), i);
                continue;
            }
            int end = i + 1;
            while (end < next.Count && !kept.Contains(next[end])) end++;
            current.InsertRange(i, next.GetRange(i, end - i));
            i = end - 1;
        }
    }

    private static Button? RowButton(RootPage target, int index) =>
        (target.Rows.ContainerFromIndex(index) as ContentPresenter)?.Child as Button;

    private static IEnumerable<Button> RealizedRowButtons(RootPage target) =>
        target.Rows.GetRealizedContainers().OfType<ContentPresenter>().Select(row => row.Child).OfType<Button>();

    private static string? FocusedRowId(RootPage target)
    {
        foreach (var container in target.Rows.GetRealizedContainers().OfType<ContentPresenter>())
            if (container.Child is Button { IsFocused: true }) return (container.Content as ListRow)?.Id;
        return null;
    }

    private bool FocusRow(int index)
    {
        if (index < 0 || index >= page.Items.Count) return false;
        page.Rows.ScrollIntoView(index);
        if (RowButton(page, index)?.Focus() == true) return true;
        // ScrollIntoView only realizes the container on the next layout pass;
        // retry there instead of dropping keyboard focus on the floor.
        Avalonia.Threading.Dispatcher.UIThread.Post(() =>
        {
            if (index < page.Items.Count) RowButton(page, index)?.Focus();
        });
        return true;
    }

    private bool FocusFirstRow() => FocusRow(NextRow(-1, 1));

    // Returns the nearest row the arrow keys can land on, or -1.
    private int NextRow(int from, int step)
    {
        for (int i = from + step; i >= 0 && i < page.Items.Count; i += step)
            if (page.Items[i].Name is not null) return i;
        return -1;
    }

    private void AttachListRowKeyboard(Button btn, string id)
    {
        btn.KeyDown += (_, e) =>
        {
            int index = -1;
            for (int i = 0; i < page.Items.Count && index < 0; i++)
                if (page.Items[i].Name is not null && page.Items[i].Id == id) index = i;
            if (index < 0) return;

            switch (e.Key)
            {
                case Avalonia.Input.Key.Down:
                    e.Handled = FocusRow(NextRow(index, 1));
                    break;
                case Avalonia.Input.Key.Up:
                    if (!FocusRow(NextRow(index, -1))) searchBox.Focus();
                    e.Handled = true;
                    break;
                case Avalonia.Input.Key.Home:
                    e.Handled = FocusFirstRow();
                    break;
                case Avalonia.Input.Key.End:
                    e.Handled = FocusRow(NextRow(page.Items.Count, -1));
                    break;
            }
        };
    }
}
