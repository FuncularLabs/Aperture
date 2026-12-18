using Aperture.App.Services;
using Aperture.App.ViewModels;
using Aperture.Core.Formatting;
using Aperture.Core.Library;
using Aperture.Core.Models;
using Aperture.Core.Settings;
using Aperture.Core.Tests.Support;

namespace Aperture.Core.Tests;

/// <summary>
/// 0.9.3 item 1 (Paul's screenshot: a 2026 row reading 18.36, 16.30, 20.44, 19.57, 19.21, 12.04, "when it should be
/// strictly newest first"). A photo's taken date is a wall-clock time; anything else is dated by its file's time, kept in
/// UTC. The caption shows that file time in local time, so the sort and the sections must read it so too, or an item with
/// no taken date sorts as many hours away as the PC is from UTC. The CI runners are in UTC, where the two are one, so each
/// test sets a zone of its own (<see cref="LocalClock.Use"/>).
/// </summary>
public class LocalDateTests : IDisposable
{
    // The expected texts are en-US's (the time's separator, the Gregorian year): a PC set to another culture (fi-FI writes
    // 20.44, th-TH the year 2569) reads them in its own (review round 15, R F-3), as the suite's other such classes pin.
    private readonly System.Globalization.CultureInfo _culture = System.Globalization.CultureInfo.CurrentCulture;

    public LocalDateTests() =>
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("en-US");

    public void Dispose() => System.Globalization.CultureInfo.CurrentCulture = _culture;

    private static readonly TimeZoneInfo Central = TimeZoneInfo.CreateCustomTimeZone("Test UTC-6", TimeSpan.FromHours(-6), "Test UTC-6", "Test UTC-6");
    private static readonly TimeZoneInfo Tokyo = TimeZoneInfo.CreateCustomTimeZone("Test UTC+9", TimeSpan.FromHours(9), "Test UTC+9", "Test UTC+9");

    // An offset no PC is set to (test-plan review m3): a test that reads the PC's own zone instead fails here too, not only
    // on CI (which is in UTC).
    private static readonly TimeZoneInfo Odd = TimeZoneInfo.CreateCustomTimeZone("Test UTC-6:17", new TimeSpan(-6, -17, 0), "Test UTC-6:17", "Test UTC-6:17");

    // A zone with daylight saving that isn't this PC's (Central): Western Europe, +1 in winter and +2 in summer.
    private static readonly TimeZoneInfo Europe = TimeZoneInfo.FindSystemTimeZoneById("W. Europe Standard Time");

    private static long _ids;

    // An item with no taken date, whose file time is the local wall-clock time given in the zone given.
    private static LibraryRow FileTimed(string name, DateTime local, TimeZoneInfo zone) => Row(name,
        mtimeUtc: TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone), taken: null);

    // A photo taken at the wall-clock time given (its file time is later: copied, synced).
    private static LibraryRow Taken(string name, DateTime local) => Row(name, mtimeUtc: new DateTime(2026, 11, 20, 12, 0, 0, DateTimeKind.Utc), taken: local);

    private static LibraryRow Row(string name, DateTime mtimeUtc, DateTime? taken) => new()
    {
        Item = new MediaItem
        {
            Id = Interlocked.Increment(ref _ids),
            RelPath = name,
            FileName = name,
            Ext = Path.GetExtension(name),
            MTimeUtc = DateTime.SpecifyKind(mtimeUtc, DateTimeKind.Utc),
            TakenUtc = taken is { } t ? DateTime.SpecifyKind(t, DateTimeKind.Unspecified) : null,
            Kind = name.EndsWith(".mp4", StringComparison.Ordinal) ? MediaKind.Video : MediaKind.Image,
        },
        RootAlias = "Camera Uploads",
        RootPath = @"C:\Photos",
    };

    private static DateTime On14(int hour, int minute) => new(2026, 11, 14, hour, minute, 0);

    private static readonly SortLevel[] NewestFirst = [new("date", descending: true)];

    private static List<string> Captions(IEnumerable<LibraryRow> rows) =>
        [.. rows.Select(r => CaptionFormatter.Format("{date:yyyy-MM-dd HH.mm}", r.Item, r.RootAlias))];

    [Fact]
    public void ADateSort_OrdersByTheDateShown()
    {
        using var _ = LocalClock.Use(Central);
        // The screenshot's first row and the start of its second: the video, the downloaded picture and one screenshot have
        // no taken date (dated by their files), the rest were taken.
        var rows = new List<LibraryRow>
        {
            FileTimed("2026-11-14 18.36.10.mp4", On14(18, 36), Central),
            FileTimed("2026-11-14 16.30.02.png", On14(16, 30), Central),
            Taken("2026-11-14 20.44.51.jpg", On14(20, 44)),
            Taken("2026-11-14 19.57.40.jpg", On14(19, 57)),
            Taken("2026-11-14 19.21.13.jpg", On14(19, 21)),
            FileTimed("2026-11-14 12.04.33.png", On14(12, 4), Central),
            Taken("2026-11-14 16.12.07.jpg", On14(16, 12)),
        };

        LibrarySorter.Sort(rows, NewestFirst);

        Assert.Equal(
            ["2026-11-14 20.44", "2026-11-14 19.57", "2026-11-14 19.21", "2026-11-14 18.36", "2026-11-14 16.30", "2026-11-14 16.12", "2026-11-14 12.04"],
            Captions(rows));
    }

    [Fact]
    public void ADateSort_EastOfUtc_Too()
    {
        using var _ = LocalClock.Use(Tokyo);
        // 08:00 in Tokyo is 23:00 UTC the day before: read in UTC, the file sorted a day early, under the 07:00 photo.
        var rows = new List<LibraryRow>
        {
            Taken("photo.jpg", On14(7, 0)),
            FileTimed("screen.png", On14(8, 0), Tokyo),
        };

        LibrarySorter.Sort(rows, NewestFirst);

        Assert.Equal(["screen.png", "photo.jpg"], rows.Select(r => r.Item.FileName));
        LibrarySorter.Sort(rows, [new("date", descending: false)]);
        Assert.Equal(["photo.jpg", "screen.png"], rows.Select(r => r.Item.FileName));
    }

    [Theory]
    [InlineData(-6, 2025, 12, 31, 23, 30)] // 05:30 UTC on 1 January: in UTC, next year's
    [InlineData(9, 2026, 1, 1, 0, 30)]     // 15:30 UTC on 31 December: in UTC, last year's
    public void TheSections_BucketByTheDateShown(int offsetHours, int year, int month, int day, int hour, int minute)
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone($"Test {offsetHours}", TimeSpan.FromHours(offsetHours), "t", "t");
        using var _ = LocalClock.Use(zone);
        var local = new DateTime(year, month, day, hour, minute, 0);
        var item = FileTimed("late.png", local, zone).Item;

        Assert.Equal(local, item.BestDate);
        Assert.Equal(year, DateBuckets.Bucket(item.BestDate, BucketMode.Year).Key);
        Assert.Equal(year * 12L + month, DateBuckets.Bucket(item.BestDate, BucketMode.Month).Key);
        Assert.Equal(local.Date.Ticks, DateBuckets.Bucket(item.BestDate, BucketMode.Day).Key);
        // The groupings (which choose the granularity) count it in its local section too: one item, one section each way.
        var groupings = DateGroupings.Of([item.BestDate, FileTimed("same-day.png", local.AddMinutes(-20), zone).Item.BestDate]);
        Assert.Equal(1, groupings.SectionCount(BucketMode.Day));
        Assert.Equal(1, groupings.SectionCount(BucketMode.Year));
    }

    [Fact]
    public void TheStoresDefaultOrder_IsTheDateShown()
    {
        using var _ = LocalClock.Use(Central);
        using var scope = new ApertureScope();
        TestImages.Write(scope.Library.Combine("photo.jpg"), 16, 12);
        TestImages.Write(scope.Library.Combine("screen.png"), 16, 12);
        var root = scope.AddLibraryRoot();
        scope.Indexer.IndexRoot(root);
        // The photo taken at 16:00; the screenshot's file at 15:00 local, 21:00 UTC. Read as a mix, the screenshot was six
        // hours newer than it is, and sorted above the photo.
        var screenUtc = TimeZoneInfo.ConvertTimeToUtc(On14(15, 0), Central);
        using (var conn = scope.Database.OpenMetadata())
        using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                UPDATE items SET taken_ticks = @taken WHERE file_name = 'photo.jpg';
                UPDATE items SET taken_ticks = NULL, mtime_ticks = @mtime WHERE file_name = 'screen.png';
                """;
            cmd.Parameters.AddWithValue("@taken", On14(16, 0).Ticks);
            cmd.Parameters.AddWithValue("@mtime", screenUtc.Ticks);
            cmd.ExecuteNonQuery();
        }

        Assert.Equal(["photo.jpg", "screen.png"], scope.Items.GetForRoot(root.Id).Select(i => i.FileName));
        Assert.Equal(["photo.jpg", "screen.png"], Storage.ItemStore.IncludedUnion(scope.Database.ReadProvider).Select(r => r.Item.FileName));
    }

    [Fact]
    public void TheCaptionAndTheSort_ReadOneClock()
    {
        using var _ = LocalClock.Use(Odd);
        var item = FileTimed("screen.png", On14(20, 44), Odd).Item;

        // What's shown ({date}, {mtime}) is the date sorted by, in the zone in force: not the PC's own.
        Assert.Equal("2026-11-14 20.44", CaptionFormatter.Format("{date:yyyy-MM-dd HH.mm}", item, ""));
        Assert.Equal("2026-11-14 20.44", CaptionFormatter.Format("{mtime:yyyy-MM-dd HH.mm}", item, ""));
        Assert.Equal(On14(20, 44), item.BestDate);
        Assert.Equal(On14(20, 44), item.ShownDate);
        // A taken date is shown and sorted as it is (it carries no zone).
        var photo = Taken("photo.jpg", On14(19, 57)).Item;
        Assert.Equal(On14(19, 57), photo.BestDate);
        Assert.Equal("2026-11-14 19.57", CaptionFormatter.Format("{date:yyyy-MM-dd HH.mm}", photo, ""));
    }

    [Fact]
    public void DaylightSaving_EachFileByItsOwnDatesOffset()
    {
        using var _ = LocalClock.Use(Europe);
        // 10:00 UTC is 12:00 in July (+2) and 11:00 in November (+1): a fixed offset gets one of them wrong.
        var july = Row("july.png", new DateTime(2026, 7, 14, 10, 0, 0, DateTimeKind.Utc), null).Item;
        var november = Row("november.png", new DateTime(2026, 11, 14, 10, 0, 0, DateTimeKind.Utc), null).Item;

        Assert.Equal(new DateTime(2026, 7, 14, 12, 0, 0), july.ShownDate);
        Assert.Equal(new DateTime(2026, 11, 14, 11, 0, 0), november.ShownDate);
        Assert.Equal("2026-07-14 12.00", CaptionFormatter.Format("{date:yyyy-MM-dd HH.mm}", july, ""));
    }

    [Fact]
    public void TheHourTheClocksGoBack_SortsByTheTimeShown()
    {
        using var _ = LocalClock.Use(Europe);
        // 25 October 2026, 03:00 summer time goes back to 02:00: 00:30 UTC shows 02:30, and 01:10 UTC (later) shows 02:10.
        // The grid sorts by what it shows, so the later file sorts below (the plan's decision, test-plan review m3).
        var rows = new List<LibraryRow>
        {
            Row("later.png", new DateTime(2026, 10, 25, 1, 10, 0, DateTimeKind.Utc), null),
            Row("earlier.png", new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc), null),
        };

        LibrarySorter.Sort(rows, NewestFirst);

        Assert.Equal(["earlier.png", "later.png"], rows.Select(r => r.Item.FileName));
        Assert.Equal(["2026-10-25 02.30", "2026-10-25 02.10"], Captions(rows));
    }

    [Fact]
    public void TheDateToken_KeepsTheKindTheMtimeTokenHas()
    {
        // Review round 12, D-2 (D4: the tokens read as before): in the PC's own zone, a file's time read there is local
        // time, and says so ({date:K}, {date:o}), as {mtime} does; kept as bare ticks, {date} lost it.
        var item = Row("screen.png", new DateTime(2026, 11, 15, 0, 36, 0, DateTimeKind.Utc), null).Item;

        Assert.Equal(DateTimeKind.Local, item.ShownDate.Kind);
        Assert.Equal(CaptionFormatter.Format("{mtime:o}", item, ""), CaptionFormatter.Format("{date:o}", item, ""));
        Assert.Equal(CaptionFormatter.Format("{mtime:HH.mm K}", item, ""), CaptionFormatter.Format("{date:HH.mm K}", item, ""));
    }

    [Fact]
    public void TheTooltip_AndThePreviewsTakenRow_ReadTheDateShown()
    {
        // Review round 14, D F3 (D4: "the caption, the tooltip and …"): both read the date shown, in the zone in force.
        using var _ = LocalClock.Use(Odd);
        using var data = new TempDir();
        using var library = new LibraryService(data.Path);
        var tile = new TileVm(FileTimed("screen.png", On14(20, 44), Odd), new ThumbnailService(library), "{name}", Annotation.Empty);

        Assert.Contains("2026-11-14 20:44", tile.Tooltip, StringComparison.Ordinal);
        Assert.Equal("2026-11-14 20:44", MainViewModel.BuildExif(tile).Single(r => r.Label == "Taken").Value);
    }

    [Fact]
    public void TheDateShown_IsWorkedOutOnce()
    {
        // The sort reads it n log n times: it's worked out the first time, and kept (test-plan review m4).
        MediaItem item;
        using (LocalClock.Use(Central))
        {
            item = FileTimed("screen.png", On14(20, 44), Central).Item;
            Assert.Equal(On14(20, 44), item.ShownDate);
        }
        using (LocalClock.Use(Tokyo))
            Assert.Equal(On14(20, 44), item.BestDate); // not worked out again in another zone
    }

    [Fact]
    public void AZoneSetInATest_IsThatTestsAlone_AndRestored()
    {
        var before = LocalClock.Zone;
        using (LocalClock.Use(Tokyo))
        {
            Assert.Same(Tokyo, LocalClock.Zone);
            // Work handed to the pool from here sees it (the grid's view is built off the UI thread).
            Assert.Same(Tokyo, Task.Run(() => LocalClock.Zone).GetAwaiter().GetResult());
            Assert.Same(TimeZoneInfo.Local, ZoneOnAFreshFlow());
        }
        Assert.Same(before, LocalClock.Zone);
        Assert.Same(TimeZoneInfo.Local, LocalClock.Zone);
    }

    // A thread started without this test's flow (ExecutionContext suppressed) sees the PC's zone: another test's zone never
    // leaks into it.
    private static TimeZoneInfo ZoneOnAFreshFlow()
    {
        TimeZoneInfo? seen = null;
        using (ExecutionContext.SuppressFlow())
        {
            var thread = new Thread(() => seen = LocalClock.Zone);
            thread.Start();
            thread.Join();
        }
        return seen!;
    }

    [Fact]
    public void TheEarliestAndLatestFileTimes_DontOverflow()
    {
        using var _ = LocalClock.Use(Central);
        Assert.Equal(DateTime.MinValue, LocalClock.FromUtc(DateTime.MinValue));
        using var east = LocalClock.Use(Tokyo);
        Assert.Equal(DateTime.MaxValue.Ticks, LocalClock.FromUtc(DateTime.MaxValue).Ticks);
    }
}
