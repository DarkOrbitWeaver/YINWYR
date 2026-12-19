#if DEBUG
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Yinwyr.Core;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Messaging;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

internal sealed record DevLaunchOptions(
    bool Enabled,
    string DevRoot,
    Uri Endpoint,
    Uri ServiceOrigin,
    string? StagingAccessKey,
    string Profile,
    bool SeedDemo,
    bool SeedOnly,
    bool AutoUnlock,
    string? AuditCaptureDir);

internal static class DebugDevHarness
{
    public static DevLaunchOptions ParseArgs(string[] args)
    {
        bool dev = string.Equals(Environment.GetEnvironmentVariable("YINWYR_DEV"), "1", StringComparison.Ordinal);
        string profile = Environment.GetEnvironmentVariable("YINWYR_DEV_PROFILE") ?? "demo";
        string endpointText = Environment.GetEnvironmentVariable("YINWYR_DEV_ENDPOINT") ?? LocalWorkerProfile.LoopbackEndpoint.AbsoluteUri;
        string? stagingUrl = Environment.GetEnvironmentVariable("YINWYR_STAGING_URL");
        string? stagingKey = Environment.GetEnvironmentVariable("YINWYR_STAGING_KEY")?.Trim();
        if (!string.IsNullOrWhiteSpace(stagingUrl)) endpointText = stagingUrl;
        string? auditDir = null;
        bool seedDemo = false;
        bool seedOnly = false;
        bool autoUnlock = true;

        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--dev": dev = true; break;
                case "--seed-demo": dev = true; seedDemo = true; break;
                case "--seed-only": dev = true; seedDemo = true; seedOnly = true; break;
                case "--no-auto-unlock": autoUnlock = false; break;
                case "--profile" when i + 1 < args.Length:
                    dev = true; profile = args[++i]; break;
                case "--endpoint" when i + 1 < args.Length:
                    dev = true; endpointText = args[++i]; break;
                case "--audit-live" when i + 1 < args.Length:
                    dev = true; seedDemo = true; auditDir = args[++i]; break;
            }
        }

        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint))
            throw new InvalidOperationException("Dev endpoint must be an absolute URI.");

        Uri serviceOrigin;
        string? accessKey = null;
        bool staging = !string.IsNullOrWhiteSpace(stagingUrl) || !string.IsNullOrWhiteSpace(stagingKey);
        if (staging)
        {
            if (string.IsNullOrWhiteSpace(stagingKey) || stagingKey.Length != 64 ||
                stagingKey.Any(c => !Uri.IsHexDigit(c)))
                throw new InvalidOperationException("Staging dev needs a 64-hex YINWYR_STAGING_KEY.");
            if (endpoint.Scheme != Uri.UriSchemeHttps || endpoint.Port != 443 || endpoint.AbsolutePath != "/" ||
                endpoint.Query.Length != 0 || endpoint.Fragment.Length != 0 || endpoint.UserInfo.Length != 0 ||
                endpoint.IsLoopback)
                throw new InvalidOperationException("Staging dev endpoint must be an HTTPS origin.");
            serviceOrigin = endpoint;
            accessKey = stagingKey;
        }
        else
        {
            if (!endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp)
                throw new InvalidOperationException("Dev endpoint must be an HTTP loopback URI.");
            serviceOrigin = LocalWorkerProfile.TestOrigin;
        }

        profile = SanitizeProfile(profile);
        if (auditDir is not null && (profile != "demo" || seedOnly))
            throw new InvalidOperationException("Run the live audit with the demo profile and without --seed-only.");

        return new DevLaunchOptions(dev, ResolveDevRoot(), endpoint, serviceOrigin, accessKey, profile, seedDemo, seedOnly, autoUnlock, auditDir);
    }

    internal static LocalWorkerProfile OpenProfile(DevLaunchOptions options)
    {
        var (seed, publicKey) = LoadOrCreateWitnessKeys(options.DevRoot);
        return new LocalWorkerProfile(Path.Combine(options.DevRoot, "profiles", options.Profile), options.Endpoint, seed, publicKey,
            options.ServiceOrigin, options.StagingAccessKey);
    }

    public static AccountHost.DebugHooks CreateHooks(
        DevLaunchOptions options,
        LocalWorkerProfile profile,
        MainWindow window,
        Func<AccountHost?> getHost)
    {
        if (options.AuditCaptureDir is not { } captureDir)
            return profile.CreateHooks(getHost, options.AutoUnlock);
        bool auditStarted = false;
        return profile.CreateHooks(getHost, options.AutoUnlock, (host, shell) =>
        {
            if (auditStarted) return;
            auditStarted = true;
            _ = RunLiveAuditAsync(options, captureDir, window, host, shell);
        });
    }

    internal static void WriteLog(string devRoot, string line)
    {
        try
        {
            Directory.CreateDirectory(devRoot);
            File.AppendAllText(Path.Combine(devRoot, "harness.log"),
                $"[{DateTimeOffset.UtcNow:HH:mm:ss}] {line}{Environment.NewLine}");
        }
        catch { }
    }

    public static async Task SeedDemoNetworkAsync(DevLaunchOptions options, CancellationToken ct = default)
    {
        Directory.CreateDirectory(options.DevRoot);
        var (witnessSeed, witnessPub) = LoadOrCreateWitnessKeys(options.DevRoot);

        using var demo = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, options.ServiceOrigin, options.StagingAccessKey, witnessSeed, witnessPub, "demo", "demo_user", "Demo User", ct);
        using var alice = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, options.ServiceOrigin, options.StagingAccessKey, witnessSeed, witnessPub, "alice", "alice_w", "Alice", ct);
        using var bob = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, options.ServiceOrigin, options.StagingAccessKey, witnessSeed, witnessPub, "bob", "bob_k", "Bob", ct);

        bool demoAliceCreated = await EnsureDirectPairAsync(demo, alice, ct);
        bool demoBobCreated = await EnsureDirectPairAsync(demo, bob, ct);
        await EnsureDirectPairAsync(alice, bob, ct);

        if (demoAliceCreated)
        {
            var m1 = await alice.Lifecycle.SendDirectTextAsync(demo.AccountId, "Hey! Live encrypted messages are connected to the local Worker now.", ct: ct);
            var m2 = await demo.Lifecycle.SendDirectTextAsync(alice.AccountId, "Nice — testing replies, reactions, attachments, and edits end-to-end.", replyTo: m1.EventId, ct: ct);
            await alice.Lifecycle.ReceiveDirectMessagesAsync(demo.AccountId, ct);
            if (m2.EventId.Length > 0)
            {
                string chatId = ConversationHex(alice.AccountId, demo.AccountId, alice.Chain.RecoveryGeneration, demo.Chain.RecoveryGeneration);
                await alice.Lifecycle.SendDirectReactionAsync(demo.AccountId, chatId, m2.EventId, "\uD83D\uDC4D", ct);
            }
            await demo.Lifecycle.ReceiveDirectMessagesAsync(alice.AccountId, ct);
        }

        if (demoBobCreated)
        {
            await bob.Lifecycle.SendDirectTextAsync(demo.AccountId, "Bob here. Ready whenever you want to test multi-account switching!", ct: ct);
            await demo.Lifecycle.ReceiveDirectMessagesAsync(bob.AccountId, ct);
        }
    }

    private static async Task RunLiveAuditAsync(
        DevLaunchOptions options,
        string captureDir,
        MainWindow window,
        AccountHost host,
        AppShellView shell)
    {
        try
        {
            window.Width = 1220;
            window.Height = 820;
            await WaitUiAsync(150);

            CaptureWindow(window, Path.Combine(captureDir, "01-chats-list.png"));

            if (!shell.DebugOpenConversationWith("alice_w"))
                throw new InvalidOperationException("Alice's conversation is missing from the demo profile.");
            await WaitUiAsync(120);
            CaptureWindow(window, Path.Combine(captureDir, "02-active-chat.png"));

            var chatPane = shell.DebugChatPane;
            string chatId = chatPane.DebugCurrentChatId ?? throw new InvalidOperationException("Alice's chat did not open.");
            var vault = host.DebugVault ?? throw new InvalidOperationException("The demo vault is locked.");
            var lifecycle = host.DebugLifecycle ?? throw new InvalidOperationException("The demo session is unavailable.");
            var (witnessSeed, witnessPub) = LoadOrCreateWitnessKeys(options.DevRoot);
            const string deliveryText = "Live Worker delivery check from Alice.";
            string eventId;
            using (var alice = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, options.ServiceOrigin, options.StagingAccessKey, witnessSeed, witnessPub, "alice", "alice_w", "Alice", CancellationToken.None))
            {
                var demoAccountId = ControlChainState.ReplayLog(vault.LoadControlLog()).AccountId;
                var sent = await alice.Lifecycle.SendDirectTextAsync(demoAccountId, deliveryText, expectedChatId: chatId);
                eventId = sent.EventId;
                await lifecycle.ReceiveDirectMessagesAsync(alice.AccountId);
            }

            // Check the new event by ID so an earlier run cannot satisfy the audit.
            var cursor = vault.ReadMessageCursor(chatId, eventId);
            if (cursor is null || vault.ReadConversationWindow(chatId, cursor, inclusive: true)?.Messages.Any(
                message => message.Id == eventId && !message.IsOwn && message.Body == deliveryText) != true)
            {
                throw new InvalidOperationException("The demo vault did not receive Alice's audit message.");
            }

            await shell.RefreshLocalWorkspaceAsync();
            await WaitUiAsync(120);
            CaptureWindow(window, Path.Combine(captureDir, "03-live-received.png"));

            chatPane.DebugSetHoverReactOpen(0, true);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "04-hover-react-flyout.png"));
            chatPane.DebugSetHoverReactOpen(0, false);
            await WaitUiAsync(40);

            chatPane.DebugToggleMessageInfo(1);
            await WaitUiAsync(60);
            CaptureWindow(window, Path.Combine(captureDir, "05-inline-message-info.png"));
            chatPane.DebugToggleMessageInfo(1);

            chatPane.DebugSetEmojiPickerOpen(true);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "06-emoji-picker-popup.png"));
            chatPane.DebugSetEmojiPickerOpen(false);
            await WaitUiAsync(40);

            await CaptureAttachmentStageAsync(captureDir, window, shell, lifecycle, chatId);
            await CaptureLiveMediaAuditAsync(options, captureDir, window, shell, host, chatId, CancellationToken.None);

            chatPane.DebugOpenDetails();
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "08-contact-details.png"));
            shell.TryBack();

            shell.DebugSelectRoute(AppRoute.Friends);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "09-friends.png"));

            shell.DebugSelectRoute(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "10-settings-account.png"));

            shell.SelectSettings(SettingsSection.Appearance);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "10b-settings-appearance.png"));

            window.Width = 420;
            window.Height = 800;
            shell.DebugSelectRoute(AppRoute.Messages);
            await WaitUiAsync(100);
            CaptureWindow(window, Path.Combine(captureDir, "11-narrow-list.png"));
            if (!shell.DebugOpenConversationWith("alice_w"))
                throw new InvalidOperationException("Alice's conversation is missing from the narrow chat list.");
            await WaitUiAsync(100);
            CaptureWindow(window, Path.Combine(captureDir, "12-narrow-chat.png"));
            chatPane.DebugSetEmojiPickerOpen(true);
            await WaitUiAsync(80);
            CaptureWindow(window, Path.Combine(captureDir, "13-narrow-emoji-picker.png"));
            chatPane.DebugSetEmojiPickerOpen(false);

            File.WriteAllText(Path.Combine(captureDir, "audit-ok.txt"), "ok\n");
        }
        catch (Exception ex)
        {
            Directory.CreateDirectory(captureDir);
            File.WriteAllText(Path.Combine(captureDir, "audit-error.txt"), ex.ToString());
            WriteLog(options.DevRoot, "Audit failed: " + ex);
        }
        finally
        {
            Dispatcher.UIThread.Post(() => window.Close());
        }
    }

    private static async Task CaptureAttachmentStageAsync(
        string captureDir, MainWindow window, AppShellView shell, AccountLifecycle lifecycle, string chatId)
    {
        const string caption = "Photo from the live audit";
        byte[] firstImage = CreateTestPngBytes(360, 220, 0x35, 0x7A, 0x62);
        byte[] secondImage = CreateTestPngBytes(240, 240, 0x72, 0x4E, 0x8C);
        using var firstStream = new MemoryStream(firstImage);
        using var secondStream = new MemoryStream(secondImage);

        // Keep the IDs of our drafts so cleanup leaves any existing drafts in place.
        var first = await lifecycle.StageDirectFileAsync(chatId, "preview-photo.png", firstStream, CancellationToken.None, caption);
        try
        {
            var second = await lifecycle.StageDirectFileAsync(chatId, "second-photo.png", secondStream, CancellationToken.None);
            try
            {
                await shell.RefreshLocalWorkspaceAsync();
                using var firstThumbnail = AttachmentImageDecoder.DecodeThumbnail(firstImage, CancellationToken.None);
                using var secondThumbnail = AttachmentImageDecoder.DecodeThumbnail(secondImage, CancellationToken.None);
                shell.SetFileThumbnail(chatId, first.Id, AttachmentBitmap.Create(firstThumbnail));
                shell.SetFileThumbnail(chatId, second.Id, AttachmentBitmap.Create(secondThumbnail));
                shell.DebugChatPane.DebugSelectStagedFile(first.Id);
                await WaitUiAsync(100);
                CaptureWindow(window, Path.Combine(captureDir, "07-attachment-stage.png"));
            }
            finally
            {
                await lifecycle.DiscardDirectAttachmentDraftAsync(chatId, second.Id);
            }
        }
        finally
        {
            await lifecycle.DiscardDirectAttachmentDraftAsync(chatId, first.Id);
            await shell.RefreshLocalWorkspaceAsync();
        }
    }

    private static async Task CaptureLiveMediaAuditAsync(
        DevLaunchOptions options,
        string captureDir,
        MainWindow window,
        AppShellView shell,
        AccountHost host,
        string chatId,
        CancellationToken ct)
    {
        string? mediaDir = Environment.GetEnvironmentVariable("YINWYR_AUDIT_MEDIA_DIR");
        if (string.IsNullOrWhiteSpace(mediaDir) || !Directory.Exists(mediaDir)) return;
        string[] photos = Directory.GetFiles(mediaDir, "photo*.*").OrderBy(path => path, StringComparer.Ordinal).Take(5).ToArray();
        string song = Path.Combine(mediaDir, "song.m4a");
        string song2 = Path.Combine(mediaDir, "song2.m4a");
        string clip = Path.Combine(mediaDir, "clip.mp4");
        if (photos.Length < 2 || !File.Exists(song) || !File.Exists(clip)) return;

        var lifecycle = host.DebugLifecycle ?? throw new InvalidOperationException("The demo session is unavailable.");
        var (witnessSeed, witnessPub) = LoadOrCreateWitnessKeys(options.DevRoot);
        using var alice = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, options.ServiceOrigin,
            options.StagingAccessKey, witnessSeed, witnessPub, "alice", "alice_w", "Alice", ct);
        byte[] peer = alice.AccountId;

        await SendAuditAttachmentAsync(lifecycle, peer, chatId, clip, null, ct);
        await SendAuditAttachmentAsync(lifecycle, peer, chatId, song, null, ct);
        if (File.Exists(song2)) await SendAuditAttachmentAsync(lifecycle, peer, chatId, song2, null, ct);
        var albumDrafts = new List<AttachmentDraft>();
        foreach (string photo in photos)
        {
            await using var stream = File.OpenRead(photo);
            albumDrafts.Add(await lifecycle.StageDirectFileAsync(chatId, Path.GetFileName(photo), stream, ct));
        }
        await lifecycle.BindDirectDraftAlbumAsync(chatId, albumDrafts.Select(draft => draft.Id).ToArray(), ct);
        await lifecycle.SetDirectAttachmentCaptionAsync(chatId, albumDrafts[0].Id, "Weekend set", ct);
        foreach (var draft in albumDrafts)
        {
            var sent = await lifecycle.SendDirectAttachmentAsync(peer, chatId, draft.Id, null, ct: ct);
            if (sent.EventId.Length == 0) throw new InvalidOperationException($"The live album draft {draft.Info.Name} was not sent.");
        }

        await shell.RefreshLocalWorkspaceAsync();
        if (!shell.DebugOpenConversationWith("alice_w")) throw new InvalidOperationException("Alice's chat is missing.");
        await WaitUiAsync(350);
        for (int i = 0; i < 40; i++)
        {
            bool tilesReady = shell.GetVisualDescendants().OfType<Button>().Any(button =>
                AutomationProperties.GetName(button)?.StartsWith("Open photo", StringComparison.Ordinal) == true);
            if (tilesReady) break;
            await WaitUiAsync(75);
        }
        if (!shell.GetVisualDescendants().OfType<Button>().Any(button =>
            AutomationProperties.GetName(button)?.StartsWith("Open photo", StringComparison.Ordinal) == true))
            throw new InvalidOperationException("The live album tiles were not rendered.");
        await WaitUiAsync(350);
        CaptureWindow(window, Path.Combine(captureDir, "14-live-album.png"));
        WriteLog(options.DevRoot, "Media audit: album captured.");

        var albumTile = shell.GetVisualDescendants().OfType<Button>().First(button =>
            AutomationProperties.GetName(button)?.StartsWith("Open photo", StringComparison.Ordinal) == true);
        albumTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(550);
        CaptureWindow(window, Path.Combine(captureDir, "15-live-album-viewer.png"));
        WriteLog(options.DevRoot, "Media audit: viewer captured.");
        var closeViewer = window.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Close");
        if (closeViewer is null) throw new InvalidOperationException("The live album viewer did not open.");
        closeViewer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(300);
        WriteLog(options.DevRoot, "Media audit: viewer closed.");

        var timeline = shell.GetVisualDescendants().OfType<ItemsControl>()
            .FirstOrDefault(control => control.ItemsPanelRoot is VirtualizingStackPanel);
        var scroll = timeline?.GetVisualAncestors().OfType<ScrollViewer>().FirstOrDefault();
        if (scroll is not null)
        {
            scroll.Offset = new Vector(0, Math.Max(0, scroll.Extent.Height - scroll.Viewport.Height));
            await WaitUiAsync(250);
        }
        WriteLog(options.DevRoot, "Media audit: timeline scrolled.");
        var play = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Play song.m4a");
        if (play is null) throw new InvalidOperationException("The live audio card was not rendered.");
        CaptureWindow(window, Path.Combine(captureDir, "16-live-media-cards.png"));
        WriteLog(options.DevRoot, "Media audit: media cards captured.");
        play.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        for (int i = 0; i < 40 && !shell.MediaBarVisible; i++) await WaitUiAsync(100);
        if (!shell.MediaBarVisible) throw new InvalidOperationException("The live audio player did not open.");
        WriteLog(options.DevRoot, "Media audit: audio player opened.");
        await WaitUiAsync(1350);
        CaptureWindow(window, Path.Combine(captureDir, "17-live-now-playing.png"));
        bool BarTitleIs(string title)
        {
            var bar = shell.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(border => AutomationProperties.GetName(border) == "Audio player");
            return bar is not null && bar.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == title);
        }
        if (File.Exists(song2))
        {
            var nextTrack = shell.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => AutomationProperties.GetName(button) == "Next track");
            if (nextTrack is null || !nextTrack.IsEnabled) throw new InvalidOperationException("The live audio queue has no next track.");
            nextTrack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 30 && !BarTitleIs("song2"); i++) await WaitUiAsync(100);
            if (!BarTitleIs("song2") || !shell.MediaBarVisible) throw new InvalidOperationException("The live player did not advance to the next track.");
            await WaitUiAsync(650);
            CaptureWindow(window, Path.Combine(captureDir, "18-live-next-track.png"));
            var previousTrack = shell.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(button => AutomationProperties.GetName(button) == "Previous track");
            if (previousTrack is null || !previousTrack.IsEnabled) throw new InvalidOperationException("The live audio queue has no previous track.");
            previousTrack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            for (int i = 0; i < 30 && !BarTitleIs("song"); i++) await WaitUiAsync(100);
            if (!BarTitleIs("song")) throw new InvalidOperationException("The live player did not return to the previous track.");
            await WaitUiAsync(500);
        }
        var pause = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Pause audio");
        if (pause is null) throw new InvalidOperationException("The live audio did not report playing.");
        pause.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(200);
        var resume = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Play audio");
        if (resume is null) throw new InvalidOperationException("The live audio did not pause.");
        resume.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(200);
        var openPlayer = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Open audio player");
        if (openPlayer is null) throw new InvalidOperationException("The audio bar did not expose the full player.");
        openPlayer.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(200);
        CaptureWindow(window, Path.Combine(captureDir, "19-live-player-full.png"));
        var closePlayer = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Close full player");
        closePlayer?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(100);
        var closeAudio = shell.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(button => AutomationProperties.GetName(button) == "Close audio player");
        closeAudio?.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        await WaitUiAsync(250);
    }

    private static async Task SendAuditAttachmentAsync(AccountLifecycle lifecycle, byte[] peer, string chatId,
        string path, string? caption, CancellationToken ct)
    {
        await using var stream = File.OpenRead(path);
        var draft = await lifecycle.StageDirectFileAsync(chatId, Path.GetFileName(path), stream, ct, caption);
        var sent = await lifecycle.SendDirectAttachmentAsync(peer, chatId, draft.Id, null, ct: ct);
        if (sent.EventId.Length == 0) throw new InvalidOperationException($"The live attachment {draft.Info.Name} was not sent.");
    }

    private static async Task WaitUiAsync(int ms)
    {
        await Task.Delay(ms);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Render);
    }

    private static void CaptureWindow(MainWindow window, string outputPath)
    {
        int w = Math.Max(320, (int)Math.Ceiling(window.Bounds.Width));
        int h = Math.Max(320, (int)Math.Ceiling(window.Bounds.Height));
        window.Measure(new Size(w, h));
        window.Arrange(new Rect(0, 0, w, h));
        window.UpdateLayout();
        using var bmp = new RenderTargetBitmap(new PixelSize(w, h), new Vector(96, 96));
        bmp.Render(window);
        bmp.Save(outputPath, new PngBitmapEncoderOptions());
    }

    private static async Task<DevProfileSession> OpenOrEnrollProfileAsync(
        string devRoot,
        Uri endpoint,
        Uri serviceOrigin,
        string? stagingAccessKey,
        byte[] witnessSeed,
        byte[] witnessPub,
        string profileName,
        string handle,
        string displayName,
        CancellationToken ct)
    {
        string profileDir = Path.Combine(devRoot, "profiles", profileName);
        var profile = new LocalWorkerProfile(profileDir, endpoint, witnessSeed, witnessPub, serviceOrigin, stagingAccessKey);
        string accountDir = profile.AccountDirectory;
        Directory.CreateDirectory(accountDir);

        const string localPassword = "Yinwyr local account";
        var vaultProtector = profile.CreateProtector();
        var adminProtector = profile.CreateProtector();
        var store = new ProtectedVault(accountDir, vaultProtector);

        var wire = new YinwyrWireClient(profile.ServiceOrigin, handler: profile.CreateWireHandler());
        var witness = profile.CreateWitness();
        string service = profile.ServiceOrigin.GetLeftPart(UriPartial.Authority);

        EncryptedVault vault;
        AccountLifecycle lifecycle;
        if (store.Presence == VaultPresence.Absent)
        {
            vault = await store.CreateAsync(ct);
            lifecycle = new AccountLifecycle(vault, wire, service, witness);
            await lifecycle.RegisterAsync(handle, displayName, "Local test device", localPassword, adminProtector, (_, _) => Task.FromResult(true), ct);
        }
        else
        {
            vault = await store.OpenAsync(ct);
            lifecycle = new AccountLifecycle(vault, wire, service, witness);
            if (!await lifecycle.RenewSessionAsync(ct))
                await lifecycle.SignInAsync(localPassword, ct);
        }

        var chain = ControlChainState.ReplayLog(vault.LoadControlLog());
        return new DevProfileSession(vault, lifecycle, chain);
    }

    private static async Task<bool> EnsureDirectPairAsync(DevProfileSession a, DevProfileSession b, CancellationToken ct)
    {
        if (a.Vault.FindContact(b.AccountId) is null)
            await a.Lifecycle.VerifyContactAsync(b.AccountId, b.Fingerprint, ct);
        if (b.Vault.FindContact(a.AccountId) is null)
            await b.Lifecycle.VerifyContactAsync(a.AccountId, a.Fingerprint, ct);

        bool alreadyEstablished = HasEstablishedChat(a, b.AccountId) && HasEstablishedChat(b, a.AccountId);
        if (alreadyEstablished) return false;

        byte[] grantAtoB = await a.Lifecycle.IssueMailboxGrantAsync(b.AccountId, ct: ct);
        byte[] grantBtoA = await b.Lifecycle.IssueMailboxGrantAsync(a.AccountId, ct: ct);
        await b.Lifecycle.AcceptMailboxGrantAsync(a.AccountId, grantAtoB, ct);
        await a.Lifecycle.AcceptMailboxGrantAsync(b.AccountId, grantBtoA, ct);

        var (creator, joiner) = PairingCeremony.ShouldCreateCanonicalGroup(a.AccountId, b.AccountId) ? (a, b) : (b, a);
        byte[] req = await joiner.Lifecycle.CreateDirectConversationRequestAsync(creator.AccountId, ct);
        byte[] resp = await creator.Lifecycle.AcceptDirectConversationRequestAsync(joiner.AccountId, req, ct);
        await joiner.Lifecycle.CompleteDirectConversationAsync(creator.AccountId, resp, ct);
        return true;
    }

    private static bool HasEstablishedChat(DevProfileSession session, byte[] peerAccountId)
    {
        string peerHex = Convert.ToHexString(peerAccountId);
        return session.Vault.BuildWorkspaceSnapshot(false, true, summariesOnly: true)
            .Conversations.Any(c => !c.IsArchived && string.Equals(c.PeerAccountId, peerHex, StringComparison.OrdinalIgnoreCase));
    }

    private static string ConversationHex(byte[] a, byte[] b, ulong genA, ulong genB) =>
        Convert.ToHexString(PairingCeremony.DeriveCanonicalDirectGroupId(a, b, genA, genB));

    private static (byte[] Seed, byte[] PublicKey) LoadOrCreateWitnessKeys(string devRoot)
    {
        Directory.CreateDirectory(devRoot);
        string path = Path.Combine(devRoot, "witness.key");
        if (File.Exists(path)) return LocalWorkerProfile.ReadWitnessKeys(path);

        var (seed, pub) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        File.WriteAllLines(path, [Convert.ToBase64String(seed), Convert.ToBase64String(pub)]);
        return (seed, pub);
    }

    private static string ResolveDevRoot()
    {
        if (Environment.GetEnvironmentVariable("YINWYR_DEV_ROOT") is { Length: > 0 } envRoot)
            return Path.GetFullPath(envRoot);

        string? dir = AppContext.BaseDirectory;
        while (!string.IsNullOrEmpty(dir))
        {
            string scratch = Path.Combine(dir, "Scratchpad");
            if (Directory.Exists(scratch))
                return Path.Combine(scratch, "dev-harness");
            dir = Path.GetDirectoryName(dir);
        }

        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YINWYR", "dev-harness");
    }

    private static string SanitizeProfile(string raw)
    {
        Span<char> buf = stackalloc char[Math.Min(raw.Length, 32)];
        int n = 0;
        foreach (char c in raw)
        {
            if (char.IsAsciiLetterOrDigit(c) || c is '-' or '_')
            {
                if (n == buf.Length) break;
                buf[n++] = char.ToLowerInvariant(c);
            }
        }
        return n == 0 ? "demo" : new string(buf[..n]);
    }

    private static byte[] CreateTestPngBytes(int width, int height, byte r, byte g, byte b)
    {
        using var surface = SkiaSharp.SKSurface.Create(new SkiaSharp.SKImageInfo(width, height));
        var canvas = surface.Canvas;
        canvas.Clear(new SkiaSharp.SKColor(r, g, b));
        using var paint = new SkiaSharp.SKPaint { Color = new SkiaSharp.SKColor(240, 240, 240, 80), IsAntialias = true };
        canvas.DrawCircle(width / 2f, height / 2f, Math.Min(width, height) * 0.28f, paint);
        using var img = surface.Snapshot();
        using var data = img.Encode(SkiaSharp.SKEncodedImageFormat.Png, 90);
        return data.ToArray();
    }

    private sealed class DevProfileSession(EncryptedVault vault, AccountLifecycle lifecycle, ControlChainState chain) : IDisposable
    {
        public EncryptedVault Vault { get; } = vault;
        public AccountLifecycle Lifecycle { get; } = lifecycle;
        public ControlChainState Chain { get; } = chain;
        public byte[] AccountId => Chain.AccountId;
        public byte[] Fingerprint { get; } = RecoveryKeyCodec.ComputeRootFingerprint(chain.RecoveryPublicKey);
        public void Dispose() => Lifecycle.DisposeAsync().AsTask().GetAwaiter().GetResult();
    }
}
#endif
