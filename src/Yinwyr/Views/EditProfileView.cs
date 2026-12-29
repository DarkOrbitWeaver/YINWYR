using System.Security.Cryptography;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Yinwyr.Controls;
using Yinwyr.Core.Storage;

namespace Yinwyr.Views;

// Edit profile screen for photo, display name, username, and visibility.
internal sealed class EditProfileView : UserControl
{
    private readonly string accountId;
    private readonly string initialDisplayName;
    private readonly ProfileVisibility initialVisibility;

    private readonly Func<Task<(string FileName, byte[] Bytes)?>> pickPhotoAsync;
    private readonly Func<byte[], Task<byte[]?>> cropPhotoAsync;
    private readonly Func<ProfileEditResult, Task<string?>> saveAsync;
    private readonly Action<bool> closeRequested;
    private readonly bool canChangeUsername;
    private readonly Func<string, CancellationToken, Task<(string? NewHandle, string? Error)>>? renameUsernameAsync;
    private readonly TextBlock handleText;
    private readonly StackPanel renamePanel;
    private readonly TextBox renameInput;
    private readonly TextBlock renameError;
    private string currentHandle;
    private CancellationTokenSource? renameCts;

    private readonly TextBox nameInput;
    private readonly Border avatarCircle;
    private readonly ContentControl avatarContentHost;
    private readonly TextBlock avatarInitials;
    private readonly Image avatarImageView;
    private readonly Button saveButton;
    private readonly Button changePhotoBtn;
    private readonly Button removePhotoBtn;
    private readonly TextBlock visibilityHint;
    private readonly TextBlock errorNote;
    private readonly Button visEveryoneBtn;
    private readonly Button visContactsBtn;
    private readonly Button visNobodyBtn;

    private ProfileVisibility selectedVisibility;
    private bool avatarChanged;
    private byte[]? stagedAvatarBytes;
    private WriteableBitmap? stagedAvatarBitmap;
    private WriteableBitmap? initialAvatarBitmap;
    private bool busy;
    private bool renameBusy;
    private bool disposed;

    internal bool IsBusy => busy || renameBusy;

    internal sealed record ProfileEditResult(
        string? DisplayName,
        bool AvatarChanged,
        string? AvatarFileName,
        byte[]? AvatarBytes,
        ProfileVisibility Visibility);

    public EditProfileView(
        string accountHandle,
        string accountId,
        string initialDisplayName,
        LocalProfile initialProfile,
        bool isOnline,
        Func<Task<(string FileName, byte[] Bytes)?>> pickPhotoAsync,
        Func<byte[], Task<byte[]?>> cropPhotoAsync,
        Func<ProfileEditResult, Task<string?>> saveAsync,
        Action<bool> closeRequested,
        bool canChangeUsername = false,
        Func<string, CancellationToken, Task<(string? NewHandle, string? Error)>>? renameUsernameAsync = null)
    {
        this.currentHandle = accountHandle;
        this.accountId = accountId;
        this.initialDisplayName = initialDisplayName;
        this.initialVisibility = initialProfile.Visibility;
        this.selectedVisibility = initialProfile.Visibility;
        this.pickPhotoAsync = pickPhotoAsync;
        this.cropPhotoAsync = cropPhotoAsync;
        this.saveAsync = saveAsync;
        this.closeRequested = closeRequested;
        this.canChangeUsername = canChangeUsername;
        this.renameUsernameAsync = renameUsernameAsync;

        bool isAndroid = OperatingSystem.IsAndroid();
        Background = isAndroid ? Palette.Canvas : Palette.Panel;

        if (initialProfile.AvatarImage is { Length: > 0 } existingBytes)
        {
            try
            {
                using var decoded = AttachmentImageDecoder.DecodeThumbnail(existingBytes, CancellationToken.None, 256);
                initialAvatarBitmap = AttachmentBitmap.Create(decoded);
            }
            catch { initialAvatarBitmap = null; }
        }

        saveButton = new Button
        {
            Content = "Save",
            MinHeight = isAndroid ? 40 : 38,
            MinWidth = isAndroid ? 76 : 104,
            Padding = new Thickness(18, 6),
            HorizontalAlignment = isAndroid ? HorizontalAlignment.Right : HorizontalAlignment.Stretch
        };
        saveButton.Classes.Add("primary");
        AutomationProperties.SetName(saveButton, "Save profile");
        saveButton.Click += async (_, _) => await SubmitSaveAsync();

        Control header;
        if (isAndroid)
        {
            var backBtn = new Button
            {
                Content = Icons.Stroke(Icons.ChevronLeft, 20, Palette.Primary),
                Width = 44,
                Height = 44,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            backBtn.Classes.Add("icon-btn");
            AutomationProperties.SetName(backBtn, "Back");
            backBtn.Click += (_, _) => RequestClose();

            var titleText = new TextBlock
            {
                Text = "Edit profile",
                FontSize = 17,
                FontWeight = FontWeight.SemiBold,
                Foreground = Palette.Primary,
                VerticalAlignment = VerticalAlignment.Center
            };

            var grid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
                ColumnSpacing = 8,
                Margin = new Thickness(12, 10, 14, 10)
            };
            grid.Children.Add(backBtn);
            Grid.SetColumn(titleText, 1);
            grid.Children.Add(titleText);
            Grid.SetColumn(saveButton, 2);
            grid.Children.Add(saveButton);

            header = new Border
            {
                Background = Palette.Chrome,
                BorderBrush = Palette.Divider,
                BorderThickness = new Thickness(0, 0, 0, 1),
                MinHeight = 58,
                Child = grid
            };
        }
        else
        {
            var closeBtn = new Button
            {
                Content = Icons.Stroke(Icons.Close, 16, Palette.Secondary),
                Width = 34,
                Height = 34,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            closeBtn.Classes.Add("icon-btn");
            AutomationProperties.SetName(closeBtn, "Close");
            closeBtn.Click += (_, _) => RequestClose();

            var headerGrid = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,Auto"),
                Children =
                {
                    new TextBlock
                    {
                        Text = "Edit profile",
                        FontSize = 19,
                        FontWeight = FontWeight.SemiBold,
                        Foreground = Palette.Primary,
                        VerticalAlignment = VerticalAlignment.Center
                    },
                    closeBtn
                }
            };
            Grid.SetColumn(closeBtn, 1);
            headerGrid.Margin = new Thickness(0, 0, 0, 8);
            header = headerGrid;
        }

        avatarImageView = new Image { Stretch = Stretch.UniformToFill, IsVisible = false };
        avatarInitials = new TextBlock
        {
            FontSize = 34,
            FontWeight = FontWeight.SemiBold,
            Foreground = AvatarVisual.Foreground(accountId),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        avatarContentHost = new ContentControl
        {
            Content = avatarInitials,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            VerticalContentAlignment = VerticalAlignment.Stretch
        };
        avatarCircle = new Border
        {
            Width = 96,
            Height = 96,
            CornerRadius = new CornerRadius(48),
            Background = AvatarVisual.Background(accountId),
            ClipToBounds = true,
            Child = avatarContentHost
        };

        var penBadge = new Border
        {
            Width = 30,
            Height = 30,
            CornerRadius = new CornerRadius(15),
            Background = Palette.Primary,
            BorderBrush = isAndroid ? Palette.Canvas : Palette.Panel,
            BorderThickness = new Thickness(2.5),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Child = Icons.Stroke(Icons.Edit, 14, Palette.Canvas, 2.1)
        };

        var avatarGrid = new Grid
        {
            Width = 100,
            Height = 100,
            Children = { avatarCircle, penBadge }
        };
        var avatarButton = new Button
        {
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Padding = new Thickness(0),
            Cursor = new Cursor(StandardCursorType.Hand),
            HorizontalAlignment = HorizontalAlignment.Center,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Content = avatarGrid
        };
        AutomationProperties.SetName(avatarButton, "Change profile photo");
        avatarButton.Click += async (_, _) => await ChangePhotoAsync();

        changePhotoBtn = new Button
        {
            Content = "Change photo",
            Padding = new Thickness(12, 5),
            MinHeight = 34,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsEnabled = true
        };
        changePhotoBtn.Classes.Add("secondary");
        AutomationProperties.SetName(changePhotoBtn, "Change photo");
        changePhotoBtn.Click += async (_, _) => await ChangePhotoAsync();

        removePhotoBtn = new Button
        {
            Content = "Remove",
            Padding = new Thickness(12, 5),
            MinHeight = 34,
            HorizontalAlignment = HorizontalAlignment.Center,
            IsVisible = initialAvatarBitmap is not null
        };
        removePhotoBtn.Classes.Add("secondary");
        AutomationProperties.SetName(removePhotoBtn, "Remove photo");
        removePhotoBtn.Click += (_, _) => RemovePhoto();

        handleText = new TextBlock
        {
            Text = "@" + accountHandle,
            FontSize = 13.5,
            Foreground = Palette.Secondary,
            VerticalAlignment = VerticalAlignment.Center
        };

        renameInput = new TextBox
        {
            Text = accountHandle,
            PlaceholderText = "New username",
            MaxLength = 32,
            MinHeight = 40
        };
        renameInput.Classes.Add("login");
        AutomationProperties.SetName(renameInput, "New username");

        renameError = new TextBlock
        {
            Foreground = Palette.ErrorText,
            FontSize = 12.5,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        AutomationProperties.SetLiveSetting(renameError, AutomationLiveSetting.Assertive);

        var applyRenameBtn = new Button
        {
            Content = "Update username",
            MinHeight = 36,
            Padding = new Thickness(14, 6)
        };
        applyRenameBtn.Classes.Add("primary");
        AutomationProperties.SetName(applyRenameBtn, "Update username");
        applyRenameBtn.Click += async (_, _) => await SubmitRenameAsync(applyRenameBtn);

        var cancelRenameBtn = new Button
        {
            Content = "Cancel",
            MinHeight = 36,
            Padding = new Thickness(12, 6)
        };
        cancelRenameBtn.Classes.Add("secondary");
        cancelRenameBtn.Click += (_, _) =>
        {
            if (IsBusy) return;
            renamePanel!.IsVisible = false;
            renameError.IsVisible = false;
        };

        renamePanel = new StackPanel
        {
            Spacing = 8,
            IsVisible = false,
            Children =
            {
                renameInput,
                new TextBlock
                {
                    Text = "3-32 letters, numbers, or underscores. Old names held 30 days.",
                    FontSize = 12,
                    Foreground = Palette.Muted,
                    TextWrapping = TextWrapping.Wrap
                },
                renameError,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    Children = { applyRenameBtn, cancelRenameBtn }
                }
            }
        };

        Control handleHeader;
        if (canChangeUsername && isOnline && renameUsernameAsync is not null)
        {
            var changeHandleBtn = new Button
            {
                Content = "Change",
                Padding = new Thickness(8, 2),
                MinHeight = 28,
                Background = Brushes.Transparent,
                BorderThickness = new Thickness(0),
                Foreground = Palette.Secondary,
                FontSize = 13
            };
            AutomationProperties.SetName(changeHandleBtn, "Change username");
            changeHandleBtn.Click += (_, _) =>
            {
                if (IsBusy) return;
                renameInput.Text = currentHandle;
                renameError.IsVisible = false;
                renamePanel.IsVisible = !renamePanel.IsVisible;
                if (renamePanel.IsVisible) renameInput.Focus();
            };
            handleHeader = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 6,
                HorizontalAlignment = HorizontalAlignment.Center,
                Children = { handleText, changeHandleBtn }
            };
        }
        else
        {
            handleText.HorizontalAlignment = HorizontalAlignment.Center;
            handleHeader = handleText;
        }

        var photoActionsRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { changePhotoBtn, removePhotoBtn }
        };

        var avatarSection = new StackPanel
        {
            Spacing = 10,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = new Thickness(0, isAndroid ? 12 : 4, 0, 8),
            Children =
            {
                avatarButton,
                handleHeader,
                renamePanel,
                photoActionsRow
            }
        };

        nameInput = new TextBox
        {
            Text = initialProfile.DisplayNameOverride ?? initialDisplayName,
            PlaceholderText = "Your name",
            MaxLength = 64,
            MinHeight = isAndroid ? 48 : 44
        };
        nameInput.Classes.Add("login");
        AutomationProperties.SetName(nameInput, "Display name");

        var nameSection = new StackPanel
        {
            Spacing = 7,
            Children =
            {
                new TextBlock
                {
                    Text = "Display name",
                    FontSize = 13,
                    FontWeight = FontWeight.Medium,
                    Foreground = Palette.Secondary
                },
                nameInput
            }
        };

        visEveryoneBtn = CreateSegmentButton("Everyone", "Everyone");
        visContactsBtn = CreateSegmentButton("Friends", "Friends");
        visNobodyBtn = CreateSegmentButton("Nobody", "Nobody");
        visEveryoneBtn.Click += (_, _) => SetVisibility(ProfileVisibility.Everyone);
        visContactsBtn.Click += (_, _) => SetVisibility(ProfileVisibility.ContactsOnly);
        visNobodyBtn.Click += (_, _) => SetVisibility(ProfileVisibility.Nobody);

        visibilityHint = new TextBlock
        {
            FontSize = 12.5,
            Foreground = Palette.Muted,
            TextWrapping = TextWrapping.Wrap
        };

        var segmentBorder = new Border
        {
            Background = Palette.Inset,
            BorderBrush = Palette.Stroke,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(3),
            Child = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*,*"),
                ColumnSpacing = 4,
                Children = { visEveryoneBtn, visContactsBtn, visNobodyBtn }
            }
        };
        Grid.SetColumn(visContactsBtn, 1);
        Grid.SetColumn(visNobodyBtn, 2);

        var visibilitySection = new StackPanel
        {
            Spacing = 7,
            Children =
            {
                new TextBlock
                {
                    Text = "Profile visibility",
                    FontSize = 13,
                    FontWeight = FontWeight.Medium,
                    Foreground = Palette.Secondary
                },
                segmentBorder,
                visibilityHint
            }
        };

        errorNote = new TextBlock
        {
            Foreground = Palette.ErrorText,
            FontSize = 13,
            TextWrapping = TextWrapping.Wrap,
            IsVisible = false
        };
        AutomationProperties.SetLiveSetting(errorNote, AutomationLiveSetting.Assertive);

        var formBody = new StackPanel
        {
            Spacing = 20,
            MaxWidth = 440,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            Margin = isAndroid ? new Thickness(22, 16, 22, 28) : new Thickness(24, 18, 24, 22),
            Children = { avatarSection, nameSection, visibilitySection, errorNote }
        };

        if (isAndroid)
        {
            var root = new Grid { RowDefinitions = new RowDefinitions("Auto,*") };
            root.Children.Add(header);
            var scroll = new ScrollViewer
            {
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = formBody
            };
            Grid.SetRow(scroll, 1);
            root.Children.Add(scroll);
            Content = root;
        }
        else
        {
            var cancelBtn = new Button
            {
                Content = "Cancel",
                MinHeight = 42,
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
            cancelBtn.Classes.Add("secondary");
            cancelBtn.Click += (_, _) => RequestClose();

            var footer = new Grid
            {
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                ColumnSpacing = 10,
                Children = { cancelBtn, saveButton }
            };
            Grid.SetColumn(saveButton, 1);
            formBody.Children.Add(footer);

            var scroller = new ScrollViewer
            {
                HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled,
                VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
                Content = formBody
            };
            var layout = new DockPanel { LastChildFill = true };
            DockPanel.SetDock(header, Dock.Top);
            layout.Children.Add(header);
            layout.Children.Add(scroller);
            Content = layout;
        }

        SetVisibility(selectedVisibility);
        RefreshAvatarPreview();
        KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                RequestClose();
                e.Handled = true;
            }
        };
    }

    private static Button CreateSegmentButton(string label, string automationName)
    {
        var btn = new Button
        {
            Content = label,
            MinHeight = 36,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(8, 4),
            BorderThickness = new Thickness(0),
            Background = Brushes.Transparent,
            Foreground = Palette.Secondary,
            FontSize = 13.5
        };
        AutomationProperties.SetName(btn, automationName);
        return btn;
    }

    private void SetVisibility(ProfileVisibility visibility)
    {
        selectedVisibility = visibility;
        ApplySegmentStyle(visEveryoneBtn, visibility == ProfileVisibility.Everyone);
        ApplySegmentStyle(visContactsBtn, visibility == ProfileVisibility.ContactsOnly);
        ApplySegmentStyle(visNobodyBtn, visibility == ProfileVisibility.Nobody);
        visibilityHint.Text = visibility switch
        {
            ProfileVisibility.Everyone => "Currently shared with verified friends.",
            ProfileVisibility.ContactsOnly => "Shared with verified friends.",
            ProfileVisibility.Nobody => "Contacts may still have earlier copies.",
            _ => ""
        };
    }

    private static void ApplySegmentStyle(Button btn, bool active)
    {
        btn.Background = active ? Palette.Selected : Brushes.Transparent;
        btn.Foreground = active ? Palette.Primary : Palette.Secondary;
        btn.FontWeight = active ? FontWeight.SemiBold : FontWeight.Normal;
    }

    private void RefreshAvatarPreview()
    {
        var bitmap = avatarChanged ? stagedAvatarBitmap : initialAvatarBitmap;
        string name = string.IsNullOrWhiteSpace(nameInput.Text) ? currentHandle : nameInput.Text.Trim();
        avatarInitials.Text = AvatarVisual.Initials(name, currentHandle);
        avatarInitials.Foreground = AvatarVisual.Foreground(accountId);
        avatarCircle.Background = AvatarVisual.Background(accountId);

        if (bitmap is not null)
        {
            avatarImageView.Source = bitmap;
            avatarImageView.IsVisible = true;
            avatarContentHost.Content = avatarImageView;
        }
        else
        {
            avatarImageView.Source = null;
            avatarImageView.IsVisible = false;
            avatarContentHost.Content = avatarInitials;
        }

        changePhotoBtn.Content = bitmap is null ? "Add photo" : "Change photo";
        removePhotoBtn.IsVisible = bitmap is not null;
    }

    private async Task ChangePhotoAsync()
    {
        if (IsBusy || disposed) return;
        busy = true;
        SetEditingEnabled(false);
        changePhotoBtn.Content = "Choosing…";
        errorNote.IsVisible = false;
        byte[]? cropped = null;
        try
        {
            var picked = await pickPhotoAsync();
            if (picked is null || disposed) return;
            cropped = await cropPhotoAsync(picked.Value.Bytes);
            if (cropped is null || cropped.Length == 0 || disposed) return;

            using var decoded = AttachmentImageDecoder.DecodeThumbnail(cropped, CancellationToken.None, 256);
            if (disposed) return;
            if (stagedAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(stagedAvatarBitmap);
            stagedAvatarBitmap = AttachmentBitmap.Create(decoded);
            if (stagedAvatarBytes is not null) CryptographicOperations.ZeroMemory(stagedAvatarBytes);
            stagedAvatarBytes = cropped;
            avatarChanged = true;
            RefreshAvatarPreview();
        }
        catch (LocalProfileException ex)
        {
            if (disposed) return;
            errorNote.Text = ex.Message;
            errorNote.IsVisible = true;
        }
        catch (Exception)
        {
            if (disposed) return;
            errorNote.Text = "Couldn't open that photo. Choose a JPEG, PNG or WebP image.";
            errorNote.IsVisible = true;
        }
        finally
        {
            if (cropped is not null && !ReferenceEquals(stagedAvatarBytes, cropped))
                CryptographicOperations.ZeroMemory(cropped);
            busy = false;
            if (!disposed)
            {
                SetEditingEnabled(true);
                RefreshAvatarPreview();
            }
        }
    }

    private void RemovePhoto()
    {
        if (IsBusy || disposed) return;
        if (stagedAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(stagedAvatarBitmap);
        stagedAvatarBitmap = null;
        if (stagedAvatarBytes is not null) CryptographicOperations.ZeroMemory(stagedAvatarBytes);
        stagedAvatarBytes = null;
        avatarChanged = true;
        RefreshAvatarPreview();
    }

    private async Task SubmitSaveAsync()
    {
        if (IsBusy || disposed) return;
        busy = true;
        saveButton.Content = "Saving…";
        SetEditingEnabled(false);
        errorNote.IsVisible = false;
        string? error;
        try
        {
            string? typed = nameInput.Text?.Trim();
            string? effectiveName = string.IsNullOrWhiteSpace(typed) || string.Equals(typed, currentHandle, StringComparison.OrdinalIgnoreCase)
                ? null
                : typed;
            var result = new ProfileEditResult(
                effectiveName,
                avatarChanged,
                avatarChanged && stagedAvatarBytes is not null ? "avatar.png" : null,
                avatarChanged ? stagedAvatarBytes : null,
                selectedVisibility);
            error = await saveAsync(result);
        }
        finally
        {
            busy = false;
            saveButton.Content = "Save";
            SetEditingEnabled(true);
        }
        if (disposed) return;
        if (string.IsNullOrEmpty(error))
        {
            closeRequested(true);
            return;
        }
        errorNote.Text = error;
        errorNote.IsVisible = true;
    }

    private void SetEditingEnabled(bool enabled)
    {
        saveButton.IsEnabled = enabled;
        nameInput.IsEnabled = enabled;
        changePhotoBtn.IsEnabled = enabled;
        removePhotoBtn.IsEnabled = enabled;
        visEveryoneBtn.IsEnabled = enabled;
        visContactsBtn.IsEnabled = enabled;
        visNobodyBtn.IsEnabled = enabled;
        renamePanel.IsEnabled = enabled;
    }

    private async Task SubmitRenameAsync(Button button)
    {
        if (renameUsernameAsync is null || IsBusy || disposed) return;
        string candidate = (renameInput.Text ?? "").Trim().TrimStart('@');
        if (string.IsNullOrWhiteSpace(candidate)) return;
        renameCts?.Cancel();
        renameCts?.Dispose();
        var cts = new CancellationTokenSource();
        renameCts = cts;
        renameBusy = true;
        object? label = button.Content;
        button.Content = "Updating…";
        button.IsEnabled = false;
        renameInput.IsEnabled = false;
        saveButton.IsEnabled = false;
        renameError.IsVisible = false;
        try
        {
            var (newHandle, err) = await renameUsernameAsync(candidate, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (!string.IsNullOrEmpty(err) || string.IsNullOrWhiteSpace(newHandle))
            {
                renameError.Text = err ?? "Couldn't update username.";
                renameError.IsVisible = true;
                return;
            }
            currentHandle = newHandle;
            handleText.Text = "@" + newHandle;
            RefreshAvatarPreview();
            renamePanel.IsVisible = false;
        }
        finally
        {
            renameBusy = false;
            button.Content = label;
            button.IsEnabled = true;
            renameInput.IsEnabled = true;
            saveButton.IsEnabled = true;
        }
    }

    public void Cleanup()
    {
        if (disposed) return;
        disposed = true;
        renameCts?.Cancel();
        renameCts?.Dispose();
        renameCts = null;
        if (stagedAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(stagedAvatarBitmap);
        if (initialAvatarBitmap is not null) AttachmentBitmap.ClearAndDispose(initialAvatarBitmap);
        if (stagedAvatarBytes is not null) CryptographicOperations.ZeroMemory(stagedAvatarBytes);
        stagedAvatarBitmap = null;
        initialAvatarBitmap = null;
        stagedAvatarBytes = null;
    }

    private void RequestClose()
    {
        if (IsBusy || disposed) return;
        closeRequested(false);
    }
}
