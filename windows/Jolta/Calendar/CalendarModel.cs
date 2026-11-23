using System.Diagnostics;
using JoltaFFI;
using Microsoft.UI.Dispatching;

namespace Jolta.Calendar;

/// <summary>
/// UI-thread calendar state wrapping <see cref="JoltaFFI.Core"/>.
/// All calendar storage, recurrence expansion, sync, free/busy, and RSVP logic
/// lives in Rust; this model queries Core and publishes updates to CalendarModeView
/// and DayPanelView.
/// </summary>
public sealed class CalendarModel : IDisposable
{
    private readonly Action<string>? _showToast;
    private readonly Action<ComposeData>? _openCompose;
    private readonly DispatcherQueueTimer? _clockTimer;
    private bool _disposed;

    public Core Core { get; }
    public CalendarViewMode ViewMode { get; private set; } = CalendarViewMode.Week;
    public DateTime AnchorDate { get; private set; } = DateTime.Today;
    public DateTimeOffset Now { get; private set; } = DateTimeOffset.Now;

    public CalendarList CalendarList { get; private set; } = new([], []);
    public IReadOnlyList<CalendarDay> Days { get; private set; } = [];
    public IReadOnlyList<EventOccurrence> Occurrences { get; private set; } = [];

    public CalendarDay? TodayDay { get; private set; }
    public IReadOnlyList<EventOccurrence> TodayOccurrences { get; private set; } = [];
    public NextMeetingRecord? NextMeeting { get; private set; }
    public WorkingHoursInfo WorkingHours { get; private set; }

    public string? SelectedId { get; private set; }
    public EventOccurrence? SelectedOccurrence =>
        SelectedId is null ? null : Occurrences.FirstOrDefault(e => e.Id == SelectedId);

    public EventDetail? SelectedDetail { get; private set; }
    public EventOccurrence? DetailOccurrence { get; private set; }
    public bool SelectedDeletable { get; private set; }
    public string? LastError { get; private set; }

    public event Action? CalendarsChanged;
    public event Action? OccurrencesChanged;
    public event Action? TodayChanged;
    public event Action? SelectionChanged;
    public event Action? DetailChanged;
    public event Action? ClockTicked;

    public CalendarModel(AppModel appModel)
        : this(appModel.Core, text => appModel.ShowToast(text), draft => appModel.RequestCompose(draft))
    {
    }

    public CalendarModel(Core core, Action<string>? showToast = null, Action<ComposeData>? openCompose = null)
    {
        Core = core;
        _showToast = showToast;
        _openCompose = openCompose;
        WorkingHours = LoadWorkingHours();

        ReloadCalendars();
        Refresh();

        if (DispatcherQueue.GetForCurrentThread() is { } dispatcher)
        {
            _clockTimer = dispatcher.CreateTimer();
            _clockTimer.Interval = TimeSpan.FromSeconds(30);
            _clockTimer.IsRepeating = true;
            _clockTimer.Tick += OnClockTick;
            _clockTimer.Start();
        }
    }

    public IReadOnlyList<CalendarInfo> AllCalendars =>
        CalendarList.Accounts.SelectMany(a => a.Calendars).Concat(CalendarList.OtherCalendars).ToArray();

    public IReadOnlyList<CalendarInfo> Calendars => AllCalendars;

    public IReadOnlyList<CalendarInfo> WritableCalendars =>
        AllCalendars.Where(c => c.Writable).ToArray();

    public bool HasNoCalendars =>
        !CalendarList.Accounts.Any(a => a.CalendarOn) && CalendarList.OtherCalendars.Length == 0;

    /// <summary>
    /// Accounts with calendar enabled, then subscriptions, then local calendars,
    /// numbered 1–9 for keyboard toggles.
    /// </summary>
    public IReadOnlyList<CalendarGroup> Groups
    {
        get
        {
            int number = 0;
            List<CalendarEntry> Numbered(IEnumerable<CalendarInfo> items)
            {
                var entries = new List<CalendarEntry>();
                foreach (var c in items)
                {
                    number++;
                    entries.Add(new CalendarEntry(c, number <= 9 ? number : null));
                }
                return entries;
            }

            var groups = new List<CalendarGroup>();
            foreach (var acct in CalendarList.Accounts)
            {
                if (!acct.CalendarOn || acct.Calendars.Length == 0) continue;
                groups.Add(new CalendarGroup(
                    $"account-{acct.Account.Id}",
                    acct.Account.Address,
                    acct.Account.Provider,
                    Numbered(acct.Calendars)));
            }

            var feeds = CalendarList.OtherCalendars.Where(c => c.Kind == CalendarKind.Webcal).ToArray();
            if (feeds.Length > 0)
            {
                groups.Add(new CalendarGroup("feeds", "Subscriptions", "Webcal", Numbered(feeds)));
            }

            var local = CalendarList.OtherCalendars.Where(c => c.Kind != CalendarKind.Webcal).ToArray();
            if (local.Length > 0)
            {
                groups.Add(new CalendarGroup("local", "On this PC", "", Numbered(local)));
            }

            return groups;
        }
    }

    public int DefaultEventLengthMinutes
    {
        get
        {
            try { return Math.Max(15, (int)Core.DefaultEventLength()); }
            catch { return 30; }
        }
    }

    public CalendarInfo? FindCalendar(long calendarId) =>
        AllCalendars.FirstOrDefault(c => c.Id == calendarId);

    public (int StartMinutes, int EndMinutes)? WorkSpan(CalendarDay day)
    {
        // Monday first, matching WorkingHoursInfo.Days.
        int weekday = ((int)day.Start.DayOfWeek + 6) % 7;
        if (weekday < 0 || weekday >= WorkingHours.Days.Length || !WorkingHours.Days[weekday]) return null;
        int start = (int)WorkingHours.Start;
        int end = (int)WorkingHours.End;
        return start < end ? (start, end) : (0, 1440);
    }

    // MARK: - Core event handling

    public void HandleCoreEvent(CoreEvent ev)
    {
        switch (ev)
        {
            case CoreEvent.CalendarChanged:
                Refresh();
                break;
            case CoreEvent.CalendarSynced:
                ReloadCalendars();
                Refresh();
                break;
            case CoreEvent.CalendarOpFailed:
                Refresh();
                break;
            case CoreEvent.CalendarNotice:
                Refresh();
                break;
        }
    }

    // MARK: - Period & view mode navigation

    public void SetViewMode(CalendarViewMode mode)
    {
        if (ViewMode == mode) return;
        ViewMode = mode;
        ReloadOccurrences();
    }

    public void Today()
    {
        AnchorDate = DateTime.Today;
        SelectedId = null;
        CloseDetail();
        ReloadOccurrences();
    }

    public void GoToday() => Today();

    public void NextPeriod() => ShiftPeriod(1);

    public void PreviousPeriod() => ShiftPeriod(-1);

    public void ShiftPeriod(int direction)
    {
        AnchorDate = ViewMode switch
        {
            CalendarViewMode.Day => AnchorDate.AddDays(direction),
            CalendarViewMode.WorkWeek or CalendarViewMode.Week => AnchorDate.AddDays(direction * 7),
            CalendarViewMode.Month => AnchorDate.AddMonths(direction),
            CalendarViewMode.Agenda => AnchorDate.AddDays(direction * CalendarLayoutHelper.AgendaDays),
            _ => AnchorDate.AddDays(direction * 7),
        };
        SelectedId = null;
        CloseDetail();
        ReloadOccurrences();
    }

    public void GoToDate(DateTime date)
    {
        AnchorDate = date.Date;
        SelectedId = null;
        CloseDetail();
        ReloadOccurrences();
    }

    public void OpenDay(DateTime date)
    {
        AnchorDate = date.Date;
        ViewMode = CalendarViewMode.Day;
        SelectedId = null;
        CloseDetail();
        ReloadOccurrences();
    }

    // MARK: - Loading from Core

    public void ReloadCalendars()
    {
        try
        {
            CalendarList = Core.Calendars();
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
        CalendarsChanged?.Invoke();
    }

    public void Refresh()
    {
        Now = DateTimeOffset.Now;
        WorkingHours = LoadWorkingHours();
        ReloadOccurrences();

        if (DetailOccurrence is { } open)
        {
            var match = Occurrences.FirstOrDefault(e =>
                e.CalendarId == open.CalendarId &&
                e.Uid == open.Uid &&
                Equals(e.Record.Time, open.Record.Time));
            if (match is not null)
            {
                OpenDetail(match);
            }
            else
            {
                CloseDetail();
            }
        }

        ReloadToday();
        RefreshNextMeeting();
    }

    public void ReloadOccurrences()
    {
        Days = CalendarLayoutHelper.BuildDays(ViewMode, AnchorDate, Now.LocalDateTime);
        if (Days.Count == 0)
        {
            Occurrences = [];
            OccurrencesChanged?.Invoke();
            return;
        }

        long fromUnix = new DateTimeOffset(Days[0].Start).ToUnixTimeSeconds();
        long toUnix = new DateTimeOffset(Days[^1].End).ToUnixTimeSeconds();
        try
        {
            var records = Core.CalendarOccurrences(fromUnix, toUnix);
            Occurrences = records.Select(r => new EventOccurrence(r)).ToArray();
            LastError = null;
        }
        catch (Exception ex)
        {
            Occurrences = [];
            LastError = ex.Message;
        }

        if (SelectedId is not null && !Occurrences.Any(e => e.Id == SelectedId))
        {
            SelectedId = null;
            SelectionChanged?.Invoke();
        }

        OccurrencesChanged?.Invoke();
    }

    public void ReloadToday()
    {
        var todayDays = CalendarLayoutHelper.BuildDays(CalendarViewMode.Day, Now.LocalDateTime, Now.LocalDateTime);
        TodayDay = todayDays.Count > 0 ? todayDays[0] : null;
        if (TodayDay is null)
        {
            TodayOccurrences = [];
            TodayChanged?.Invoke();
            return;
        }

        long fromUnix = new DateTimeOffset(TodayDay.Start).ToUnixTimeSeconds();
        long toUnix = new DateTimeOffset(TodayDay.End).ToUnixTimeSeconds();
        try
        {
            var records = Core.CalendarOccurrences(fromUnix, toUnix);
            TodayOccurrences = records.Select(r => new EventOccurrence(r)).ToArray();
        }
        catch
        {
            TodayOccurrences = [];
        }
        TodayChanged?.Invoke();
    }

    public void RefreshNextMeeting()
    {
        try
        {
            NextMeeting = Core.NextMeeting(DateTimeOffset.Now.ToUnixTimeSeconds());
        }
        catch
        {
            NextMeeting = null;
        }
        TodayChanged?.Invoke();
    }

    // MARK: - Calendar visibility

    public void SetCalendarVisible(long calendarId, bool shown)
    {
        try
        {
            Core.SetCalendarShown(calendarId, shown);
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            NotifyToast(ex.Message);
        }
        ReloadCalendars();
        Refresh();
    }

    public void ToggleCalendarByNumber(int number)
    {
        var entry = Groups.SelectMany(g => g.Calendars).FirstOrDefault(c => c.Number == number);
        if (entry is null) return;
        SetCalendarVisible(entry.Info.Id, !entry.Info.Shown);
    }

    // MARK: - Selection & Detail

    public void SelectOccurrence(EventOccurrence? occ, bool openDetailIfOpen = true)
    {
        string? nextId = occ?.Id;
        if (SelectedId == nextId) return;
        SelectedId = nextId;
        SelectionChanged?.Invoke();
        if (openDetailIfOpen && occ is not null && DetailOccurrence is not null)
        {
            OpenDetail(occ);
        }
    }

    public void SelectNext(int step)
    {
        if (Occurrences.Count == 0) return;
        if (SelectedOccurrence is not { } current)
        {
            var firstUpcoming = Occurrences.FirstOrDefault(e => !e.IsPast(Now)) ?? Occurrences[0];
            SelectOccurrence(firstUpcoming);
            return;
        }
        int idx = -1;
        for (int i = 0; i < Occurrences.Count; i++)
        {
            if (Occurrences[i].Id == current.Id) { idx = i; break; }
        }
        int nextIdx = Math.Clamp(idx + step, 0, Occurrences.Count - 1);
        SelectOccurrence(Occurrences[nextIdx]);
    }

    public void OpenDetail(EventOccurrence occ)
    {
        SelectedId = occ.Id;
        SelectionChanged?.Invoke();
        try
        {
            SelectedDetail = Core.CalendarEvent(occ.EventId, occ.Record.Time, "");
            DetailOccurrence = occ;
            try
            {
                SelectedDeletable = Core.PlanDelete(occ.EventId, occ.Record.Time).Refusal is null;
            }
            catch
            {
                SelectedDeletable = false;
            }
            LastError = null;
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
            NotifyToast(ex.Message);
        }
        DetailChanged?.Invoke();
    }

    public void CloseDetail()
    {
        if (SelectedDetail is null && DetailOccurrence is null) return;
        SelectedDetail = null;
        DetailOccurrence = null;
        SelectedDeletable = false;
        DetailChanged?.Invoke();
    }

    public void RevealEvent(EventOccurrence occ) => RevealEvent(occ.EventId, occ.Record.Time);

    public void RevealEvent(long eventId, OccurrenceTime? time)
    {
        DateTime targetDate = DateTime.Today;
        switch (time)
        {
            case OccurrenceTime.Timed timed:
                targetDate = DateTimeOffset.FromUnixTimeSeconds(timed.Start).LocalDateTime.Date;
                break;
            case OccurrenceTime.AllDay allDay when CalendarLayoutHelper.ParseDayKey(allDay.FirstDay) is { } dt:
                targetDate = dt;
                break;
        }

        if (!Days.Any(d => d.Start.Date == targetDate))
        {
            AnchorDate = targetDate;
            ReloadOccurrences();
        }

        var match = Occurrences.FirstOrDefault(e =>
                e.EventId == eventId && (time is null || Equals(e.Record.Time, time)))
            ?? Occurrences.FirstOrDefault(e => e.EventId == eventId);

        if (match is not null)
        {
            OpenDetail(match);
        }
    }

    // MARK: - Event CRUD & RSVP

    public EventDraft NewDraft(long? calendarId = null, OccurrenceTime? time = null) =>
        Core.NewDraft(calendarId, time);

    public EventDraft NewDraftAt(CalendarDay day, int minuteOfDay)
    {
        int snapped = Math.Clamp(minuteOfDay / 30 * 30, 0, 23 * 60 + 30);
        var startLocal = day.Start.AddMinutes(snapped);
        long startUnix = new DateTimeOffset(startLocal).ToUnixTimeSeconds();
        long endUnix = startUnix + DefaultEventLengthMinutes * 60L;
        return Core.NewDraft(null, new OccurrenceTime.Timed(startUnix, endUnix));
    }

    public EventDraft NewDraftRange(DateTime startLocal, DateTime endLocal)
    {
        long startUnix = new DateTimeOffset(startLocal).ToUnixTimeSeconds();
        long endUnix = new DateTimeOffset(endLocal).ToUnixTimeSeconds();
        if (endUnix <= startUnix) endUnix = startUnix + 15 * 60L;
        return Core.NewDraft(null, new OccurrenceTime.Timed(startUnix, endUnix));
    }

    public EventDraft DraftForEvent(EventOccurrence occ) =>
        Core.DraftForEvent(occ.EventId, occ.Record.Time);

    public EventDraft CopyDraft(EventOccurrence occ) =>
        Core.CopyDraft(occ.EventId, occ.Record.Time);

    public bool IsCalendarWritable(long calendarId) =>
        FindCalendar(calendarId)?.Writable == true;

    public bool CanMoveOccurrence(EventOccurrence occ, out string? reason)
    {
        reason = null;
        try
        {
            var draft = Core.DraftForEvent(occ.EventId, occ.Record.Time);
            if (draft.Locks.Contains(DraftField.Time))
            {
                reason = draft.Notice ?? $"{occ.Title} can't be moved.";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = ex.Message;
            return false;
        }
    }

    public VideoChoice[] GetVideoChoices(long calendarId)
    {
        try { return Core.VideoChoices(calendarId); }
        catch { return []; }
    }

    public string? GetZoomLink()
    {
        try { return Core.ZoomLink(); }
        catch { return null; }
    }

    public CapabilitiesInfo? GetCapabilities(long calendarId)
    {
        try { return Core.Capabilities(calendarId); }
        catch { return null; }
    }

    public DraftProblem[] CheckDraft(EventDraft draft) =>
        Core.CheckDraft(draft);

    public SavePlan PlanSave(EventDraft draft) =>
        Core.PlanSave(draft);

    public DeletePlan PlanDelete(EventOccurrence occ) =>
        Core.PlanDelete(occ.EventId, occ.Record.Time);

    public DeletePlan PlanDeleteDraft(EventDraft draft) =>
        Core.PlanDeleteDraft(draft);

    public Task<SavedEdit> SaveEventAsync(
        EventDraft draft,
        EditScope? scope = null,
        NotifyChoice? notify = null,
        string? message = null)
    {
        var saved = Core.SaveEvent(draft, scope, notify, message);
        Refresh();

        long targetCalId = draft.MoveTo ?? draft.CalendarId;
        var created = Occurrences.FirstOrDefault(e =>
                e.Uid == saved.Uid && e.CalendarId == targetCalId && Equals(e.Record.Time, draft.Time))
            ?? Occurrences.FirstOrDefault(e => e.Uid == saved.Uid && e.CalendarId == targetCalId);

        if (created is not null)
        {
            SelectedId = created.Id;
            SelectionChanged?.Invoke();
            OpenDetail(created);
        }

        if (!string.IsNullOrWhiteSpace(saved.Message))
        {
            NotifyToast(saved.Message);
        }
        return Task.FromResult(saved);
    }

    public Task<SavedEdit> DeleteEventAsync(
        EventOccurrence occ,
        EditScope? scope = null,
        string? message = null)
    {
        SavedEdit saved;
        if (scope.HasValue)
        {
            var draft = Core.DraftForEvent(occ.EventId, occ.Record.Time);
            saved = Core.DeleteDraft(draft, scope, message);
        }
        else
        {
            saved = Core.DeleteEvent(occ.EventId, message);
        }

        CloseDetail();
        Refresh();
        if (!string.IsNullOrWhiteSpace(saved.Message))
        {
            NotifyToast(saved.Message);
        }
        return Task.FromResult(saved);
    }

    public Task<SavedEdit> DeleteDraftAsync(
        EventDraft draft,
        EditScope? scope = null,
        string? message = null)
    {
        var saved = Core.DeleteDraft(draft, scope, message);
        CloseDetail();
        Refresh();
        if (!string.IsNullOrWhiteSpace(saved.Message))
        {
            NotifyToast(saved.Message);
        }
        return Task.FromResult(saved);
    }

    public async Task<string> DeclineAndRemoveAsync(
        EventOccurrence occ,
        bool occurrenceOnly = false,
        bool tell = true)
    {
        string result = await Core.DeclineAndRemove(occ.EventId, occ.Record.Time, occurrenceOnly, tell);
        CloseDetail();
        Refresh();
        if (!string.IsNullOrWhiteSpace(result)) NotifyToast(result);
        return result;
    }

    public bool CanAnswer(EventOccurrence occ)
    {
        if (occ.MyResponse is null || occ.IsCancelled) return false;
        if (DetailOccurrence?.Id == occ.Id && SelectedDetail is not null)
        {
            return SelectedDetail.CanAnswer;
        }
        try
        {
            return Core.CalendarEvent(occ.EventId, occ.Record.Time, "").CanAnswer;
        }
        catch
        {
            return false;
        }
    }

    public async Task<string> AnswerInvitationAsync(
        EventOccurrence occ,
        InvitationAnswer answer,
        AnswerOptions? options = null)
    {
        var opts = options ?? new AnswerOptions("", true, false);
        string msg = await Core.AnswerEvent(occ.EventId, occ.Record.Time, answer, opts);
        Refresh();
        if (!string.IsNullOrWhiteSpace(msg)) NotifyToast(msg);
        return msg;
    }

    public void EmailGuests(EventOccurrence occ, string? address = null)
    {
        try
        {
            var compose = Core.EmailGuests(occ.EventId, occ.Record.Time, address);
            _openCompose?.Invoke(compose);
        }
        catch (Exception ex)
        {
            NotifyToast(ex.Message);
        }
    }

    public void ApplyMine(long op)
    {
        try
        {
            Core.ApplyMine(op);
            Refresh();
        }
        catch (Exception ex)
        {
            NotifyToast(ex.Message);
        }
    }

    public void UndoCalendar(long token)
    {
        try
        {
            Core.UndoCalendar(token);
            Refresh();
            NotifyToast("Undone");
        }
        catch (Exception ex)
        {
            NotifyToast(ex.Message);
        }
    }

    public void JoinMeeting(MeetingInfo meeting)
    {
        OpenExternalUrl(meeting.JoinUrl);
    }

    public void JoinOccurrence(EventOccurrence occ)
    {
        try
        {
            var detail = Core.CalendarEvent(occ.EventId, occ.Record.Time, "");
            if (detail.Meeting is not null)
            {
                JoinMeeting(detail.Meeting);
                return;
            }
        }
        catch { }

        if (!string.IsNullOrWhiteSpace(occ.JoinUrl))
        {
            OpenExternalUrl(occ.JoinUrl);
        }
    }

    public void NotifyToast(string text)
    {
        if (!string.IsNullOrWhiteSpace(text))
        {
            _showToast?.Invoke(text);
        }
    }

    private WorkingHoursInfo LoadWorkingHours()
    {
        try
        {
            return Core.WorkingHours() ?? Core.StandardWorkingHours();
        }
        catch
        {
            return new WorkingHoursInfo([true, true, true, true, true, false, false], 9 * 60, 17 * 60, TimeZoneInfo.Local.Id);
        }
    }

    private void OnClockTick(DispatcherQueueTimer sender, object args)
    {
        var previous = Now;
        Now = DateTimeOffset.Now;
        if (previous.LocalDateTime.Date != Now.LocalDateTime.Date)
        {
            Refresh();
        }
        else
        {
            RefreshNextMeeting();
            ClockTicked?.Invoke();
        }
    }

    private static void OpenExternalUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return;
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }
        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_clockTimer is not null)
        {
            _clockTimer.Stop();
            _clockTimer.Tick -= OnClockTick;
        }
    }
}
