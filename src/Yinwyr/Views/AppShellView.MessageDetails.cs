using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private (string ChatId, string EventId)? detailsTarget;
    private StackPanel? detailsBody;
    private Button? detailsSave;

    private void ClearOpenMessageDetails()
    {
        detailsTarget = null;
        detailsBody = null;
        detailsSave = null;
    }

    private void ShowMessageDetailsSheet(MessageEntry message)
    {
        var body = new StackPanel { Spacing = 8 };
        var close = new Button { Content = "Close" };
        close.Classes.Add("primary");
        close.Click += (_, _) => CloseSheet();
        if (localVault is null || selectedConversationId is not { } chatId)
        {
            body.Children.Add(DetailLine("Author", message.IsOwn ? "You" : message.Author));
            body.Children.Add(DetailLine("Message time", $"{message.DateGroup}, {message.Timestamp}"));
            body.Children.Add(DetailLine("Status", ChatPane.DeliveryLabel(message)));
            ShowSheet("Message info", body, close);
            return;
        }

        var save = new Button { IsVisible = false };
        save.Classes.Add("secondary");
        save.Click += (_, _) =>
        {
            if (workspaceBusy || localVault is not { } vault || detailsTarget is not { } target) return;
            try
            {
                var info = vault.ReadMessageDetails(target.ChatId, target.EventId, DateTimeOffset.UtcNow.ToUnixTimeSeconds());
                var chat = conversations.FirstOrDefault(c => c.Id == target.ChatId);
                if (info is not { CanSave: true } || chat is null) { RefreshOpenMessageDetails(); return; }
                CloseSheet();
                SetMessageSaved(chat, message with { CanSave = true, IsSaved = info.IsSaved }, !info.IsSaved);
            }
            catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
            { ShowLocalError("Couldn’t verify this message."); }
        };
        ShowSheet("Message info", body, close, save);
        detailsTarget = (chatId, message.Id);
        detailsBody = body;
        detailsSave = save;
        RefreshOpenMessageDetails();
    }

    private void RefreshOpenMessageDetails()
    {
        if (detailsTarget is not { } target || detailsBody is not { } body || detailsSave is not { } save || localVault is not { } vault) return;
        body.Children.Clear();
        save.IsVisible = false;
        MessageDetails? info;
        try { info = vault.ReadMessageDetails(target.ChatId, target.EventId, DateTimeOffset.UtcNow.ToUnixTimeSeconds()); }
        catch (Exception ex) when (ex is InvalidOperationException or Microsoft.Data.Sqlite.SqliteException)
        {
            body.Children.Add(new TextBlock { Text = "Couldn’t verify this message.", Foreground = SecondaryBrush });
            return;
        }
        if (info is null)
        {
            body.Children.Add(new TextBlock { Text = "This message is no longer available on this device.",
                Foreground = SecondaryBrush, TextWrapping = TextWrapping.Wrap });
            return;
        }
        body.Children.Add(DetailLine("Author", info.IsOwn ? "You" : info.Author));
        body.Children.Add(DetailLine("Message time", LocalMessageTime(info.CreatedAt)));
        body.Children.Add(DetailLine("Status", info.IsWithdrawn ? "Withdrawn" : ChatPane.DeliveryLabel(info.IsOwn, info.Delivery)));
        if (!info.IsWithdrawn && info.EditedAt is { } edited) body.Children.Add(DetailLine("Edited", LocalMessageTime(edited)));
        body.Children.Add(DetailLine("Expiry", info.ExpiresAt is { } expires ? LocalMessageTime(expires) : "No expiry"));
        save.Content = info.IsSaved ? "Remove from saved" : "Save on this device";
        save.IsVisible = info.CanSave && !workspaceBusy;
    }

    private static string LocalMessageTime(long seconds)
    {
        try { return DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime().ToString("f", CultureInfo.CurrentCulture); }
        catch (ArgumentOutOfRangeException) { return "Time unavailable"; }
    }
}
