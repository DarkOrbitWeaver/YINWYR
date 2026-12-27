using System.Security.Cryptography;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private ChatWallpaperKind wallpaperKind = ChatWallpaperKind.Theme;
    private WriteableBitmap? wallpaperPhoto;
    private Task<bool>? wallpaperWrite;
    private Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>>? pickWallpaperPhoto;
    internal Func<CancellationToken, Task<(string FileName, byte[] Bytes)?>>? PickWallpaperPhotoAsync
    {
        get => pickWallpaperPhoto;
        set
        {
            pickWallpaperPhoto = value;
            settingsPane.SetWallpaperAvailable(value is not null);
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
                ct.ThrowIfCancellationRequested();
                wallpaperPhoto = AttachmentBitmap.Create(decoded);
            }
            wallpaperKind = preference.Kind;
        }
        catch (InvalidDataException)
        {
            wallpaperKind = ChatWallpaperKind.Theme;
        }
        finally
        {
            if (preference.Image is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void PresentChatWallpaper()
    {
        if (localVault is null || closed || !chatPane.IsAttachedToVisualTree()) return;
        chatPane.SetChatWallpaper(ChatWallpaperArtwork.GetImage(wallpaperKind, theme, wallpaperPhoto),
            ChatWallpaperArtwork.Opacity(wallpaperKind, theme));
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
    }

    private async void ShowChatWallpaperPicker()
    {
        if (closed || localVault is not { } vault || PickWallpaperPhotoAsync is not { } pick ||
            fullScreenOverlayScrim.IsVisible || wallpaperWrite is not null) return;
        WallpaperPickerView? picker = null;
        ChatWallpaperPreference? choice;
        try
        {
            choice = await ShowProfileOverlayAsync<ChatWallpaperPreference?>((accept, dismiss) =>
                picker = new WallpaperPickerView(wallpaperKind, wallpaperPhoto, theme, pick, accept, dismiss,
                    androidLayout: OperatingSystem.IsAndroid()));
        }
        finally { picker?.Dispose(); }

        if (choice is null) return;
        try
        {
            if (closed || !ReferenceEquals(localVault, vault) || !this.IsAttachedToVisualTree()) return;
            wallpaperWrite = SaveChatWallpaperAsync(vault, choice);
            await wallpaperWrite;
        }
        finally
        {
            wallpaperWrite = null;
            if (choice.Image is { } bytes) CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private async Task<bool> SaveChatWallpaperAsync(EncryptedVault vault, ChatWallpaperPreference choice)
    {
        WriteableBitmap? newPhoto = null;
        try
        {
            if (choice.Image is { } bytes)
            {
                using var decoded = await Task.Run(() => AttachmentImageDecoder.DecodeThumbnail(bytes, CancellationToken.None, 1600));
                if (closed) return false;
                newPhoto = AttachmentBitmap.Create(decoded);
            }
            await Task.Run(() => vault.SaveChatWallpaper(choice));
            if (closed || !ReferenceEquals(localVault, vault)) return true;
            ClearWallpaperPhoto();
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
