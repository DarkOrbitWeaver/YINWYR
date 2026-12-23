using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    // Returns what went wrong, or an empty string once the service has deleted the file.
    internal Func<string, string, CancellationToken, Task<string>>? DeleteUpload { get; set; }

    private MessageDetails? ReadMessageDetails(string chatId, string eventId) =>
        localVault?.ReadMessageDetails(chatId, eventId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());

    private void ShowDeleteUpload(ConversationEntry chat, MessageEntry message)
    {
        if (closed || DeleteUpload is not { } deleteUpload) return;
        var status = new TextBlock { FontSize = 13.5, Foreground = Palette.WarningText, TextWrapping = TextWrapping.Wrap, IsVisible = false };
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var body = new StackPanel
        {
            Spacing = 10,
            Children =
            {
                new TextBlock
                {
                    Text = "Nobody will be able to download it any more. The message and copies people already opened stay.",
                    FontSize = 13.5, LineHeight = 19, Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap
                },
                status
            }
        };
        var cancellation = new CancellationTokenSource();
        body.DetachedFromVisualTree += (_, _) => cancellation.Cancel();
        var cancel = new Button { Content = "Cancel" };
        cancel.Classes.Add("secondary");
        cancel.Click += (_, _) => CloseSheet();
        var delete = new Button { Content = "Delete file" };
        delete.Classes.Add("danger");
        delete.Click += async (_, _) =>
        {
            delete.IsEnabled = false;
            delete.Content = "Deleting\u2026";
            status.IsVisible = false;
            string problem = await deleteUpload(chat.Id, message.Id, cancellation.Token);
            if (closed || !sheetBody.Children.Contains(body)) return;
            if (problem.Length == 0)
            {
                CloseSheet();
                chatPane.RefreshMessageInfo(message);
                return;
            }
            status.Text = problem;
            status.IsVisible = true;
            delete.Content = "Try again";
            delete.IsEnabled = true;
        };
        ShowSheet("Delete the uploaded file?", body, cancel, delete);
    }
}
