using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed record StickerEntry(LocalSticker Sticker, byte[] Png);
internal enum StickerAction { Select, Favorite, Delete, Create, Close }
internal sealed record StickerChoice(StickerAction Action, Guid Id = default);
internal sealed record StickerLibraryPosition(string Search = "", bool Favorites = false, bool Manage = false, int Page = 0);

internal sealed class StickerLibraryView : UserControl, IDisposable
{
    private const int PageSize = 12;
    private readonly IReadOnlyList<StickerEntry> entries;
    private readonly TextBox search = new() { PlaceholderText = "Search stickers", MaxLength = 48 };
    private readonly UniformGrid grid = new() { Columns = 3, RowSpacing = 8, ColumnSpacing = 8, VerticalAlignment = VerticalAlignment.Top };
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button previous, next, favorites, manage;
    private readonly DispatcherTimer searchTimer = new() { Interval = TimeSpan.FromMilliseconds(200) };
    private readonly List<(Image Image, WriteableBitmap Bitmap)> pictures = [];
    private readonly TaskCompletionSource<StickerChoice> result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool favoritesOnly, managing;
    private int page;
    private Guid? confirmingDelete;

    public StickerLibraryPosition Position => new(search.Text ?? "", favoritesOnly, managing, page);

    public StickerLibraryView(IReadOnlyList<StickerEntry> entries, StickerLibraryPosition position)
    {
        this.entries = entries;
        favoritesOnly = position.Favorites;
        managing = position.Manage;
        page = position.Page;
        search.Text = position.Search;
        search.Classes.Add("login");
        favorites = ButtonFor("Favorites", () => { favoritesOnly = !favoritesOnly; page = 0; RenderPage(); });
        manage = ButtonFor("Manage", () => { managing = !managing; confirmingDelete = null; RenderPage(); });
        var create = ButtonFor("Create sticker", () => result.TrySetResult(new(StickerAction.Create)));
        var close = ButtonFor("Close", () => result.TrySetResult(new(StickerAction.Close)));
        previous = ButtonFor("Previous", () => { page--; RenderPage(); });
        next = ButtonFor("Next", () => { page++; RenderPage(); });
        var actions = new WrapPanel { Orientation = Orientation.Horizontal, Children = { favorites, manage, create, close } };
        var pages = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center, Children = { previous, next } };
        var body = new ScrollViewer { Content = grid, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,Auto,*,Auto,Auto"), RowSpacing = 10 };
        layout.Children.Add(new TextBlock { Text = "Stickers", FontSize = 24, FontWeight = FontWeight.SemiBold });
        Grid.SetRow(search, 1); layout.Children.Add(search);
        Grid.SetRow(actions, 2); layout.Children.Add(actions);
        Grid.SetRow(body, 3); layout.Children.Add(body);
        Grid.SetRow(status, 4); layout.Children.Add(status);
        Grid.SetRow(pages, 5); layout.Children.Add(pages);
        Content = new Border { MaxWidth = 560, Margin = new Thickness(16), HorizontalAlignment = HorizontalAlignment.Stretch, Child = layout };
        SizeChanged += (_, e) => grid.Columns = e.NewSize.Width >= 440 ? 4 : 3;
        search.TextChanged += (_, _) => { page = 0; searchTimer.Stop(); searchTimer.Start(); };
        searchTimer.Tick += (_, _) => { searchTimer.Stop(); RenderPage(); };
        try { RenderPage(); }
        catch { ClearPictures(); throw; }
    }

    private static Button ButtonFor(string text, Action action)
    {
        var button = new Button { Content = text, MinHeight = 44, Margin = new Thickness(0, 0, 6, 0) };
        button.Classes.Add("secondary");
        button.Click += (_, _) => action();
        return button;
    }

    private void RenderPage()
    {
        ClearPictures();
        grid.Children.Clear();
        string query = (search.Text ?? "").Trim();
        var matches = entries.Where(e => (!favoritesOnly || e.Sticker.Favorite) &&
            e.Sticker.Name.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        int pages = Math.Max(1, (matches.Length + PageSize - 1) / PageSize);
        page = Math.Clamp(page, 0, pages - 1);
        previous.IsEnabled = page > 0;
        next.IsEnabled = page + 1 < pages;
        previous.IsVisible = next.IsVisible = pages > 1;
        favorites.Content = favoritesOnly ? "All stickers" : "Favorites";
        manage.Content = managing ? "Done" : "Manage";
        status.Text = matches.Length == 0 ? "No stickers found." : $"{page + 1} / {pages}";
        status.IsVisible = matches.Length == 0 || pages > 1;
        foreach (var entry in matches.Skip(page * PageSize).Take(PageSize))
        {
            Control picture;
            bool valid = true;
            try
            {
                using var decoded = AttachmentImageDecoder.Decode(entry.Png);
                var bitmap = AttachmentBitmap.Create(decoded);
                var image = new Image { Source = bitmap, Width = 88, Height = 88, Stretch = Stretch.Uniform };
                pictures.Add((image, bitmap));
                picture = image;
            }
            catch (InvalidDataException)
            {
                valid = false;
                picture = new TextBlock { Text = "Preview unavailable", TextWrapping = TextWrapping.Wrap };
            }
            var label = new TextBlock { Text = entry.Sticker.Name, TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Center };
            var tile = new StackPanel { Spacing = 4, Children = { picture, label } };
            if (!managing)
            {
                var select = new Button { Content = tile, HorizontalContentAlignment = HorizontalAlignment.Center, MinHeight = 120, IsEnabled = valid };
                select.Classes.Add("secondary");
                select.Click += (_, _) => result.TrySetResult(new(StickerAction.Select, entry.Sticker.Id));
                grid.Children.Add(select);
            }
            else
            {
                tile.Children.Add(ButtonFor(entry.Sticker.Favorite ? "Unfavorite" : "Favorite",
                    () => result.TrySetResult(new(StickerAction.Favorite, entry.Sticker.Id))));
                bool confirming = confirmingDelete == entry.Sticker.Id;
                tile.Children.Add(ButtonFor(confirming ? "Confirm delete" : "Delete", () =>
                {
                    if (confirming) result.TrySetResult(new(StickerAction.Delete, entry.Sticker.Id));
                    else { confirmingDelete = entry.Sticker.Id; RenderPage(); }
                }));
                if (confirming) tile.Children.Add(ButtonFor("Cancel", () => { confirmingDelete = null; RenderPage(); }));
                grid.Children.Add(tile);
            }
        }
    }

    private void ClearPictures()
    {
        foreach (var (image, bitmap) in pictures) { image.Source = null; AttachmentBitmap.ClearAndDispose(bitmap); }
        pictures.Clear();
    }

    public Task<StickerChoice> WaitForChoiceAsync(CancellationToken ct) => result.Task.WaitAsync(ct);
    public void Dispose() { searchTimer.Stop(); ClearPictures(); }
}

internal sealed class StickerCreationView : UserControl, IDisposable
{
    private readonly WriteableBitmap bitmap;
    private readonly Image image;
    private readonly TaskCompletionSource<string?> result = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public StickerCreationView(byte[] png, string initialName)
    {
        LocalSticker.ValidatePng(png);
        using var decoded = AttachmentImageDecoder.Decode(png);
        bitmap = AttachmentBitmap.Create(decoded);
        image = new Image { Source = bitmap, Width = 160, Height = 160, Stretch = Stretch.Uniform,
            HorizontalAlignment = HorizontalAlignment.Center };
        var name = new TextBox { Text = initialName, PlaceholderText = "Sticker name", MaxLength = 48 };
        name.Classes.Add("login");
        var error = new TextBlock { TextWrapping = TextWrapping.Wrap, IsVisible = false };
        var save = new Button { Content = "Save sticker", HorizontalAlignment = HorizontalAlignment.Stretch };
        save.Classes.Add("primary");
        save.Click += (_, _) =>
        {
            string value = (name.Text ?? "").Trim();
            try { LocalSticker.ValidateName(value); result.TrySetResult(value); }
            catch (InvalidDataException ex) { error.Text = ex.Message; error.IsVisible = true; }
        };
        var cancel = new Button { Content = "Cancel", HorizontalAlignment = HorizontalAlignment.Stretch };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => result.TrySetResult(null);
        Content = AccountHost.Page("Create sticker", "Save this image to your local sticker library.", image, name, error, save, cancel);
    }

    public Task<string?> WaitForNameAsync(CancellationToken ct) => result.Task.WaitAsync(ct);
    public void Dispose() { image.Source = null; AttachmentBitmap.ClearAndDispose(bitmap); }
}
