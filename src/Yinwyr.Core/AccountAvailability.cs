namespace Yinwyr.Core;

public static class AccountAvailability
{
    // Enable authentication and messaging only after the protocol, vault, and independent freshness checks qualify.
    public const bool CanSignIn = false;
    public const bool CanCreateAccount = false;
    public const bool CanSendMessages = false;
    public const bool CanInviteContacts = false;
    public const bool CanSyncHistory = false;
}
