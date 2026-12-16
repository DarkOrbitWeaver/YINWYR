using Yinwyr.Core;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static class PreviewWorkspace
{
    internal static AppShellView Create()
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
            Friends = chats.Select(c => new FriendEntry(c.Id, c.DisplayName, c.Handle, c.Initial,
                FriendTrustState.Verified, "Sample fingerprint — not a real identity", null, true)).ToArray()
        });
        shell.EnableVoicePreview();
        shell.EnableMediaPickerPreview();
        shell.EnableCallPreview();
        return shell;
    }

    private static ConversationEntry MakeChat(string id, string name, IReadOnlyList<MessageEntry> messages) =>
        new(id, name, id, name[..1], messages.LastOrDefault()?.Body ?? "", "12:30", 0,
            false, false, false, FriendTrustState.Verified, null, messages);
}
