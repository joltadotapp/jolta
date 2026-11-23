using System.Diagnostics;
using System.Globalization;
using Jolta.Calendar;
using JoltaFFI;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;

namespace Jolta.Platform;

/// <summary>
/// UI-ready payload raised when a scheduled calendar reminder fires or when the user
/// activates one of its toast buttons (Join, Snooze 5 min, Open).
/// </summary>
public sealed record CalendarReminderInfo(
    string Id,
    long FireAt,
    long EventId,
    long CalendarId,
    string Title,
    string Body,
    string Location,
    OccurrenceTime Time,
    MeetingProvider? MeetingProvider,
    string? JoinUrl);

/// <summary>
/// Schedules and delivers upcoming calendar reminders from <see cref="Core.CalendarReminders"/>
/// covering the next 48 hours. Refreshes at <see cref="Start"/>, whenever <see cref="Refresh"/>
/// is called (including automatically on <see cref="CoreEvent.CalendarChanged"/> and
/// <see cref="CoreEvent.CalendarSynced"/>), and on a 30-minute periodic timer.
/// </summary>
/// <remarks>
/// Safe in unpackaged development runs (<c>WindowsPackageType=None</c>): tracks reminders
/// in memory with per-reminder <see cref="CancellationTokenSource"/> timers and a lightweight
/// <see cref="PeriodicTimer"/>, attempts Windows toast delivery via <see cref="AppNotificationBuilder"/>,
/// and falls back cleanly to <see cref="AppModel.ShowToast"/> + <see cref="ReminderFired"/> when
/// platform toast delivery is unavailable.
/// </remarks>
public sealed class CalendarReminderScheduler : IDisposable
{
    public const string ArgAction = "action";
    public const string ArgReminderId = "reminder_id";
    public const string ArgFireAt = "fire_at";
    public const string ArgEventId = "event_id";
    public const string ArgJoinUrl = "join_url";

    public const string ActionJoin = "cal-join";
    public const string ActionSnooze = "cal-snooze";
    public const string ActionOpen = "cal-open";

    private const string ReminderTagPrefix = "cal-";
    private const string SnoozeKeyPrefix = "calsnooze-";
    private const string NotificationGroup = "calendar";
    private const int MaxTagLength = 64;
    private const long LookaheadSeconds = 48L * 3600L;
    private const long LateFireGraceSeconds = 90L;
    private static readonly TimeSpan PeriodicRefreshInterval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RefreshDebounceInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultSnoozeDuration = TimeSpan.FromMinutes(5);

    private sealed class ScheduledReminder
    {
        public required string Key { get; init; }
        public required ReminderRecord Record { get; init; }
        public required long OriginalFireAt { get; init; }
        public required long TargetFireAt { get; init; }
        public required bool IsSnoozed { get; init; }
        public required CancellationTokenSource Cts { get; init; }
    }

    private readonly AppModel _model;
    private readonly DispatcherQueue _dispatcher;
    private readonly object _gate = new();
    private readonly Dictionary<string, ScheduledReminder> _scheduled = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _firedByKey = new(StringComparer.Ordinal);
    private readonly Dictionary<string, CalendarReminderInfo> _deliveredById = new(StringComparer.Ordinal);

    private CancellationTokenSource? _lifecycleCts;
    private CancellationTokenSource? _debounceCts;
    private bool _started;
    private bool _disposed;
    private bool _subscribedToModel;
    private bool _subscribedToNotifications;

    /// <summary>
    /// Raised on the UI dispatcher whenever a calendar reminder fires.
    /// </summary>
    public event Action<CalendarReminderInfo>? ReminderFired;

    /// <summary>
    /// Raised on the UI dispatcher when the user clicks Open (or the toast body) on a reminder.
    /// </summary>
    public event Action<CalendarReminderInfo>? OpenEventRequested;

    /// <summary>
    /// Raised on the UI dispatcher when the user clicks Join on an online meeting reminder.
    /// When no handler is attached, the scheduler opens <see cref="CalendarReminderInfo.JoinUrl"/> directly.
    /// </summary>
    public event Action<CalendarReminderInfo>? JoinMeetingRequested;

    public CalendarReminderScheduler(AppModel model, DispatcherQueue dispatcher)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
    }

    /// <summary>
    /// Starts the 48-hour reminder scheduler, subscribes to calendar change events,
    /// performs an immediate refresh, and starts the 30-minute periodic refresh timer.
    /// </summary>
    public void Start()
    {
        CancellationToken lifecycleToken;
        lock (_gate)
        {
            if (_started || _disposed) return;
            _started = true;
            _lifecycleCts = new CancellationTokenSource();
            lifecycleToken = _lifecycleCts.Token;
        }

        if (!_subscribedToModel)
        {
            _model.CoreEventReceived += HandleCoreEvent;
            _subscribedToModel = true;
        }

        TryHookNotificationInvoked();

        _ = RefreshCoreAsync(lifecycleToken);
        _ = RunPeriodicRefreshLoopAsync(lifecycleToken);
    }

    /// <summary>
    /// Re-queries the next 48 hours of reminders from <see cref="Core.CalendarReminders"/>
    /// (debounced briefly so rapid sync bursts reschedule once).
    /// </summary>
    public void Refresh()
    {
        CancellationToken lifecycleToken;
        CancellationToken debounceToken;
        lock (_gate)
        {
            if (_disposed) return;
            if (!_started)
            {
                Start();
                return;
            }
            lifecycleToken = _lifecycleCts!.Token;
            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = CancellationTokenSource.CreateLinkedTokenSource(lifecycleToken);
            debounceToken = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RefreshDebounceInterval, debounceToken).ConfigureAwait(false);
                await RefreshCoreAsync(lifecycleToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer Refresh() call or scheduler disposal.
            }
        }, CancellationToken.None);
    }

    /// <summary>
    /// Schedules an in-memory snooze for a fired reminder (defaults to 5 minutes).
    /// </summary>
    public void Snooze(CalendarReminderInfo reminder, TimeSpan? duration = null)
    {
        ArgumentNullException.ThrowIfNull(reminder);
        var delay = duration ?? DefaultSnoozeDuration;
        if (delay < TimeSpan.FromSeconds(5)) delay = TimeSpan.FromSeconds(5);

        long targetUnix = DateTimeOffset.UtcNow.Add(delay).ToUnixTimeSeconds();
        var record = new ReminderRecord(
            reminder.Id,
            reminder.FireAt,
            reminder.EventId,
            reminder.CalendarId,
            reminder.Title,
            reminder.Location,
            reminder.Time,
            reminder.MeetingProvider,
            reminder.JoinUrl);

        string snoozeKey = SnoozeKeyPrefix + reminder.Id;
        ScheduleEntry(snoozeKey, record, originalFireAt: reminder.FireAt, targetFireAt: targetUnix, isSnoozed: true);
    }

    /// <summary>
    /// Processes a Windows toast activation if it belongs to a calendar reminder.
    /// Returns <see langword="true"/> if handled, or <see langword="false"/> for non-calendar toasts.
    /// </summary>
    public bool TryHandleNotificationActivation(AppNotificationActivatedEventArgs args)
    {
        if (_disposed || args is null) return false;

        string? action = null;
        string? reminderId = null;
        long fireAt = 0;
        long eventId = 0;
        string? joinUrl = null;

        try
        {
            var arguments = args.Arguments;
            if (arguments is null) return false;
            if (!arguments.TryGetValue(ArgAction, out action) ||
                action is not (ActionJoin or ActionSnooze or ActionOpen))
            {
                return false;
            }

            arguments.TryGetValue(ArgReminderId, out reminderId);
            if (arguments.TryGetValue(ArgFireAt, out var fireAtText))
            {
                long.TryParse(fireAtText, NumberStyles.Integer, CultureInfo.InvariantCulture, out fireAt);
            }
            if (arguments.TryGetValue(ArgEventId, out var eventIdText))
            {
                long.TryParse(eventIdText, NumberStyles.Integer, CultureInfo.InvariantCulture, out eventId);
            }
            arguments.TryGetValue(ArgJoinUrl, out joinUrl);
        }
        catch
        {
            return false;
        }

        _ = Task.Run(() => HandleActivationBackground(action!, reminderId, fireAt, eventId, joinUrl));
        return true;
    }

    private void HandleCoreEvent(CoreEvent ev)
    {
        if (ev is CoreEvent.CalendarChanged or CoreEvent.CalendarSynced)
        {
            Refresh();
        }
    }

    private async Task RunPeriodicRefreshLoopAsync(CancellationToken token)
    {
        using var timer = new PeriodicTimer(PeriodicRefreshInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(token).ConfigureAwait(false))
            {
                await RefreshCoreAsync(token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private Task RefreshCoreAsync(CancellationToken token)
    {
        return Task.Run(() =>
        {
            if (token.IsCancellationRequested) return;

            long now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            ReminderRecord[] reminders;
            try
            {
                reminders = _model.Core.CalendarReminders(now, now + LookaheadSeconds);
            }
            catch
            {
                return;
            }

            if (token.IsCancellationRequested) return;

            // Validate any pending snoozed reminders against the latest Core state.
            List<ScheduledReminder> pendingSnoozes;
            lock (_gate)
            {
                if (_disposed) return;
                pendingSnoozes = _scheduled.Values.Where(s => s.IsSnoozed).ToList();
            }

            var lapsedSnoozeKeys = new List<string>();
            foreach (var snooze in pendingSnoozes)
            {
                if (token.IsCancellationRequested) return;
                if (!IsReminderStillDue(snooze.Record.Id, snooze.OriginalFireAt))
                {
                    lapsedSnoozeKeys.Add(snooze.Key);
                }
            }

            var desiredByKey = new Dictionary<string, ReminderRecord>(StringComparer.Ordinal);
            foreach (var r in reminders)
            {
                if (r.FireAt < now - LateFireGraceSeconds) continue;
                desiredByKey[r.Id] = r;
            }

            List<ScheduledReminder> toSchedule = [];
            List<CancellationTokenSource> toCancel = [];

            lock (_gate)
            {
                if (_disposed) return;

                PruneOldFiredEntriesLocked(now);

                foreach (var key in lapsedSnoozeKeys)
                {
                    if (_scheduled.Remove(key, out var lapsed))
                    {
                        toCancel.Add(lapsed.Cts);
                    }
                }

                // Cancel and remove regular reminders no longer returned or whose fire time changed.
                var existingKeys = _scheduled.Keys.ToList();
                foreach (var key in existingKeys)
                {
                    var existing = _scheduled[key];
                    if (existing.IsSnoozed) continue;

                    if (!desiredByKey.TryGetValue(key, out var fresh) ||
                        fresh.FireAt != existing.TargetFireAt ||
                        fresh.EventId != existing.Record.EventId ||
                        !string.Equals(fresh.Title, existing.Record.Title, StringComparison.Ordinal) ||
                        !string.Equals(fresh.JoinUrl, existing.Record.JoinUrl, StringComparison.Ordinal))
                    {
                        _scheduled.Remove(key);
                        toCancel.Add(existing.Cts);
                    }
                }

                // Add newly appearing or updated reminders.
                foreach (var (key, record) in desiredByKey)
                {
                    if (_scheduled.ContainsKey(key)) continue;
                    string firedKey = MakeFiredKey(record.Id, record.FireAt);
                    if (_firedByKey.ContainsKey(firedKey)) continue;

                    var entryCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts!.Token);
                    var entry = new ScheduledReminder
                    {
                        Key = key,
                        Record = record,
                        OriginalFireAt = record.FireAt,
                        TargetFireAt = record.FireAt,
                        IsSnoozed = false,
                        Cts = entryCts,
                    };
                    _scheduled[key] = entry;
                    toSchedule.Add(entry);
                }
            }

            foreach (var cts in toCancel)
            {
                CancelAndDisposeSafe(cts);
            }

            foreach (var entry in toSchedule)
            {
                StartReminderWaiter(entry);
            }
        }, CancellationToken.None);
    }

    private void ScheduleEntry(string key, ReminderRecord record, long originalFireAt, long targetFireAt, bool isSnoozed)
    {
        ScheduledReminder? entry = null;
        CancellationTokenSource? replaced = null;

        lock (_gate)
        {
            if (_disposed || _lifecycleCts is null) return;

            if (_scheduled.Remove(key, out var existing))
            {
                replaced = existing.Cts;
            }

            entry = new ScheduledReminder
            {
                Key = key,
                Record = record,
                OriginalFireAt = originalFireAt,
                TargetFireAt = targetFireAt,
                IsSnoozed = isSnoozed,
                Cts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token),
            };
            _scheduled[key] = entry;
        }

        if (replaced is not null)
        {
            CancelAndDisposeSafe(replaced);
        }

        if (entry is not null)
        {
            StartReminderWaiter(entry);
        }
    }

    private void StartReminderWaiter(ScheduledReminder entry)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                var token = entry.Cts.Token;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                long targetMs = entry.TargetFireAt * 1000L;
                long delayMs = targetMs - nowMs;
                if (delayMs > 0)
                {
                    await Task.Delay(TimeSpan.FromMilliseconds(delayMs), token).ConfigureAwait(false);
                }

                if (token.IsCancellationRequested) return;

                bool stillActive;
                lock (_gate)
                {
                    stillActive = !_disposed &&
                        _scheduled.TryGetValue(entry.Key, out var current) &&
                        ReferenceEquals(current, entry);
                    if (stillActive)
                    {
                        _scheduled.Remove(entry.Key);
                        if (!entry.IsSnoozed)
                        {
                            _firedByKey[MakeFiredKey(entry.Record.Id, entry.OriginalFireAt)] =
                                DateTimeOffset.UtcNow.ToUnixTimeSeconds();
                        }
                    }
                }

                if (!stillActive || token.IsCancellationRequested) return;

                FireReminder(entry);
            }
            catch (OperationCanceledException)
            {
                // Reminder was cancelled, superseded, or scheduler was disposed.
            }
            finally
            {
                try { entry.Cts.Dispose(); } catch { }
            }
        }, CancellationToken.None);
    }

    private void FireReminder(ScheduledReminder entry)
    {
        // Re-verify with Rust Core that the event wasn't deleted, moved, or muted since scheduling.
        ReminderRecord? fresh = TryLookupReminder(entry.Record.Id, entry.OriginalFireAt);
        if (fresh is null) return;

        var info = ToInfo(fresh);

        lock (_gate)
        {
            if (_disposed) return;
            _deliveredById[info.Id] = info;
            if (_deliveredById.Count > 128)
            {
                _deliveredById.Clear();
                _deliveredById[info.Id] = info;
            }
        }

        bool toastShown = TryShowWindowsToast(info, entry.IsSnoozed);

        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;

            if (!toastShown)
            {
                string fallback = string.IsNullOrWhiteSpace(info.Body)
                    ? $"Reminder: {info.Title}"
                    : $"{info.Title} · {info.Body}";
                _model.ShowToast(fallback);
            }

            ReminderFired?.Invoke(info);
        });
    }

    private bool TryShowWindowsToast(CalendarReminderInfo info, bool isSnoozed)
    {
        try
        {
            if (!AppNotificationManager.IsSupported()) return false;

            string rawTag = (isSnoozed ? SnoozeKeyPrefix : ReminderTagPrefix) + info.Id;
            string tag = NormalizeKey(rawTag, "cal-reminder");
            string fireAtText = info.FireAt.ToString(CultureInfo.InvariantCulture);
            string eventIdText = info.EventId.ToString(CultureInfo.InvariantCulture);

            var builder = new AppNotificationBuilder()
                .SetTag(tag)
                .SetGroup(NotificationGroup)
                .AddArgument(ArgAction, ActionOpen)
                .AddArgument(ArgReminderId, info.Id)
                .AddArgument(ArgFireAt, fireAtText)
                .AddArgument(ArgEventId, eventIdText)
                .AddText(info.Title);

            if (!string.IsNullOrWhiteSpace(info.Body))
            {
                builder.AddText(info.Body);
            }

            if (!string.IsNullOrWhiteSpace(info.JoinUrl))
            {
                builder.AddArgument(ArgJoinUrl, info.JoinUrl);
                var joinBtn = new AppNotificationButton("Join")
                    .AddArgument(ArgAction, ActionJoin)
                    .AddArgument(ArgReminderId, info.Id)
                    .AddArgument(ArgFireAt, fireAtText)
                    .AddArgument(ArgEventId, eventIdText)
                    .AddArgument(ArgJoinUrl, info.JoinUrl);
                builder.AddButton(joinBtn);
            }

            var snoozeBtn = new AppNotificationButton("Snooze 5 min")
                .AddArgument(ArgAction, ActionSnooze)
                .AddArgument(ArgReminderId, info.Id)
                .AddArgument(ArgFireAt, fireAtText)
                .AddArgument(ArgEventId, eventIdText);
            builder.AddButton(snoozeBtn);

            var openBtn = new AppNotificationButton("Open")
                .AddArgument(ArgAction, ActionOpen)
                .AddArgument(ArgReminderId, info.Id)
                .AddArgument(ArgFireAt, fireAtText)
                .AddArgument(ArgEventId, eventIdText);
            builder.AddButton(openBtn);

            try
            {
                builder.SetScenario(AppNotificationScenario.Reminder);
            }
            catch
            {
                // Ignore if Reminder scenario is unsupported on this OS build.
            }

            try
            {
                builder.SetAudioEvent(AppNotificationSoundEvent.Reminder);
            }
            catch
            {
                // Ignore audio event failures.
            }

            AppNotification notification = builder.BuildNotification();
            notification.Expiration = DateTimeOffset.Now.AddHours(4);
            notification.Priority = AppNotificationPriority.High;

            AppNotificationManager.Default.Show(notification);
            return true;
        }
        catch
        {
            // Unpackaged runs or unavailable notification service fall back to AppModel.ShowToast.
            return false;
        }
    }

    private void TryHookNotificationInvoked()
    {
        if (_subscribedToNotifications) return;
        try
        {
            if (!AppNotificationManager.IsSupported()) return;
            AppNotificationManager.Default.NotificationInvoked += OnNotificationInvoked;
            _subscribedToNotifications = true;
        }
        catch
        {
            _subscribedToNotifications = false;
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        TryHandleNotificationActivation(args);
    }

    private void HandleActivationBackground(
        string action,
        string? reminderId,
        long fireAt,
        long eventId,
        string? joinUrl)
    {
        if (_disposed) return;

        CalendarReminderInfo? info = null;
        if (!string.IsNullOrWhiteSpace(reminderId))
        {
            var fresh = TryLookupReminder(reminderId, fireAt);
            if (fresh is not null)
            {
                info = ToInfo(fresh);
            }
            else
            {
                lock (_gate)
                {
                    _deliveredById.TryGetValue(reminderId, out info);
                }
            }
        }

        switch (action)
        {
            case ActionSnooze:
                if (info is not null)
                {
                    Snooze(info, DefaultSnoozeDuration);
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_disposed) _model.ShowToast($"Snoozed \"{info.Title}\" for 5 minutes");
                    });
                }
                break;

            case ActionJoin:
                string? effectiveUrl = info?.JoinUrl ?? joinUrl;
                if (info is not null && JoinMeetingRequested is not null)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_disposed) JoinMeetingRequested?.Invoke(info);
                    });
                }
                else if (!string.IsNullOrWhiteSpace(effectiveUrl))
                {
                    OpenExternalUrl(effectiveUrl);
                }
                else if (eventId > 0)
                {
                    try
                    {
                        var detail = _model.Core.CalendarEvent(eventId, info?.Time, "");
                        if (detail.Meeting is not null)
                        {
                            OpenExternalUrl(detail.Meeting.JoinUrl);
                        }
                    }
                    catch { }
                }
                break;

            case ActionOpen:
                if (info is not null)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        if (!_disposed) OpenEventRequested?.Invoke(info);
                    });
                }
                break;
        }
    }

    private bool IsReminderStillDue(string id, long fireAt) =>
        TryLookupReminder(id, fireAt) is not null;

    private ReminderRecord? TryLookupReminder(string id, long fireAt)
    {
        try
        {
            return _model.Core.CalendarReminder(id, fireAt);
        }
        catch
        {
            return null;
        }
    }

    private static CalendarReminderInfo ToInfo(ReminderRecord record)
    {
        string title = string.IsNullOrWhiteSpace(record.Title) ? "(no title)" : record.Title;
        string body = FormatReminderBody(record);
        return new CalendarReminderInfo(
            record.Id,
            record.FireAt,
            record.EventId,
            record.CalendarId,
            title,
            body,
            record.Location,
            record.Time,
            record.MeetingProvider,
            record.JoinUrl);
    }

    /// <summary>
    /// Formats a reminder body matching apple/Jolta/Notifier.swift, e.g.
    /// "10:00–11:00 · Microsoft Teams" or "All day · Conference Room".
    /// </summary>
    private static string FormatReminderBody(ReminderRecord r)
    {
        var parts = new List<string>(2);
        switch (r.Time)
        {
            case OccurrenceTime.Timed timed:
                var startLocal = DateTimeOffset.FromUnixTimeSeconds(timed.Start).ToLocalTime();
                var endLocal = DateTimeOffset.FromUnixTimeSeconds(timed.End).ToLocalTime();
                string dayPrefix = startLocal.Date == DateTime.Today
                    ? ""
                    : startLocal.ToString("ddd ", CultureInfo.CurrentCulture);
                parts.Add($"{dayPrefix}{startLocal:HH:mm}\u2013{endLocal:HH:mm}");
                break;

            case OccurrenceTime.AllDay:
                parts.Add("All day");
                break;
        }

        if (r.MeetingProvider is { } provider)
        {
            parts.Add(CalendarLayoutHelper.FormatProviderName(provider));
        }
        else if (!string.IsNullOrWhiteSpace(r.Location))
        {
            parts.Add(r.Location.Trim());
        }

        return string.Join(" · ", parts);
    }

    private void PruneOldFiredEntriesLocked(long nowUnix)
    {
        if (_firedByKey.Count == 0) return;
        long cutoff = nowUnix - LookaheadSeconds;
        var expired = _firedByKey.Where(kv => kv.Value < cutoff).Select(kv => kv.Key).ToList();
        foreach (var k in expired)
        {
            _firedByKey.Remove(k);
        }
    }

    private static string MakeFiredKey(string id, long fireAt) =>
        $"{id}@{fireAt.ToString(CultureInfo.InvariantCulture)}";

    private static string NormalizeKey(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        string trimmed = value.Trim();
        return trimmed.Length <= MaxTagLength ? trimmed : trimmed[..MaxTagLength];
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

    private static void CancelAndDisposeSafe(CancellationTokenSource cts)
    {
        try { cts.Cancel(); } catch { }
        try { cts.Dispose(); } catch { }
    }

    public void Dispose()
    {
        CancellationTokenSource? lifecycle;
        CancellationTokenSource? debounce;
        List<CancellationTokenSource> scheduledCts;

        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            lifecycle = _lifecycleCts;
            _lifecycleCts = null;
            debounce = _debounceCts;
            _debounceCts = null;
            scheduledCts = _scheduled.Values.Select(s => s.Cts).ToList();
            _scheduled.Clear();
            _deliveredById.Clear();
            _firedByKey.Clear();
        }

        if (_subscribedToModel)
        {
            _model.CoreEventReceived -= HandleCoreEvent;
            _subscribedToModel = false;
        }

        if (_subscribedToNotifications)
        {
            _subscribedToNotifications = false;
            try
            {
                AppNotificationManager.Default.NotificationInvoked -= OnNotificationInvoked;
            }
            catch { }
        }

        if (debounce is not null) CancelAndDisposeSafe(debounce);
        foreach (var cts in scheduledCts) CancelAndDisposeSafe(cts);
        if (lifecycle is not null) CancelAndDisposeSafe(lifecycle);
    }
}
