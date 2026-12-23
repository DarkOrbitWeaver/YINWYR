using Xunit;
using Yinwyr.Core.Messaging;

namespace Yinwyr.Core.Tests;

public sealed class RetryAfterTests
{
    private const long Now = 1_700_000_000;

    [Fact]
    public void ShortRetryAfterDoesNotCancelTheBackoff()
    {
        Assert.Equal(Now + 200, MessagingEngine.ApplyRetryAfter(Now + 200, Now + 1000, Now, 60));
        Assert.Equal(Now + 600, MessagingEngine.ApplyRetryAfter(Now + 200, Now + 1000, Now, 600));
        Assert.Equal(Now + 1000, MessagingEngine.ApplyRetryAfter(Now + 200, Now + 1000, Now, 86400));
        Assert.Equal(Now + 200, MessagingEngine.ApplyRetryAfter(Now + 200, Now + 1000, Now, null));
    }
}
