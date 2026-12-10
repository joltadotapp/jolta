using System.Collections.Concurrent;
using System.Globalization;
using System.Runtime.InteropServices;
using JoltaFFI;
using Microsoft.UI.Dispatching;
using Microsoft.Windows.AppNotifications;
using Microsoft.Windows.AppNotifications.Builder;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace Jolta.Platform;

/// <summary>
/// Delivers core-planned notifications (<see cref="Notice"/>) via Windows App SDK
/// <see cref="AppNotificationManager"/>, updates the taskbar badge (when packaged as MSIX)
/// or system tray tooltip/badge count (when unpackaged), and routes notification clicks
/// and inline buttons back to <see cref="AppModel"/> and <see cref="Core"/>.
/// </summary>
/// <remarks>
/// Safe in unpackaged development runs (<c>WindowsPackageType=None</c>): package-identity
/// APIs are gated by <see cref="IsPackaged"/> and all WinRT/AppNotification calls catch
/// platform errors cleanly so startup and sync never crash when COM/AUMID registration or
/// the Windows App Runtime Singleton package is unavailable.
/// </remarks>
public sealed class WindowsNotifier : IDisposable
{
    public const string ArgAction = "action";
    public const string ArgNoticeId = "notice_id";
    public const string ArgThreadId = "thread_id";

    public const string ActionOpen = "open";
    public const string ActionArchive = "archive";
    public const string ActionMarkRead = "mark-read";
    public const string ActionReply = "reply";

    /// <summary>
    /// Core mail/reminder notice ID prefixes cleared on startup so stale toasts from a
    /// previous session do not linger in Notification Center.
    /// </summary>
    private static readonly string[] EarlierNoticePrefixes =
    [
        "mail-",
        "snooze-",
        "noreply-",
        "reminders",
    ];

    private const int MaxTagLength = 64;
    private const int ErrorSuccess = 0;
    private const int ErrorInsufficientBuffer = 122;

    private static readonly Lazy<bool> PackagedLazy = new(DetectPackageIdentity);

    private readonly AppModel _model;
    private readonly DispatcherQueue _dispatcher;
    private readonly ConcurrentDictionary<string, string> _groupsByTag = new(StringComparer.Ordinal);

    private bool _started;
    private bool _disposed;
    private bool _subscribedToModel;
    private (string Text, UndoTarget? Undo)? _pendingToast;

    /// <summary>True when the current process has MSIX package identity.</summary>
    public static bool IsPackaged => PackagedLazy.Value;

    /// <summary>True if <see cref="AppNotificationManager"/> reports support on this system.</summary>
    public bool IsSupported { get; private set; }

    /// <summary>True after <see cref="AppNotificationManager.Register()"/> succeeded.</summary>
    public bool IsRegistered { get; private set; }

    /// <summary>Most recent badge count delivered from the Rust core.</summary>
    public uint BadgeCount { get; private set; }

    /// <summary>
    /// Optional tray icon controller synchronized with <see cref="BadgeCount"/> and used to
    /// bring the main window to the foreground when a notification is clicked.
    /// </summary>
    public TrayIconController? TrayIcon { get; set; }

    /// <summary>
    /// Raised when the user clicks a notification body. The argument is the conversation
    /// thread ID, or <see langword="null"/> for a summary (open the unified inbox).
    /// </summary>
    public event Action<long?>? OpenThreadRequested;

    /// <summary>
    /// Raised when the user clicks the inline Reply button on a mail notification.
    /// </summary>
    public event Action<long>? ReplyRequested;

    /// <summary>
    /// Raised whenever the unread badge count changes.
    /// </summary>
    public event Action<uint>? BadgeCountChanged;

    public WindowsNotifier(AppModel model, DispatcherQueue dispatcher, TrayIconController? trayIcon = null)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        TrayIcon = trayIcon;
    }

    /// <summary>
    /// Registers with <see cref="AppNotificationManager"/> (hooking
    /// <see cref="AppNotificationManager.NotificationInvoked"/> before registering as
    /// required by Windows App SDK), clears earlier mail notifications, and syncs the
    /// initial badge count from <see cref="Core.BadgeCount"/>.
    /// </summary>
    /// <param name="subscribeToModelEvents">
    /// When <see langword="true"/>, automatically forwards <see cref="CoreEvent.NoticeEvent"/>
    /// from <see cref="AppModel.CoreEventReceived"/> to <see cref="Deliver"/>.
    /// </param>
    public void Start(bool subscribeToModelEvents = false)
    {
        if (_started || _disposed) return;
        _started = true;

        if (subscribeToModelEvents && !_subscribedToModel)
        {
            _model.CoreEventReceived += HandleCoreEvent;
            _subscribedToModel = true;
        }

        TryRegisterAppNotifications();

        if (IsRegistered)
        {
            _ = ClearEarlierNoticesAsync();
        }

        try
        {
            uint initialBadge = _model.Core.BadgeCount();
            UpdateBadge(initialBadge);
        }
        catch
        {
            // Ignore startup read errors; the engine will emit Notice.Badge once running.
        }
    }

    /// <summary>
    /// Convenience adapter for wiring <see cref="AppModel.CoreEventReceived"/> directly.
    /// </summary>
    public void HandleCoreEvent(CoreEvent ev)
    {
        if (ev is CoreEvent.NoticeEvent noticeEvent)
        {
            Deliver(noticeEvent.Notice);
        }
    }

    /// <summary>
    /// Delivers a single <see cref="Notice"/> decided by the Rust core: shows or replaces
    /// a toast, withdraws previously delivered toasts, or updates the badge count.
    /// </summary>
    public void Deliver(Notice notice)
    {
        if (_disposed || notice is null) return;

        switch (notice)
        {
            case Notice.Show show:
                ShowNotification(show.Content);
                break;
            case Notice.Withdraw withdraw:
                WithdrawNotifications(withdraw.Ids);
                break;
            case Notice.Badge badge:
                UpdateBadge(badge.Count);
                break;
        }
    }

    /// <summary>
    /// Displays any undo toast queued from a background Archive or Mark Read toast action
    /// once the main window returns to the foreground.
    /// </summary>
    public void FlushPendingToast()
    {
        if (_disposed || _pendingToast is not { } pending) return;
        _pendingToast = null;
        _model.ShowToast(pending.Text, pending.Undo);
    }

    /// <summary>
    /// Handles a notification activation payload (either live via
    /// <see cref="AppNotificationManager.NotificationInvoked"/> or cold-start via
    /// <c>AppInstance.GetActivatedEventArgs()</c>).
    /// </summary>
    public void HandleActivation(AppNotificationActivatedEventArgs args)
    {
        if (_disposed || args is null) return;

        string action = ActionOpen;
        string? noticeId = null;
        long? threadId = null;

        try
        {
            var arguments = args.Arguments;
            if (arguments is not null)
            {
                if (arguments.ContainsKey(CalendarReminderScheduler.ArgReminderId))
                {
                    return;
                }
                if (arguments.TryGetValue(ArgAction, out var a) && !string.IsNullOrWhiteSpace(a))
                {
                    action = a;
                }
                if (arguments.TryGetValue(ArgNoticeId, out var nid) && !string.IsNullOrWhiteSpace(nid))
                {
                    noticeId = nid;
                }
                if (arguments.TryGetValue(ArgThreadId, out var tidStr) &&
                    long.TryParse(tidStr, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedTid))
                {
                    threadId = parsedTid;
                }
            }
        }
        catch
        {
            return;
        }

        if (string.IsNullOrEmpty(noticeId))
        {
            return;
        }

        _dispatcher.TryEnqueue(() => DispatchActivation(action, noticeId, threadId));
    }

    /// <summary>
    /// Removes stale mail notifications left in Notification Center by a prior session.
    /// </summary>
    public async Task ClearEarlierNoticesAsync()
    {
        if (_disposed || !IsRegistered) return;

        try
        {
            var manager = AppNotificationManager.Default;
            var delivered = await manager.GetAllAsync();
            foreach (var item in delivered)
            {
                var tag = item.Tag;
                if (string.IsNullOrEmpty(tag)) continue;

                bool isEarlierNotice = false;
                foreach (var prefix in EarlierNoticePrefixes)
                {
                    if (tag.StartsWith(prefix, StringComparison.Ordinal))
                    {
                        isEarlierNotice = true;
                        break;
                    }
                }

                if (!isEarlierNotice) continue;

                try
                {
                    if (!string.IsNullOrEmpty(item.Group))
                    {
                        await manager.RemoveByTagAndGroupAsync(tag, item.Group);
                    }
                    else
                    {
                        await manager.RemoveByTagAsync(tag);
                    }
                }
                catch
                {
                    // Best-effort cleanup of individual stale notices.
                }
            }
        }
        catch
        {
            // Notification Center enumeration is optional; degrade silently.
        }
    }

    private void TryRegisterAppNotifications()
    {
        try
        {
            IsSupported = AppNotificationManager.IsSupported();
            if (!IsSupported) return;

            var manager = AppNotificationManager.Default;
            if (Program.AppNotificationsRegistered)
            {
                // Program.Main already subscribed NotificationInvoked and called Register();
                // Windows App SDK 2.7 rejects late NotificationInvoked subscriptions after Register().
                IsRegistered = true;
                return;
            }

            manager.NotificationInvoked += OnNotificationInvoked;

            try
            {
                if (IsPackaged)
                {
                    manager.Register();
                }
                else
                {
                    RegisterUnpackaged(manager);
                }
                IsRegistered = true;
            }
            catch
            {
                // Unpackaged runs without Singleton package, elevated processes, or missing
                // AUMID/COM activation must degrade gracefully instead of crashing.
                try { manager.NotificationInvoked -= OnNotificationInvoked; } catch { }
                IsRegistered = false;
            }
        }
        catch
        {
            IsSupported = false;
            IsRegistered = false;
        }
    }

    private static void RegisterUnpackaged(AppNotificationManager manager)
    {
        Uri? iconUri = TryFindAppIconUri();
        if (iconUri is not null)
        {
            try
            {
                manager.Register("Jolta", iconUri);
                return;
            }
            catch
            {
                // Fall back to default registration using the executable's shell identity.
            }
        }

        manager.Register();
    }

    private static Uri? TryFindAppIconUri()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Assets", "Square44x44Logo.png"),
            Path.Combine(baseDir, "Assets", "StoreLogo.png"),
            Path.Combine(baseDir, "Assets", "Jolta.png"),
            Path.Combine(baseDir, "Assets", "Jolta.ico"),
            Path.Combine(baseDir, "Jolta.ico"),
        ];

        foreach (var path in candidates)
        {
            if (File.Exists(path) && Uri.TryCreate(path, UriKind.Absolute, out var uri))
            {
                return uri;
            }
        }

        return null;
    }

    private void ShowNotification(NoticeContent content)
    {
        if (!IsRegistered) return;

        try
        {
            string tag = NormalizeKey(content.Id, "mail");
            string group = NormalizeKey(content.Group, "mail");

            var builder = new AppNotificationBuilder()
                .SetTag(tag)
                .SetGroup(group)
                .AddArgument(ArgAction, ActionOpen)
                .AddArgument(ArgNoticeId, content.Id);

            if (content.ThreadId is { } threadId)
            {
                builder.AddArgument(ArgThreadId, threadId.ToString(CultureInfo.InvariantCulture));
            }

            // Windows App Notifications support up to three text lines:
            // title (sender/summary), subtitle (subject), body (snippet).
            int addedTexts = 0;
            if (!string.IsNullOrEmpty(content.Title))
            {
                builder.AddText(content.Title);
                addedTexts++;
            }
            if (!string.IsNullOrEmpty(content.Subtitle))
            {
                builder.AddText(content.Subtitle);
                addedTexts++;
            }
            if (!string.IsNullOrEmpty(content.Body))
            {
                builder.AddText(content.Body);
                addedTexts++;
            }
            if (addedTexts == 0)
            {
                builder.AddText("Jolta");
            }

            if (content.Arrived > 0)
            {
                try
                {
                    builder.SetTimeStamp(DateTimeOffset.FromUnixTimeSeconds(content.Arrived));
                }
                catch
                {
                    // Ignore out-of-range timestamps.
                }
            }

            if (content.Level == NoticeLevel.Urgent)
            {
                try
                {
                    if (AppNotificationBuilder.IsUrgentScenarioSupported())
                    {
                        builder.SetScenario(AppNotificationScenario.Urgent);
                    }
                }
                catch
                {
                    // Fall back to default scenario when urgent check is unsupported.
                }
            }

            if (!content.Sound || content.Level == NoticeLevel.Quiet)
            {
                builder.MuteAudio();
            }
            else
            {
                builder.SetAudioEvent(AppNotificationSoundEvent.Mail);
            }

            AddActionButtons(builder, content);

            AppNotification notification = builder.BuildNotification();
            notification.Expiration = DateTimeOffset.Now.AddHours(24);

            if (content.Level == NoticeLevel.Quiet)
            {
                notification.SuppressDisplay = true;
            }
            else if (content.Level == NoticeLevel.Urgent)
            {
                notification.Priority = AppNotificationPriority.High;
            }

            string? previousGroup = _groupsByTag.TryGetValue(tag, out var prev) ? prev : null;
            _groupsByTag[tag] = group;

            if (previousGroup is not null && !string.Equals(previousGroup, group, StringComparison.Ordinal))
            {
                _ = ReplaceAcrossGroupsAsync(tag, previousGroup, notification);
            }
            else
            {
                // Same Tag + Group replaces any existing notification in place atomically.
                AppNotificationManager.Default.Show(notification);
            }
        }
        catch
        {
            // Never allow toast delivery errors to surface as unhandled exceptions.
        }
    }

    private static void AddActionButtons(AppNotificationBuilder builder, NoticeContent content)
    {
        if (content.Actions is null || content.Actions.Length == 0) return;

        string? threadIdText = content.ThreadId?.ToString(CultureInfo.InvariantCulture);

        foreach (var action in content.Actions)
        {
            switch (action)
            {
                case NoticeAction.Archive:
                {
                    var btn = new AppNotificationButton("Archive")
                        .AddArgument(ArgAction, ActionArchive)
                        .AddArgument(ArgNoticeId, content.Id);
                    if (threadIdText is not null) btn.AddArgument(ArgThreadId, threadIdText);
                    builder.AddButton(btn);
                    break;
                }
                case NoticeAction.MarkRead:
                {
                    var btn = new AppNotificationButton("Mark Read")
                        .AddArgument(ArgAction, ActionMarkRead)
                        .AddArgument(ArgNoticeId, content.Id);
                    if (threadIdText is not null) btn.AddArgument(ArgThreadId, threadIdText);
                    builder.AddButton(btn);
                    break;
                }
                case NoticeAction.Reply when threadIdText is not null:
                {
                    var btn = new AppNotificationButton("Reply")
                        .AddArgument(ArgAction, ActionReply)
                        .AddArgument(ArgNoticeId, content.Id)
                        .AddArgument(ArgThreadId, threadIdText);
                    builder.AddButton(btn);
                    break;
                }
            }
        }
    }

    private async Task ReplaceAcrossGroupsAsync(string tag, string oldGroup, AppNotification replacement)
    {
        try
        {
            var manager = AppNotificationManager.Default;
            await manager.RemoveByTagAndGroupAsync(tag, oldGroup);
            if (!_disposed && IsRegistered)
            {
                manager.Show(replacement);
            }
        }
        catch
        {
            // Best-effort replacement across groups.
        }
    }

    private void WithdrawNotifications(string[] ids)
    {
        if (!IsRegistered || ids is null || ids.Length == 0) return;

        foreach (var id in ids)
        {
            if (string.IsNullOrWhiteSpace(id)) continue;
            string tag = NormalizeKey(id, "mail");
            _groupsByTag.TryRemove(tag, out _);
            _ = RemoveByTagSafeAsync(tag);
        }
    }

    private async Task RemoveByTagSafeAsync(string tag)
    {
        try
        {
            if (!_disposed && IsRegistered)
            {
                await AppNotificationManager.Default.RemoveByTagAsync(tag);
            }
        }
        catch
        {
            // Best-effort withdrawal.
        }
    }

    private void UpdateBadge(uint count)
    {
        BadgeCount = count;

        try
        {
            TrayIcon?.SetUnreadCount(count);
        }
        catch
        {
            // Tray icon update must never fail badge handling.
        }

        BadgeCountChanged?.Invoke(count);

        // Windows.UI.Notifications.BadgeUpdateManager requires MSIX package identity;
        // skip it completely when unpackaged so we never trigger WinRT identity exceptions.
        if (!IsPackaged) return;

        try
        {
            var updater = BadgeUpdateManager.CreateBadgeUpdaterForApplication();
            if (count == 0)
            {
                updater.Clear();
                return;
            }

            XmlDocument xml = BadgeUpdateManager.GetTemplateContent(BadgeTemplateType.BadgeNumber);
            if (xml.SelectSingleNode("/badge") is XmlElement badgeElement)
            {
                badgeElement.SetAttribute("value", count.ToString(CultureInfo.InvariantCulture));
                updater.Update(new BadgeNotification(xml));
            }
        }
        catch
        {
            // Degrade cleanly if the shell badge updater is temporarily unavailable.
        }
    }

    private void OnNotificationInvoked(AppNotificationManager sender, AppNotificationActivatedEventArgs args)
    {
        HandleActivation(args);
    }

    private void DispatchActivation(string action, string? noticeId, long? threadId)
    {
        if (_disposed) return;

        switch (action)
        {
            case ActionArchive:
                if (!string.IsNullOrEmpty(noticeId))
                {
                    PerformNoticeAction(noticeId, NoticeAction.Archive);
                }
                break;

            case ActionMarkRead:
                if (!string.IsNullOrEmpty(noticeId))
                {
                    PerformNoticeAction(noticeId, NoticeAction.MarkRead);
                }
                break;

            case ActionReply:
                TrayIcon?.ShowWindow();
                FlushPendingToast();
                if (threadId is { } replyThreadId)
                {
                    if (ReplyRequested is { } replyHandler)
                    {
                        replyHandler.Invoke(replyThreadId);
                    }
                    else
                    {
                        _ = OpenReplyFallbackAsync(replyThreadId);
                    }
                }
                break;

            default:
                TrayIcon?.ShowWindow();
                FlushPendingToast();
                if (OpenThreadRequested is { } openHandler)
                {
                    openHandler.Invoke(threadId);
                }
                else
                {
                    OpenThreadFallback(threadId);
                }
                break;
        }
    }

    private void PerformNoticeAction(string noticeId, NoticeAction action)
    {
        try
        {
            long[] tokens = _model.Core.NoticeAction(noticeId, action);
            if (tokens.Length == 0) return;

            string label = action == NoticeAction.Archive ? "Archived" : "Marked read";
            var undo = new UndoTarget.Actions(tokens);

            if (_model.IsWindowActive)
            {
                _model.ShowToast(label, undo);
            }
            else
            {
                _pendingToast = (label, undo);
            }
        }
        catch (Exception ex)
        {
            if (_model.IsWindowActive)
            {
                _model.ShowToast(ex.Message);
            }
            else
            {
                _pendingToast = (ex.Message, null);
            }
        }
    }

    private void OpenThreadFallback(long? threadId)
    {
        _model.SetSearch("");
        _model.SetSource(new ListSource.UnifiedInbox());
        if (threadId is { } tid)
        {
            _ = _model.OpenThreadAsync(tid);
        }
    }

    private async Task OpenReplyFallbackAsync(long threadId)
    {
        try
        {
            var draft = await _model.Core.ReplyCompose(threadId, ReplyMode.Reply, _model.UtcOffsetSeconds);
            _model.RequestCompose(draft);
        }
        catch (Exception ex)
        {
            _model.ShowToast($"Couldn't start reply: {ex.Message}");
        }
    }

    private static string NormalizeKey(string? value, string fallback)
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        string trimmed = value.Trim();
        return trimmed.Length <= MaxTagLength ? trimmed : trimmed[..MaxTagLength];
    }

    private static bool DetectPackageIdentity()
    {
        try
        {
            uint length = 0;
            int result = GetCurrentPackageFullName(ref length, null);
            return result == ErrorSuccess || result == ErrorInsufficientBuffer;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int GetCurrentPackageFullName(ref uint packageFullNameLength, char[]? packageFullName);

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_subscribedToModel)
        {
            _model.CoreEventReceived -= HandleCoreEvent;
            _subscribedToModel = false;
        }

        if (IsRegistered)
        {
            IsRegistered = false;
            if (!Program.AppNotificationsRegistered)
            {
                try
                {
                    var manager = AppNotificationManager.Default;
                    manager.NotificationInvoked -= OnNotificationInvoked;
                    manager.Unregister();
                }
                catch
                {
                    // Ignore teardown errors when the notification service is shutting down.
                }
            }
        }
    }
}
