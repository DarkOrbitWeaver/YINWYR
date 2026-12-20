namespace Yinwyr.Core.Platform;

// Result of the fresh device check before an explicit export. Dismissal is an ordinary
// user choice, so the caller returns quietly instead of showing a failure.
public enum DeviceVerificationResult
{
    Dismissed,
    Verified
}

// The platform cannot run the check (no screen lock or Windows Hello, locked out, policy).
// The export must stop. The message is user-facing and shown as written.
public sealed class DeviceVerificationUnavailableException(string message) : Exception(message);
