using System.Buffers;
using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestStickerLibrary(string chatId)
    {
        if (!CanUseWorkspace() || !AccountAvailability.CanSendAttachments || !AccountAvailability.CanUseStickers) return;
        attachmentPreviewActive = true;
        BeginWorkspace(async ct =>
        {
            try
            {
                var position = new StickerLibraryPosition();
                while (true)
                {
                    var entries = await Task.Run(() => LoadStickerEntries(vault!, ct), ct);
                    StickerChoice choice;
                    try
                    {
                        using var view = new StickerLibraryView(entries, position);
                        Content = view;
                        choice = await view.WaitForChoiceAsync(ct);
                        position = view.Position;
                    }
                    finally { foreach (var entry in entries) CryptographicOperations.ZeroMemory(entry.Png); }
                    ct.ThrowIfCancellationRequested();
                    switch (choice.Action)
                    {
                        case StickerAction.Close: return;
                        case StickerAction.Select:
                            await lifecycle!.StageDirectStickerAsync(chatId, choice.Id, ct);
                            await shell!.RefreshLocalWorkspaceAsync();
                            return;
                        case StickerAction.Favorite:
                            var sticker = vault!.ListLocalStickers().SingleOrDefault(s => s.Id == choice.Id)
                                ?? throw new InvalidOperationException("The sticker is unavailable.");
                            if (!vault.UpdateLocalSticker(sticker.Id, !sticker.Favorite)) throw new InvalidOperationException("The sticker changed.");
                            break;
                        case StickerAction.Delete:
                            if (!vault!.DeleteLocalSticker(choice.Id)) throw new InvalidOperationException("The sticker changed.");
                            break;
                        case StickerAction.Create:
                            if (OperatingSystem.IsAndroid())
                            {
                                Dispatcher.UIThread.Post(() => RequestAndroidDocumentPicker(DocumentTaskKind.Sticker));
                                return;
                            }
                            await CreateLocalStickerAsync(ct);
                            break;
                        default: throw new InvalidOperationException("Unknown sticker action.");
                    }
                }
            }
            finally
            {
                attachmentPreviewActive = false;
                if (!stopping && locking is null && shell is not null) Content = shell;
            }
        });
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

    private async Task CreateLocalStickerAsync(CancellationToken ct)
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
            if (files.Count == 1) await CreateLocalStickerFromFileAsync(files[0], ct);
        }
        finally { foreach (var file in files) file.Dispose(); }
    }

    private async Task CreateLocalStickerFromFileAsync(IStorageFile file, CancellationToken ct)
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
            if (name is null) return;
            ct.ThrowIfCancellationRequested();
            await Task.Run(() => vault!.SaveLocalSticker(name, png), ct);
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
                throw new InvalidDataException("The image exceeds 8 MiB.");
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
