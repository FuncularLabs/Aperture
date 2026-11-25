namespace Aperture.Core.Models;

/// <summary>
/// One indexed image. Timestamps are stored as ticks in the database; here they
/// are surfaced as <see cref="DateTime"/>.
/// </summary>
/// <remarks>
/// <see cref="MTimeUtc"/> is the file's last-write time in UTC.
/// <see cref="TakenUtc"/> is the EXIF DateTimeOriginal as wall-clock time (EXIF
/// carries no timezone), or null when absent. For sorting/grouping prefer
/// <see cref="BestDate"/>, which falls back to mtime in local time.
/// </remarks>
public sealed class MediaItem
{
    public long Id { get; init; }
    public long RootId { get; init; }

    /// <summary>Path relative to the owning root, using the OS separator.</summary>
    public required string RelPath { get; init; }
    public required string FileName { get; init; }

    /// <summary>Lower-case extension including the leading dot (e.g. ".jpg").</summary>
    public required string Ext { get; init; }

    public long SizeBytes { get; init; }
    public DateTime MTimeUtc { get; init; }
    public DateTime? TakenUtc { get; init; }
    public int? Width { get; init; }
    public int? Height { get; init; }
    public string? Camera { get; init; }

    /// <summary>Raw EXIF orientation value (1-8), or null when unknown.</summary>
    public int? Orientation { get; init; }

    public DateTime IndexedUtc { get; init; }

    public MediaKind Kind { get; init; } = MediaKind.Image;

    public bool IsVideo => Kind == MediaKind.Video;

    /// <summary>
    /// The date to group and sort by: <see cref="ShownDate"/>, so the order and the sections follow what the captions say
    /// (0.9.3 item 1: read as UTC, an item without a taken date sorted as many hours away as the PC is from UTC).
    /// </summary>
    public DateTime BestDate => ShownDate;

    // The date shown, in ticks, once read: -1 until then. A long is read and written whole, so the grid's build thread
    // and the UI thread never see half of one; both work it out alike (the times it's made from are init-only).
    private long _shownTicks = -1;

    /// <summary>
    /// The date shown for it: the EXIF taken date if present (wall-clock), else the file's time in local time. Worked out
    /// once (the sort reads it many times; test-plan review m4).
    /// </summary>
    public DateTime ShownDate
    {
        get
        {
            var ticks = Interlocked.Read(ref _shownTicks);
            if (ticks < 0)
                Interlocked.Exchange(ref _shownTicks, ticks = (TakenUtc ?? LocalClock.FromUtc(MTimeUtc)).Ticks);
            return new DateTime(ticks);
        }
    }
}
