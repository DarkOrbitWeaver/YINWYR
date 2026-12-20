using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AccountHost
{
    private void RequestSaveMessageToSaved(ConversationEntry source, MessageEntry message)
    {
        if (!CanUseWorkspace() || source.IsSelfConversation || !message.CanSave) return;
        BeginWorkspace(async ct =>
        {
            ct.ThrowIfCancellationRequested();
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            try
            {
                if (message.Attachment is not null)
                    await Task.Run(() => vault!.SaveCachedAttachmentCopyToSaved(source.Id, message.Id, now, ct), ct);
                else
                    await Task.Run(() => vault!.SaveTextCopyToSaved(source.Id, message.Id, now), ct);
            }
            catch (InvalidOperationException ex) when (ex.Message.StartsWith("Download this attachment", StringComparison.Ordinal))
            {
                shell?.ShowOperationError(ex.Message);
                return;
            }
            catch (InvalidOperationException)
            {
                shell?.ShowOperationError("Couldn’t save this message. It may no longer be available.");
                return;
            }
            ct.ThrowIfCancellationRequested();
            await shell!.RefreshLocalWorkspaceAsync();
            shell.ShowOperationError("Saved to Saved messages.");
        });
    }
}
