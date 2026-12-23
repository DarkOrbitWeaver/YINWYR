using System.Security.Cryptography;

namespace Yinwyr.Core.Encoding;

internal static class UntrustedInput
{
    // What reading bytes made by someone else can end in. Parsing them must never fail in a way its caller
    // doesn't expect, or one hostile record would stop everything that is read after it.
    internal static bool IsRejection(Exception ex) => ex is InvalidDataException or CryptographicException or
        InvalidOperationException or ArgumentException or OverflowException or FormatException or NotSupportedException;
}
