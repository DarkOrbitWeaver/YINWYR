using System.Globalization;

namespace Yinwyr.Core.Messaging;

public static class MessageLinks
{
    private const int MaxLinks = 8;
    private static readonly string[] PrivateSuffixes =
        ["localhost", "local", "internal", "lan", "home", "onion", "arpa", "invalid", "test", "example"];

    public static IReadOnlyList<Uri> Find(string text)
    {
        var links = new List<Uri>();
        if (text.Length > 8192) return links;
        int offset = 0;
        while (links.Count < MaxLinks)
        {
            int start = text.IndexOf("https://", offset, StringComparison.OrdinalIgnoreCase);
            if (start < 0) break;
            int end = start + 8;
            while (end < text.Length && !char.IsWhiteSpace(text[end]) && text[end] is not ('<' or '>' or '"' or '\'' or '`')) end++;
            int next = end;
            while (end > start + 8 && text[end - 1] is '.' or ',' or '!' or '?' or ';' or ':' or ')' or ']' or '}') end--;
            if (TryCreate(text[start..end], out var link) && !links.Contains(link)) links.Add(link);
            offset = Math.Max(next, start + 8);
        }
        return links;
    }

    public static bool TryCreate(string value, out Uri link)
    {
        link = null!;
        if (value.Length is < 9 or > 2048 || !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            value.Any(c => char.IsWhiteSpace(c) || char.IsControl(c) || c == '\\' ||
                char.GetUnicodeCategory(c) == UnicodeCategory.Format)) return false;
        int authorityEnd = value.IndexOfAny(['/', '?', '#'], 8);
        if (authorityEnd < 0) authorityEnd = value.Length;
        string authority = value[8..authorityEnd];
        // Reject credentials, encoded hosts, IP literals and explicit ports before URI normalization.
        if (authority.Length == 0 || authority.IndexOfAny(['@', '%', ':', '[', ']']) >= 0 ||
            !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            uri.HostNameType != UriHostNameType.Dns || uri.UserInfo.Length != 0) return false;
        string host;
        try { host = uri.IdnHost.ToLowerInvariant(); }
        catch (UriFormatException) { return false; }
        string[] labels = host.Split('.');
        if (host.Length > 253 || labels.Length < 2 || labels.Any(label => label.Length is < 1 or > 63 ||
                label[0] == '-' || label[^1] == '-' || label.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-')) ||
            !labels[^1].Any(char.IsAsciiLetter) ||
            PrivateSuffixes.Any(suffix => host == suffix || host.EndsWith("." + suffix, StringComparison.Ordinal))) return false;
        for (int i = authorityEnd; i + 2 < value.Length; i++)
        {
            if (value[i] != '%' || !byte.TryParse(value.AsSpan(i + 1, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out byte b)) continue;
            if (b < 0x20 || b == 0x7f || b == '\\') return false;
        }
        try { link = new UriBuilder(uri) { Host = host, Port = -1 }.Uri; }
        catch (UriFormatException) { return false; }
        return true;
    }
}
