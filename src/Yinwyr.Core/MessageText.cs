using System.Text;

namespace Yinwyr.Core;

// One rule for message text and drafts: line feeds only, no whitespace at the edges,
// and at most one blank line in a row. Empty or whitespace-only text becomes "".
public static class MessageText
{
    public static string Normalize(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return Collapse(Lines(text).Trim());
    }

    // While typing, blank lines follow the same rule and line endings are already
    // line feeds, but trailing spaces stay so the next word can be typed.
    public static string WhileTyping(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        string value = Lines(text);
        int first = 0;
        while (first < value.Length && char.IsWhiteSpace(value[first])) first++;
        // Only whitespace so far: a line break would just grow an empty draft.
        if (first == value.Length) return value.Contains('\n') ? "" : value;
        if (first > 0 && value.AsSpan(0, first).Contains('\n')) value = value[first..];
        return Collapse(value);
    }

    private static string Lines(string text) => text.Replace("\r\n", "\n").Replace('\r', '\n');

    private static string Collapse(string value)
    {
        if (value.Length == 0) return "";
        var builder = new StringBuilder(value.Length);
        int newlines = 0;
        foreach (char c in value)
        {
            if (c == '\n')
            {
                // A single break or one blank line is kept; more in a row adds nothing.
                if (++newlines <= 2) builder.Append(c);
                continue;
            }
            newlines = 0;
            builder.Append(c);
        }
        return builder.ToString();
    }
}
