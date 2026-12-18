using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private MessageDetails? ReadMessageDetails(string chatId, string eventId) =>
        localVault?.ReadMessageDetails(chatId, eventId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
}
