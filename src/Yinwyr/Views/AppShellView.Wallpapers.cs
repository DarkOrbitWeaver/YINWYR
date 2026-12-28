using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private ChatWallpaperKind wallpaperKind = ChatWallpaperKind.Theme;
    private WriteableBitmap? wallpaperPhoto;
    private ChatWallpaperKind? overrideWallpaperKind;
    private WriteableBitmap? overrideWallpaperPhoto;
    private string? overrideWallpaperChat;
    private CancellationTokenSource? wallpaperReadCancellation;
    private Task? wallpaperRead;
    private Task? initialWallpaperRead;
    private bool wallpaperLoaded;
    private Task<bool>? wallpaperWrite;
    private Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>>? pickWallpaperPhoto;
    internal Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>>? PickWallpaperPhotoAsync
    {
        get => pickWallpaperPhoto;
        set
        {
            pickWallpaperPhoto = value;
            settingsPane.SetWallpaperAvailable(value is not null);
            chatPane.CanChangeWallpaper = value is not null && localVault is not null;
        }
    }

    private async Task LoadChatWallpaperAsync(EncryptedVault vault, CancellationToken ct)
    {
        var preference = await Task.Run(vault.ReadChatWallpaper, ct);
        try
        {
            if (preference.Image is { } bytes)
            {
                using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, ct, 1600), ct);
                if (closed || !ReferenceEquals(localVault, vault)) return;
                ct.ThrowIfCancellationRequested();
                wallpaperPhoto = AttachmentBitmap.Create(decoded);
            }
            else if (OperatingSystem.IsAndroid())
            {
                string currentTheme = theme;
                await Task.Run(() => ChatWallpaperArtwork.GetImage(preference.Kind, currentTheme), ct);
                if (closed || !ReferenceEquals(localVault, vault)) return;
            }
            wallpaperKind = preference.Kind;
        }
        catch (InvalidDataException)
        {
            wallpaperKind = ChatWallpaperKind.Theme;
        }
        finally
        {
            wallpaperLoaded = true;
            if (preference.Image is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task LoadInitialWallpaperAsync(EncryptedVault vault)
    {
        try
        {
            await LoadChatWallpaperAsync(vault, CancellationToken.None);
            PresentChatWallpaper();
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            wallpaperLoaded = true;
            if (!closed) ShowLocalError("Couldn't load the chat wallpaper.");
        }
    }

    private void PresentChatWallpaper()
    {
        if (localVault is not { } vault || closed || !chatPane.IsAttachedToVisualTree()) return;
        if (OperatingSystem.IsAndroid())
        {
            if (selectedConversationId is null) return;
            if (!wallpaperLoaded)
            {
                initialWallpaperRead ??= LoadInitialWallpaperAsync(vault);
                return;
            }
        }
        bool overridden = overrideWallpaperKind is not null && overrideWallpaperChat == selectedConversationId;
        var kind = overridden ? overrideWallpaperKind.GetValueOrDefault() : wallpaperKind;
        chatPane.SetChatWallpaper(ChatWallpaperArtwork.GetImage(kind, theme, overridden ? overrideWallpaperPhoto : wallpaperPhoto),
            ChatWallpaperArtwork.Opacity(kind, theme));
    }

    internal void CancelWallpaperPicker()
    {
        if (fullScreenOverlayCard.Child is WallpaperPickerView picker)
        {
            picker.Dispose();
            fullScreenOverlayDismiss?.Invoke();
        }
    }

    private void FitWallpaperOverlay()
    {
        if (OperatingSystem.IsAndroid()) return;
        bool wallpaperOpen = fullScreenOverlayCard.Child is WallpaperPickerView;
        bool compactWallpaper = wallpaperOpen && Bounds.Width < 512;
        fullScreenOverlayCard.Width = compactWallpaper ? double.NaN : wallpaperOpen ? 460 : 436;
        fullScreenOverlayCard.MaxWidth = wallpaperOpen ? 460 : 440;
        fullScreenOverlayCard.HorizontalAlignment = compactWallpaper
            ? Avalonia.Layout.HorizontalAlignment.Stretch : Avalonia.Layout.HorizontalAlignment.Center;
        fullScreenOverlayCard.Margin = compactWallpaper ? new Avalonia.Thickness(12, 20) : new Avalonia.Thickness(24, 36);
    }

    private void ClearWallpaperPhoto()
    {
        chatPane.SetChatWallpaper(null, 0);
        if (wallpaperPhoto is { } photo) AttachmentBitmap.ClearAndDispose(photo);
        wallpaperPhoto = null;
        wallpaperReadCancellation?.Cancel();
        ClearConversationWallpaper();
    }

    private void ClearConversationWallpaper()
    {
        overrideWallpaperKind = null;
        overrideWallpaperChat = null;
        if (overrideWallpaperPhoto is not { } photo) return;
        chatPane.SetChatWallpaper(null, 0);
        AttachmentBitmap.ClearAndDispose(photo);
        overrideWallpaperPhoto = null;
    }

    private void RefreshConversationWallpaper()
    {
        wallpaperReadCancellation?.Cancel();
        ClearConversationWallpaper();
        PresentChatWallpaper();
        if (closed || localVault is not { } vault || selectedConversationId is not { } chatId) return;
        var cancellation = new CancellationTokenSource();
        wallpaperReadCancellation = cancellation;
        wallpaperRead = LoadConversationWallpaperAsync(vault, chatId, cancellation);
    }

    private async Task LoadConversationWallpaperAsync(EncryptedVault vault, string chatId, CancellationTokenSource cancellation)
    {
        var ct = cancellation.Token;
        try
        {
            var choice = await Task.Run(() => vault.ReadChatWallpaperOverride(chatId), ct);
            try
            {
                if (choice is null || ct.IsCancellationRequested || selectedConversationId != chatId || closed) return;
                if (choice.Image is { } bytes)
                {
                    using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, ct, 1600), ct);
                    if (ct.IsCancellationRequested || selectedConversationId != chatId || closed) return;
                    overrideWallpaperPhoto = AttachmentBitmap.Create(decoded);
                }
                overrideWallpaperKind = choice.Kind;
                overrideWallpaperChat = chatId;
                PresentChatWallpaper();
            }
            finally
            {
                if (choice?.Image is { } bytes) CryptographicOperations.ZeroMemory(bytes);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or InvalidDataException or InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed && !ct.IsCancellationRequested) ShowLocalError("Couldn’t load this chat’s wallpaper.");
        }
        finally
        {
            if (ReferenceEquals(wallpaperReadCancellation, cancellation)) wallpaperReadCancellation = null;
            cancellation.Dispose();
        }
    }

    private async void ShowChatWallpaperPicker() => await ShowWallpaperPickerAsync(null);

    internal async Task ShowConversationWallpaperPickerAsync(string chatId)
    {
        if (wallpaperRead is { } read) await read;
        if (selectedConversationId == chatId) await ShowWallpaperPickerAsync(chatId);
    }

    private async Task ShowWallpaperPickerAsync(string? chatId)
    {
        if (closed || localVault is not { } vault || PickWallpaperPhotoAsync is not { } pick ||
            fullScreenOverlayScrim.IsVisible || wallpaperWrite is not null) return;
        if (!wallpaperLoaded)
        {
            await (initialWallpaperRead ??= LoadInitialWallpaperAsync(vault));
            if (closed || fullScreenOverlayScrim.IsVisible || wallpaperWrite is not null) return;
            if (chatId is not null && selectedConversationId != chatId) return;
        }
        WallpaperPickerView? picker = null;
        ChatWallpaperPreference? choice;
        try
        {
            var current = chatId is null ? wallpaperKind : overrideWallpaperKind ?? ChatWallpaperKind.Inherit;
            choice = await ShowProfileOverlayAsync<ChatWallpaperPreference?>((accept, dismiss) =>
                picker = new WallpaperPickerView(current, chatId is null ? wallpaperPhoto : overrideWallpaperPhoto, theme, pick,
                    accept, dismiss, androidLayout: OperatingSystem.IsAndroid(),
                    inheritedKind: chatId is null ? null : wallpaperKind, inheritedPhoto: wallpaperPhoto));
        }
        finally { picker?.Dispose(); }

        if (choice is null) return;
        try
        {
            if (closed || !ReferenceEquals(localVault, vault) || !this.IsAttachedToVisualTree()) return;
            wallpaperWrite = SaveChatWallpaperAsync(vault, choice, chatId);
            await wallpaperWrite;
        }
        finally
        {
            wallpaperWrite = null;
            if (choice.Image is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<bool> SaveChatWallpaperAsync(EncryptedVault vault, ChatWallpaperPreference choice, string? chatId)
    {
        WriteableBitmap? newPhoto = null;
        try
        {
            if (chatId is not null)
            {
                bool saved = await Task.Run(() => vault.SaveChatWallpaperOverride(chatId, choice));
                if (!saved && !closed) ShowLocalError("This chat is no longer available.");
                if (saved && !closed && selectedConversationId == chatId) RefreshConversationWallpaper();
                return saved;
            }
            if (choice.Image is { } bytes)
            {
                using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, CancellationToken.None, 1600));
                if (closed) return false;
                newPhoto = AttachmentBitmap.Create(decoded);
            }
            await Task.Run(() => vault.SaveChatWallpaper(choice));
            if (closed || !ReferenceEquals(localVault, vault)) return true;
            chatPane.SetChatWallpaper(null, 0);
            if (wallpaperPhoto is { } prior) AttachmentBitmap.ClearAndDispose(prior);
            wallpaperPhoto = newPhoto;
            newPhoto = null;
            wallpaperKind = choice.Kind;
            PresentChatWallpaper();
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or
            ArgumentException or Microsoft.Data.Sqlite.SqliteException)
        {
            if (!closed) ShowLocalError("Couldn’t save the chat wallpaper.");
            return false;
        }
        finally
        {
            if (newPhoto is not null) AttachmentBitmap.ClearAndDispose(newPhoto);
        }
    }
}
