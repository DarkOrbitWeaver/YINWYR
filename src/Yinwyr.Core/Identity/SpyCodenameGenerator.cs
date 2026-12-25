using System.Security.Cryptography;

namespace Yinwyr.Core.Identity;

// Generates playful, memorable spy-game display names completely independent of the account handle.
public static class SpyCodenameGenerator
{
    private static readonly string[] Adjectives =
    [
        "Velvet", "Stealth", "Midnight", "Turbo", "Rogue", "Ghostly", "Sneaky", "Tactical",
        "Phantom", "Cipher", "Slick", "Secret", "Covert", "Shadow", "Daring", "Silent",
        "Cosmic", "Crispy", "Pocket", "Wobbly", "Snazzy", "Ninja", "Lucky", "Sly",
        "Quantum", "Frosty", "Sunny", "Breezy", "Pixel", "Dizzy", "Misty", "Nifty",
        "Clumsy", "Zippy", "Sparky", "Fuzzy", "Grumpy", "Bold", "Swift", "Clever"
    ];

    private static readonly string[] Nouns =
    [
        "Toaster", "Potato", "Pickle", "Pigeon", "Teapot", "Waffle", "Badger", "Duck",
        "Bagel", "Llama", "Pretzel", "Otter", "Muffin", "Goose", "Noodle", "Taco",
        "Ferret", "Biscuit", "Raccoon", "Wombat", "Pancake", "Squirrel", "Avocado", "Walrus",
        "Croissant", "Penguin", "Nugget", "Hamster", "Baguette", "Lobster", "Dumpling", "Koala",
        "Cactus", "Capybara", "Falcon", "Platypus", "Turnip", "Marmot", "Falafel", "Gecko"
    ];

    public static string Generate(string? avoid = null)
    {
        for (int attempt = 0; attempt < 8; attempt++)
        {
            string adjective = Adjectives[RandomNumberGenerator.GetInt32(Adjectives.Length)];
            string noun = Nouns[RandomNumberGenerator.GetInt32(Nouns.Length)];
            string candidate = $"{adjective} {noun}";
            if (!string.Equals(candidate, avoid, StringComparison.OrdinalIgnoreCase))
                return candidate;
        }
        return $"{Adjectives[RandomNumberGenerator.GetInt32(Adjectives.Length)]} {Nouns[RandomNumberGenerator.GetInt32(Nouns.Length)]}";
    }
}
