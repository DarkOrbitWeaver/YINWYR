using Yinwyr.Core;
using Yinwyr.Views;
using Yinwyr.Core.Messaging;
using SkiaSharp;
using Avalonia.VisualTree;

namespace Yinwyr.Product.Tests;

internal static class PreviewWorkspace
{
    internal static ChatPane CreateAttachmentReview()
    {
        var files = new List<AttachmentDraft>
        {
            new(Guid.NewGuid(), new("Landscape.png", AttachmentKind.Image, 2048), false),
            new(Guid.NewGuid(), new("Night sky.png", AttachmentKind.Image, 2048), false),
            new(Guid.NewGuid(), new("Walk.mov", AttachmentKind.Video, 42000), false),
            new(Guid.NewGuid(), new("Soundtrack.mp3", AttachmentKind.Audio, 80000), false),
            new(Guid.NewGuid(), new("Notes.pdf", AttachmentKind.File, 12000), false)
        };
        var chat = MakeChat("mira", "Mira", []) with { PeerAccountId = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef", AttachmentDrafts = files.ToArray() };
        var pane = new ChatPane();
        pane.SetMessagingAccess(true, false, true);
        pane.LoadConversation(chat, "Unsent draft", null, true);
        for (int i = 0; i < 2; i++)
        {
            using var image = new SKBitmap(320, 200);
            using var canvas = new SKCanvas(image);
            canvas.Clear(i == 0 ? SKColors.DarkSlateGray : SKColors.DarkSlateBlue);
            using var paint = new SKPaint { Color = SKColors.LightGray, IsAntialias = true };
            canvas.DrawCircle(160, 100, 55, paint);
            using var encoded = image.Encode(SKEncodedImageFormat.Png, 90);
            using var thumbnail = AttachmentImageDecoder.DecodeThumbnail(encoded.ToArray(), default);
            var bitmap = AttachmentBitmap.Create(thumbnail);
            if (!pane.SetFileThumbnail(chat.Id, files[i].Id, bitmap)) AttachmentBitmap.ClearAndDispose(bitmap);
        }
        pane.AttachmentRemoveRequested += (_, draft) =>
        {
            files.RemoveAll(f => f.Id == draft.Id);
            chat = chat with { AttachmentDrafts = files.ToArray() };
            pane.LoadConversation(chat, "Unsent draft", null, true);
        };
        pane.AttachmentCaptionRequested += (_, draft, caption) =>
        {
            int index = files.FindIndex(f => f.Id == draft.Id);
            if (index < 0) return;
            files[index] = files[index] with { Info = files[index].Info with { Caption = caption } };
            chat = chat with { AttachmentDrafts = files.ToArray() };
            pane.LoadConversation(chat, "Unsent draft", null, true);
        };
        pane.FilePickerRequested += (_, _) =>
        {
            if (files.Count >= AttachmentDraft.MaxFiles) return;
            files.Add(new(Guid.NewGuid(), new("Another file.txt", AttachmentKind.Text, 500), false));
            chat = chat with { AttachmentDrafts = files.ToArray() };
            pane.LoadConversation(chat, "Unsent draft", null, true);
        };
        pane.ShowMobileAttachmentReview(chat.Id);
        return pane;
    }

    internal static AppShellView Create(bool compactCallBanner = false)
    {
        var chats = new[]
        {
            MakeChat("mira", "Mira", [
                new("m1", "Mira", "Hey! Did you get a chance to look at the new designs?", "14:21", false, false, MessageDeliveryState.Delivered),
                new("m2", "You", "Yes, the monochrome direction looks great.", "14:22", true, false, MessageDeliveryState.Delivered),
                new("m3", "Mira", "I’ll send the remaining notes tomorrow.", "14:23", false, false, MessageDeliveryState.Delivered, Reactions: ["🤍", "🤍"]),
                new("m4", "You", "Perfect. Let’s keep the interface simple and quick.", "14:24", true, false, MessageDeliveryState.Delivered, IsEdited: true),
                new("m5", "Mira", "Agreed! 🌙", "14:25", false, false, MessageDeliveryState.Delivered)]),
            MakeChat("ren", "Ren", [new("r1", "Ren", "Are you free later?", "13:10", false, true, MessageDeliveryState.Delivered)]),
            MakeChat("aya", "Aya", [new("a1", "You", "Thanks for the feedback!", "11:42", true, false, MessageDeliveryState.Sent)]),
            MakeChat("kai", "Kai", [new("k1", "Kai", "See you tomorrow.", "10:09", false, false, MessageDeliveryState.Delivered)])
        };
        var shell = new AppShellView(WorkspaceSnapshot.Empty with
        {
            AccountHandle = "preview",
            AccountDisplayName = "Layout preview",
            Conversations = chats,
            Friends = chats.Select(c => new FriendEntry(c.ContactId, c.DisplayName, c.Handle, c.Initial,
                FriendTrustState.Verified, "Sample fingerprint — not a real identity", null, true)).ToArray()
        }, compactCallBanner);
        shell.SetPreviewMessagingAccess(true);
        shell.SendReactionRequested += (_, chatId, messageId, glyph) =>
        {
            for (int i = 0; i < chats.Length; i++)
            {
                if (chats[i].Id != chatId) continue;
                var messages = chats[i].Messages.ToList();
                int index = messages.FindIndex(m => m.Id == messageId);
                if (index < 0) return;
                var message = messages[index];
                var reactions = (message.Reactions ?? []).ToList();
                if (message.OwnReaction is { } old) reactions.Remove(old);
                if (glyph.Length > 0) reactions.Add(glyph);
                messages[index] = message with
                {
                    OwnReaction = glyph.Length == 0 ? null : glyph,
                    Reactions = reactions
                };
                var updated = chats[i] with { Messages = messages };
                chats[i] = updated;
                if (shell.GetVisualDescendants().OfType<ChatPane>().FirstOrDefault() is { } pane)
                    pane.LoadConversation(updated, pane.CurrentDraft, null,
                        OperatingSystem.IsAndroid() || pane.Bounds.Width < 700);
                return;
            }
        };
        return shell;
    }

    private static ConversationEntry MakeChat(string id, string name, IReadOnlyList<MessageEntry> messages) =>
        new(id, name, id, name[..1], messages.LastOrDefault()?.Body ?? "", "12:30", messages.Count(message => message.IsUnread),
            false, false, false, FriendTrustState.Verified, null, messages, PeerAccountId: Convert.ToHexString(System.Text.Encoding.UTF8.GetBytes(id)).ToLowerInvariant().PadRight(64, '0'));
}
