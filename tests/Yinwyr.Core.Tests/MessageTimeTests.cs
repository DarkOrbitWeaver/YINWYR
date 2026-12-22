using System.Globalization;
using Xunit;
using Yinwyr.Core;

namespace Yinwyr.Core.Tests;

public sealed class MessageTimeTests
{
    [Fact]
    public void Older_Messages_Show_Their_Date_Instead_Of_Only_A_Clock_Time()
    {
        var culture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            var today = new DateTime(2026, 1, 2);
            Assert.Equal("Today", MessageTime.Day(new DateTime(2026, 1, 2, 23, 59, 0), today));
            Assert.Equal("1 January", MessageTime.Day(new DateTime(2026, 1, 1, 23, 59, 0), today));
            Assert.Equal("31 December 2025", MessageTime.Day(new DateTime(2025, 12, 31), today));
            Assert.Equal("09:05", MessageTime.ListTime(new DateTime(2026, 1, 2, 9, 5, 0), today));
            Assert.Equal("1 Jan", MessageTime.ListTime(new DateTime(2026, 1, 1, 9, 5, 0), today));
            Assert.Equal("31 Dec 2025", MessageTime.ListTime(new DateTime(2025, 12, 31), today));
        }
        finally { CultureInfo.CurrentCulture = culture; }
    }
}
