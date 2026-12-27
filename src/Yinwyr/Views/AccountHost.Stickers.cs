using System.Buffers;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private async Task HandleStickerPickerActionAsync(string chatId, StickerAction action, Guid id)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseStickers) return;
        if (action == StickerAction.Create)
        {
            if (OperatingSystem.IsAndroid())
            {
                RequestAndroidDocumentPicker(DocumentTaskKind.Sticker);
                return;
            }
            BeginWorkspace(async ct =>
            {
                bool saved = false;
                try { saved = await CreateLocalStickerAsync(ct); }
                finally { ShowShellContent(); }
                if (saved)
                {
                    if (shell is not null) await shell.ReloadStickersAsync();
                }
            });
            return;
        }
        try
        {
            if (action == StickerAction.Select)
            {
                var draft = await lifecycle!.StageDirectStickerAsync(chatId, id, CancellationToken.None);
                await shell!.RefreshLocalWorkspaceAsync();
                var chat = vault!.LoadConversations().FirstOrDefault(c => c.ChatId == chatId);
                string peerId = chat is not null ? Convert.ToHexString(chat.PeerAccountId) : "";
                RequestAttachmentSend(peerId, chatId, [draft], null, 0);
                return;
            }
            if (action == StickerAction.Favorite)
            {
                var sticker = vault!.ListLocalStickers().SingleOrDefault(s => s.Id == id)
                    ?? throw new InvalidOperationException("The sticker is unavailable.");
                if (!vault.UpdateLocalSticker(sticker.Id, !sticker.Favorite)) throw new InvalidOperationException("The sticker changed.");
            }
            else if (action == StickerAction.Delete)
            {
                if (!vault!.DeleteLocalSticker(id)) throw new InvalidOperationException("The sticker changed.");
            }
        }
        catch (Exception ex) when (ex is IOException or CryptographicException or InvalidOperationException or
            InvalidDataException or HttpRequestException or Microsoft.Data.Sqlite.SqliteException)
        {
            shell?.ShowOperationError(action == StickerAction.Select ? "Couldn't send that sticker." : "Couldn't update stickers.");
        }
    }
    private static List<StickerEntry> LoadStickerEntries(EncryptedVault vault, CancellationToken ct)
    {
        var entries = new List<StickerEntry>();
        try
        {
            foreach (var sticker in vault.ListLocalStickers())
            {
                ct.ThrowIfCancellationRequested();
                entries.Add(new(sticker, vault.ReadLocalSticker(sticker.Id)));
            }
            return entries;
        }
        catch
        {
            foreach (var entry in entries) CryptographicOperations.ZeroMemory(entry.Png);
            throw;
        }
    }

    private async Task<bool> CreateLocalStickerAsync(CancellationToken ct)
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || !storage.CanOpen) throw new InvalidOperationException("The file picker is unavailable.");
        Content = Page("Choose sticker image", "Select an image to create a local sticker.", Progress());
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Choose a sticker image", AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("Images") { Patterns = ["*.png", "*.jpg", "*.jpeg", "*.webp"] }]
        }).WaitAsync(ct);
        try
        {
            return files.Count == 1 && await CreateLocalStickerFromFileAsync(files[0], ct);
        }
        finally { foreach (var file in files) file.Dispose(); }
    }

    private async Task<bool> CreateLocalStickerFromFileAsync(IStorageFile file, CancellationToken ct)
    {
        await using var source = await file.OpenReadAsync();
        byte[] input = await ReadStickerSourceAsync(source, ct);
        byte[]? png = null;
        try
        {
            png = await Task.Run(() => StickerImageEncoder.Create(input, ct), ct);
            ct.ThrowIfCancellationRequested();
            using var review = new StickerCreationView(png, SuggestedStickerName(file.Name));
            Content = review;
            string? name = await review.WaitForNameAsync(ct);
            if (name is null) return false;
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => vault!.SaveLocalSticker(name, png), ct);
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(input);
            if (png is not null) CryptographicOperations.ZeroMemory(png);
        }
    }

    private static string SuggestedStickerName(string fileName)
    {
        int dot = fileName.LastIndexOf('.');
        string name = dot > 0 ? fileName[..dot] : fileName;
        name = new string(name.Where(c => !char.IsControl(c) &&
            char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format).ToArray()).Trim();
        if (name.Length > 48) name = name[..48].TrimEnd();
        try { LocalSticker.ValidateName(name); return name; }
        catch (InvalidDataException) { return "Sticker"; }
    }

    private static async Task<byte[]> ReadStickerSourceAsync(Stream source, CancellationToken ct)
    {
        const int limit = 8 * 1024 * 1024;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(limit + 1);
        try
        {
            int count = 0;
            while (count < limit)
            {
                int read = await source.ReadAsync(buffer.AsMemory(count, limit - count), ct);
                if (read == 0) break;
                count += read;
            }
            if (count == limit && await source.ReadAsync(buffer.AsMemory(limit, 1), ct) != 0)
                throw new InvalidDataException("The image is over 8 MB.");
            if (count == 0) throw new InvalidDataException("The image is empty.");
            return buffer.AsSpan(0, count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(buffer); ArrayPool<byte>.Shared.Return(buffer); }
    }

    private void RequestStickerDraftReview(string chatId, Guid id)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseStickers) return;
        attachmentPreviewActive = true;
        BeginWorkspace(async ct =>
        {
            byte[] png = await lifecycle!.OpenDirectStickerDraftAsync(chatId, id, ct);
            try { LocalSticker.ValidatePng(png); await ReviewAttachmentImageAsync("Sticker.png", png, ct); }
            finally { CryptographicOperations.ZeroMemory(png); }
        });
    }
}
