using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Yinwyr.Controls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

internal sealed class WallpaperPickerView : UserControl, IDisposable
{
    private readonly ChatWallpaperKind original;
    private readonly string theme;
    private readonly Bitmap? currentPhoto;
    private readonly ChatWallpaperKind? inheritedKind;
    private readonly Bitmap? inheritedPhoto;
    private readonly Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>> pickPhoto;
    private readonly CancellationTokenSource lifetime = new();
    private readonly Image preview;
    private readonly Image customThumbnail;
    private readonly TextBlock feedback;
    private readonly Button apply;
    private readonly Button add;
    private readonly WrapPanel gallery;
    private readonly Button customChoice;
    private readonly Dictionary<ChatWallpaperKind, (Button Button, Border Frame, Border Check)> options = [];
    private ChatWallpaperKind selected;
    private byte[]? photoBytes;
    private WriteableBitmap? photoPreview;
    private bool disposed;

    internal WallpaperPickerView(ChatWallpaperKind current, Bitmap? currentPhoto, string theme,
        Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>> pickPhoto,
        Action<ChatWallpaperPreference> accept, Action dismiss, bool androidLayout,
        ChatWallpaperKind? inheritedKind = null, Bitmap? inheritedPhoto = null)
    {
        original = selected = current;
        this.currentPhoto = currentPhoto;
        this.theme = theme;
        this.pickPhoto = pickPhoto;
        this.inheritedKind = inheritedKind;
        this.inheritedPhoto = inheritedPhoto;

        preview = new Image { Stretch = Stretch.UniformToFill };
        var example = new Grid
        {
            IsHitTestVisible = false,
            Children =
            {
                preview,
                new StackPanel
                {
                    Margin = new Thickness(14), Spacing = 8, VerticalAlignment = VerticalAlignment.Center,
                    Children = { Bubble("See you tonight", false), Bubble("I’ll be there", true) }
                }
            }
        };
        AutomationProperties.SetName(example, "Chat wallpaper preview");

        gallery = new WrapPanel { ItemWidth = 96, ItemHeight = 104 };
        gallery.SizeChanged += (_, change) =>
        {
            if (change.NewSize.Width <= 0) return;
            gallery.ItemWidth = Math.Floor(change.NewSize.Width / 3);
            gallery.ItemHeight = androidLayout || change.NewSize.Width < 360 ? 126 : 104;
        };
        if (inheritedKind is { } fallback)
            gallery.Children.Add(Choice(ChatWallpaperKind.Inherit, new Image
            {
                Source = ChatWallpaperArtwork.GetImage(fallback, theme, inheritedPhoto), Stretch = Stretch.UniformToFill
            }));
        foreach (var kind in ChatWallpaperArtwork.Presets)
        {
            if (kind == ChatWallpaperKind.Theme && inheritedKind is not null && current != ChatWallpaperKind.Theme)
                continue;
            gallery.Children.Add(Choice(kind, PreviewTile(kind)));
        }
        customThumbnail = new Image { Source = currentPhoto, Stretch = Stretch.UniformToFill };
        customChoice = Choice(ChatWallpaperKind.Custom, customThumbnail);
        if (currentPhoto is not null) gallery.Children.Add(customChoice);

        add = new Button
        {
            Classes = { "secondary" },
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Margin = new Thickness(3),
            Content = new StackPanel
            {
                Spacing = 7,
                Children =
                {
                    new Viewbox
                    {
                        Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Center,
                        Child = Icons.Stroke(Icons.Plus, 22, Palette.Primary)
                    },
                    new TextBlock { Text = "Add photo", FontSize = 12, TextAlignment = TextAlignment.Center }
                }
            }
        };
        AutomationProperties.SetName(add, "Add wallpaper photo");
        add.Click += async (_, _) => await ChoosePhotoAsync();
        gallery.Children.Add(add);

        feedback = new TextBlock { Foreground = Palette.ErrorText, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        apply = new Button { Content = "Apply", Classes = { "primary" }, MinHeight = androidLayout ? 48 : 44 };
        apply.Click += (_, _) =>
        {
            if (disposed || !apply.IsEnabled) return;
            byte[]? result = selected == ChatWallpaperKind.Custom ? photoBytes : null;
            if (result is not null) photoBytes = null;
            accept(new ChatWallpaperPreference(selected, result));
        };
        var body = new StackPanel
        {
            Spacing = 13,
            Children =
            {
                new Border { Height = 144, Background = Palette.Canvas, CornerRadius = new CornerRadius(10), ClipToBounds = true, Child = example },
                gallery,
                feedback
            }
        };
        var scroll = new ScrollViewer { Content = body, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };

        if (androidLayout)
        {
            Background = Palette.Canvas;
            scroll.Padding = new Thickness(16, 12, 16, 8);
            apply.Margin = new Thickness(16, 8, 16, 16);
            apply.HorizontalAlignment = HorizontalAlignment.Stretch;
            apply.HorizontalContentAlignment = HorizontalAlignment.Center;
            Grid.SetRow(scroll, 1);
            Grid.SetRow(apply, 2);
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("Auto,*,Auto"),
                Children = { new AndroidPageHeader("Chat wallpaper", dismiss), scroll, apply }
            };
        }
        else
        {
            body.Children.Insert(0, new TextBlock
            {
                Text = "Chat wallpaper", FontSize = 20, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary
            });
            var cancel = new Button { Content = "Cancel", Classes = { "secondary" }, MinHeight = 44 };
            cancel.Click += (_, _) => dismiss();
            var footer = new StackPanel
            {
                Orientation = Orientation.Horizontal, Spacing = 8, HorizontalAlignment = HorizontalAlignment.Right,
                Children = { cancel, apply }
            };
            Grid.SetRow(footer, 1);
            Content = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 14, Margin = new Thickness(16),
                Children = { scroll, footer }
            };
        }
        Select(current);
    }

    private Control PreviewTile(ChatWallpaperKind kind)
    {
        if (kind == ChatWallpaperKind.Theme)
        {
            var dark = new Image { Source = ChatWallpaperArtwork.GetImage(kind, UiTheme.Obsidian), Stretch = Stretch.UniformToFill };
            var light = new Image { Source = ChatWallpaperArtwork.GetImage(kind, UiTheme.Snow), Stretch = Stretch.UniformToFill };
            Grid.SetColumn(light, 1);
            return new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), Children = { dark, light } };
        }
        return new Image { Source = ChatWallpaperArtwork.GetImage(kind, theme), Stretch = Stretch.UniformToFill };
    }

    private Button Choice(ChatWallpaperKind kind, Control picture)
    {
        var button = new Button
        {
            Margin = new Thickness(3),
            Padding = new Thickness(0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        string title = kind == ChatWallpaperKind.Theme && inheritedKind is not null
            ? "Theme wallpaper" : ChatWallpaperArtwork.Name(kind);
        var caption = new TextBlock
        {
            Text = title, FontSize = 12, TextAlignment = TextAlignment.Center, TextWrapping = TextWrapping.Wrap,
            Foreground = Palette.Primary
        };
        var check = new Border
        {
            Width = 22, Height = 22, CornerRadius = new CornerRadius(11), Background = Palette.Panel,
            Margin = new Thickness(4), IsHitTestVisible = false,
            HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Top,
            Child = Icons.Stroke(Icons.Check, 14, Palette.Primary)
        };
        Grid.SetRow(caption, 1);
        var frame = new Border
        {
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(9), Padding = new Thickness(4),
            Child = new Grid
            {
                RowDefinitions = new RowDefinitions("*,Auto"), RowSpacing = 5,
                Children =
                {
                    new Border { CornerRadius = new CornerRadius(5), ClipToBounds = true, Background = Palette.Canvas, Child = picture },
                    check,
                    caption
                }
            }
        };
        button.Content = frame;
        AutomationProperties.SetName(button, title);
        button.Click += (_, _) => Select(kind);
        options.Add(kind, (button, frame, check));
        return button;
    }

    private void Select(ChatWallpaperKind kind)
    {
        selected = kind;
        foreach (var (key, option) in options)
        {
            bool active = key == kind;
            option.Frame.BorderBrush = active ? Palette.Primary : Palette.Stroke;
            option.Frame.Background = active ? Palette.Selected : Palette.Panel;
            option.Check.IsVisible = active;
            AutomationProperties.SetHelpText(option.Button, active ? "Selected" : "");
        }
        var previewKind = kind == ChatWallpaperKind.Inherit ? inheritedKind ?? ChatWallpaperKind.Theme : kind;
        var photo = kind == ChatWallpaperKind.Inherit ? inheritedPhoto : photoPreview ?? currentPhoto;
        preview.Source = ChatWallpaperArtwork.GetImage(previewKind, theme, photo);
        preview.Opacity = ChatWallpaperArtwork.Opacity(previewKind, theme);
        apply.IsEnabled = kind != original || (kind == ChatWallpaperKind.Custom && photoBytes is not null);
    }

    private async Task ChoosePhotoAsync()
    {
        add.IsEnabled = false;
        feedback.IsVisible = false;
        CancellationToken ct = lifetime.Token;
        try
        {
            if (await pickPhoto(ct) is not { } photo) return;
            byte[]? prepared = null;
            try
            {
                prepared = await Task.Run(() => ChatWallpaperArtwork.PreparePhoto(photo.FileName, photo.Bytes, ct), ct);
                ct.ThrowIfCancellationRequested();
                using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(prepared, ct, 640), ct);
                ct.ThrowIfCancellationRequested();
                var image = AttachmentBitmap.Create(decoded);
                var prior = photoPreview;
                if (photoBytes is { } old) CryptographicOperations.ZeroMemory(old);
                photoBytes = prepared;
                prepared = null;
                photoPreview = image;
                customThumbnail.Source = image;
                if (!gallery.Children.Contains(customChoice))
                    gallery.Children.Insert(gallery.Children.Count - 1, customChoice);
                Select(ChatWallpaperKind.Custom);
                if (prior is not null) AttachmentBitmap.ClearAndDispose(prior);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(photo.Bytes);
                if (prepared is not null) CryptographicOperations.ZeroMemory(prepared);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or
            ArgumentException or InvalidOperationException or LocalProfileException)
        {
            if (!disposed)
            {
                feedback.Text = "Couldn’t open this photo. Choose a JPEG, PNG or WebP image under 8 MB.";
                feedback.IsVisible = true;
            }
        }
        finally { if (!disposed) add.IsEnabled = true; }
    }

    private static Border Bubble(string text, bool outgoing) => new()
    {
        HorizontalAlignment = outgoing ? HorizontalAlignment.Right : HorizontalAlignment.Left,
        Background = outgoing ? Palette.Outgoing : Palette.Incoming,
        BorderBrush = outgoing ? Palette.OutgoingBorder : Palette.IncomingBorder,
        BorderThickness = new Thickness(1),
        CornerRadius = new CornerRadius(9),
        Padding = new Thickness(10, 6),
        Child = new TextBlock { Text = text, FontSize = 13, Foreground = Palette.Primary }
    };

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        lifetime.Cancel();
        lifetime.Dispose();
        preview.Source = null;
        customThumbnail.Source = null;
        if (photoPreview is not null) AttachmentBitmap.ClearAndDispose(photoPreview);
        if (photoBytes is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        photoBytes = null;
    }
}
