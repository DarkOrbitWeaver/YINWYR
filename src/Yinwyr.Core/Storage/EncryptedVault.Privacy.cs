using System.Security.Cryptography;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Storage;

public enum AppLockMode
{
    Normal = 0,
    Pin = 1,
    RequireUnlockKey = 2
}

public enum OnlineStatusVisibility
{
    FriendsOnly = 0,
    Everyone = 1,
    Nobody = 2
}

public sealed record PrivacyPreferences(AppLockMode LockMode, bool HasPin, bool ProtectScreenContent = false,
    bool VerifyDownloads = false, bool CleanMediaMetadata = true, bool ShowAccountNameOnLockScreen = false,
    OnlineStatusVisibility OnlineStatusVisibility = OnlineStatusVisibility.FriendsOnly,
    bool ShowTypingIndicators = true,
    bool ShowGroupTypingIndicators = false);

public sealed partial class EncryptedVault
{
    // The PIN is an optional local UI check. It never derives, wraps or recovers the vault key.
    private const int PinSaltLength = 16;
    private const int PinHashLength = 32;
    private const int PinIterations = 210_000;

    public PrivacyPreferences ReadPrivacyPreferences() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT lock_mode, pin_hash, pin_salt, pin_iterations, screen_protection, verify_downloads,
                   clean_media_metadata, show_account_name_on_lock_screen, online_status_visibility,
                   show_typing_indicators, show_group_typing_indicators FROM local_privacy WHERE id=1;
            """;
        using var row = cmd.ExecuteReader();
        if (!row.Read()) return new PrivacyPreferences(AppLockMode.Normal, false);

        int rawMode = row.GetInt32(0);
        if (!Enum.IsDefined(typeof(AppLockMode), rawMode))
            throw new InvalidDataException("Unknown local privacy mode.");

        var mode = (AppLockMode)rawMode;
        object hash = row.GetValue(1), salt = row.GetValue(2);
        bool hasPin = hash is byte[] { Length: PinHashLength } &&
            salt is byte[] { Length: PinSaltLength } && row.GetInt32(3) >= 100_000;
        if (mode == AppLockMode.Pin && !hasPin)
            throw new InvalidDataException("PIN lock is configured without valid PIN material.");
        int onlineRaw = row.GetInt32(8);
        var onlineVis = Enum.IsDefined(typeof(OnlineStatusVisibility), onlineRaw)
            ? (OnlineStatusVisibility)onlineRaw
            : OnlineStatusVisibility.FriendsOnly;
        return new PrivacyPreferences(mode, mode == AppLockMode.Pin && hasPin, row.GetInt32(4) != 0, row.GetInt32(5) != 0,
            row.GetInt32(6) != 0, row.GetInt32(7) != 0, onlineVis, row.GetInt32(9) != 0, row.GetInt32(10) != 0);
    });

    public void SetEnrollmentPrivacy(bool restrictActivity) => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        // Persist individual controls only. Never store a risk category or replace a lock.
        cmd.CommandText = """
            INSERT INTO local_privacy(id, lock_mode, screen_protection, verify_downloads,
                online_status_visibility, show_typing_indicators, show_group_typing_indicators)
            VALUES(1, 0, $protect, $protect, $visibility, $typing, 0)
            ON CONFLICT(id) DO UPDATE SET
                screen_protection=excluded.screen_protection,
                verify_downloads=excluded.verify_downloads,
                online_status_visibility=excluded.online_status_visibility,
                show_typing_indicators=excluded.show_typing_indicators,
                show_group_typing_indicators=0;
            """;
        cmd.Parameters.AddWithValue("$protect", restrictActivity ? 1 : 0);
        cmd.Parameters.AddWithValue("$typing", restrictActivity ? 0 : 1);
        cmd.Parameters.AddWithValue("$visibility", (int)(restrictActivity
            ? OnlineStatusVisibility.Nobody : OnlineStatusVisibility.FriendsOnly));
        cmd.ExecuteNonQuery();
    });

    public void SetPinLock(string pin)
    {
        var check = LocalCodePolicy.Validate(pin);
        if (!check.IsValid) throw new ArgumentException(check.ErrorMessage ?? "Choose a stronger PIN.", nameof(pin));

        string normalized = NormalizePin(pin);
        byte[] salt = RandomNumberGenerator.GetBytes(PinSaltLength);
        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(normalized);
        byte[] hash = Rfc2898DeriveBytes.Pbkdf2(utf8, salt, PinIterations, HashAlgorithmName.SHA256, PinHashLength);
        try
        {
            RunWriteTransaction((conn, tx) =>
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT INTO local_privacy(id, lock_mode, pin_hash, pin_salt, pin_iterations)
                    VALUES(1, $mode, $hash, $salt, $iterations)
                    ON CONFLICT(id) DO UPDATE SET
                        lock_mode=excluded.lock_mode, pin_hash=excluded.pin_hash,
                        pin_salt=excluded.pin_salt, pin_iterations=excluded.pin_iterations;
                    """;
                cmd.Parameters.AddWithValue("$mode", (int)AppLockMode.Pin);
                cmd.Parameters.AddWithValue("$hash", hash);
                cmd.Parameters.AddWithValue("$salt", salt);
                cmd.Parameters.AddWithValue("$iterations", PinIterations);
                cmd.ExecuteNonQuery();
            });
        }
        finally
        {
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(utf8);
            CryptographicOperations.ZeroMemory(hash);
        }
    }

    public void SetScreenProtection(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, pin_hash, pin_salt, pin_iterations, screen_protection)
                VALUES(1, 0, NULL, NULL, 0, $protect)
                ON CONFLICT(id) DO UPDATE SET screen_protection=excluded.screen_protection;
                """;
            cmd.Parameters.AddWithValue("$protect", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetDownloadVerification(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, verify_downloads)
                VALUES(1, 0, $verify)
                ON CONFLICT(id) DO UPDATE SET verify_downloads=excluded.verify_downloads;
                """;
            cmd.Parameters.AddWithValue("$verify", enabled);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetCleanMediaMetadata(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, clean_media_metadata)
                VALUES(1, 0, $clean)
                ON CONFLICT(id) DO UPDATE SET clean_media_metadata=excluded.clean_media_metadata;
                """;
            cmd.Parameters.AddWithValue("$clean", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetOnlineStatusVisibility(OnlineStatusVisibility visibility)
    {
        if (!Enum.IsDefined(visibility)) throw new ArgumentOutOfRangeException(nameof(visibility));
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, online_status_visibility)
                VALUES(1, 0, $vis)
                ON CONFLICT(id) DO UPDATE SET online_status_visibility=excluded.online_status_visibility;
                """;
            cmd.Parameters.AddWithValue("$vis", (int)visibility);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetShowTypingIndicators(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, show_typing_indicators)
                VALUES(1, 0, $show)
                ON CONFLICT(id) DO UPDATE SET show_typing_indicators=excluded.show_typing_indicators;
                """;
            cmd.Parameters.AddWithValue("$show", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        });
    }

    public void SetShowGroupTypingIndicators(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, show_group_typing_indicators)
                VALUES(1, 0, $show)
                ON CONFLICT(id) DO UPDATE SET show_group_typing_indicators=excluded.show_group_typing_indicators;
                """;
            cmd.Parameters.AddWithValue("$show", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        });
    }

    // Off by default: locked screens never display @username or account identity unless opted in.
    public void SetShowAccountNameOnLockScreen(bool enabled)
    {
        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, show_account_name_on_lock_screen)
                VALUES(1, 0, $show)
                ON CONFLICT(id) DO UPDATE SET show_account_name_on_lock_screen=excluded.show_account_name_on_lock_screen;
                """;
            cmd.Parameters.AddWithValue("$show", enabled ? 1 : 0);
            cmd.ExecuteNonQuery();
        });
    }

    // Authenticated recovery only: clears a PIN mode whose stored material is malformed.
    public bool ResetMalformedPinLock() => RunWriteTransaction((conn, tx) =>
    {
        bool hasPin;
        int rawMode;
        using (var read = conn.CreateCommand())
        {
            read.Transaction = tx;
            read.CommandText = "SELECT lock_mode, pin_hash, pin_salt, pin_iterations FROM local_privacy WHERE id=1;";
            using var row = read.ExecuteReader();
            if (!row.Read()) return false;
            rawMode = row.GetInt32(0);
            object hash = row.GetValue(1), salt = row.GetValue(2);
            hasPin = hash is byte[] { Length: PinHashLength } &&
                salt is byte[] { Length: PinSaltLength } && row.GetInt32(3) >= 100_000;
        }
        if (rawMode != (int)AppLockMode.Pin || hasPin) return false;
        using var update = conn.CreateCommand();
        update.Transaction = tx;
        update.CommandText = """
            UPDATE local_privacy
            SET lock_mode = $normal, pin_hash = NULL, pin_salt = NULL, pin_iterations = 0
            WHERE id = 1;
            """;
        update.Parameters.AddWithValue("$normal", (int)AppLockMode.Normal);
        return update.ExecuteNonQuery() == 1;
    });

    public void SetLockMode(AppLockMode mode)
    {
        if (!Enum.IsDefined(mode)) throw new ArgumentOutOfRangeException(nameof(mode));
        if (mode == AppLockMode.Pin && !ReadPrivacyPreferences().HasPin)
            throw new InvalidOperationException("Set a PIN before enabling app lock.");
        if (mode == AppLockMode.Pin) return;

        RunWriteTransaction((conn, tx) =>
        {
            using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, pin_hash, pin_salt, pin_iterations)
                VALUES(1, $mode, NULL, NULL, 0)
                ON CONFLICT(id) DO UPDATE SET
                    lock_mode=excluded.lock_mode, pin_hash=NULL, pin_salt=NULL, pin_iterations=0;
                """;
            cmd.Parameters.AddWithValue("$mode", (int)mode);
            cmd.ExecuteNonQuery();
        });
    }

    // The attempt counter lives in the vault so restarting the app does not reset it.
    public int AddPinFailure() => RunWriteTransaction((conn, tx) =>
    {
        using (var bump = conn.CreateCommand())
        {
            bump.Transaction = tx;
            bump.CommandText = """
                INSERT INTO local_privacy(id, lock_mode, pin_failures) VALUES(1, 0, 1)
                ON CONFLICT(id) DO UPDATE SET pin_failures = pin_failures + 1;
                """;
            bump.ExecuteNonQuery();
        }
        using var read = conn.CreateCommand();
        read.Transaction = tx;
        read.CommandText = "SELECT pin_failures FROM local_privacy WHERE id=1;";
        return Convert.ToInt32(read.ExecuteScalar());
    });

    public int ReadPinFailures() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT pin_failures FROM local_privacy WHERE id=1;";
        object? value = cmd.ExecuteScalar();
        return value is null or DBNull ? 0 : Convert.ToInt32(value);
    });

    public (int Failures, string? Handle) ReadPinGate() => RunRead(conn =>
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT pin_failures, CASE WHEN show_account_name_on_lock_screen = 1
                THEN (SELECT handle FROM account_meta WHERE id = 1) END
            FROM local_privacy
            WHERE id = 1 AND lock_mode = $pin AND typeof(pin_hash) = 'blob' AND length(pin_hash) = $hash
                AND typeof(pin_salt) = 'blob' AND length(pin_salt) = $salt AND pin_iterations >= 100000;
            """;
        cmd.Parameters.AddWithValue("$pin", (int)AppLockMode.Pin);
        cmd.Parameters.AddWithValue("$hash", PinHashLength);
        cmd.Parameters.AddWithValue("$salt", PinSaltLength);
        using var row = cmd.ExecuteReader();
        if (!row.Read()) throw new InvalidDataException("PIN lock data is unavailable.");
        return (row.GetInt32(0), row.IsDBNull(1) ? null : row.GetString(1));
    });

    public void ResetPinFailures() => RunWriteTransaction((conn, tx) =>
    {
        using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "UPDATE local_privacy SET pin_failures = 0 WHERE id = 1;";
        cmd.ExecuteNonQuery();
    });
    public bool VerifyPin(string? pin)
    {
        if (string.IsNullOrEmpty(pin)) return false;
        string normalized = NormalizePin(pin);

        byte[]? salt = null;
        byte[]? expected = null;
        int iterations = 0;
        RunRead(conn =>
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT lock_mode, pin_hash, pin_salt, pin_iterations FROM local_privacy WHERE id=1;";
            using var row = cmd.ExecuteReader();
            if (!row.Read() || row.GetInt32(0) != (int)AppLockMode.Pin) return 0;
            if (row.IsDBNull(1) || row.IsDBNull(2)) return 0;
            expected = row.GetFieldValue<byte[]>(1);
            salt = row.GetFieldValue<byte[]>(2);
            iterations = row.GetInt32(3);
            return 0;
        });

        if (expected is not { Length: PinHashLength } || salt is not { Length: PinSaltLength } || iterations < 100_000)
            return false;

        byte[] utf8 = System.Text.Encoding.UTF8.GetBytes(normalized);
        byte[] actual = Rfc2898DeriveBytes.Pbkdf2(utf8, salt, iterations, HashAlgorithmName.SHA256, PinHashLength);
        try
        {
            return CryptographicOperations.FixedTimeEquals(actual, expected);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(utf8);
            CryptographicOperations.ZeroMemory(actual);
            CryptographicOperations.ZeroMemory(salt);
            CryptographicOperations.ZeroMemory(expected);
        }
    }

    private static string NormalizePin(string pin) => pin.Normalize(System.Text.NormalizationForm.FormC);
}
