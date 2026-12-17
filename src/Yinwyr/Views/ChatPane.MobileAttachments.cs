using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private readonly Border mobileAttachmentReview = new() { IsVisible = false, Background = Palette.Canvas };
    private readonly Button mobileFileSummary = new();
    private IReadOnlyList<AttachmentDraft> mobileReviewFiles = [];

    private void RefreshMobileFileSummary(IReadOnlyList<AttachmentDraft> files)
    {
        if (!OperatingSystem.IsAndroid()) return;
        var previews = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3 };
        foreach (var file in files.Take(3))
        {
            Control art = fileThumbnails.TryGetValue(file.Id, out var bitmap)
                ? new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
                : Icons.Stroke(AttachmentPresentation.Icon(file.Info.Kind), 18, SecondaryBrush);
            previews.Children.Add(new Border { Width = 30, Height = 30, CornerRadius = new CornerRadius(5),
                Background = Palette.NestedSurface, ClipToBounds = true, Child = art });
        }
        var label = new TextBlock { Text = files.Count == 1 ? "1 attachment" : $"{files.Count} attachments",
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center };
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8,
            Children = { previews, label, Icons.Stroke(Icons.ChevronRight, 16, SecondaryBrush) } };
        mobileFileSummary.Content = row;
        AutomationProperties.SetName(mobileFileSummary, files.Count == 1 ? "Review 1 attachment" : $"Review {files.Count} attachments");
    }

    internal void ShowMobileAttachmentReview(string chatId)
    {
        if (!OperatingSystem.IsAndroid() || current?.Id != chatId || current.StagedFiles.Count == 0) return;
        mobileAttachmentReview.IsVisible = true;
        RefreshMobileAttachmentReview(force: true);
    }

    private bool CloseMobileAttachmentReview()
    {
        if (!mobileAttachmentReview.IsVisible) return false;
        mobileAttachmentReview.IsVisible = false;
        mobileAttachmentReview.Child = null;
        mobileReviewFiles = [];
        return true;
    }

    private void RefreshMobileAttachmentReview(bool force = false)
    {
        if (!mobileAttachmentReview.IsVisible) return;
        if (current is not { StagedFiles.Count: > 0 } chat) { CloseMobileAttachmentReview(); return; }
        mobileAttachmentReview.IsEnabled = !workspaceBusy;
        if (!force && mobileReviewFiles.SequenceEqual(chat.StagedFiles)) return;
        mobileReviewFiles = chat.StagedFiles;

        var close = IconActionButton(Icons.ChevronLeft, "Back to composer", 21);
        close.Click += (_, _) => CloseMobileAttachmentReview();
        var title = new TextBlock { Text = "Review attachments", FontSize = 17, FontWeight = FontWeight.SemiBold,
            Foreground = PrimaryBrush, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        var add = IconActionButton(Icons.Plus, "Add files", 21);
        add.IsEnabled = chat.StagedFiles.Count < AttachmentDraft.MaxFiles && chat.StagedFiles.All(d => d.IsRegularFile);
        add.Click += (_, _) =>
        {
            if (CanAddFiles() && current is { } target) FilePickerRequested?.Invoke(target);
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"), ColumnSpacing = 8,
            Margin = new Thickness(8, 4), Children = { close, title, add } };
        Grid.SetColumn(title, 1);
        Grid.SetColumn(add, 2);

        var tiles = new WrapPanel { Margin = new Thickness(8) };
        foreach (var draft in chat.StagedFiles) tiles.Children.Add(CreateMobileReviewTile(chat, draft));
        void ResizeTiles(double width)
        {
            int columns = Math.Clamp((int)(width / 112), 2, 5);
            double size = Math.Max(80, (width - 16) / columns);
            tiles.ItemWidth = size;
            tiles.ItemHeight = size + (chat.StagedFiles.Any(d => d.IsPastedText && CanInsertPastedText(d)) ? 52 : 28);
        }
        var scroll = new ScrollViewer { Content = tiles, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled };
        scroll.SizeChanged += (_, e) => ResizeTiles(e.NewSize.Width);
        ResizeTiles(Math.Max(240, Bounds.Width));
        var footer = new Button { Content = new TextBlock { Text = "Done", Foreground = Palette.OpaqueCanvas },
            MinHeight = 44, Margin = new Thickness(12, 8),
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center };
        footer.Classes.Add("primary");
        footer.Click += (_, _) => CloseMobileAttachmentReview();
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*,Auto"), Children = { header, scroll, footer } };
        Grid.SetRow(scroll, 1);
        Grid.SetRow(footer, 2);
        mobileAttachmentReview.Child = layout;
    }

    private Control CreateMobileReviewTile(ConversationEntry chat, AttachmentDraft draft)
    {
        Control art = fileThumbnails.TryGetValue(draft.Id, out var bitmap)
            ? new Image { Source = bitmap, Stretch = Stretch.UniformToFill }
            : Icons.Stroke(AttachmentPresentation.Icon(draft.Info.Kind), 30, SecondaryBrush);
        var preview = new Border { Background = InsetBrush, CornerRadius = new CornerRadius(8), ClipToBounds = true, Child = art };
        bool image = AccountAvailability.CanPreviewImages && AttachmentPresentation.IsPreviewableImage(draft.Info);
        Control content = preview;
        if (image || draft.Info.Kind == AttachmentKind.Text)
        {
            var open = new Button { Content = preview, Padding = new Thickness(0), HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch };
            open.Classes.Add("link");
            AutomationProperties.SetName(open, $"Preview {draft.Info.Name}");
            open.Click += (_, _) =>
            {
                if (!CanUseAttachments() || current?.Id != chat.Id || !current.StagedFiles.Contains(draft)) return;
                if (image) ImageDraftReviewRequested?.Invoke(current, draft);
                else TextDraftPreviewRequested?.Invoke(current, draft);
            };
            content = open;
        }
        var remove = new Button { Width = 48, Height = 48, Padding = new Thickness(0),
            Content = new Border { Width = 24, Height = 24, CornerRadius = new CornerRadius(12),
                Background = Palette.Overlay, Child = Icons.Stroke(Icons.Close, 14, PrimaryBrush) },
            HorizontalContentAlignment = HorizontalAlignment.Center, VerticalContentAlignment = VerticalAlignment.Center };
        remove.Classes.Add("link");
        AutomationProperties.SetName(remove, $"Remove {draft.Info.Name}");
        remove.HorizontalAlignment = HorizontalAlignment.Right;
        remove.VerticalAlignment = VerticalAlignment.Top;
        remove.Click += (_, _) => RemoveFileTile(chat, draft, remove);
        var imageArea = new Grid { Children = { content, remove } };
        var name = new TextBlock { Text = draft.IsPastedText ? "Pasted text" : draft.Info.Name, FontSize = 12,
            Foreground = PrimaryBrush, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(2, 4, 2, 0) };
        var tile = new Grid { RowDefinitions = new RowDefinitions("*,Auto"), Margin = new Thickness(3), Children = { imageArea, name } };
        Grid.SetRow(name, 1);
        if (draft.IsPastedText && CanInsertPastedText(draft))
        {
            var insert = new Button { Content = "Show in text field", FontSize = 12, Padding = new Thickness(2, 0),
                HorizontalAlignment = HorizontalAlignment.Left };
            insert.Classes.Add("link");
            insert.Click += (_, _) =>
            {
                if (CanUseAttachments() && current?.Id == chat.Id && CanInsertPastedText(draft))
                    PastedTextInsertRequested?.Invoke(current, draft.Id);
            };
            var labels = new StackPanel { Children = { name, insert } };
            tile.Children.Remove(name);
            Grid.SetRow(labels, 1);
            tile.Children.Add(labels);
        }
        return tile;
    }
}
