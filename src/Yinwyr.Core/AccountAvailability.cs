namespace Yinwyr.Core;

public static class AccountAvailability
{
#if DEBUG
    private static bool debugOverride;

    public static void SetDebugOverride(bool enabled) => debugOverride = enabled;

    public static bool CanSignIn => debugOverride;
    public static bool CanCreateAccount => debugOverride;
    public static bool CanLinkDevices => debugOverride;
    public static bool CanRecoverAccount => debugOverride;
    public static bool CanSendMessages => debugOverride;
    public static bool CanSendAttachments => debugOverride;
    public static bool CanUseVoiceNotes => debugOverride;
    public static bool CanPreviewImages => debugOverride;
    public static bool CanUseStickers => debugOverride;
    public static bool CanInviteContacts => debugOverride;
    public static bool CanSyncHistory => debugOverride;
    public static bool CanUseCalls => debugOverride;
#else
    // Enable authentication and messaging only after the protocol, vault, and independent freshness checks qualify.
    public const bool CanSignIn = false;
    public const bool CanCreateAccount = false;
    public static bool CanLinkDevices => false;
    public static bool CanRecoverAccount => false;
    public const bool CanSendMessages = false;
    public const bool CanSendAttachments = false;
    // Voice capture and playback also require platform permission, interruption and device checks.
    public static bool CanUseVoiceNotes => false;
    // Untrusted image decoding stays hidden until the platform and resource limits qualify.
    public static bool CanPreviewImages => false;
    public static bool CanUseStickers => false;
    public const bool CanInviteContacts = false;
    public const bool CanSyncHistory = false;
    // Calls stay hidden until a platform media endpoint passes qualification.
    public static bool CanUseCalls => false;
#endif
}
