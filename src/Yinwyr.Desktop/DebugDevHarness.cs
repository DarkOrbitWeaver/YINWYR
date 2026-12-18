#if DEBUG
using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using Yinwyr.Core;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Yinwyr.Views;

namespace Yinwyr.Desktop;

internal sealed record DevLaunchOptions(
    bool Enabled,
    string DevRoot,
    Uri Endpoint,
    string Profile,
    bool SeedDemo,
    bool SeedOnly,
    bool AutoUnlock,
    string? AuditCaptureDir);

internal static class DebugDevHarness
{
    internal static readonly Uri ServiceOrigin = new("https://yinwyr.test");
    private static readonly Uri WitnessOrigin = new("https://witness.test");
    private const string RpId = "yinwyr.test";

    public static DevLaunchOptions ParseArgs(string[] args)
    {
        bool dev = string.Equals(Environment.GetEnvironmentVariable("YINWYR_DEV"), "1", StringComparison.Ordinal);
        string profile = Environment.GetEnvironmentVariable("YINWYR_DEV_PROFILE") ?? "demo";
        string endpointText = Environment.GetEnvironmentVariable("YINWYR_DEV_ENDPOINT") ?? "http://127.0.0.1:8787";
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

        if (!Uri.TryCreate(endpointText, UriKind.Absolute, out var endpoint) ||
            !endpoint.IsLoopback || endpoint.Scheme != Uri.UriSchemeHttp)
            throw new InvalidOperationException("Dev endpoint must be an HTTP loopback URI.");

        profile = SanitizeProfile(profile);
        if (auditDir is not null && (profile != "demo" || seedOnly))
            throw new InvalidOperationException("Run the live audit with the demo profile and without --seed-only.");

        return new DevLaunchOptions(dev, ResolveDevRoot(), endpoint, profile, seedDemo, seedOnly, autoUnlock, auditDir);
    }

    public static string ProfileAccountDirectory(DevLaunchOptions options) =>
        Path.Combine(options.DevRoot, "profiles", options.Profile, "account");

    public static AccountHost.DebugHooks CreateHooks(
        DevLaunchOptions options,
        MainWindow window,
        Func<AccountHost?> getHost)
    {
        string profileDir = Path.Combine(options.DevRoot, "profiles", options.Profile);
        Directory.CreateDirectory(profileDir);
        var (witnessSeed, witnessPub) = LoadOrCreateWitnessKeys(options.DevRoot);
        DispatcherTimer? syncTimer = null;
        bool autoUnlockAttempted = false;
        bool auditStarted = false;

        void StartAutoSync(AccountHost host)
        {
            if (syncTimer is not null) return;
            syncTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
            bool inFlight = false;
            syncTimer.Tick += async (_, _) =>
            {
                if (inFlight || host.DebugShell is null) return;
                inFlight = true;
                try { await host.DebugSyncAndRefreshAsync(); }
                finally { inFlight = false; }
            };
            syncTimer.Start();
        }

        return new AccountHost.DebugHooks
        {
            CreateWireHandler = () => new LoopbackWireHandler(options.Endpoint),
            CreateWitness = () =>
            {
                var directory = new YinwyrWireClient(ServiceOrigin, new LoopbackWireHandler(options.Endpoint));
                return new HttpFreshnessWitness(WitnessOrigin, witnessPub, handler: new LocalWitnessHandler(directory, witnessSeed, disposeDirectory: true));
            },
            OverrideProtector = _ => new DevFileVaultProtector(Path.Combine(profileDir, "protector.key")),
            AutoConfirmRecovery = true,
            OnEntryShown = host =>
            {
                syncTimer?.Stop();
                syncTimer = null;
                if (!options.AutoUnlock || autoUnlockAttempted) return;
                if (host.DebugHasVault)
                {
                    autoUnlockAttempted = true;
                    Dispatcher.UIThread.Post(() => host.DebugStartOpen());
                }
            },
            OnWorkspaceOpened = (shell, _, _) =>
            {
                var host = getHost();
                if (host is not null && options.AuditCaptureDir is null) StartAutoSync(host);
                if (options.AuditCaptureDir is { } captureDir && !auditStarted && host is not null)
                {
                    auditStarted = true;
                    _ = RunLiveAuditAsync(options, captureDir, window, host, shell);
                }
            }
        };
    }

    public static IAccountPasskeys CreatePasskeys(DevLaunchOptions options)
    {
        string profileDir = Path.Combine(options.DevRoot, "profiles", options.Profile);
        return new DevPasskeys(Path.Combine(profileDir, "passkey.json"));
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

        using var demo = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, witnessSeed, witnessPub, "demo", "demo_user", "Demo User", ct);
        using var alice = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, witnessSeed, witnessPub, "alice", "alice_w", "Alice", ct);
        using var bob = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, witnessSeed, witnessPub, "bob", "bob_k", "Bob", ct);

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
            using (var alice = await OpenOrEnrollProfileAsync(options.DevRoot, options.Endpoint, witnessSeed, witnessPub, "alice", "alice_w", "Alice", CancellationToken.None))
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
        byte[] witnessSeed,
        byte[] witnessPub,
        string profileName,
        string handle,
        string displayName,
        CancellationToken ct)
    {
        string profileDir = Path.Combine(devRoot, "profiles", profileName);
        string accountDir = Path.Combine(profileDir, "account");
        Directory.CreateDirectory(accountDir);

        var passkeys = new DevPasskeys(Path.Combine(profileDir, "passkey.json"));
        var vaultProtector = new DevFileVaultProtector(Path.Combine(profileDir, "protector.key"));
        var adminProtector = new DevFileVaultProtector(Path.Combine(profileDir, "protector.key"));
        var store = new ProtectedVault(accountDir, vaultProtector);

        var wire = new YinwyrWireClient(ServiceOrigin, handler: new LoopbackWireHandler(endpoint));
        var witnessDirectory = new YinwyrWireClient(ServiceOrigin, handler: new LoopbackWireHandler(endpoint));
        var witness = new HttpFreshnessWitness(WitnessOrigin, witnessPub, handler: new LocalWitnessHandler(witnessDirectory, witnessSeed, disposeDirectory: true));

        EncryptedVault vault;
        AccountLifecycle lifecycle;
        if (store.Presence == VaultPresence.Absent)
        {
            vault = await store.CreateAsync(ct);
            lifecycle = new AccountLifecycle(vault, wire, passkeys, ServiceOrigin.GetLeftPart(UriPartial.Authority), witness);
            await lifecycle.RegisterAsync(handle, displayName, "Desktop Dev", adminProtector, (_, _) => Task.FromResult(true), ct);
        }
        else
        {
            vault = await store.OpenAsync(ct);
            lifecycle = new AccountLifecycle(vault, wire, passkeys, ServiceOrigin.GetLeftPart(UriPartial.Authority), witness);
            await lifecycle.ConnectAsync(explicitSignIn: true, ct: ct);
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
        if (File.Exists(path))
        {
            string[] lines = File.ReadAllLines(path);
            if (lines.Length != 2) throw new InvalidDataException("Invalid witness key file.");
            return (Convert.FromBase64String(lines[0]), Convert.FromBase64String(lines[1]));
        }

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

    // Local test vaults use a file key in place of platform key protection.
    private sealed class DevFileVaultProtector(string keyPath) : IVaultKeyProtector
    {
        public PlatformQualificationReport ProbeQualification() =>
            new(KeyProtectionKind.ExternalSecret, false, false, "Debug-only local file protector", true);

        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            byte[] kek = LoadOrCreateKey();
            try
            {
                byte[] output = new byte[12 + 16 + secretKey.Length];
                RandomNumberGenerator.Fill(output.AsSpan(0, 12));
                using var aes = new AesGcm(kek, 16);
                aes.Encrypt(output.AsSpan(0, 12), secretKey, output.AsSpan(12 + 16), output.AsSpan(12, 16), purposeContext);
                return Task.FromResult(output);
            }
            finally { CryptographicOperations.ZeroMemory(kek); }
        }

        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (wrappedBlob.Length < 29) throw new CryptographicException("Invalid dev key envelope.");
            byte[] kek = LoadOrCreateKey();
            try
            {
                byte[] plain = new byte[wrappedBlob.Length - 28];
                using var aes = new AesGcm(kek, 16);
                aes.Decrypt(wrappedBlob.AsSpan(0, 12), wrappedBlob.AsSpan(28), wrappedBlob.AsSpan(12, 16), plain, purposeContext);
                return Task.FromResult(plain);
            }
            finally { CryptographicOperations.ZeroMemory(kek); }
        }

        private byte[] LoadOrCreateKey()
        {
            if (File.Exists(keyPath))
            {
                byte[] bytes = Convert.FromBase64String(File.ReadAllText(keyPath).Trim());
                if (bytes.Length == 32) return bytes;
            }
            Directory.CreateDirectory(Path.GetDirectoryName(keyPath)!);
            byte[] generated = RandomNumberGenerator.GetBytes(32);
            File.WriteAllText(keyPath, Convert.ToBase64String(generated));
            return generated;
        }
    }

    // Each test profile keeps its own software passkey on disk.
    private sealed class DevPasskeys(string path) : IAccountPasskeys
    {
        public Task<PasskeyCreation> CreateAsync(string rpId, byte[] accountId, string handle, byte[] challenge, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (rpId != RpId) throw new InvalidOperationException("Unexpected RP ID.");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            byte[] credId = RandomNumberGenerator.GetBytes(32);
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            File.WriteAllLines(path, [
                Convert.ToBase64String(credId),
                Convert.ToBase64String(key.ExportPkcs8PrivateKey())
            ]);

            var p = key.ExportParameters(false);
            byte[] raw = [4, .. p.Q.X!, .. p.Q.Y!];
            using var cose = new CborCanonicalWriter();
            cose.WriteMapHeader(5);
            cose.WriteInt(1); cose.WriteInt(2); cose.WriteInt(3); cose.WriteInt(-7);
            cose.WriteInt(-1); cose.WriteInt(1); cose.WriteInt(-2); cose.WriteBytes(p.Q.X!);
            cose.WriteInt(-3); cose.WriteBytes(p.Q.Y!);

            byte[] prefix = new byte[55];
            AuthData(creation: true).CopyTo(prefix, 0);
            BinaryPrimitives.WriteUInt16BigEndian(prefix.AsSpan(53), (ushort)credId.Length);
            byte[] auth = [.. prefix, .. credId, .. cose.ToArray()];
            using var att = new CborCanonicalWriter();
            using var empty = new CborCanonicalWriter(); empty.WriteMapHeader(0);
            att.WriteCanonicalMap([
                (CborCanonicalWriter.EncodeText("fmt"), CborCanonicalWriter.EncodeText("none")),
                (CborCanonicalWriter.EncodeText("authData"), CborCanonicalWriter.EncodeBytes(auth)),
                (CborCanonicalWriter.EncodeText("attStmt"), empty.ToArray())
            ]);
            return Task.FromResult(new PasskeyCreation(credId, raw, att.ToArray(), ClientData("webauthn.create", challenge)));
        }

        public Task<PasskeyAssertion> AssertAsync(string rpId, byte[] credentialId, byte[] challenge, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (rpId != RpId) throw new InvalidOperationException("Unexpected RP ID.");
            string[] lines = File.ReadAllLines(path);
            if (lines.Length != 2) throw new InvalidOperationException("Missing dev passkey.");
            if (!Convert.FromBase64String(lines[0]).SequenceEqual(credentialId))
                throw new InvalidOperationException("Passkey credential mismatch.");
            using var key = ECDsa.Create();
            key.ImportPkcs8PrivateKey(Convert.FromBase64String(lines[1]), out _);
            byte[] auth = AuthData(creation: false);
            byte[] data = ClientData("webauthn.get", challenge);
            byte[] signed = [.. auth, .. SHA256.HashData(data)];
            byte[] sig = key.SignData(signed, HashAlgorithmName.SHA256, DSASignatureFormat.Rfc3279DerSequence);
            return Task.FromResult(new PasskeyAssertion(credentialId, auth, data, sig));
        }

        private static byte[] AuthData(bool creation)
        {
            byte[] auth = new byte[37];
            SHA256.HashData(Encoding.UTF8.GetBytes(RpId)).CopyTo(auth, 0);
            auth[32] = creation ? (byte)0x45 : (byte)0x05;
            return auth;
        }

        private static byte[] ClientData(string type, byte[] challenge)
        {
            using var output = new MemoryStream();
            using (var w = new Utf8JsonWriter(output))
            {
                w.WriteStartObject();
                w.WriteString("type", type);
                w.WriteString("challenge", Convert.ToBase64String(challenge).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
                w.WriteString("origin", "https://" + RpId);
                w.WriteEndObject();
            }
            return output.ToArray();
        }
    }

    // Send local Worker requests directly so a system proxy cannot see them.
    private sealed class LoopbackWireHandler(Uri endpoint) : DelegatingHandler(
        new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.GetLeftPart(UriPartial.Authority) != ServiceOrigin.GetLeftPart(UriPartial.Authority) || !endpoint.IsLoopback)
                throw new InvalidOperationException("Dev request escaped configured loopback endpoint.");
            request.RequestUri = new Uri(endpoint.GetLeftPart(UriPartial.Authority) + request.RequestUri.PathAndQuery);
            return base.SendAsync(request, ct);
        }
    }

    // This test witness signs the same local Worker's view for the client.
    private sealed class LocalWitnessHandler(YinwyrWireClient directory, byte[] signingSeed, bool disposeDirectory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.RequestUri?.AbsoluteUri != "https://witness.test/v1/witness/head")
                throw new InvalidOperationException("Unexpected witness request.");
            byte[] body = await request.Content!.ReadAsByteArrayAsync(ct);
            var r = new CborCanonicalReader(body);
            if (r.ReadMapHeader(3) != 3 || r.ReadInt32() != 1) throw new InvalidDataException();
            byte[] account = r.ReadBytes(32).ToArray();
            if (r.ReadInt32() != 2) throw new InvalidDataException();
            byte[] expectedHead = r.ReadBytes(48).ToArray();
            if (r.ReadInt32() != 3) throw new InvalidDataException();
            byte[] nonce = r.ReadBytes(16).ToArray();
            r.EnsureConsumed();

            var chain = ControlChainState.ReplayLog(await directory.LookupControlLogAsync(account, null, ct));
            if (!chain.HeadDigest.SequenceEqual(expectedHead))
                return new HttpResponseMessage(HttpStatusCode.Conflict);

            var commitment = new WitnessHeadCommitment(account, chain.RecoveryGeneration, chain.Sequence, chain.HeadDigest,
                chain.DeletionFloor, null, nonce, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), []);
            byte[] sig = SignaturePrimitives.Sign(SignatureAlgorithmKind.MlDsa44, signingSeed,
                FreshnessEvaluator.EncodeWitnessCommitmentBody(commitment));
            using var w = new CborCanonicalWriter();
            w.WriteCanonicalMap([
                (CborCanonicalWriter.EncodeInt(1), CborCanonicalWriter.EncodeBytes(account)),
                (CborCanonicalWriter.EncodeInt(2), CborCanonicalWriter.EncodeUInt(chain.RecoveryGeneration)),
                (CborCanonicalWriter.EncodeInt(3), CborCanonicalWriter.EncodeUInt(chain.Sequence)),
                (CborCanonicalWriter.EncodeInt(4), CborCanonicalWriter.EncodeBytes(chain.HeadDigest)),
                (CborCanonicalWriter.EncodeInt(5), CborCanonicalWriter.EncodeUInt(chain.DeletionFloor)),
                (CborCanonicalWriter.EncodeInt(7), CborCanonicalWriter.EncodeBytes(nonce)),
                (CborCanonicalWriter.EncodeInt(8), CborCanonicalWriter.EncodeInt(commitment.WitnessTimestampUnixSeconds)),
                (CborCanonicalWriter.EncodeInt(9), CborCanonicalWriter.EncodeBytes(sig))
            ]);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(w.ToArray())
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/cbor") }
                }
            };
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && disposeDirectory) directory.Dispose();
            base.Dispose(disposing);
        }
    }
}
#endif
