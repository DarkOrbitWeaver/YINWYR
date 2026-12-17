namespace Yinwyr.Core;

public static class AccountAvailability
{
    // Enable authentication and messaging only after the protocol, vault, and independent freshness checks qualify.
    public const bool CanSignIn = false;
    public const bool CanCreateAccount = false;
    public static bool CanLinkDevices => false;
    public static bool CanRecoverAccount => false;
    public const bool CanSendMessages = false;
    public static bool CanSendAttachments => false;
    // Voice capture and playback also require platform permission, interruption and device checks.
    public static bool CanUseVoiceNotes => false;
    // Untrusted image decoding stays hidden until the platform and resource limits qualify.
    public static bool CanPreviewImages => false;
    public static bool CanUseStickers => false;
    public const bool CanInviteContacts = false;
    public const bool CanSyncHistory = false;
}
