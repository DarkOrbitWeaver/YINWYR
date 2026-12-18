using System.Security.Cryptography;
using Yinwyr.Core.Identity;
using Yinwyr.Core.Platform;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class PasswordCredentialTests
{
    [Fact]
    public void PasswordPolicyKeepsLongPassphrasesAndRejectsShortOrBlankInput()
    {
        Assert.False(AccountPassword.Validate(null).IsValid);
        Assert.False(AccountPassword.Validate("short").IsValid);
        Assert.False(AccountPassword.Validate("        ").IsValid);
        Assert.False(AccountPassword.Validate(new string('a', AccountPassword.MaxLength + 1)).IsValid);
        Assert.True(AccountPassword.Validate("correct horse battery staple").IsValid);
        Assert.True(AccountPassword.Validate("pässwörd with 8+ chars").IsValid);
        Assert.True(AccountPassword.Validate("12345678").IsValid);
    }

    [Fact]
    public void PasswordKeyDependsOnSaltAndNormalizedPassword()
    {
        byte[] salt = Enumerable.Range(0, AccountPassword.SaltLength).Select(i => (byte)i).ToArray();
        byte[] other = Enumerable.Range(1, AccountPassword.SaltLength).Select(i => (byte)i).ToArray();
        byte[] first = AccountPassword.DeriveKey("Caf\u00E9 passphrase", salt);
        byte[] normalized = AccountPassword.DeriveKey("Cafe\u0301 passphrase", salt);
        byte[] salted = AccountPassword.DeriveKey("Caf\u00E9 passphrase", other);
        byte[] otherPassword = AccountPassword.DeriveKey("Caf\u00E9 passphrase!", salt);
        try
        {
            Assert.Equal(AccountPassword.KeyLength, first.Length);
            Assert.Equal(first, normalized);
            Assert.NotEqual(first, salted);
            Assert.NotEqual(first, otherPassword);
            Assert.Throws<ArgumentException>(() => AccountPassword.DeriveKey("short", salt));
            Assert.Throws<ArgumentException>(() => AccountPassword.DeriveKey("long enough password", new byte[3]));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(first);
            CryptographicOperations.ZeroMemory(normalized);
            CryptographicOperations.ZeroMemory(salted);
            CryptographicOperations.ZeroMemory(otherPassword);
        }
    }

    [Fact]
    public void IndependentUnlockRecordRoundTripsAndRejectsMalformedInput()
    {
        byte[] secret = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        string record = UnlockSecretText.Format(secret);
        Assert.Equal(71, record.Length);
        Assert.True(UnlockSecretText.TryParse(record.ToLowerInvariant(), out var parsed));
        Assert.Equal(secret, parsed);
        Assert.True(UnlockSecretText.TryParse(record.Replace("-", " \n"), out parsed));
        Assert.Equal(secret, parsed);
        Assert.False(UnlockSecretText.TryParse(record.AsSpan(0, record.Length - 1), out parsed));
        Assert.Empty(parsed);
        Assert.False(UnlockSecretText.TryParse(record + "00", out _));
        Assert.False(UnlockSecretText.TryParse(record.Replace('A', 'G'), out _));
    }
}