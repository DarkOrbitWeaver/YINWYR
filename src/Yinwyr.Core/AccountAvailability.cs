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
    public const bool CanSignIn = true;
    public const bool CanCreateAccount = true;
    public static bool CanLinkDevices => true;
    public static bool CanRecoverAccount => false;
    public const bool CanSendMessages = true;
    public const bool CanSendAttachments = true;
    public static bool CanUseVoiceNotes => true;
    public static bool CanPreviewImages => true;
    public static bool CanUseStickers => true;
    public const bool CanInviteContacts = true;
    public const bool CanSyncHistory = false;
    public static bool CanUseCalls => true;
#endif
}
