using System.Security.Cryptography;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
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
        });
    }

    private void RequestLocalProfileAvatar()
    {
        if (!CanUseWorkspace()) return;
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
