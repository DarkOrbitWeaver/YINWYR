using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.TextInput;
using Avalonia.Layout;
using Avalonia.Media;
using Yinwyr.Core;

namespace Yinwyr.Views;

// Finds one person by exact username or invite code. The account host does the network work,
// so this only holds what was typed and shows what came back. Closing it stops a running request.
internal sealed class AddFriendView : StackPanel
{
    internal sealed record Person(byte[] AccountId, byte[] Fingerprint, string Handle, FriendTrustState? Trust = null);

    // Each returns a message to show when there is no result. OpenChat closes the sheet itself when it succeeds.
    internal sealed record Actions(
        Func<string, CancellationToken, Task<(Person? Person, string Problem)>> Find,
        Func<Person, CancellationToken, Task<string>> OpenChat,
        Func<CancellationToken, Task<(string? Code, string Problem)>> CreateInvite,
        Action<Person> CompareCodes,
        Func<string, CancellationToken, Task<(bool Ok, string Problem)>>? RevokeInvite = null);

    private readonly Actions actions;
    private readonly TextBox query;
    private readonly Button search;
    private readonly TextBlock status;
    private readonly StackPanel result = new() { Spacing = 10 };
    private readonly StackPanel invite = new() { Spacing = 8 };
    private CancellationTokenSource? running;

    internal AddFriendView(Actions actions)
    {
        this.actions = actions;
        bool touch = OperatingSystem.IsAndroid();
        Spacing = 12;
        query = new TextBox
        {
            PlaceholderText = "Username or invite code", MaxLength = 128, IsUndoEnabled = false, MinHeight = touch ? 48 : 40
        };
        query.Classes.Add("login");
        TextInputOptions.SetShowSuggestions(query, false);
        TextInputOptions.SetAutoCapitalization(query, false);
        TextInputOptions.SetReturnKeyType(query, TextInputReturnKeyType.Search);
        AutomationProperties.SetName(query, "Username or invite code");
        // TextChanged comes a moment later and would clear a quick answer.
        query.PropertyChanged += (_, e) => { if (e.Property == TextBox.TextProperty && running is null) ClearResult(); };
        query.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Search();
        };
        search = new Button { Content = "Search", MinHeight = touch ? 48 : 40, VerticalAlignment = VerticalAlignment.Stretch };
        search.Classes.Add("secondary");
        search.Click += (_, _) => Search();
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 8, Children = { query, search } };
        Grid.SetColumn(search, 1);

        status = Text("");
        status.IsVisible = false;
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        var create = new Button { Content = "Create an invite code", MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) };
        create.Classes.Add("link");
        create.Click += (_, _) => CreateInvite(create);
        invite.Children.Add(create);

        Children.Add(Text("Enter someone's exact username, or paste an invite code they gave you."));
        Children.Add(row);
        Children.Add(status);
        Children.Add(result);
        Children.Add(new Border { Height = 1, Background = Palette.Divider });
        Children.Add(invite);
        DetachedFromVisualTree += (_, _) => running?.Cancel();
    }

    internal void FocusInput() => query.Focus();

    private async void Search()
    {
        string text = (query.Text ?? "").Trim();
        if (running is not null) return;
        ClearResult();
        await RunAsync(search, "Searching\u2026", async ct =>
        {
            var (person, problem) = await actions.Find(text, ct);
            if (ct.IsCancellationRequested) return;
            if (person is not null) ShowPerson(person);
            else
            {
                ShowStatus(problem);
                query.Focus();
            }
        });
    }

    private void ShowPerson(Person person)
    {
        string name = person.Handle.Length > 0 ? "@" + person.Handle : "This person";
        string identity = Convert.ToHexString(person.AccountId);
        var avatar = new Border
        {
            Width = 44, Height = 44, CornerRadius = new CornerRadius(22), Background = AvatarVisual.Background(identity),
            Child = new TextBlock
            {
                Text = AvatarVisual.Initials(null, person.Handle), FontSize = 17, FontWeight = FontWeight.SemiBold,
                Foreground = AvatarVisual.Foreground(identity),
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
            }
        };
        var label = new TextBlock
        {
            Text = name, FontSize = 16, FontWeight = FontWeight.SemiBold, Foreground = Palette.Primary,
            VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis
        };
        var header = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), ColumnSpacing = 12, Children = { avatar, label } };
        Grid.SetColumn(label, 1);
        result.Children.Add(header);

        if (person.Trust == FriendTrustState.Blocked)
        {
            ShowStatus("You blocked this person. Unblock them in Settings, Privacy to message them.");
            return;
        }
        bool changed = person.Trust == FriendTrustState.IdentityChanged;
        if (changed) ShowStatus($"{name} recovered their account, which replaces their devices. Compare your safety codes to message them again.");
        var action = new Button
        {
            Content = changed ? "Compare safety codes" : "Send message", MinHeight = 44,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Center
        };
        action.Classes.Add("primary");
        AutomationProperties.SetName(action, changed ? $"Compare safety codes with {name}" : $"Send a message to {name}");
        if (changed) action.Click += (_, _) => actions.CompareCodes(person);
        else action.Click += (_, _) => OpenChat(person, action);
        result.Children.Add(action);
        UiTextScale.Apply(result, UiTextScale.Current);
        action.Focus();
    }

    private async void OpenChat(Person person, Button action)
    {
        if (running is not null) return;
        ShowStatus("");
        await RunAsync(action, "Opening\u2026", async ct =>
        {
            string problem = await actions.OpenChat(person, ct);
            if (!ct.IsCancellationRequested) ShowStatus(problem);
        });
    }

    private async void CreateInvite(Button create)
    {
        if (running is not null) return;
        await RunAsync(create, "Creating\u2026", async ct =>
        {
            var (code, problem) = await actions.CreateInvite(ct);
            if (ct.IsCancellationRequested) return;
            if (code is null)
            {
                ShowStatus(problem);
                return;
            }
            var field = new TextBox { Text = code, IsReadOnly = true, TextWrapping = TextWrapping.Wrap, IsUndoEnabled = false };
            field.Classes.Add("login");
            AutomationProperties.SetName(field, "Your invite code");
            var copy = new Button { Content = "Copy code", MinHeight = 44 };
            copy.Classes.Add("secondary");
            copy.Click += async (_, _) =>
            {
                if (await ClipboardText.TryCopyAsync(this, code)) copy.Content = "Copied";
                else ShowStatus(ClipboardText.Unavailable);
            };
            var inviteButtons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            inviteButtons.Children.Add(copy);
            if (actions.RevokeInvite is { } revokeInvite)
            {
                var revoke = new Button { Content = "Revoke", MinHeight = 44 };
                revoke.Classes.Add("danger");
                AutomationProperties.SetName(revoke, "Revoke invite code");
                revoke.Click += async (_, _) =>
                {
                    if (running is not null) return;
                    ShowStatus("");
                    await RunAsync(revoke, "Revoking\u2026", async token =>
                    {
                        var (ok, revokeProblem) = await revokeInvite(code, token);
                        if (token.IsCancellationRequested) return;
                        if (!ok)
                        {
                            ShowStatus(string.IsNullOrWhiteSpace(revokeProblem) ? "Couldn't revoke that invite code." : revokeProblem);
                            return;
                        }
                        ResetInviteSection("Invite code revoked.");
                    });
                };
                inviteButtons.Children.Add(revoke);
            }
            invite.Children.Clear();
            invite.Children.Add(Text("Give this code to one person. It works once, for 7 days."));
            invite.Children.Add(field);
            invite.Children.Add(inviteButtons);
            UiTextScale.Apply(invite, UiTextScale.Current);
            copy.Focus();
        });
    }

    private void ResetInviteSection(string? confirmation = null)
    {
        var create = new Button { Content = "Create an invite code", MinHeight = 44, HorizontalAlignment = HorizontalAlignment.Left, Padding = new Thickness(0) };
        create.Classes.Add("link");
        create.Click += (_, _) => CreateInvite(create);
        invite.Children.Clear();
        if (!string.IsNullOrWhiteSpace(confirmation))
            invite.Children.Add(Text(confirmation));
        invite.Children.Add(create);
        UiTextScale.Apply(invite, UiTextScale.Current);
    }

    // One request at a time. The button says what is happening until it ends.
    private async Task RunAsync(Button button, string busy, Func<CancellationToken, Task> action)
    {
        using var cancellation = new CancellationTokenSource();
        running = cancellation;
        object? label = button.Content;
        button.Content = busy;
        button.IsEnabled = false;
        try { await action(cancellation.Token); }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            running = null;
            button.Content = label;
            button.IsEnabled = true;
        }
    }

    private void ClearResult()
    {
        ShowStatus("");
        result.Children.Clear();
    }

    private void ShowStatus(string text)
    {
        status.Text = text;
        status.IsVisible = text.Length > 0;
    }

    private static TextBlock Text(string text) => new()
    {
        Text = text, FontSize = 13.5, LineHeight = 20, Foreground = Palette.Secondary, TextWrapping = TextWrapping.Wrap
    };
}
