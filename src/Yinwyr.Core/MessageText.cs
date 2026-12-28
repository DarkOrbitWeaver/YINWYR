namespace Yinwyr.Core;

// One rule for message text and drafts: line feeds only, no whitespace at the edges,
// and at most one blank line in a row. A line holding only spaces or tabs is a
// blank line. Empty or whitespace-only text becomes "".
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

    private static string Lines(string text) => text.Contains('\r')
        ? text.Replace("\r\n", "\n").Replace('\r', '\n') : text;

    private static string Collapse(string value)
    {
        if (!value.Contains('\n')) return value;
        string[] lines = value.Split('\n');
        var emitted = new List<string>(lines.Length);
        bool inBlankRun = false;
        // Interior lines: a run of blank lines (empty or spaces/tabs only) is
        // kept as one blank line. The final segment is the line still being
        // typed, so it is kept exactly as-is.
        for (int i = 0; i < lines.Length - 1; i++)
        {
            string line = lines[i];
            if (string.IsNullOrWhiteSpace(line))
            {
                if (inBlankRun) continue;
                inBlankRun = true;
                emitted.Add("");
            }
            else
            {
                inBlankRun = false;
                emitted.Add(line);
            }
        }
        emitted.Add(lines[^1]);
        return string.Join("\n", emitted);
    }
}
