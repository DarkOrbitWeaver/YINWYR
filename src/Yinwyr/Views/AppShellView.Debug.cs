#if DEBUG
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    internal ChatPane DebugChatPane => chatPane;

    internal void DebugUpdateCallDiagnostics(int transmitFrames, int receiveFrames, int decryptFailures)
    {
        if (callBanner.IsVisible)
            callStatus.Text = $"{callStatusBase} tx={transmitFrames} rx={receiveFrames} fail={decryptFailures}";
    }

    internal void DebugSelectRoute(AppRoute next) => Navigate(next);

    internal bool DebugOpenConversationWith(string handle)
    {
        var match = conversations.FirstOrDefault(c =>
            string.Equals(c.DisplayName, handle, StringComparison.OrdinalIgnoreCase) ||
            string.Equals(c.Handle, handle, StringComparison.OrdinalIgnoreCase));
        if (match is null) return false;
        OpenConversation(match.Id, focusComposer: false);
        return true;
    }
}
#endif
