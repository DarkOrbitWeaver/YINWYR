using System.Security.Cryptography;

namespace Yinwyr.Core.Platform;

public static class UnlockSecretText
{
    private const int SecretLength = 32;
    private const string Hex = "0123456789ABCDEF";

    public static string Format(ReadOnlySpan<byte> secret)
    {
        if (secret.Length != SecretLength) throw new ArgumentException("Expected 32 bytes.", nameof(secret));
        Span<char> text = stackalloc char[71];
        try
        {
            int pos = 0;
            for (int i = 0; i < secret.Length; i++)
            {
                if (i > 0 && i % 4 == 0) text[pos++] = '-';
                text[pos++] = Hex[secret[i] >> 4];
                text[pos++] = Hex[secret[i] & 15];
            }
            return new string(text);
        }
        finally { text.Clear(); }
    }

    public static bool TryParse(ReadOnlySpan<char> text, out byte[] secret)
    {
        secret = [];
        if (text.Length is < 64 or > 128) return false;
        Span<byte> bytes = stackalloc byte[SecretLength];
        try
        {
            int digits = 0;
            foreach (char c in text)
            {
                if (c is '-' or ' ' or '\r' or '\n') continue;
                int digit = c switch
                {
                    >= '0' and <= '9' => c - '0',
                    >= 'A' and <= 'F' => c - 'A' + 10,
                    >= 'a' and <= 'f' => c - 'a' + 10,
                    _ => -1
                };
                if (digit < 0 || digits >= 64) return false;
                if (digits % 2 == 0) bytes[digits / 2] = (byte)(digit << 4);
                else bytes[digits / 2] |= (byte)digit;
                digits++;
            }
            if (digits != 64) return false;
            secret = bytes.ToArray();
            return true;
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }
}
