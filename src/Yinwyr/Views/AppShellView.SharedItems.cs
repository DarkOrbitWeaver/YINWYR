using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Yinwyr.Controls;
using Yinwyr.Core;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Views;

public sealed partial class AppShellView
{
    private void OpenSharedItems(string chatId)
    {
        if (!inspectorOpen || sheetScrim.IsVisible || sharedScrim.IsVisible || localVault is not { } vault ||
            !conversations.Any(chat => chat.Id == chatId)) return;

        sharedOpener = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement() as Control;
        var shared = new SharedAttachmentsView(
            (filter, offset, count, ct) => vault.ReadSharedItems(chatId, filter, offset, count, ct),
            showHeader: false);
        shared.OpenRequested += item => OpenAttachmentItem(chatId, item.EventId, item.Info);
        shared.DownloadRequested += item =>
        {
            if (!workspaceBusy && serviceAuthenticated && AccountAvailability.CanSendAttachments)
                AttachmentDownloadRequested?.Invoke(chatId, [item.EventId]);
        };
        shared.LinkRequested += link => ShowLinkReview([link]);

        var back = new Button { Content = Icons.Stroke(Icons.ChevronLeft, 18, SecondaryBrush) };
        back.Classes.Add("icon-btn");
        AutomationProperties.SetName(back, "Back to contact details");
        ToolTip.SetTip(back, "Back");
        back.Click += (_, _) => CloseSharedItems();
        var header = new StackPanel
        {
            Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12, 8),
            Children = { back, new TextBlock { Text = "Shared items", FontSize = 19,
                FontWeight = Avalonia.Media.FontWeight.SemiBold, Foreground = PrimaryBrush,
                VerticalAlignment = VerticalAlignment.Center } }
        };
        var scroll = new ScrollViewer
        {
            HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
            Content = shared, Padding = new Thickness(16, 8, 16, 16)
        };
        var layout = new Grid { RowDefinitions = new RowDefinitions("Auto,*"), Children = { header, scroll } };
        Grid.SetRow(scroll, 1);
        sharedCard.Child = layout;
        UiTextScale.Apply(sharedCard, textScale);
        sharedScrim.IsVisible = true;
        profileScrim.IsEnabled = false;
        Dispatcher.UIThread.Post(() => back.Focus());
    }

    private void CloseSharedItems()
    {
        if (!sharedScrim.IsVisible) return;
        ClearSharedItems();
        profileScrim.IsEnabled = !sheetScrim.IsVisible;
        var opener = sharedOpener;
        sharedOpener = null;
        if (opener is not null) Dispatcher.UIThread.Post(() => opener.Focus());
    }

    private void ClearSharedItems()
    {
        sharedScrim.IsVisible = false;
        sharedCard.Child = null;
    }
}
