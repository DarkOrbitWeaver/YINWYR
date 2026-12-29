using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.VisualTree;
using Yinwyr.Core;
using Yinwyr.Core.Crypto;
using Yinwyr.Core.Encoding;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Yinwyr.Core.Storage;
using Yinwyr.Core.Transport;
using Yinwyr.Views;

namespace Yinwyr.Product.Tests;

internal static partial class Program
{
    // A link code and an account deletion keep working on the network after the app locks. Neither may draw over the PIN gate.
    private static async Task ExercisePinGateKeepsPromptsBehindItAsync(MainWindow window)
    {
        const string password = "correct horse battery staple 9!", pin = "482915";
        var origin = new Uri("https://yinwyr.test");
        string root = Path.Combine(Path.GetTempPath(), "yinwyr-pin-gate-" + Guid.NewGuid().ToString("N"));
        string directory = Path.Combine(root, "account");
        Directory.CreateDirectory(directory);
        using var protector = new TestVaultProtector();
        using var deviceProtector = new TestDeviceProtector();
        var administrator = new WaitingAdministratorKey();
        var service = new LinkOfferService();
        var (_, witnessKey) = SignaturePrimitives.Generate(SignatureAlgorithmKind.MlDsa44);
        HttpFreshnessWitness Witness() => new(new Uri("https://witness.test"), witnessKey, handler: new OfflineHttpHandler());
        byte[] accountId = RandomNumberGenerator.GetBytes(32), salt = RandomNumberGenerator.GetBytes(AccountPassword.SaltLength);
        AccountAvailability.SetDebugOverride(true);
        AccountHost? host = null;
        try
        {
            var store = new ProtectedVault(directory, protector, deviceProtector);
            using (var seeded = await store.CreateAsync(enableDeviceUnlock: true))
            {
                SeedApprovingAccount(seeded, accountId, salt);
                seeded.SetPinLock(pin);
            }
            store.SetSignedOut(true);

            bool opened = false;
            bool canProtectScreen = true;
            var login = new LoginView();
            host = new AccountHost(login, directory, origin, _ => null, true,
                deviceKeyProtector: () => deviceProtector,
                applyScreenProtection: enabled => !enabled || canProtectScreen,
                debugHooks: new AccountHost.DebugHooks
                {
                    OverrideProtector = purpose => purpose == "administrator" ? administrator : protector,
                    OverrideDeviceProtector = () => deviceProtector,
                    CreateWireHandler = () => service,
                    CreateWitness = Witness,
                    OnWorkspaceOpened = (_, _, _) => opened = true
                });
            window.SetView(host);
            await SettleAsync(window);
            login.FindControl<TextBox>("PasswordBox")!.Text = password;
            Click(login.FindControl<Button>("SignInButton")!);
            await WaitAsync(() => opened && host.DebugShell is not null, "Signing in opens the workspace.");
            var shell = host.DebugShell!;

            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Devices);
            await SettleAsync(window);
            canProtectScreen = false;
            Click(shell.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Link a device"));
            await WaitAsync(() => HostShows("Screen protection is unavailable. Try again."), "The link prompt requires screen protection.");
            canProtectScreen = true;
            Click(shell.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Link a device"));
            string? code = null;
            await WaitAsync(() => (code = host.GetVisualDescendants().OfType<TextBlock>().Select(AutomationProperties.GetName)
                .FirstOrDefault(n => n?.StartsWith("Link code ", StringComparison.Ordinal) == true)) is not null, "The link code is shown.");
            Require(LinkDropProtocol.TryDeriveFromShortCode(code!["Link code ".Length..], "https://yinwyr.test", LinkDropMode.Offer,
                DateTimeOffset.UtcNow.ToUnixTimeSeconds() + LinkDropProtocol.TtlSeconds, out var offer) && offer is not null, "The shown code is valid.");

            await LockAsync();
            service.Request = LinkDropProtocol.EncryptRequestEnvelope(offer!.PairingSecret, offer.BoxId, accountId,
                await CreateLinkRequestAsync(Path.Combine(root, "phone.db")), "New phone");
            await StaysLockedAsync("A device that answers a link code after the app locked waits behind the PIN gate.");
            await UnlockAsync();

            await using (var hold = new VaultWriteHold(host.DebugVault!))
            {
                await hold.Entered;
                host.HandleAppBackground();
                host.RestorePinGate();
                Require(host.Content is PinLockView && !hold.IsFinished,
                    "The PIN gate mounts before an outstanding vault writer finishes.");
            }
            await UnlockAsync();

            shell.Navigate(AppRoute.Settings);
            shell.SelectSettings(SettingsSection.Account);
            await SettleAsync(window);
            Click(shell.GetVisualDescendants().OfType<Button>().First(b => AutomationProperties.GetName(b) == "Delete account"));
            await WaitAsync(() => HostShows("Delete account?"), "The deletion prompt opens.");
            await ConfirmDeletionAsync();
            administrator.Refuse();
            await WaitAsync(() => HostShows("Couldn't confirm deletion. Check your connection and try again."), "A deletion that fails says so and asks again.");
            await ConfirmDeletionAsync();
            await LockAsync();
            administrator.Refuse();
            await StaysLockedAsync("A deletion that fails after the app locked leaves the PIN gate in place.");
            await UnlockAsync();
        }
        finally
        {
            AccountAvailability.SetDebugOverride(false);
            if (host is not null) await host.StopAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }

        async Task ConfirmDeletionAsync()
        {
            Click(host!.GetVisualDescendants().OfType<Button>().Single(b => b.IsEffectivelyVisible && Equals(b.Content, "Delete account")));
            await WaitAsync(() => administrator.Asked, "Deletion asks for the administrator key.");
        }

        bool HostShows(string text) => host!.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == text);

        async Task WaitAsync(Func<bool> done, string message)
        {
            for (int i = 0; i < 400 && !done(); i++)
            {
                await Task.Delay(25);
                await SettleAsync(window);
            }
            Require(done(), message);
        }

        async Task LockAsync()
        {
            host!.HandleAppBackground();
            await SettleAsync(window);
            host.RestorePinGate();
            await SettleAsync(window);
            Require(host.Content is PinLockView, "Coming back to the app shows the PIN gate.");
        }

        // Longer than two polls for an answered link code.
        async Task StaysLockedAsync(string message)
        {
            for (int i = 0; i < 60; i++)
            {
                await Task.Delay(100);
                await SettleAsync(window);
                Require(host!.Content is PinLockView, message + " Shown instead: " + string.Join(" | ", host.GetVisualDescendants()
                    .OfType<TextBlock>().Where(t => !string.IsNullOrWhiteSpace(t.Text)).Select(t => t.Text).Take(8)));
            }
        }

        async Task UnlockAsync()
        {
            var gate = (PinLockView)host!.Content!;
            Button? unlock = null;
            await WaitAsync(() =>
            {
                unlock = gate.GetVisualDescendants().OfType<Button>().FirstOrDefault(b => Equals(b.Content, "Unlock"));
                return unlock?.IsEnabled == true;
            }, "PIN input becomes available after storage is ready.");
            gate.GetVisualDescendants().OfType<TextBox>().First().Text = pin;
            Click(unlock!);
            await WaitAsync(() => ReferenceEquals(host.Content, host.DebugShell), "The PIN opens the workspace again.");
        }

        async Task<byte[]> CreateLinkRequestAsync(string database)
        {
            var vault = EncryptedVault.OpenOrCreate(database, RandomNumberGenerator.GetBytes(32));
            await using var phone = new AccountLifecycle(vault, new YinwyrWireClient(origin, new OfflineHttpHandler()), "https://yinwyr.test", Witness());
            return await phone.BeginDeviceLinkAsync(accountId, "New phone");
        }
    }

    private sealed class VaultWriteHold : IAsyncDisposable
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Task writer;

        internal VaultWriteHold(EncryptedVault vault) => writer = Task.Run(() =>
            vault.RunWriteTransaction((_, _) =>
            {
                entered.SetResult();
                release.Task.WaitAsync(TimeSpan.FromSeconds(5)).GetAwaiter().GetResult();
            }));

        internal Task Entered => entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        internal bool IsFinished => writer.IsCompleted;

        public async ValueTask DisposeAsync()
        {
            release.TrySetResult();
            await writer;
        }
    }

    private static void SeedApprovingAccount(EncryptedVault vault, byte[] accountId, byte[] salt) => vault.RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        using var serviceKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        cmd.CommandText = @"
            INSERT INTO account_meta(id,account_id,handle,display_name,own_device_id,is_approving_device,
                service_p256_priv,service_p256_pub,mls_sig_priv,mls_sig_pub,archive_writer_priv,archive_writer_pub,
                wrapped_admin_priv,head_digest,hw_recovery_gen,hw_sequence,hw_deletion_floor,hw_witness_ts,is_retired,is_frozen)
            VALUES(1,$account,'pin_gate','Nadia',$device,1,$servicePriv,$servicePub,$zero,$zero,$zero,$zero,$adminKey,$zero,1,1,0,0,0,0);
            INSERT INTO account_enrollment(id,service_origin,credential_id,password_salt,password_iterations,
                inbox_write_capability,is_confirmed,stay_signed_in)
            VALUES(1,'https://yinwyr.test',X'',$salt,$iterations,$capability,1,1);
            INSERT INTO devices(device_id,label,service_pub,mls_pub,archive_pub,added_at,is_approving,pending_removal)
            VALUES($device,'This PC',$zero,$zero,$zero,1,1,0);";
        cmd.Parameters.AddWithValue("$account", accountId);
        cmd.Parameters.AddWithValue("$device", RandomNumberGenerator.GetBytes(16));
        cmd.Parameters.AddWithValue("$zero", new byte[32]);
        cmd.Parameters.AddWithValue("$servicePriv", serviceKey.ExportPkcs8PrivateKey());
        cmd.Parameters.AddWithValue("$servicePub", serviceKey.ExportSubjectPublicKeyInfo());
        cmd.Parameters.AddWithValue("$adminKey", RandomNumberGenerator.GetBytes(64));
        cmd.Parameters.AddWithValue("$salt", salt);
        cmd.Parameters.AddWithValue("$iterations", AccountPassword.KdfIterations);
        cmd.Parameters.AddWithValue("$capability", RandomNumberGenerator.GetBytes(32));
        cmd.ExecuteNonQuery();
    });

    // Holds an unwrap until the test lets it fail, as a slow or refused key store does.
    private sealed class WaitingAdministratorKey : IVaultKeyProtector
    {
        private TaskCompletionSource<byte[]>? answer;
        public bool Asked => Volatile.Read(ref answer) is not null;
        public void Refuse() => Interlocked.Exchange(ref answer, null)?.TrySetException(new CryptographicException("Administrator key refused."));
        public PlatformQualificationReport ProbeQualification() => new(KeyProtectionKind.ExternalSecret, false, false, "Product test fixture", true, true);
        public Task<byte[]> WrapAsync(byte[] secretKey, byte[] purposeContext, CancellationToken ct) => Task.FromResult(secretKey.ToArray());
        public Task<byte[]> UnwrapAsync(byte[] wrappedBlob, byte[] purposeContext, CancellationToken ct)
        {
            var waiting = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Volatile.Write(ref answer, waiting);
            return waiting.Task;
        }
    }

    private sealed class LinkOfferService : HttpMessageHandler
    {
        private volatile byte[]? request;
        public byte[]? Request { get => request; set => request = value; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            using var w = new CborCanonicalWriter();
            switch (message.RequestUri?.AbsolutePath)
            {
                case "/v1/auth/start":
                    w.WriteMapHeader(3);
                    w.WriteInt(1); w.WriteText(Guid.NewGuid().ToString("D"));
                    w.WriteInt(2); w.WriteBytes(RandomNumberGenerator.GetBytes(32));
                    w.WriteInt(3); w.WriteInt(now + 60);
                    break;
                case "/v1/auth/finish" or "/v1/auth/device":
                    w.WriteMapHeader(3);
                    w.WriteInt(1); w.WriteText(new string('a', 64));
                    w.WriteInt(2); w.WriteText("linked");
                    w.WriteInt(3); w.WriteInt(now + 600);
                    break;
                case "/v1/link/drop/create-offer":
                    w.WriteMapHeader(1);
                    w.WriteInt(1); w.WriteInt(now + 300);
                    break;
                case "/v1/link/drop/status-approver":
                    byte[]? waiting = request;
                    w.WriteMapHeader(waiting is null ? 2 : 3);
                    w.WriteInt(1); w.WriteInt(waiting is null ? 0 : 1);
                    if (waiting is not null) { w.WriteInt(2); w.WriteBytes(waiting); }
                    w.WriteInt(3); w.WriteInt(now + 300);
                    break;
                default:
                    return Task.FromException<HttpResponseMessage>(new HttpRequestException("Offline endpoint in test fixture."));
            }
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(w.ToArray()) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/cbor");
            return Task.FromResult(response);
        }
    }
}
