using Yinwyr.Core.Messaging;
using Xunit;

namespace Yinwyr.Core.Tests;

public sealed class MessageLinkTests
{
    [Theory]
    [InlineData("http://example.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user@example.com/")]
    [InlineData("https://example.com:443/")]
    [InlineData("https://127.0.0.1/")]
    [InlineData("https://2130706433/")]
    [InlineData("https://[::1]/")]
    [InlineData("https://printer.local/")]
    [InlineData("https://localhost/")]
    [InlineData("https://example.com\\@evil.com/")]
    [InlineData("https://example.com/%0dtest")]
    [InlineData("https://example.com/\u202Etext")]
    public void RejectsUnsafeOrAmbiguousDestinations(string value) => Assert.False(MessageLinks.TryCreate(value, out _));

    [Fact]
    public void FindsBoundedLinksAndShowsAsciiHost()
    {
        var links = MessageLinks.Find("See (https://bücher.de/a), https://example.com/path. https://example.com/path.");
        Assert.Equal(2, links.Count);
        Assert.Equal("xn--bcher-kva.de", links[0].IdnHost);
        Assert.Equal("https://example.com/path", links[1].AbsoluteUri);
        Assert.Equal(8, MessageLinks.Find(string.Join(' ', Enumerable.Range(1, 12).Select(i => $"https://example.com/{i}"))).Count);
        Assert.Empty(MessageLinks.Find(new string('x', 8193)));
    }
}
