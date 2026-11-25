namespace Aperture.Core.Models;

/// <summary>
/// The clock file times are shown, sorted and grouped by: a file's time is kept in UTC and read in the PC's local time
/// (0.9.3 item 1). A test sets a zone of its own with <see cref="Use"/>, for its own flow only: the CI runners are in UTC,
/// where local time and UTC are one.
/// </summary>
public static class LocalClock
{
    private static readonly AsyncLocal<TimeZoneInfo?> Override = new();

    /// <summary>The zone in force: the PC's, unless this flow has set another (<see cref="Use"/>).</summary>
    public static TimeZoneInfo Zone => Override.Value ?? TimeZoneInfo.Local;

    /// <summary>A UTC time as the local wall-clock time (clamped at the ends of the calendar).</summary>
    public static DateTime FromUtc(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone);

    /// <summary>Reads times in <paramref name="zone"/> on this flow (and what it starts) until disposed (tests).</summary>
    internal static IDisposable Use(TimeZoneInfo zone)
    {
        var previous = Override.Value;
        Override.Value = zone;
        return new Restore(previous);
    }

    private sealed class Restore(TimeZoneInfo? previous) : IDisposable
    {
        public void Dispose() => Override.Value = previous;
    }
}
