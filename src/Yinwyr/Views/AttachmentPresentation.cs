using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Controls;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal static class AttachmentPresentation
{
    internal static string Icon(AttachmentKind kind) => kind switch
    {
        AttachmentKind.Text => Icons.FileText,
        AttachmentKind.Image => Icons.Image,
        AttachmentKind.Video => Icons.Video,
        AttachmentKind.Audio => Icons.Music,
        AttachmentKind.Voice => Icons.Mic,
        AttachmentKind.Sticker => Icons.Smile,
        _ => Icons.File
    };

    // 1024-based like Windows Explorer, with the familiar KB/MB labels.
    internal static string Size(int bytes) => bytes < 1024 ? $"{bytes:N0} B" :
        bytes < 1024 * 1024 ? $"{bytes / 1024d:0.#} KB" : $"{bytes / (1024d * 1024):0.#} MB";

    internal static bool IsPreviewableImage(AttachmentInfo info) => info.Kind == AttachmentKind.Image &&
        Path.GetExtension(info.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp" or ".gif";

    internal static string? MetadataNote(AttachmentInfo info, bool clean) =>
        MetadataNote(info.Name, info.Kind, clean);

    internal static string? MetadataNote(string name, AttachmentKind kind, bool clean)
    {
        if (kind is not (AttachmentKind.Image or AttachmentKind.Video or AttachmentKind.Audio or AttachmentKind.File))
            return null;
        if (!clean) return AttachmentMediaBudget.OriginalMetadataPolicy;
        return kind == AttachmentKind.Image && AttachmentMetadataCleaner.Supports(name)
            ? AttachmentMetadataCleaner.CleanedPhotoPolicy
            : AttachmentMetadataCleaner.UnsupportedMediaPolicy;
    }

    internal static Control Row(AttachmentInfo info, IBrush foreground, IBrush secondary, string? subtitle = null)
    {
        var details = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        details.Children.Add(new TextBlock
        {
            Text = info.Name, Foreground = foreground, FontWeight = FontWeight.SemiBold,
            TextTrimming = TextTrimming.CharacterEllipsis
        });
        details.Children.Add(new TextBlock { Text = subtitle ?? info.Caption ?? Size(info.Size), Foreground = secondary, FontSize = 12,
            TextWrapping = TextWrapping.Wrap, MaxLines = 3 });
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 10, MinHeight = 42 };
        grid.Children.Add(Icons.Stroke(Icon(info.Kind), 22, secondary));
        Grid.SetColumn(details, 1);
        grid.Children.Add(details);
        return grid;
    }
}
