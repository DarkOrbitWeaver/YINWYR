using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Yinwyr.Core;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestEditProfile()
    {
        if (!CanUseWorkspace() || shell is null || vault is null) return;
        var activeShell = shell;
        var activeVault = vault;
        var snap = activeShell.CurrentSnapshot;
        if (string.IsNullOrWhiteSpace(snap.AccountHandle)) return;

        bool isOnline = activeShell.CurrentSnapshot.IsOnline && !signInNeeded && !deviceRemoved;
        bool isApproving = snap.Devices.Any(d => d.IsCurrentDevice && d.IsApprovingDevice);

        _ = OpenEditProfileAsync(activeShell, activeVault, snap, isOnline, isApproving);
    }

    private async Task OpenEditProfileAsync(
        AppShellView activeShell,
        EncryptedVault activeVault,
        WorkspaceSnapshot snap,
        bool isOnline,
        bool isApproving)
    {
        LocalProfile currentProfile;
        try { currentProfile = await Task.Run(activeVault.ReadLocalProfile); }
        catch (Exception ex) when (ex is InvalidDataException or InvalidOperationException or IOException or Microsoft.Data.Sqlite.SqliteException)
        {
            activeShell.ShowOperationError("Couldn't open your profile right now.");
            return;
        }

        EditProfileView? activeView = null;
        try
        {
            if (IsContentPrivate || !ReferenceEquals(shell, activeShell) || !ReferenceEquals(vault, activeVault)) return;
            bool saved = await activeShell.ShowProfileOverlayAsync<bool>((onDone, _) =>
            {
                string accountHandle = snap.AccountHandle;
                activeView = new EditProfileView(
                    accountHandle,
                    snap.AccountId ?? accountHandle,
                    string.IsNullOrWhiteSpace(snap.AccountDisplayName) ? accountHandle : snap.AccountDisplayName,
                    currentProfile,
                    isOnline,
                    pickPhotoAsync: async () => await PickProfilePhotoForCropAsync(),
                    cropPhotoAsync: async bytes => await AvatarCropView.ShowAsync(
                        activeShell,
                        bytes,
                        OperatingSystem.IsAndroid() ? builder => activeShell.ShowProfileOverlayAsync<byte[]?>(builder) : null),
                    saveAsync: async edit => await CommitProfileEditAsync(activeVault, edit),
                    closeRequested: onDone,
                    canChangeUsername: isApproving && !signInNeeded && lifecycle is not null,
                    renameUsernameAsync: async (newHandle, ct) => await CommitUsernameRenameAsync(newHandle, ct));
                return activeView;
            }, canDismiss: () => activeView?.IsBusy != true);
            if (saved && !IsContentPrivate && ReferenceEquals(shell, activeShell) && ReferenceEquals(vault, activeVault))
                activeShell.ShowOperationStatus("Profile saved on this device.");
        }
        finally
        {
            activeView?.Cleanup();
            if (currentProfile.AvatarImage is { } img) CryptographicOperations.ZeroMemory(img);
        }
    }

    private async Task<(string FileName, byte[] Bytes)?> PickProfilePhotoForCropAsync()
    {
        if (await PickLocalPhotoAsync("Choose a profile photo", CancellationToken.None) is not { } photo) return null;
        try
        {
            byte[] cleaned = await Task.Run(() => AttachmentMetadataCleaner.Clean(photo.FileName, photo.Bytes));
            return ("avatar.png", cleaned);
        }
        catch (InvalidDataException)
        {
            throw new LocalProfileException("That profile photo could not be read. Choose a valid JPEG, PNG or WebP photo.");
        }
        finally { CryptographicOperations.ZeroMemory(photo.Bytes); }
    }

    private async Task<(string FileName, byte[] Bytes)?> PickLocalPhotoAsync(string title, CancellationToken ct)
    {
        if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
            throw new InvalidOperationException("A local file picker is unavailable.");
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            FileTypeFilter =
            [
                new FilePickerFileType("JPEG, PNG or WebP photos")
                {
                    Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"]
                }
            ]
        });
        try
        {
            ct.ThrowIfCancellationRequested();
            if (files.Count == 0) return null;
            var file = files[0];
            RequireScopedSource(file);
            if (!AttachmentMetadataCleaner.Supports(file.Name))
                throw new LocalProfileException("Choose a JPEG, PNG or WebP photo.");
            await using var source = await file.OpenReadAsync();
            return (file.Name, await ReadProfilePhotoAsync(source, ct));
        }
        finally
        {
            DisposeDocumentFiles(files);
        }
    }

    private async Task<string?> CommitProfileEditAsync(EncryptedVault activeVault, EditProfileView.ProfileEditResult edit)
    {
        if (!CanUseWorkspace() || !ReferenceEquals(vault, activeVault))
            return "Workspace is unavailable.";
        try
        {
            await Task.Run(() =>
            {
                byte[]? thumbnail = null;
                try
                {
                    if (edit.AvatarChanged && edit.AvatarBytes is { Length: > 0 } rawAvatar)
                    {
                        using var decoded = AttachmentImageDecoder.DecodeThumbnail(rawAvatar, CancellationToken.None, 256);
                        if (rawAvatar.Length > EncryptedVault.MaxSyncedAvatarBytes)
                            thumbnail = ProfileAvatarCompressor.CompressForSync(rawAvatar);
                    }
                    activeVault.SetLocalProfileBatch(edit.DisplayName, edit.AvatarChanged, edit.AvatarFileName,
                        edit.AvatarBytes, edit.Visibility, thumbnail);
                }
                finally
                {
                    if (thumbnail is not null) CryptographicOperations.ZeroMemory(thumbnail);
                }
            });

            var updated = await Task.Run(activeVault.ReadLocalProfile);
            if (!IsContentPrivate && ReferenceEquals(vault, activeVault) && shell is { } activeShell)
            {
                activeShell.SetLocalProfile(updated);
                activeShell.RefreshAccountSummary();
                RequestPendingSends();
            }
            else if (updated.AvatarImage is { } image) CryptographicOperations.ZeroMemory(image);
            return null;
        }
        catch (LocalProfileException ex) { return ex.Message; }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or Microsoft.Data.Sqlite.SqliteException)
        {
            return "Couldn't save profile changes. Try again.";
        }
    }

    private async Task<(string? NewHandle, string? Error)> CommitUsernameRenameAsync(string rawHandle, CancellationToken ct)
    {
        if (!CanUseWorkspace() || lifecycle is null || vault is null)
            return (null, "Sign in on your approving device to change your username.");
        Touch();
        try
        {
            string normalized = HandleRules.NormalizeAndValidate(rawHandle);
            if (string.Equals(normalized, vault.ReadAccountHandle(), StringComparison.Ordinal))
                return (normalized, null);
            var updated = await lifecycle.RenameAccountAsync(normalized, AdminProtector(), ct);
            string newHandle = updated.Chain.Handle;
            shell?.RefreshAccountSummary();
            return (newHandle, null);
        }
        catch (ReservedNameException ex) { return (null, ex.Message); }
        catch (ArgumentException) { return (null, "Use 3-32 letters, numbers, or underscores."); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            return (null, "That username is taken or still in its 30-day hold period.");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.TooManyRequests)
        {
            return (null, "Too many username changes. Try again later.");
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or InvalidOperationException or
            CryptographicException or OperationCanceledException or TimeoutException or Microsoft.Data.Sqlite.SqliteException or
            Yinwyr.Core.Platform.DeviceVerificationUnavailableException)
        {
            return (null, DescribeWorkspaceFailure(ex));
        }
    }

    private void RequestLocalProfileDisplayName(string? displayName)
    {
        if (!CanUseWorkspace()) return;
        BeginWorkspace(async ct =>
        {
            var activeVault = vault!;
            await Task.Run(() => activeVault.SetLocalProfileDisplayName(displayName), ct);
            var profile = await Task.Run(activeVault.ReadLocalProfile, ct);
            if (ct.IsCancellationRequested || shell is null)
            {
                if (profile.AvatarImage is { } image) CryptographicOperations.ZeroMemory(image);
                ct.ThrowIfCancellationRequested();
                return;
            }
            shell.SetLocalProfile(profile);
            shell.RefreshAccountSummary();
        });
    }

    private void RequestLocalProfileAvatar()
    {
        if (!CanUseWorkspace()) return;
        if (signInNeeded)
        {
            shell?.ShowOperationError("Connect to change your photo.");
            return;
        }
        BeginWorkspace(async ct =>
        {
            if (TopLevel.GetTopLevel(this)?.StorageProvider is not { } storage)
                throw new InvalidOperationException("A local file picker is unavailable.");
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = "Choose a profile photo",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType("JPEG, PNG or WebP photos")
                    {
                        Patterns = ["*.jpg", "*.jpeg", "*.png", "*.webp"]
                    }
                ]
            });
            try
            {
                if (files.Count == 0) return;
                var file = files[0];
                RequireScopedSource(file);
                await using var source = await file.OpenReadAsync();
                byte[] encoded = await ReadProfilePhotoAsync(source, ct);
                byte[] cleaned = [];
                try
                {
                    cleaned = await Task.Run(() =>
                    {
                        if (!AttachmentMetadataCleaner.Supports(file.Name))
                            throw new LocalProfileException("Choose a JPEG, PNG or WebP photo.");
                        try { return AttachmentMetadataCleaner.Clean(file.Name, encoded, ct); }
                        catch (InvalidDataException)
                        {
                            throw new LocalProfileException("That profile photo could not be read. Choose a valid JPEG, PNG or WebP photo.");
                        }
                    }, ct);
                    if (cleaned.Length > EncryptedVault.MaxLocalProfileAvatarBytes)
                        throw new LocalProfileException("The cleaned profile photo must be no larger than 1 MB.");
                    using var decoded = await Task.Run(() =>
                    {
                        try { return AttachmentImageDecoder.DecodeThumbnail(cleaned, ct, 256, file.Name); }
                        catch (InvalidDataException)
                        {
                            throw new LocalProfileException("That profile photo could not be read. Choose a valid JPEG, PNG or WebP photo.");
                        }
                    }, ct);
                    ct.ThrowIfCancellationRequested();
                    var activeVault = vault!;
                    await Task.Run(() => activeVault.SetLocalProfileAvatar(file.Name, cleaned), ct);
                    var profile = await Task.Run(activeVault.ReadLocalProfile, ct);
                    if (ct.IsCancellationRequested || shell is null)
                    {
                        if (profile.AvatarImage is { } image) CryptographicOperations.ZeroMemory(image);
                        ct.ThrowIfCancellationRequested();
                        return;
                    }
                    shell.SetLocalProfile(profile);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(encoded);
                    CryptographicOperations.ZeroMemory(cleaned);
                }
            }
            finally
            {
                DisposeDocumentFiles(files);
            }
        });
    }

    private void RequestLocalProfileAvatarRemoval()
    {
        if (!CanUseWorkspace()) return;
        BeginWorkspace(async ct =>
        {
            var activeVault = vault!;
            await Task.Run(() => activeVault.SetLocalProfileAvatar(null, null), ct);
            var profile = await Task.Run(activeVault.ReadLocalProfile, ct);
            if (ct.IsCancellationRequested || shell is null)
            {
                if (profile.AvatarImage is { } image) CryptographicOperations.ZeroMemory(image);
                ct.ThrowIfCancellationRequested();
                return;
            }
            shell.SetLocalProfile(profile);
        });
    }

    private static async Task<byte[]> ReadProfilePhotoAsync(Stream source, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int remaining = AttachmentDraft.MaxFileBytes + 1 - (int)buffer.Length;
                if (remaining <= 0) throw new LocalProfileException("The profile photo is over 8 MB.");
                int read = await source.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), ct);
                if (read == 0) break;
                if (buffer.Length + read > AttachmentDraft.MaxFileBytes)
                    throw new LocalProfileException("The profile photo is over 8 MB.");
                buffer.Write(chunk, 0, read);
            }
            if (buffer.Length == 0) throw new LocalProfileException("The profile photo is empty.");
            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            if (buffer.TryGetBuffer(out var bytes))
                CryptographicOperations.ZeroMemory(bytes.AsSpan(0, checked((int)buffer.Length)));
        }
    }
}
