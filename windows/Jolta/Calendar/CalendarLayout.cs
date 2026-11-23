using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;
using JoltaFFI;
using Microsoft.UI.Xaml.Media;
using Windows.UI;

namespace Jolta.Calendar;

public enum CalendarViewMode
{
    Day,
    WorkWeek,
    Week,
    Month,
    Agenda,
}

public sealed record CalendarDay(
    DateTime Start,
    DateTime End,
    string Key,
    bool IsToday,
    bool IsOutside = false);

public sealed record CalendarEntry(CalendarInfo Info, int? Number)
{
    public long Id => Info.Id;
}

public sealed record CalendarGroup(
    string Id,
    string Title,
    string Detail,
    IReadOnlyList<CalendarEntry> Calendars);

/// <summary>
/// UI-ready view of a Rust <see cref="OccurrenceRecord"/>. All recurrence,
/// free/busy, and storage logic remains in Rust; this wrapper only computes
/// display coordinates and formatting.
/// </summary>
public sealed class EventOccurrence : IEquatable<EventOccurrence>
{
    public string Id { get; }
    public OccurrenceRecord Record { get; }
    public DateTimeOffset? Start { get; }
    public DateTimeOffset? End { get; }
    public DateTime? StartLocal => Start?.LocalDateTime;
    public DateTime? EndLocal => End?.LocalDateTime;

    public long EventId => Record.EventId;
    public long CalendarId => Record.CalendarId;
    public string Uid => Record.Uid;
    public string? Color => Record.Color;
    public string Title => string.IsNullOrWhiteSpace(Record.Title) ? "(no title)" : Record.Title;
    public string Location => Record.Location;
    public string? JoinUrl => Record.JoinUrl;
    public MeetingProvider? MeetingProvider => Record.MeetingProvider;
    public EventResponse? MyResponse => Record.MyResponse;
    public bool HasAttendees => Record.HasAttendees;
    public bool NotSynced => Record.NotSynced;
    public uint Copies => Record.Copies;

    public bool IsTimed => Start.HasValue && End.HasValue;
    public bool IsAllDay => Record.Time is OccurrenceTime.AllDay;
    public string? WorkingLocationLabel => Record.Kind is OccurrenceKind.WorkingLocation wl ? wl.Place : null;
    public bool IsOutOfOffice => Record.Kind is OccurrenceKind.OutOfOffice;
    public bool IsFocus => Record.Kind is OccurrenceKind.Focus;

    /// <summary>All-day events, timed events of 24h+, and working locations render in the top strip.</summary>
    public bool IsLong =>
        !Start.HasValue || !End.HasValue || WorkingLocationLabel is not null || (End.Value - Start.Value).TotalSeconds >= 86400;

    public bool IsTentative =>
        Record.Status == EventStatus.Tentative ||
        Record.ShowAs == ShowAs.Tentative ||
        Record.MyResponse == EventResponse.Tentative;

    public bool IsFree => Record.ShowAs == ShowAs.Free;
    public bool IsDeclined => Record.MyResponse == EventResponse.Declined;
    public bool IsCancelled => Record.Status == EventStatus.Cancelled;
    public bool IsUnanswered => Record.MyResponse == EventResponse.NeedsAction && !IsCancelled;

    public string FirstDayKey { get; }
    public string LastDayKey { get; }
    public string TimeRangeText => CalendarLayoutHelper.FormatTimeRange(this);
    public string Subtitle => CalendarLayoutHelper.FormatSubtitle(this);

    public EventOccurrence(OccurrenceRecord record)
    {
        Record = record;
        switch (record.Time)
        {
            case OccurrenceTime.Timed timed:
                Start = DateTimeOffset.FromUnixTimeSeconds(timed.Start).ToLocalTime();
                End = DateTimeOffset.FromUnixTimeSeconds(timed.End).ToLocalTime();
                Id = $"{record.EventId}@{timed.Start}";
                FirstDayKey = CalendarLayoutHelper.DayKey(Start.Value.LocalDateTime);
                var endAdjusted = End.Value.AddSeconds(-1).LocalDateTime;
                LastDayKey = CalendarLayoutHelper.DayKey(endAdjusted < Start.Value.LocalDateTime ? Start.Value.LocalDateTime : endAdjusted);
                break;

            case OccurrenceTime.AllDay allDay:
                Start = null;
                End = null;
                Id = $"{record.EventId}@{allDay.FirstDay}";
                FirstDayKey = allDay.FirstDay;
                LastDayKey = allDay.LastDay;
                break;

            default:
                Id = $"{record.EventId}@0";
                FirstDayKey = "";
                LastDayKey = "";
                break;
        }
    }

    public bool IsPast(DateTimeOffset now)
    {
        if (End.HasValue) return End.Value <= now;
        return string.CompareOrdinal(LastDayKey, CalendarLayoutHelper.DayKey(now.LocalDateTime)) < 0;
    }

    public bool CoversDay(CalendarDay day)
    {
        if (StartLocal.HasValue && EndLocal.HasValue && !IsLong)
        {
            return StartLocal.Value < day.End && EndLocal.Value > day.Start;
        }
        return string.CompareOrdinal(FirstDayKey, day.Key) <= 0 &&
               string.CompareOrdinal(LastDayKey, day.Key) >= 0;
    }

    public bool Equals(EventOccurrence? other) => other is not null && Id == other.Id;
    public override bool Equals(object? obj) => obj is EventOccurrence other && Equals(other);
    public override int GetHashCode() => Id.GetHashCode(StringComparison.Ordinal);
}

public sealed record PlacedOccurrence(
    EventOccurrence Occurrence,
    int DayIndex,
    double TopMinutes,
    double BottomMinutes,
    int Column,
    int Columns,
    int Span)
{
    public string Id => $"{Occurrence.Id}#{DayIndex}";
}

public sealed record LaneOccurrence(
    EventOccurrence Occurrence,
    int FirstDay,
    int LastDay,
    int Lane);

/// <summary>
/// Pure layout packing and formatting helpers ported from apple/Jolta/CalendarLayout.swift.
/// </summary>
public static partial class CalendarLayoutHelper
{
    public const double HourHeight = 48.0;
    public const double GutterWidth = 56.0;
    public const double ShortestMinutes = 20.0;
    public const int MaxAllDayLanes = 3;
    public const int AgendaDays = 14;

    public static string DayKey(DateTime date) =>
        date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    public static DateTime? ParseDayKey(string key) =>
        DateTime.TryParseExact(key, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
            ? dt
            : null;

    public static IReadOnlyList<CalendarDay> BuildDays(CalendarViewMode mode, DateTime anchor, DateTime today)
    {
        var anchorDate = anchor.Date;
        var todayKey = DayKey(today.Date);
        DateTime first;
        int count;
        DateTime? monthStart = null;
        DateTime? monthEnd = null;

        switch (mode)
        {
            case CalendarViewMode.Day:
                first = anchorDate;
                count = 1;
                break;

            case CalendarViewMode.WorkWeek:
                first = StartOfIsoWeek(anchorDate);
                count = 5;
                break;

            case CalendarViewMode.Week:
                first = StartOfCultureWeek(anchorDate);
                count = 7;
                break;

            case CalendarViewMode.Month:
                var mStart = new DateTime(anchorDate.Year, anchorDate.Month, 1);
                var mEnd = mStart.AddMonths(1);
                monthStart = mStart;
                monthEnd = mEnd;
                first = StartOfCultureWeek(mStart);
                var lastWeekEnd = StartOfCultureWeek(mEnd.AddDays(-1)).AddDays(7);
                count = Math.Max(28, (lastWeekEnd - first).Days);
                break;

            case CalendarViewMode.Agenda:
            default:
                first = anchorDate;
                count = AgendaDays;
                break;
        }

        var result = new List<CalendarDay>(count);
        for (int i = 0; i < count; i++)
        {
            var start = first.AddDays(i);
            var end = start.AddDays(1);
            var key = DayKey(start);
            bool isOutside = monthStart.HasValue && monthEnd.HasValue && (start < monthStart.Value || start >= monthEnd.Value);
            result.Add(new CalendarDay(start, end, key, key == todayKey, isOutside));
        }
        return result;
    }

    public static DateTime StartOfIsoWeek(DateTime date)
    {
        int diff = ((int)date.DayOfWeek - (int)DayOfWeek.Monday + 7) % 7;
        return date.Date.AddDays(-diff);
    }

    public static DateTime StartOfCultureWeek(DateTime date)
    {
        var firstDayOfWeek = CultureInfo.CurrentCulture.DateTimeFormat.FirstDayOfWeek;
        int diff = ((int)date.DayOfWeek - (int)firstDayOfWeek + 7) % 7;
        return date.Date.AddDays(-diff);
    }

    /// <summary>
    /// Packs timed events per day column so overlapping items share horizontal space
    /// and expand into unused columns to their right.
    /// </summary>
    public static IReadOnlyList<PlacedOccurrence> PackTimed(
        IReadOnlyList<EventOccurrence> events,
        IReadOnlyList<CalendarDay> days)
    {
        var output = new List<PlacedOccurrence>();
        for (int d = 0; d < days.Count; d++)
        {
            var day = days[d];
            double dayMinutes = Math.Min((day.End - day.Start).TotalMinutes, 24 * 60);
            var items = new List<(EventOccurrence Occ, double Top, double Bottom)>();

            foreach (var occ in events)
            {
                if (occ.IsLong || !occ.StartLocal.HasValue || !occ.EndLocal.HasValue) continue;
                var start = occ.StartLocal.Value;
                var end = occ.EndLocal.Value;
                if (start >= day.End || end <= day.Start) continue;

                double top = Math.Max(0, (start - day.Start).TotalMinutes);
                double rawBottom = Math.Min(dayMinutes, (end - day.Start).TotalMinutes);
                double bottom = Math.Max(rawBottom, Math.Min(dayMinutes, top + ShortestMinutes));
                items.Add((occ, top, bottom));
            }

            items.Sort((a, b) =>
            {
                int cmp = a.Top.CompareTo(b.Top);
                return cmp != 0 ? cmp : b.Bottom.CompareTo(a.Bottom);
            });

            var group = new List<(EventOccurrence Occ, double Top, double Bottom, int Column)>();
            var columnEnds = new List<double>();
            double groupEnd = -1.0;

            void FlushGroup()
            {
                if (group.Count == 0) return;
                int cols = columnEnds.Count;
                for (int i = 0; i < group.Count; i++)
                {
                    var item = group[i];
                    int span = 1;
                    while (item.Column + span < cols &&
                           !group.Any(other =>
                               other.Column == item.Column + span &&
                               other.Top < item.Bottom &&
                               other.Bottom > item.Top))
                    {
                        span++;
                    }
                    output.Add(new PlacedOccurrence(item.Occ, d, item.Top, item.Bottom, item.Column, cols, span));
                }
                group.Clear();
                columnEnds.Clear();
            }

            foreach (var (occ, top, bottom) in items)
            {
                if (top >= groupEnd) FlushGroup();
                int col = -1;
                for (int c = 0; c < columnEnds.Count; c++)
                {
                    if (columnEnds[c] <= top)
                    {
                        col = c;
                        break;
                    }
                }
                if (col < 0)
                {
                    col = columnEnds.Count;
                    columnEnds.Add(bottom);
                }
                else
                {
                    columnEnds[col] = bottom;
                }
                group.Add((occ, top, bottom, col));
                groupEnd = Math.Max(groupEnd, bottom);
            }
            FlushGroup();
        }
        return output;
    }

    /// <summary>Packs all-day and multi-day events into non-overlapping horizontal lanes.</summary>
    public static IReadOnlyList<LaneOccurrence> PackLanes(
        IReadOnlyList<EventOccurrence> events,
        IReadOnlyList<CalendarDay> days)
    {
        if (days.Count == 0) return [];
        string firstKey = days[0].Key;
        string lastKey = days[^1].Key;
        var laneEnds = new List<int>();
        var output = new List<LaneOccurrence>();

        foreach (var occ in events)
        {
            if (!occ.IsLong) continue;
            if (string.CompareOrdinal(occ.FirstDayKey, lastKey) > 0 ||
                string.CompareOrdinal(occ.LastDayKey, firstKey) < 0)
            {
                continue;
            }

            int firstIdx = 0;
            for (int i = 0; i < days.Count; i++)
            {
                if (string.CompareOrdinal(days[i].Key, occ.FirstDayKey) >= 0)
                {
                    firstIdx = i;
                    break;
                }
            }

            int lastIdx = days.Count - 1;
            for (int i = days.Count - 1; i >= 0; i--)
            {
                if (string.CompareOrdinal(days[i].Key, occ.LastDayKey) <= 0)
                {
                    lastIdx = i;
                    break;
                }
            }

            int lane = -1;
            for (int l = 0; l < laneEnds.Count; l++)
            {
                if (laneEnds[l] < firstIdx)
                {
                    lane = l;
                    break;
                }
            }
            if (lane < 0)
            {
                lane = laneEnds.Count;
                laneEnds.Add(lastIdx);
            }
            else
            {
                laneEnds[lane] = lastIdx;
            }
            output.Add(new LaneOccurrence(occ, firstIdx, lastIdx, lane));
        }

        return output;
    }

    public static string FormatClock(DateTimeOffset dt) =>
        dt.ToLocalTime().ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string FormatClock(DateTime dt) =>
        dt.ToString("HH:mm", CultureInfo.InvariantCulture);

    public static string FormatTimeRange(EventOccurrence occ)
    {
        if (!occ.Start.HasValue || !occ.End.HasValue || occ.IsAllDay) return "all day";
        return $"{FormatClock(occ.Start.Value)} to {FormatClock(occ.End.Value)}";
    }

    public static string FormatTimeRange(DateTime start, DateTime end) =>
        $"{FormatClock(start)} to {FormatClock(end)}";

    public static string FormatShortLink(string link)
    {
        if (string.IsNullOrWhiteSpace(link)) return "";
        string bare = link.Trim();
        if (bare.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) bare = bare[8..];
        else if (bare.StartsWith("http://", StringComparison.OrdinalIgnoreCase)) bare = bare[7..];
        int q = bare.IndexOf('?');
        return q >= 0 ? bare[..q] : bare;
    }

    public static int SnapToQuarterHour(double minutes) =>
        (int)Math.Round(minutes / 15.0, MidpointRounding.AwayFromZero) * 15;

    public static string FormatSubtitle(EventOccurrence occ)
    {
        if (occ.WorkingLocationLabel is { Length: > 0 } place) return place;
        if (occ.MeetingProvider is { } provider && provider != MeetingProvider.Other)
        {
            return FormatProviderName(provider);
        }
        return occ.Location;
    }

    public static string FormatProviderName(MeetingProvider provider) => provider switch
    {
        MeetingProvider.Zoom => "Zoom",
        MeetingProvider.Teams => "Microsoft Teams",
        MeetingProvider.Meet => "Google Meet",
        MeetingProvider.Webex => "Webex",
        MeetingProvider.GoTo => "GoTo Meeting",
        MeetingProvider.Whereby => "Whereby",
        MeetingProvider.Jitsi => "Jitsi",
        MeetingProvider.Chime => "Amazon Chime",
        MeetingProvider.Slack => "Slack huddle",
        MeetingProvider.FaceTime => "FaceTime",
        MeetingProvider.RingCentral => "RingCentral",
        MeetingProvider.Zoho => "Zoho Meeting",
        _ => "Online",
    };

    public static string FormatProviderShort(MeetingProvider provider) => provider switch
    {
        MeetingProvider.Teams => "Teams",
        MeetingProvider.Meet => "Meet",
        MeetingProvider.Other => "",
        _ => FormatProviderName(provider),
    };

    public static string FormatResponseWord(EventResponse response) => response switch
    {
        EventResponse.NeedsAction => "No answer",
        EventResponse.Accepted => "Accepted",
        EventResponse.Tentative => "Maybe",
        EventResponse.Declined => "Declined",
        EventResponse.Delegated => "Delegated",
        _ => "",
    };

    public static bool IsLive(long startUnix, long endUnix, DateTimeOffset now)
    {
        long t = now.ToUnixTimeSeconds();
        return t >= startUnix - 300 && t < endUnix;
    }

    public static string FormatCountdown(long startUnix, long endUnix, DateTimeOffset now)
    {
        long t = now.ToUnixTimeSeconds();
        if (t >= startUnix && t < endUnix) return "now";
        long mins = (startUnix - t + 59) / 60;
        if (mins <= 0) return "now";
        if (mins < 60) return $"in {mins} min";
        var startLocal = DateTimeOffset.FromUnixTimeSeconds(startUnix).ToLocalTime();
        if (startLocal.Date == now.ToLocalTime().Date) return $"at {FormatClock(startLocal)}";
        return startLocal.ToString("ddd HH:mm", CultureInfo.CurrentCulture);
    }

    public static string FormatUpNextLabel(long startUnix, long endUnix, DateTimeOffset now)
    {
        long t = now.ToUnixTimeSeconds();
        if (t >= startUnix && t < endUnix)
        {
            var endLocal = DateTimeOffset.FromUnixTimeSeconds(endUnix).ToLocalTime();
            return $"NOW, UNTIL {FormatClock(endLocal)}";
        }
        long diff = startUnix - t;
        if (diff < 3600)
        {
            long mins = Math.Max(1, (diff + 59) / 60);
            return $"IN {mins} MIN";
        }
        var startLocal = DateTimeOffset.FromUnixTimeSeconds(startUnix).ToLocalTime();
        return $"NEXT, {FormatClock(startLocal)}";
    }

    public static string? FormatAlarms(AlarmInfo[] alarms)
    {
        if (alarms.Length == 0) return null;
        var mins = alarms
            .OfType<AlarmInfo.Before>()
            .Where(a => !a.Email)
            .Select(a => a.Minutes)
            .OrderByDescending(m => m)
            .ToList();
        if (mins.Count == 0) return "reminder set";

        var parts = mins.Select(m =>
        {
            if (m == 0) return "at start";
            if (m < 0) return $"{-m} min after";
            if (m % 1440 == 0) return $"{m / 1440} day{(m == 1440 ? "" : "s")} before";
            if (m % 60 == 0) return $"{m / 60} h before";
            return $"{m} min before";
        });
        return (mins.Count == 1 ? "reminder " : "reminders ") + string.Join(", ", parts);
    }

    public static string StripHtmlToPlainText(string html)
    {
        if (string.IsNullOrWhiteSpace(html)) return "";
        string text = StyleOrScriptRegex().Replace(html, "");
        text = BreakTagRegex().Replace(text, "\n");
        text = BlockCloseTagRegex().Replace(text, "\n");
        text = AnyTagRegex().Replace(text, "");
        text = WebUtility.HtmlDecode(text);
        text = MultiBlankLineRegex().Replace(text, "\n\n");
        return text.Trim();
    }

    [GeneratedRegex(@"<(style|script)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex StyleOrScriptRegex();

    [GeneratedRegex(@"<br\s*/?>", RegexOptions.IgnoreCase)]
    private static partial Regex BreakTagRegex();

    [GeneratedRegex(@"</(p|div|li|tr|h[1-6])>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockCloseTagRegex();

    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultiBlankLineRegex();
}

/// <summary>
/// Contrast-preserving calendar color mixing matching apple/Jolta/CalendarLayout.swift.
/// Ensures server-supplied calendar colors stay crisp against both Graphite Dark and Light surfaces.
/// </summary>
public static class CalendarColorHelper
{
    public static Color? ParseHex(string? hex)
    {
        if (string.IsNullOrWhiteSpace(hex)) return null;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            return Color.FromArgb(0xFF, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
        }
        return null;
    }

    public static Color BarColor(string? hex, GraphiteTheme theme, bool onSideSurface = false)
    {
        Color surface = onSideSurface ? theme.Side : theme.Bg;
        Color raw = ParseHex(hex) ?? theme.Text3;
        return EnsureContrast(raw, theme.Text, surface, 3.0);
    }

    public static Color FillColor(string? hex, GraphiteTheme theme, bool onSideSurface = false)
    {
        Color surface = onSideSurface ? theme.Side : theme.Bg;
        Color bar = BarColor(hex, theme, onSideSurface);
        return Mix(surface, bar, theme.IsDark ? 0.20 : 0.14);
    }

    public static Color AllDayFillColor(string? hex, GraphiteTheme theme, bool onSideSurface = false)
    {
        Color surface = onSideSurface ? theme.Side : theme.Bg;
        Color bar = BarColor(hex, theme, onSideSurface);
        return Mix(surface, bar, theme.IsDark ? 0.28 : 0.20);
    }

    public static Color OffHoursColor(GraphiteTheme theme, bool onSideSurface = false)
    {
        Color surface = onSideSurface ? theme.Side : theme.Bg;
        return EnsureContrast(surface, theme.Text, surface, 1.06);
    }

    public static SolidColorBrush BarBrush(string? hex, GraphiteTheme theme, bool onSideSurface = false) =>
        new(BarColor(hex, theme, onSideSurface));

    public static SolidColorBrush FillBrush(string? hex, GraphiteTheme theme, bool onSideSurface = false) =>
        new(FillColor(hex, theme, onSideSurface));

    public static SolidColorBrush AllDayFillBrush(string? hex, GraphiteTheme theme, bool onSideSurface = false) =>
        new(AllDayFillColor(hex, theme, onSideSurface));

    public static SolidColorBrush OffHoursBrush(GraphiteTheme theme, bool onSideSurface = false) =>
        new(OffHoursColor(theme, onSideSurface));

    public static Color Mix(Color a, Color b, double amount)
    {
        double t = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromArgb(
            0xFF,
            (byte)Math.Round(a.R + (b.R - a.R) * t),
            (byte)Math.Round(a.G + (b.G - a.G) * t),
            (byte)Math.Round(a.B + (b.B - a.B) * t));
    }

    private static Color EnsureContrast(Color color, Color toward, Color background, double targetRatio)
    {
        if (ContrastRatio(color, background) >= targetRatio) return color;
        for (int step = 1; step <= 100; step++)
        {
            Color candidate = Mix(color, toward, step / 100.0);
            if (ContrastRatio(candidate, background) >= targetRatio) return candidate;
        }
        return toward;
    }

    private static double ContrastRatio(Color a, Color b)
    {
        double la = Luminance(a);
        double lb = Luminance(b);
        double hi = Math.Max(la, lb);
        double lo = Math.Min(la, lb);
        return (hi + 0.05) / (lo + 0.05);
    }

    private static double Luminance(Color c)
    {
        static double Channel(byte v)
        {
            double s = v / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }
        return 0.2126 * Channel(c.R) + 0.7152 * Channel(c.G) + 0.0722 * Channel(c.B);
    }
}
