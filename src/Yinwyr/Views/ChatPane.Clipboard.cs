using System.Runtime.InteropServices;
using System.Text;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

internal sealed partial class ChatPane
{
    private bool pasteInFlight;
    internal event Action<ConversationEntry, string>? PastedTextRequested;
    internal event Action<ConversationEntry>? AndroidClipboardRequested;

    private void ConfigureAndroidAttachmentMenu()
    {
        attachButton.Click += (_, _) =>
        {
            if (HasPickerSwitch)
            {
                if (!CanPickSticker()) return;
                mediaPicker!.ToggleStickerPage();
                UpdatePickerSwitch();
                return;
            }
            if (!CanAddFiles() || current is not { } chat) return;
            bool StillCurrent() => current?.Id == chat.Id && CanAddFiles();
            TouchAction[] actions =
            [
                new("Choose files", Controls.Icons.File, () => _ = PickAttachmentAsync(), StillCurrent),
                new("Paste attachment", Controls.Icons.Copy, () => PasteAndroidAttachment(chat), StillCurrent)
            ];
            var body = new StackPanel { Spacing = 2 };
            TouchActionList.AddButtons(body, actions, () => TouchActionsClosed?.Invoke());
            TouchActionsRequested?.Invoke(body);
        };
    }

    private async void PasteAndroidAttachment(ConversationEntry chat)
    {
        if (AndroidClipboardRequested is { } native) native(chat);
        else if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await PasteIntoComposerAsync(clipboard.TryGetDataAsync, attachmentsOnly: true);
    }

    private async void OnComposerPaste(object? sender, RoutedEventArgs e)
    {
        if (e is not PastingFromClipboardEventArgs { Clipboard: { } clipboard }) return;
        e.Handled = true;
        await PasteIntoComposerAsync(clipboard.TryGetDataAsync);
    }

    internal async Task PasteIntoComposerAsync(Func<Task<IAsyncDataTransfer?>> readClipboard, bool attachmentsOnly = false)
    {
        if (pasteInFlight || current is not { } chat || workspaceBusy || composerBox.IsReadOnly) return;
        pasteInFlight = true;
        string original = composerBox.Text ?? "";
        int start = composerBox.SelectionStart, end = composerBox.SelectionEnd;
        IAsyncDataTransfer? data = null;
        try
        {
            data = await readClipboard();
            if (current?.Id != chat.Id || workspaceBusy || data is null) return;

            if (data.Contains(DataFormat.File))
            {
                if (!CanAddFiles(data.GetItems(DataFormat.File).Take(AttachmentDraft.MaxFiles + 1).Count()))
                {
                    AttachmentError?.Invoke("There isn’t room to add these files to the tray.");
                    return;
                }
                var items = await data.TryGetFilesAsync() ?? [];
                if (items.Length == 0 || items.Any(item => item is not IStorageFile))
                {
                    foreach (var item in items) item.Dispose();
                    AttachmentError?.Invoke("Copy files to attach them. Folders can’t be attached.");
                    return;
                }
                var owned = data;
                data = null;
                AcceptSelectedFiles(chat, items.Cast<IStorageFile>().ToArray(), owned);
                return;
            }

            if (data.Contains(DataFormat.Bitmap))
            {
                if (!CanAddFiles()) { AttachmentError?.Invoke("There isn’t room to add an image to the tray."); return; }
                var bitmap = await data.TryGetBitmapAsync();
                if (bitmap is null) { AttachmentError?.Invoke("Couldn’t read the copied image."); return; }
                if (current?.Id == chat.Id && CanAddFiles() && ClipboardImageSelected is { } selected)
                    selected(chat, bitmap);
                else bitmap.Dispose();
                return;
            }

            if (attachmentsOnly)
            {
                AttachmentError?.Invoke("Copy a file or image first, then paste it here.");
                return;
            }
            string? text = await data.TryGetTextAsync();
            if (string.IsNullOrEmpty(text) || current?.Id != chat.Id || workspaceBusy || composerBox.IsReadOnly ||
                composerBox.SelectionStart != start || composerBox.SelectionEnd != end ||
                !string.Equals(composerBox.Text ?? "", original, StringComparison.Ordinal)) return;
            int first = Math.Clamp(Math.Min(start, end), 0, original.Length);
            int last = Math.Clamp(Math.Max(start, end), first, original.Length);
            text = text.Replace("\0", "", StringComparison.Ordinal);
            if (text.Length > AttachmentDraft.MaxFileBytes || Encoding.UTF8.GetByteCount(text) > AttachmentDraft.MaxFileBytes)
            {
                AttachmentError?.Invoke("That paste is over 8 MB. The draft was kept.");
                return;
            }
            long combined = (long)Encoding.UTF8.GetByteCount(text) + Encoding.UTF8.GetByteCount(original.AsSpan(0, first)) +
                Encoding.UTF8.GetByteCount(original.AsSpan(last));
            bool separate = text.Length >= 1024 || text.Count(c => c == '\n') >= 8 || combined > MaxUtf8Bytes;
            if (separate && CanAddFiles() && PastedTextRequested is { } stage)
            {
                stage(chat, text);
                return;
            }
            if (combined > MaxUtf8Bytes)
            {
                AttachmentError?.Invoke("That paste exceeds the message limit. The draft was kept.");
                return;
            }
            composerBox.SelectedText = text;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or
            NotSupportedException or ExternalException)
        {
            if (current?.Id == chat.Id && !workspaceBusy) AttachmentError?.Invoke("Couldn’t read the clipboard.");
        }
        finally
        {
            data?.Dispose();
            pasteInFlight = false;
        }
    }
}
