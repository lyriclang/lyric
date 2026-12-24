using System.Globalization;
using System.Text;

using static Lyric5.Tests.PackageFixture;

namespace Lyric5.Tests;

/// <summary>
/// <c>Zone.local()</c> is the system's zone. .NET is the second reader of it: it asks the same
/// system — the zone files, or on Windows the zone set in the system.
/// </summary>
[Collection("console")]
public class LocalZoneTests
{
    /// <summary>The offset at every hour of this year, winter and summer and both changes: the
    /// program writes the hours at which it differs from the hour before.</summary>
    [Fact]
    public void The_local_zone_has_the_systems_offset_at_every_hour_of_the_year()
    {
        // With 'TZ' set, std.time reads that; .NET on Windows does not.
        if (Environment.GetEnvironmentVariable("TZ") is not null) return;

        var start = new DateTimeOffset(DateTime.UtcNow.Year, 1, 1, 0, 0, 0, TimeSpan.Zero);
        var hours = (int)(start.AddYears(1) - start).TotalHours;
        var expected = new StringBuilder();
        long? last = null;
        for (var hour = 0; hour < hours; hour++)
        {
            var offset = (long)TimeZoneInfo.Local.GetUtcOffset(start.AddHours(hour)).TotalSeconds;
            if (offset != last) expected.Append(CultureInfo.InvariantCulture, $"{hour} {offset}\n");
            last = offset;
        }

        var root = Package(("lyric.toml", AppManifest), ("src/main.lyr", $$"""
            import std.io { println };
            import std.time { Instant, Zone };

            fn main(): void {
                let zone = Zone.local();
                var last = 1000000;
                for (hour in 0..{{hours}}) {
                    let at = Instant.ofEpochMillis({{start.ToUnixTimeMilliseconds()}} + hour * 3600000);
                    let offset = zone.offsetAt(at).secs();
                    if (offset != last) {
                        println(f"{hour} {offset}");
                        last = offset;
                    }
                }
            }
            """));

        Assert.Equal(expected.ToString(), BuildAndRun(root, "app", "build", "-C", root));
    }
}
