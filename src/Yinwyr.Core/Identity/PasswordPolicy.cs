using System.Globalization;
using System.Text;

namespace Yinwyr.Core.Identity;

public sealed record PasswordCheckResult(bool IsValid, string? ErrorMessage);

// Blueprint Section 3 optional local preference validator.
// Never derives or recovers keys, and never acts as sole authentication authority.
public static class LocalCodePolicy
{
    public const int MinLengthGeneral = 5;
    public const int MinLengthDecimal = 6;
    public const int MaxLength = 128;
    public const int MaxFailuresBeforeCancel = 5;

    private static readonly HashSet<string> CommonDecimalCodes = new(StringComparer.Ordinal)
    {
        "000000", "111111", "123123", "121212", "112233", "102030", "123321",
        "123456", "654321", "1234567", "12345678", "123456789", "1234567890",
        "00000000", "258025", "135790", "147258", "159753", "010203", "111222",
        "200000", "199000", "202020", "696969", "420420", "314159", "271828"
    };

    public static PasswordCheckResult Validate(string? rawInput)
    {
        if (rawInput is null)
            return new PasswordCheckResult(false, "Enter at least 5 characters.");

        string normalized = rawInput.Normalize(NormalizationForm.FormC);
        int scalarCount = 0;
        var foldedDigits = new List<int>(normalized.Length);
        bool allDecimal = true;
        Span<char> utf16 = stackalloc char[2];

        foreach (Rune rune in normalized.EnumerateRunes())
        {
            scalarCount++;
            if (scalarCount > MaxLength)
                return new PasswordCheckResult(false, "Use 128 characters or fewer.");

            int utf16Len = rune.EncodeToUtf16(utf16);
            int digit = CharUnicodeInfo.GetDecimalDigitValue(new string(utf16[..utf16Len]), 0);
            if (digit >= 0)
                foldedDigits.Add(digit);
            else
                allDecimal = false;
        }

        if (allDecimal)
        {
            if (scalarCount < MinLengthDecimal)
                return new PasswordCheckResult(false, "Use at least 6 digits for a numeric code.");

            if (IsWeakDecimalCode(foldedDigits))
                return new PasswordCheckResult(false, "Choose a less predictable numeric code.");

            return new PasswordCheckResult(true, null);
        }

        if (scalarCount < MinLengthGeneral)
            return new PasswordCheckResult(false, "Use at least 5 characters.");

        return new PasswordCheckResult(true, null);
    }

    private static bool IsWeakDecimalCode(IReadOnlyList<int> digits)
    {
        if (digits.Count == 0) return true;

        // Reject single repeated digit (e.g. 777777)
        bool allSame = true;
        for (int i = 1; i < digits.Count; i++)
        {
            if (digits[i] != digits[0])
            {
                allSame = false;
                break;
            }
        }
        if (allSame) return true;

        // Reject straight ascending or descending runs including wraparound (e.g. 789012, 210987)
        bool ascending = true;
        bool descending = true;
        for (int i = 1; i < digits.Count; i++)
        {
            if ((digits[i - 1] + 1) % 10 != digits[i])
                ascending = false;
            if ((digits[i - 1] + 9) % 10 != digits[i])
                descending = false;
        }
        if (ascending || descending) return true;

        // Folded ASCII string check against versioned offline list
        Span<char> ascii = digits.Count <= 128 ? stackalloc char[digits.Count] : new char[digits.Count];
        for (int i = 0; i < digits.Count; i++)
            ascii[i] = (char)('0' + digits[i]);

        return CommonDecimalCodes.Contains(new string(ascii));
    }
}
