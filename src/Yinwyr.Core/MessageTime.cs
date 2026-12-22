using System.Globalization;

namespace Yinwyr.Core;

// Day labels in a chat and the time shown beside it in the chat list.
internal static class MessageTime
{
    internal static string Day(DateTime local, DateTime today) =>
        local.Date == today.Date ? "Today"
            : local.ToString(local.Year == today.Year ? "d MMMM" : "d MMMM yyyy", CultureInfo.CurrentCulture);

    internal static string ListTime(DateTime local, DateTime today) =>
        local.Date == today.Date ? local.ToString("HH:mm", CultureInfo.InvariantCulture)
            : local.ToString(local.Year == today.Year ? "d MMM" : "d MMM yyyy", CultureInfo.CurrentCulture);
}
