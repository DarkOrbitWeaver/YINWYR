using System.Security.Cryptography;
using Yinwyr.Core.Media;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Identity;

public sealed partial class AccountLifecycle
{
    public Task<AttachmentDraft> StageDirectStickerAsync(string chatId, Guid stickerId, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            await Task.Run(() => vault.StageLocalSticker(group, chatId, stickerId, token), token).ConfigureAwait(false);
            return vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault()
                ?? throw new InvalidOperationException("The sticker draft was not saved.");
        }, ct);

    public Task<AttachmentDraft> StageDirectVoiceNoteAsync(string chatId, VoiceNotePcm note, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            await Task.Run(() => vault.StageVoiceAttachment(group, chatId, note, token), token).ConfigureAwait(false);
            return vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault()
                ?? throw new InvalidOperationException("The voice note draft was not saved.");
        }, ct);

    // The caller owns and clears the returned plaintext after local review.
    public Task<byte[]> OpenDirectVoiceDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Voice, ct);

    public Task<byte[]> OpenDirectStickerDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Sticker, ct);

    public Task<byte[]> OpenDirectImageDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Image, ct);

    public Task<byte[]> OpenDirectVideoDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Video, ct);

    public Task<byte[]> OpenDirectAudioDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Audio, ct);

    private Task<byte[]> OpenDirectMediaDraftAsync(string chatId, Guid id, AttachmentKind kind, CancellationToken ct) =>
        RunAsync(token => Task.Run(() =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            var draft = vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault(d => d.Id == id);
            if (draft?.Info.Kind != kind)
                throw new InvalidOperationException("The media draft changed.");
            using var staged = vault.ReadStagedAttachmentForTransfer(group, id, token);
            return AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext, token);
        }, token), ct);

    public Task<SendOutcome> ForwardDirectAttachmentAsync(byte[] peerAccountId, string chatId, string sourceChatId,
        string sourceEventId, AttachmentInfo reviewedInfo, IProgress<AttachmentProgress>? progress = null, CancellationToken ct = default)
    {
        byte[] peer = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            var (group, _, _) = await PrepareDirectSendAsync(peer, chatId, token).ConfigureAwait(false);
            async Task<DirectSendAuthority> Refresh(CancellationToken inner)
            {
                var (currentGroup, own, contact) = await PrepareDirectSendAsync(peer, chatId, inner).ConfigureAwait(false);
                if (!currentGroup.AsSpan().SequenceEqual(group)) throw new InvalidOperationException("The conversation changed.");
                return new DirectSendAuthority(own.Chain, contact.Chain, own.Freshness, contact.Freshness);
            }
            return await new MessagingEngine(vault, wire).ForwardAttachmentAsync(chatId, group, peer, sourceChatId,
                DirectAttachmentGroup(sourceChatId), sourceEventId, reviewedInfo, Refresh, token, progress: progress).ConfigureAwait(false);
        }, ct);
    }

    public Task<AttachmentDraft> StageDirectTextDraftAsync(string chatId, string draft, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            await Task.Run(() => vault.StageTextAttachment(group, draft, token, chatId), token).ConfigureAwait(false);
            return vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault()
                ?? throw new InvalidOperationException("The attachment draft was not saved.");
        }, ct);

    public Task<AttachmentDraft> StageDirectPastedTextAsync(string chatId, string text, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            Guid id = await Task.Run(() => vault.StagePastedTextAttachment(group, chatId, text, token), token).ConfigureAwait(false);
            return vault.ReadAttachmentDrafts(chatId, group).Single(d => d.Id == id);
        }, ct);

    public Task<byte[]> OpenDirectPastedTextAsync(string chatId, Guid id, CancellationToken ct = default) =>
        RunAsync(token => Task.Run(() =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            var draft = vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault(d => d.Id == id);
            if (draft is not { IsPastedText: true, Info.Kind: AttachmentKind.Text })
                throw new InvalidOperationException("The pasted text draft changed.");
            using var staged = vault.ReadStagedAttachmentForTransfer(group, id, token);
            return AttachmentManifest.Open(staged.Manifest, group, staged.Ciphertext, token);
        }, token), ct);

    public Task<byte[]> OpenDirectTextDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        OpenDirectMediaDraftAsync(chatId, id, AttachmentKind.Text, ct);

    public Task<AttachmentDraft> StageDirectFileAsync(string chatId, string name, Stream source, CancellationToken ct = default, string? caption = null) =>
        RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            Guid id;
            if (!vault.ReadPrivacyPreferences().CleanMediaMetadata || !AttachmentMetadataCleaner.Supports(name))
            {
                id = await vault.StageFileAttachmentAsync(group, name, source, token, chatId, caption).ConfigureAwait(false);
            }
            else
            {
                byte[] original = await ReadAttachmentForCleaningAsync(source, token).ConfigureAwait(false);
                byte[] cleaned = [];
                try
                {
                    cleaned = await Task.Run(() => AttachmentMetadataCleaner.Clean(name, original, token), token)
                        .ConfigureAwait(false);
                    using var cleanedSource = new MemoryStream(cleaned, writable: false);
                    id = await vault.StageFileAttachmentAsync(group, name, cleanedSource, token, chatId, caption)
                        .ConfigureAwait(false);
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(original);
                    CryptographicOperations.ZeroMemory(cleaned);
                }
            }
            return vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault(d => d.Id == id)
                ?? throw new InvalidOperationException("The attachment draft was not saved.");
        }, ct);

    private static async Task<byte[]> ReadAttachmentForCleaningAsync(Stream source, CancellationToken ct)
    {
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[64 * 1024];
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int remaining = AttachmentDraft.MaxFileBytes + 1 - (int)buffer.Length;
                if (remaining <= 0) throw new InvalidDataException("The file is over 8 MB.");
                int read = await source.ReadAsync(chunk.AsMemory(0, Math.Min(chunk.Length, remaining)), ct)
                    .ConfigureAwait(false);
                if (read == 0) break;
                if (buffer.Length + read > AttachmentDraft.MaxFileBytes)
                    throw new InvalidDataException("The file is over 8 MB.");
                buffer.Write(chunk, 0, read);
            }
            if (buffer.Length == 0) throw new InvalidDataException("The file is empty.");
            return buffer.ToArray();
        }
        finally
        {
            CryptographicOperations.ZeroMemory(chunk);
            if (buffer.TryGetBuffer(out var bytes))
                CryptographicOperations.ZeroMemory(bytes.AsSpan(0, checked((int)buffer.Length)));
        }
    }

    public Task<AttachmentDraft> SetDirectAttachmentCaptionAsync(string chatId, Guid id, string? caption, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            byte[] group = DirectAttachmentGroup(chatId);
            if (!vault.SetAttachmentDraftCaption(chatId, group, id, caption))
                throw new InvalidOperationException("The attachment draft changed.");
            return Task.FromResult(vault.ReadAttachmentDrafts(chatId, group).Single(d => d.Id == id));
        }, ct);

    public Task<bool> DiscardDirectAttachmentDraftAsync(string chatId, Guid id, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(vault.DiscardAttachmentDraft(chatId, DirectAttachmentGroup(chatId), id));
        }, ct);

    private bool HasUpload(string chatId, string eventId) =>
        vault.ReadMessageDetails(chatId, eventId, DateTimeOffset.UtcNow.ToUnixTimeSeconds())?.Upload == UploadState.Available;

    // Deletes the service's encrypted copy of a file this device sent, so nobody can download it any more.
    // Copies already opened, here and on other devices, stay readable.
    public Task<bool> DeleteUploadedAttachmentAsync(string chatId, string eventId, CancellationToken ct = default) =>
        RunAsync(async token =>
        {
            RequireServiceSession();
            if (!HasUpload(chatId, eventId))
                throw new InvalidOperationException("This device has no upload for that message.");
            await DeleteUploadCoreAsync(chatId, eventId, token).ConfigureAwait(false);
            return true;
        }, ct);

    private async Task DeleteUploadCoreAsync(string chatId, string eventId, CancellationToken ct)
    {
        byte[] id = vault.DescribeMessageAttachment(chatId, eventId, DirectAttachmentGroup(chatId)).Id;
        try { await wire.DeleteAttachmentAsync(id, ct).ConfigureAwait(false); }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound) { /* Already dropped by the service. */ }
        vault.MarkUploadDeleted(eventId);
    }

    public Task BindDirectDraftAlbumAsync(string chatId, IReadOnlyList<Guid> selected, CancellationToken ct = default)
    {
        Guid[] ids = selected.ToArray();
        return RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            vault.BindDraftAlbum(chatId, DirectAttachmentGroup(chatId), ids);
            return Task.FromResult(true);
        }, ct);
    }

    public Task<SendOutcome> SendDirectAttachmentAsync(byte[] peerAccountId, string chatId, Guid id,
        string? originalDraft, IProgress<AttachmentProgress>? progress = null, CancellationToken ct = default,
        long draftRevision = 0)
    {
        byte[] peer = peerAccountId.ToArray();
        return RunAsync(async token =>
        {
            byte[] group = DirectAttachmentGroup(chatId);
            var pending = vault.LoadPendingAttachmentSends(chatId: chatId, peerAccountId: peer, includeFailed: false)
                .FirstOrDefault(intent => intent.AttachmentId == id);
            var draft = vault.ReadAttachmentDrafts(chatId, group).SingleOrDefault(d => d.Id == id);
            if (pending is null && (draft is null || draft.IsTextDraft != (originalDraft is not null)))
                throw new InvalidOperationException("The attachment draft changed.");
            if (pending is not null && originalDraft is not null)
                throw new InvalidOperationException("The attachment draft changed.");

            async Task<DirectSendAuthority> Refresh(CancellationToken inner)
            {
                var (currentGroup, own, contact) = await PrepareDirectSendAsync(peer, chatId, inner).ConfigureAwait(false);
                if (!currentGroup.AsSpan().SequenceEqual(group))
                    throw new InvalidOperationException("The conversation changed.");
                return new DirectSendAuthority(own.Chain, contact.Chain, own.Freshness, contact.Freshness);
            }

            try
            {
                return await new MessagingEngine(vault, wire).SendStagedAttachmentAsync(
                    chatId, group, peer, id, originalDraft, Refresh, token, progress: progress,
                    existingEventId: pending?.EventId, eventCreatedAtUnixSeconds: pending?.CreatedAtUnixSeconds,
                    eventLogicalSequence: pending?.LogicalSequence, draftRevision: draftRevision).ConfigureAwait(false);
            }
            catch (Exception ex) when (!token.IsCancellationRequested &&
                (ex is HttpRequestException or IOException or System.Net.WebSockets.WebSocketException or OperationCanceledException or SessionExpiredException))
            {
                // Keep the staged ciphertext and a stable event ID; reconnect uploads and seals it once.
                if (pending is not null && !vault.HasAttachmentDraft(chatId, group, id))
                    return new SendOutcome(pending.EventId, pending.Delivery, pending.Reason);
                if (draft is null || !draft.CanQueueOffline || !vault.HasAttachmentDraft(chatId, group, id)) throw;
                return vault.QueuePendingAttachmentSend(peer, chatId, group, id,
                    DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            }
        }, ct);
    }

    public Task<AttachmentInfo> GetDirectAttachmentInfoAsync(string chatId, string eventId, CancellationToken ct = default) =>
        RunAsync(token =>
        {
            token.ThrowIfCancellationRequested();
            return Task.FromResult(vault.ReadMessageAttachmentInfo(chatId, eventId, DirectAttachmentGroup(chatId)));
        }, ct);

    // The caller owns the returned plaintext and must clear it after viewing or exporting.
    public Task<byte[]> OpenDirectAttachmentAsync(string chatId, string eventId, CancellationToken ct = default,
        IProgress<AttachmentProgress>? progress = null) =>
        RunAsync(token => new MessagingEngine(vault, wire).OpenAttachmentAsync(
            chatId, eventId, DirectAttachmentGroup(chatId), token, progress), ct);

    private static byte[] DirectAttachmentGroup(string chatId)
    {
        if (chatId.Length != 64) throw new ArgumentException("Invalid conversation ID.", nameof(chatId));
        return Convert.FromHexString(chatId);
    }
}
