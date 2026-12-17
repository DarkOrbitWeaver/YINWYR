using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private void ShowAttachmentActions(string chatId, MessageEntry message)
    {
        if (!message.IsWithdrawn && message.Attachment is { } info) ShowAttachmentActions(chatId, message.Id, info);
    }

    private void ShowAttachmentActions(string chatId, string eventId, AttachmentInfo info)
    {
        if (!serviceAuthenticated || !AccountAvailability.CanSendAttachments || workspaceBusy ||
            localVault is not { } vault) return;
        try { if (vault.ReadSharedAttachmentInfo(chatId, eventId) != info) return; }
        catch (Exception ex) when (ex is InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        { ShowOperationError("Couldn’t verify the attachment."); return; }

        var close = new Button { Content = "Close" };
        close.Click += (_, _) => CloseSheet();
        var export = new Button { Content = "Save a copy" };
        export.Click += async (_, _) =>
        {
            var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
            if (storage is null || !storage.CanSave) return;
            export.IsEnabled = false;
            try
            {
                var destination = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
                {
                    Title = "Save an unencrypted copy", SuggestedFileName = info.Name
                });
                if (destination is null || !serviceAuthenticated || workspaceBusy) return;
                CloseSheet();
                AttachmentExportRequested?.Invoke(chatId, eventId, destination);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or NotSupportedException)
            {
                CloseSheet();
                ShowOperationError("Couldn’t open the save dialog.");
            }
            finally { export.IsEnabled = true; }
        };
        var body = new StackPanel { Spacing = 12 };
        body.Children.Add(AttachmentPresentation.Row(info, PrimaryBrush, SecondaryBrush));
        body.Children.Add(new TextBlock
        {
            Text = "Saving creates an unencrypted copy outside the vault. You’ll need to verify your unlock key.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        });
        if (info.Kind == AttachmentKind.Text || info.Kind == AttachmentKind.Voice && AccountAvailability.CanUseVoiceNotes ||
            info.Kind == AttachmentKind.Sticker && AccountAvailability.CanUseStickers ||
            info.Kind == AttachmentKind.Image && AccountAvailability.CanPreviewImages &&
                Path.GetExtension(info.Name).ToLowerInvariant() is ".png" or ".jpg" or ".jpeg" or ".webp")
        {
            var preview = new Button { Content = info.Kind switch
            {
                AttachmentKind.Text => "Preview text",
                AttachmentKind.Voice => "Play voice note",
                AttachmentKind.Sticker => "View sticker",
                _ => "View image"
            } };
            preview.Click += (_, _) => { CloseSheet(); AttachmentPreviewRequested?.Invoke(chatId, eventId); };
            ShowSheet("Attachment", body, close, preview, export);
        }
        else ShowSheet("Attachment", body, close, export);
    }

    internal void ShowAttachmentText(string name, string text, bool truncated)
    {
        var content = new StackPanel { Spacing = 8 };
        if (truncated) content.Children.Add(new TextBlock
        {
            Text = "Showing the first 64 KiB.", Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
        });
        content.Children.Add(new ScrollViewer
        {
            MaxHeight = 360, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = new TextBlock { Text = text, Foreground = PrimaryBrush, TextWrapping = TextWrapping.Wrap }
        });
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => CloseSheet();
        ShowSheet(name, content, close);
    }

    internal void ShowAttachmentSaved()
    {
        var close = new Button { Content = "Close" };
        close.Click += (_, _) => CloseSheet();
        ShowSheet("Copy saved", new TextBlock
        {
            Text = "The unencrypted copy is in the location you selected.",
            TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush
        }, close);
    }
}
