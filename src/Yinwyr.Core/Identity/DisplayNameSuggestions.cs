namespace Yinwyr.Core.Identity;

public static class DisplayNameSuggestions
{
    private static readonly string[] Titles = ["Mrs", "Mr", "Ms"];

    private static readonly string[] FirstNames =
    [
        "Ada", "Aisha", "Akira", "Alex", "Ali", "Amara", "Amir", "Ana", "Anika", "Arjun",
        "Avery", "Ben", "Camila", "Casey", "Chloe", "Daniel", "David", "Dina", "Eden", "Eli",
        "Elena", "Ella", "Emi", "Emma", "Eva", "Farah", "Felix", "Hana", "Hannah", "Harper",
        "Hugo", "Idris", "Imani", "Iris", "Isabel", "Jack", "Jade", "James", "Jamie", "Jane",
        "Jin", "John", "Jordan", "Julia", "Kai", "Layla", "Leah", "Leo", "Liam", "Lina",
        "Luca", "Luis", "Maya", "Mei", "Mia", "Mila", "Mina", "Mira", "Nadia", "Naomi",
        "Nina", "Noah", "Nora", "Omar", "Oscar", "Priya", "Rafael", "Ravi", "Rina", "Robin",
        "Rosa", "Ruby", "Sam", "Sara", "Sofia", "Sora", "Tariq", "Tessa", "Theo", "Victor",
        "Yara", "Yuki", "Zara", "Zoe"
    ];

    private static readonly string[] LastNames =
    [
        "Almeida", "Anand", "Baker", "Bell", "Bennett", "Carter", "Chen", "Clark", "Costa",
        "Das", "Diaz", "Ellis", "Garcia", "Hassan", "Hill", "Ibrahim", "Ito", "Jain", "Kaur",
        "Khan", "Kim", "Lee", "Lin", "Lopez", "Martin", "Miller", "Morgan", "Murphy", "Ng",
        "Nguyen", "Novak", "Park", "Patel", "Perez", "Reed", "Rivera", "Rossi", "Roy",
        "Santos", "Shah", "Sharma", "Singh", "Smith", "Tan", "Taylor", "Tran", "Wang", "Wong"
    ];

    public static string Generate(string username, string? avoid = null)
    {
        string letters = string.Concat(username.Take(32).Where(char.IsAsciiLetter));

        var match = FindName(letters);
        if (match.First is null)
        {
            foreach (string prefix in Titles)
            {
                if (!letters.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

                string remainder = letters[prefix.Length..];
                var titledMatch = FindName(remainder);
                string? last = titledMatch.Last ?? FindLastName(remainder);
                if (last is not null)
                {
                    string titled = $"{prefix}. {last}";
                    if (titledMatch.First is null)
                    {
                        if (!SameName(titled, avoid)) return titled;
                        break;
                    }

                    string full = $"{titledMatch.First} {last}";
                    if (avoid is null) return full;
                    if (SameName(full, avoid)) return titled;
                    match = titledMatch;
                    break;
                }
            }
        }

        if (match.First is { } first)
        {
            if (match.Last is { } surname && avoid is null) return $"{first} {surname}";
            if (!SameName(first, avoid)) return first;
        }

        if (avoid is null && letters.Length > 0) return ClosestFirstName(letters);

        string given = FirstNames[Random.Shared.Next(FirstNames.Length)];
        string family = LastNames[Random.Shared.Next(LastNames.Length)];
        string suggestion = Random.Shared.Next(3) == 0 ? given : $"{given} {family}";
        if (!SameName(suggestion, avoid)) return suggestion;
        return suggestion == given ? $"{given} {family}" : given;
    }

    private static bool SameName(string value, string? other) =>
        string.Equals(value, other, StringComparison.OrdinalIgnoreCase);

    private static (string? First, string? Last) FindName(string letters)
    {
        foreach (string first in FirstNames)
        {
            if (SameName(first, letters)) return (first, null);
            if (letters.StartsWith(first, StringComparison.OrdinalIgnoreCase) &&
                FindLastName(letters[first.Length..]) is { } last)
                return (first, last);
        }
        return (null, null);
    }

    private static string? FindLastName(string letters) =>
        Array.Find(LastNames, name => SameName(name, letters));

    private static string ClosestFirstName(string letters)
    {
        string? prefix = null;
        string closest = FirstNames[0];
        int bestDistance = int.MaxValue;
        foreach (string name in FirstNames)
        {
            if (letters.StartsWith(name, StringComparison.OrdinalIgnoreCase) &&
                (prefix is null || name.Length > prefix.Length))
                prefix = name;

            int distance = EditDistance(letters, name);
            if (distance >= bestDistance) continue;

            bestDistance = distance;
            closest = name;
        }
        return prefix ?? closest;
    }

    private static int EditDistance(string left, string right)
    {
        Span<int> row = stackalloc int[right.Length + 1];
        for (int j = 0; j < row.Length; j++) row[j] = j;

        for (int i = 0; i < left.Length; i++)
        {
            int previous = row[0];
            row[0] = i + 1;
            char letter = char.ToLowerInvariant(left[i]);
            for (int j = 0; j < right.Length; j++)
            {
                int above = row[j + 1];
                int substitution = previous + (letter == char.ToLowerInvariant(right[j]) ? 0 : 1);
                row[j + 1] = Math.Min(substitution, 1 + Math.Min(above, row[j]));
                previous = above;
            }
        }
        return row[^1];
    }
}
