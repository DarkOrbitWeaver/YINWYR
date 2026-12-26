using Xunit;
using Yinwyr.Core.Identity;

namespace Yinwyr.Core.Tests;

public sealed class DisplayNameTests
{
    [Theory]
    [InlineData("john_smith42", "John Smith")]
    [InlineData("mrjohnsmith", "John Smith")]
    [InlineData("mr_smith", "Mr. Smith")]
    [InlineData("nadia_88", "Nadia")]
    [InlineData("nadiya123", "Nadia")]
    [InlineData("nadialovesthesea", "Nadia")]
    public void SuggestsNamesFromUsernames(string username, string expected)
    {
        Assert.Equal(expected, DisplayNameSuggestions.Generate(username));
    }

    [Theory]
    [InlineData("xkjzq928")]
    [InlineData("12345")]
    public void UnrecognizedHandlesStillGetValidNames(string username)
    {
        string name = DisplayNameSuggestions.Generate(username);
        Assert.True(HandleRules.TryValidateCleanDisplayName(name, out string clean, out _));
        Assert.Equal(name, clean);
    }

    [Fact]
    public void ShuffleOffersDifferentValidNames()
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? previous = "Nadia";
        for (int i = 0; i < 40; i++)
        {
            string name = DisplayNameSuggestions.Generate("xkjzq928", avoid: previous);
            Assert.True(HandleRules.TryValidateCleanDisplayName(name, out string clean, out string error),
                $"Generated name '{name}' failed validation: {error}");
            Assert.Equal(name, clean);
            Assert.NotEqual(previous, name);
            seen.Add(name);
            previous = name;
        }
        Assert.True(seen.Count >= 10);
    }

    [Fact]
    public void ShuffleCanUseATitlePresentInTheUsername()
    {
        Assert.Equal("Mr. Smith", DisplayNameSuggestions.Generate("mrjohnsmith", avoid: "John Smith"));
        Assert.Equal("John", DisplayNameSuggestions.Generate("mrjohnsmith", avoid: "Mr. Smith"));
        Assert.Equal("John", DisplayNameSuggestions.Generate("johnsmith", avoid: "John Smith"));
    }

    [Theory]
    [InlineData("Nadia Benali", "Nadia Benali")]
    [InlineData("  Sam_B.   2  ", "Sam_B. 2")]
    [InlineData("O'Connor-Lee", "O'Connor-Lee")]
    [InlineData("Zoé", "Zoé")]
    [InlineData("太郎", "太郎")]
    [InlineData("Maya ✨", "Maya ✨")]
    [InlineData("Shadow Fox 🦊", "Shadow Fox 🦊")]
    [InlineData("Chef 🧑‍🍳", "Chef 🧑‍🍳")]
    public void TryValidateCleanDisplayName_AcceptsCleanNamesAndKnownEmojis(string input, string expected)
    {
        bool ok = HandleRules.TryValidateCleanDisplayName(input, out string clean, out string error);
        Assert.True(ok, $"Expected '{input}' to pass, got: {error}");
        Assert.Equal(expected, clean);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\u200B\u200C\uFEFF")]
    [InlineData("\u3164\u2800")]
    [InlineData("\u202Eadmin")]
    [InlineData("$$$")]
    [InlineData("Alex@Home")]
    [InlineData("Hey!!!")]
    [InlineData("...")]
    [InlineData("✨🔥")]
    [InlineData("Too many emojis 😀😃😄😁")]
    [InlineData("Z\u0301\u0302\u0303\u0304a")]
    [InlineData("yinwyr")]
    [InlineData("Official Support")]
    [InlineData("admin")]
    [InlineData("12345678901234567890123456789012345678901")]
    public void TryValidateCleanDisplayName_RejectsEmptyInvisibleSpamReservedAndTooLong(string input)
    {
        Assert.False(HandleRules.TryValidateCleanDisplayName(input, out _, out string error));
        Assert.False(string.IsNullOrWhiteSpace(error));
    }

    [Fact]
    public void SanitizeDisplayText_StripsZeroWidthAndBlankFillers()
    {
        string result = HandleRules.SanitizeDisplayText("N\u200Ba\uFEFFd\u3164i\u2800a\u202E", 64);
        Assert.Equal("Nadia", result);
    }
}
