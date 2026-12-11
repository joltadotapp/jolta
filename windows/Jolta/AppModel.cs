using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using JoltaFFI;
using Microsoft.UI.Dispatching;
using Windows.Storage.Pickers;
using WinRT.Interop;

namespace Jolta;

public enum SearchScope
{
    AllMail,
    List,
}

public enum MarkReadDelay
{
    Immediate,
    AfterOneSecond,
    Never,
}

public enum DefaultReplyMode
{
    Reply,
    ReplyAll,
}

public abstract record ListSource
{
    public sealed record UnifiedInbox : ListSource
    {
        public override string Query => "in:inbox";
        public override ListContext ActionContext => new ListContext.Inbox();
        public override string Title => "Inbox";
    }

    public sealed record Starred : ListSource
    {
        public override string Query => "is:starred";
        public override ListContext ActionContext => new ListContext.Inbox();
        public override string Title => "Starred";
    }

    public sealed record Role(string RoleName) : ListSource
    {
        public override string Query => $"in:{RoleName}";
        public override ListContext ActionContext => new ListContext.Role(RoleName);
        public override string Title => RoleName.Length > 0
            ? char.ToUpperInvariant(RoleName[0]) + RoleName[1..]
            : RoleName;
    }

    public sealed record Mailbox(long Id, string Name) : ListSource
    {
        public override string Query => $"mailbox:{Id}";
        public override ListContext ActionContext => new ListContext.Mailbox(Id);
        public override string Title => Name;
    }

    public sealed record AllMail : ListSource
    {
        public override string Query => "";
        public override ListContext ActionContext => new ListContext.Inbox();
        public override string Title => "All Mail";
    }

    public abstract string Query { get; }
    public abstract ListContext ActionContext { get; }
    public abstract string Title { get; }
}

public sealed record AccountSection(AccountInfo Account, MailboxInfo[] Mailboxes)
{
    public long Id => Account.Id;
    public string Title => Account.Address;
}

public abstract record UndoTarget
{
    public sealed record Actions(long[] Tokens) : UndoTarget;
    public sealed record Send(long Token) : UndoTarget;
    public sealed record Unsubscribe(long SendToken, long[] ArchiveTokens) : UndoTarget;
    public sealed record Vips(string[] Addresses, bool RestoreVip) : UndoTarget;
    public sealed record DiscardDraft(ComposeData Draft) : UndoTarget;
}

public sealed record ToastMessage(
    Guid Id,
    string Text,
    UndoTarget? Undo = null,
    long? ReviewDraftId = null,
    DateTimeOffset? CountdownUntil = null)
{
    public double DurationSeconds =>
        ReviewDraftId is not null ? 12 :
        CountdownUntil is { } until ? Math.Max(1.0, (until - DateTimeOffset.UtcNow).TotalSeconds) :
        Undo is not null ? 6 :
        Text.Length > 56 ? 6 : 3.5;

    public string RenderText()
    {
        if (CountdownUntil is null) return Text;
        int left = Math.Max(1, (int)Math.Ceiling((CountdownUntil.Value - DateTimeOffset.UtcNow).TotalSeconds));
        return Text.Replace("{seconds}", left == 1 ? "1 second" : $"{left} seconds");
    }
}

/// <summary>
/// Shared UI-thread application state wrapping JoltaFFI.Core.
/// All mail and calendar logic lives in Rust; AppModel holds UI view state,
/// marshals CoreListener callbacks to the WinUI DispatcherQueue, and exposes
/// clean extension hooks for W2–W5 modules.
/// </summary>
public sealed class AppModel : CoreListener, IDisposable
{
    private static readonly string[] SidebarRoleOrder = ["snoozed", "drafts", "sent", "archive", "spam", "trash"];

    private readonly DispatcherQueue _dispatcher;
    private readonly Dictionary<string, int> _unreadCache = new();
    private int _unreadCacheRevision = -1;
    private long _openSeq;
    private long _refreshSeq;
    private CancellationTokenSource? _markReadCts;
    private CancellationTokenSource? _toastCts;
    private CancellationTokenSource? _engineWaitCts;
    private CancellationTokenSource? _listsChangedDebounceCts;
    private int _accountsReloading;
    private bool _accountsReloadPending;
    private (long ThreadId, long[] MessageIds)? _shownPage;
    private readonly List<long> _shownUnread = new();
    private UndoTarget? _lastUndo;

    public Core Core { get; }
    public ThemeStore Theme { get; }
    public string DataDir { get; }
    public double CoreOpenMs { get; }

    // Navigation & query state
    public ListSource Source { get; private set; }
    public SectionInfo? ActiveSection { get; private set; }
    public string SearchText { get; private set; } = "";
    public SearchScope SearchScope { get; private set; } = SearchScope.AllMail;
    public ListSort Sort { get; private set; } = new(SortKey.Date, false);
    public int ListRevision { get; private set; }
    public int ListCount { get; set; } = -1;
    public bool UserChangedList { get; set; }

    // Accounts, mailboxes, splits, snoozed, scheduled
    public IReadOnlyList<AccountSection> Accounts { get; private set; } = [];
    public bool AccountsLoaded { get; private set; }
    public bool NeedsAccount => AccountsLoaded && Accounts.Count == 0;
    public IReadOnlyList<SectionInfo> Sections { get; private set; } = [];
    public IReadOnlyList<SnoozeInfo> Snoozed { get; private set; } = [];
    public IReadOnlyList<ScheduledInfo> Scheduled { get; private set; } = [];
    public HashSet<long> SyncingAccountIds { get; } = new();
    public Dictionary<long, string> SyncErrors { get; } = new();
    public DateTimeOffset? LastSynced { get; private set; }
    public bool WaitingForEngine { get; private set; }
    public string? LastError { get; private set; }
    public string McpStatus { get; private set; } = "MCP off";
    public string McpPipePath { get; private set; } = "";
    public uint BadgeCount { get; private set; }

    // Selection & open conversation
    public long? SelectedThreadId { get; private set; }
    public List<long> SelectedThreadIds { get; } = new();
    public bool IsMultiSelection => SelectedThreadIds.Count > 1;
    public ThreadRow? CursorRow { get; set; }
    public ThreadView? OpenThread { get; private set; }
    public string? OpenFailure { get; private set; }
    public HashSet<long> ImagesLoaded { get; } = new();
    public Dictionary<long, bool> ExpandedMessages { get; } = new();
    public double ReaderZoom { get; private set; } = 1.0;
    public MarkReadDelay MarkReadMode { get; set; } = MarkReadDelay.AfterOneSecond;
    private DefaultReplyMode _defaultReplyMode = DefaultReplyMode.Reply;
    public DefaultReplyMode DefaultReplyMode
    {
        get => _defaultReplyMode;
        set
        {
            if (_defaultReplyMode == value) return;
            _defaultReplyMode = value;
            PrefsChanged?.Invoke();
        }
    }
    public ReplyMode PrimaryReplyMode =>
        _defaultReplyMode == DefaultReplyMode.ReplyAll ? ReplyMode.ReplyAll : ReplyMode.Reply;
    public ReplyMode AlternateReplyMode =>
        _defaultReplyMode == DefaultReplyMode.ReplyAll ? ReplyMode.Reply : ReplyMode.ReplyAll;
    public bool IsWindowActive { get; private set; } = true;
    public bool SidebarCollapsed { get; private set; }
    public ToastMessage? CurrentToast { get; private set; }

    // Events for views & W2–W5 modules
    public event Action? AccountsChanged;
    public event Action<bool>? ListChanged; // bool = fullReset
    public event Action? OpenThreadChanged;
    public event Action? SyncStateChanged;
    public event Action? ToastChanged;
    public event Action? FindRequested;
    public event Action<int>? ReaderScrollRequested;
    public event Action<double>? ZoomChanged;
    public event Action? SidebarToggled;
    public event Action? PrefsChanged;
    public event Action<CoreEvent>? CoreEventReceived;
    public event Action<string>? PaletteRequested;   // "commands" | "snooze" | "move" | "label" | "themes" | "help"
    public event Action<ComposeData>? ComposeRequested;
    public event Action<string?>? SettingsRequested;

    public AppModel(DispatcherQueue dispatcher, ThemeStore theme, LaunchOptions opts)
    {
        _dispatcher = dispatcher;
        Theme = theme;
        DataDir = opts.DataDir;

        var sw = Stopwatch.StartNew();
        Core = Core.Open(DataDir, this);
        sw.Stop();
        CoreOpenMs = sw.Elapsed.TotalMilliseconds;

        // Default to Inbox unless a launch query overrides (e.g. leak-check or explicit --query).
        if (!string.IsNullOrEmpty(opts.InitialQuery))
        {
            Source = new ListSource.AllMail();
            SearchText = opts.InitialQuery;
        }
        else if (opts.LeakCheckDonePath is not null)
        {
            Source = new ListSource.AllMail();
        }
        else
        {
            Source = new ListSource.UnifiedInbox();
        }

        ReloadAccountsSync();
        if (Source is ListSource.UnifiedInbox && Core.ListCount("in:inbox", Sort) == 0 && Core.ListCount("", Sort) > 0)
        {
            // Keep Inbox as default for real accounts; for synthetic data without inbox role fall back gracefully.
            bool hasInboxBox = Accounts.Any(a => a.Mailboxes.Any(m => m.Role == "inbox"));
            if (!hasInboxBox) Source = new ListSource.AllMail();
        }

        if (opts.LeakCheckDonePath is null)
        {
            StartEngineAndMcp();
        }
    }

    public int UtcOffsetSeconds => (int)TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.Now).TotalSeconds;

    public IReadOnlyList<string> Roles
    {
        get
        {
            var present = Accounts
                .SelectMany(a => a.Mailboxes)
                .Select(m => m.Role)
                .Where(r => !string.IsNullOrEmpty(r))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            return SidebarRoleOrder.Where(present.Contains).ToArray();
        }
    }

    public bool ShowsSections =>
        Source is ListSource.UnifiedInbox &&
        string.IsNullOrWhiteSpace(SearchText) &&
        Sections.Count > 0;

    public bool ShowsSearchScope =>
        Source is not ListSource.AllMail &&
        !string.IsNullOrWhiteSpace(SearchText) &&
        !JoltaFfiMethods.SearchNamesMailbox(SearchText.Trim());

    public string ListQuery
    {
        get
        {
            var parts = new List<string>(2);
            if (!string.IsNullOrEmpty(Source.Query)) parts.Add(Source.Query);
            if (Source is ListSource.UnifiedInbox && ActiveSection is not null && !string.IsNullOrEmpty(ActiveSection.Query))
            {
                parts.Add(ActiveSection.Query);
            }
            return string.Join(" ", parts);
        }
    }

    public string Query
    {
        get
        {
            var search = SearchText.Trim();
            if (string.IsNullOrEmpty(search)) return ListQuery;
            var listScope = SearchScope == SearchScope.AllMail ? "" : Source.Query;
            return JoltaFfiMethods.SearchWithin(listScope, search);
        }
    }

    public bool ShowsDrafts => Source switch
    {
        ListSource.Role { RoleName: "drafts" } => true,
        ListSource.Mailbox { Id: var id } => Accounts.SelectMany(a => a.Mailboxes).FirstOrDefault(m => m.Id == id)?.Role == "drafts",
        _ => false,
    };

    public int UnreadCount(string query)
    {
        if (_unreadCacheRevision != ListRevision)
        {
            _unreadCache.Clear();
            _unreadCacheRevision = ListRevision;
        }
        if (_unreadCache.TryGetValue(query, out int cached)) return cached;
        try
        {
            var q = string.IsNullOrWhiteSpace(query) ? "is:unread" : $"{query} is:unread";
            int count = (int)Core.QueryCount(q);
            _unreadCache[query] = count;
            return count;
        }
        catch
        {
            return 0;
        }
    }

    public void SetSource(ListSource source)
    {
        if (Equals(Source, source) && ActiveSection is null) return;
        Source = source;
        ActiveSection = null;
        SearchScope = SearchScope.AllMail;
        BumpList(fullReset: true);
        FocusSync();
        AccountsChanged?.Invoke();
    }

    public void SetSection(SectionInfo? section)
    {
        if (ActiveSection?.Id == section?.Id) return;
        ActiveSection = section;
        BumpList(fullReset: true);
        AccountsChanged?.Invoke();
    }

    public void NextSection(bool backwards = false)
    {
        if (!ShowsSections) return;
        var all = new SectionInfo?[Sections.Count + 1];
        all[0] = null;
        for (int i = 0; i < Sections.Count; i++) all[i + 1] = Sections[i];
        int cur = 0;
        for (int i = 0; i < all.Length; i++)
        {
            if (all[i]?.Id == ActiveSection?.Id) { cur = i; break; }
        }
        int next = (cur + (backwards ? all.Length - 1 : 1)) % all.Length;
        SetSection(all[next]);
    }

    public void SetSearch(string search)
    {
        var normalized = search ?? "";
        if (SearchText == normalized) return;
        SearchText = normalized;
        if (string.IsNullOrWhiteSpace(SearchText)) SearchScope = SearchScope.AllMail;
        BumpList(fullReset: true);
    }

    public void SetSearchScope(SearchScope scope)
    {
        if (SearchScope == scope) return;
        SearchScope = scope;
        BumpList(fullReset: true);
    }

    public void ToggleSearchScope() =>
        SetSearchScope(SearchScope == SearchScope.AllMail ? SearchScope.List : SearchScope.AllMail);

    public void SetSort(ListSort sort)
    {
        if (Sort == sort) return;
        Sort = sort;
        BumpList(fullReset: true);
    }

    public void ToggleSidebar()
    {
        SidebarCollapsed = !SidebarCollapsed;
        SidebarToggled?.Invoke();
    }

    public void RequestFind() => FindRequested?.Invoke();
    public void RequestReaderScroll(int pages) => ReaderScrollRequested?.Invoke(pages);
    public void RequestPalette(string mode) => PaletteRequested?.Invoke(mode);
    public void RequestSettings(string? page = null) => SettingsRequested?.Invoke(page);
    public void RequestCompose(ComposeData draft) => ComposeRequested?.Invoke(draft);

    public void ZoomReader(int? step)
    {
        ReaderZoom = step is { } delta
            ? Math.Clamp(Math.Round((ReaderZoom + delta * 0.1) * 10.0) / 10.0, 0.5, 3.0)
            : 1.0;
        ZoomChanged?.Invoke(ReaderZoom);
    }

    public void SetWindowActive(bool active)
    {
        IsWindowActive = active;
        try { Core.SetForeground(active); } catch { }
        ScheduleMarkRead();
    }

    public void SelectMultiple(IEnumerable<long> threadIds)
    {
        SelectedThreadIds.Clear();
        SelectedThreadIds.AddRange(threadIds);
        if (SelectedThreadIds.Count > 1)
        {
            _markReadCts?.Cancel();
            SelectedThreadId = null;
            OpenThread = null;
            OpenFailure = null;
            OpenThreadChanged?.Invoke();
        }
    }

    public void CloseThread()
    {
        _markReadCts?.Cancel();
        Interlocked.Increment(ref _openSeq);
        Interlocked.Increment(ref _refreshSeq);
        _shownPage = null;
        _shownUnread.Clear();
        SelectedThreadId = null;
        SelectedThreadIds.Clear();
        OpenThread = null;
        OpenFailure = null;
        CursorRow = null;
        OpenThreadChanged?.Invoke();
    }

    public async Task<ThreadView?> OpenThreadAsync(long threadId)
    {
        long seq = Interlocked.Increment(ref _openSeq);
        Interlocked.Increment(ref _refreshSeq);

        if (SelectedThreadId != threadId)
        {
            ExpandedMessages.Clear();
            _shownUnread.Clear();
            _shownPage = null;
        }

        SelectedThreadId = threadId;
        SelectedThreadIds.Clear();
        SelectedThreadIds.Add(threadId);
        OpenFailure = null;
        _markReadCts?.Cancel();

        try
        {
            var view = await Core.OpenThread(threadId, GraphiteTheme.ReaderBaseCss, UtcOffsetSeconds);
            if (seq != _openSeq || SelectedThreadId != threadId) return null;

            bool alreadyShown = OpenThread?.ThreadId == threadId;
            OpenThread = view;
            OpenFailure = null;
            OpenThreadChanged?.Invoke();
            if (alreadyShown)
            {
                MarkShownSoon();
            }
            return view;
        }
        catch (Exception ex)
        {
            if (seq != _openSeq || SelectedThreadId != threadId) return null;
            _markReadCts?.Cancel();
            OpenThread = null;
            OpenFailure = ex.Message;
            OpenThreadChanged?.Invoke();
            return null;
        }
    }

    public void ConversationShown(long threadId, long[] messageIds)
    {
        _shownPage = (threadId, messageIds);
        MarkShownSoon();
    }

    private void MarkShownSoon()
    {
        if (_shownPage is not { } page || SelectedThreadId != page.ThreadId) return;
        foreach (var id in page.MessageIds)
        {
            if (!_shownUnread.Contains(id)) _shownUnread.Add(id);
        }
        ScheduleMarkRead();
    }

    private void ScheduleMarkRead()
    {
        _markReadCts?.Cancel();
        if (SelectedThreadId is not { } threadId || OpenThread?.ThreadId != threadId) return;
        if (_shownUnread.Count == 0 || !IsWindowActive || IsMultiSelection || OpenFailure is not null) return;
        if (MarkReadMode == MarkReadDelay.Never) return;

        var cts = new CancellationTokenSource();
        _markReadCts = cts;
        int delayMs = MarkReadMode == MarkReadDelay.Immediate ? 0 : 1000;
        var ids = _shownUnread.ToArray();

        _ = Task.Run(async () =>
        {
            try
            {
                if (delayMs > 0) await Task.Delay(delayMs, cts.Token);
                if (cts.IsCancellationRequested) return;
                _dispatcher.TryEnqueue(() =>
                {
                    if (cts.IsCancellationRequested || !IsWindowActive || SelectedThreadId != threadId || OpenThread?.ThreadId != threadId)
                        return;
                    try
                    {
                        Core.MarkReadShown(threadId, ids);
                        _shownUnread.Clear();
                    }
                    catch { }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    public HashSet<long> AllowedRemoteImageMessages(ThreadView thread)
    {
        var allowed = new HashSet<long>(thread.TrustedImageMessages);
        foreach (var id in thread.RemoteImages.Keys)
        {
            if (ImagesLoaded.Contains(id)) allowed.Add(id);
        }
        return allowed;
    }

    public uint BlockedRemoteImageCount(ThreadView thread)
    {
        var allowed = AllowedRemoteImageMessages(thread);
        uint total = 0;
        foreach (var (msgId, count) in thread.RemoteImages)
        {
            if (!allowed.Contains(msgId)) total += count;
        }
        return total;
    }

    public void LoadImagesForOpenThread()
    {
        if (OpenThread is null) return;
        foreach (var msgId in OpenThread.RemoteImages.Keys)
        {
            ImagesLoaded.Add(msgId);
        }
        OpenThreadChanged?.Invoke();
    }

    public void TrustImageSender(string address, bool trusted)
    {
        if (string.IsNullOrEmpty(address)) return;
        try
        {
            Core.SetSenderTrusted(address, trusted);
            if (OpenThread is not null)
            {
                if (trusted)
                {
                    foreach (var msgId in OpenThread.RemoteImages.Keys) ImagesLoaded.Add(msgId);
                }
                else
                {
                    foreach (var msgId in OpenThread.RemoteImages.Keys) ImagesLoaded.Remove(msgId);
                }
            }
            ShowToast(trusted ? $"Always loading images from {address}" : $"Stopped loading images from {address}");
            _ = RefreshOpenThreadAsync(forceEmit: true);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    // Core mail actions
    public void Act(ThreadAction action, string label, long? threadId = null)
    {
        long[] threads = threadId is { } one
            ? [one]
            : IsMultiSelection
                ? SelectedThreadIds.ToArray()
                : SelectedThreadId is { } sel ? [sel]
                : CursorRow is { } row ? [row.ThreadId]
                : [];

        if (threads.Length == 0) return;
        if (threads.Any(SelectedThreadIds.Contains)) UserChangedList = true;

        try
        {
            var tokens = Core.Perform(action, threads, Source.ActionContext);
            string text = threads.Length > 1 ? $"{label}: {threads.Length} conversations" : label;
            if (tokens.Length > 0)
            {
                ShowToast(text, new UndoTarget.Actions(tokens));
            }
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    public void ToggleRead(long? threadId = null)
    {
        bool unread = (CursorRow?.UnreadCount ?? 0) > 0;
        if (unread) Act(new ThreadAction.MarkRead(), "Marked read", threadId);
        else Act(new ThreadAction.MarkUnread(), "Marked unread", threadId);
    }

    public void ToggleStar(long? threadId = null)
    {
        bool flagged = CursorRow?.Flagged == true;
        if (flagged) Act(new ThreadAction.Unflag(), "Unstarred", threadId);
        else Act(new ThreadAction.Flag(), "Starred", threadId);
    }

    public void ToggleVip()
    {
        var sender = CursorRow?.FromAddr;
        if (string.IsNullOrWhiteSpace(sender)) return;
        bool mine = Accounts.Any(a => a.Account.Address.Equals(sender, StringComparison.OrdinalIgnoreCase));
        if (mine) return;

        try
        {
            bool currentlyVip = Core.IsVip(sender);
            bool next = !currentlyVip;
            Core.SetVips([sender], next);
            ShowToast(next ? $"{sender} is now a VIP" : $"{sender} is no longer a VIP", new UndoTarget.Vips([sender], currentlyVip));
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    public async Task UnsubscribeAsync()
    {
        var thread = SelectedThreadId ?? CursorRow?.ThreadId;
        if (thread is not { } id) return;
        ShowToast("Unsubscribing…");
        try
        {
            var result = await Core.Unsubscribe(id);
            switch (result)
            {
                case UnsubscribeResult.Unsubscribed u:
                    Act(new ThreadAction.Archive(), $"Unsubscribed from {u.List} and archived", id);
                    break;
                case UnsubscribeResult.Emailed e:
                    if (SelectedThreadIds.Contains(id)) UserChangedList = true;
                    long[] archived = [];
                    try { archived = Core.Perform(new ThreadAction.Archive(), [id], Source.ActionContext); } catch { }
                    ShowToast(
                        $"Unsubscribe email to {e.To} in {{seconds}}",
                        new UndoTarget.Unsubscribe(e.Token, archived),
                        countdownUntil: DateTimeOffset.UtcNow.AddSeconds(10));
                    break;
                case UnsubscribeResult.OpenPage p:
                    if (Uri.TryCreate(p.Url, UriKind.Absolute, out var uri))
                    {
                        Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
                    }
                    Act(new ThreadAction.Archive(), $"Opened {p.List}'s unsubscribe page and archived", id);
                    break;
                case UnsubscribeResult.NotAList:
                    ShowToast("This conversation has no unsubscribe link");
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Couldn't unsubscribe: {ex.Message}");
        }
    }

    public void MarkAllRead(ListSource? list = null)
    {
        var target = list ?? Source;
        try
        {
            var tokens = Core.MarkAllRead(list is null ? Query : target.Query);
            ShowToast(
                tokens.Length == 0 ? $"Nothing unread in {target.Title}" : $"Marked all read in {target.Title}",
                tokens.Length > 0 ? new UndoTarget.Actions(tokens) : null);
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    public MailboxInfo[] TrashFolders(ListSource list)
    {
        var all = Accounts.SelectMany(a => a.Mailboxes);
        return list switch
        {
            ListSource.Role { RoleName: "trash" } => all.Where(m => m.Role == "trash").ToArray(),
            ListSource.Mailbox { Id: var id } => all.Where(m => m.Id == id && m.Role == "trash").ToArray(),
            _ => [],
        };
    }

    public void EmptyTrash(ListSource list)
    {
        try
        {
            var ids = TrashFolders(list).Select(m => m.Id).ToArray();
            if (ids.Length == 0) return;
            Core.EmptyMailboxes(ids);
            ShowToast("Trash emptied");
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    public void SetMailboxHidden(MailboxInfo box, bool hidden)
    {
        try
        {
            Core.SetMailboxHidden(box.Id, hidden);
            if (hidden && Source is ListSource.Mailbox m && m.Id == box.Id)
            {
                SetSource(new ListSource.UnifiedInbox());
            }
            ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            ShowToast(ex.Message);
        }
    }

    public void Undo()
    {
        var undo = _lastUndo;
        _lastUndo = null;
        switch (undo)
        {
            case UndoTarget.Actions a:
                UserChangedList = true;
                try { Core.Undo(a.Tokens); ShowToast("Undone"); }
                catch (Exception ex) { ShowToast(ex.Message); }
                break;
            case UndoTarget.Vips v:
                try { Core.SetVips(v.Addresses, v.RestoreVip); ShowToast("Undone"); }
                catch (Exception ex) { ShowToast(ex.Message); }
                break;
            case UndoTarget.Send s:
                try
                {
                    var back = Core.CancelSend(s.Token);
                    if (back is not null)
                    {
                        RequestCompose(back);
                        ShowToast("Sending cancelled");
                    }
                    else
                    {
                        ShowToast("Already sent");
                    }
                }
                catch (Exception ex) { ShowToast(ex.Message); }
                break;
            case UndoTarget.Unsubscribe u:
                UserChangedList = true;
                try
                {
                    var back = Core.CancelSend(u.SendToken);
                    if (back?.DraftId is { } did) { try { Core.DiscardDraft(did); } catch { } }
                    Core.Undo(u.ArchiveTokens);
                    ShowToast(back is null ? "Already sent; the conversation is back" : "Unsubscribe cancelled");
                }
                catch (Exception ex) { ShowToast(ex.Message); }
                break;
            case UndoTarget.DiscardDraft d:
                RequestCompose(d.Draft with { DraftId = null });
                break;
            default:
                ShowToast("Nothing to undo");
                break;
        }
    }

    public async Task OpenAttachmentAsync(long messageId, uint index, IntPtr windowHandle = default)
    {
        try
        {
            var file = await Core.Attachment(messageId, index);
            var safeName = Path.GetFileName(string.IsNullOrWhiteSpace(file.Name) ? $"attachment-{index}" : file.Name);
            if (Platform.AttachmentSecurity.IsBlockedForDirectOpen(safeName))
            {
                ShowToast($"Won't open \"{safeName}\" directly. Use Save All if you trust the sender.");
                return;
            }

            var dir = Path.Combine(Path.GetTempPath(), "jolta-attachments", $"{messageId}-{index}");
            Directory.CreateDirectory(dir);
            var path = Path.Combine(dir, safeName);
            await File.WriteAllBytesAsync(path, file.Bytes);
            Platform.AttachmentSecurity.SaveAndExecuteWithAttachmentManager(path, safeName, windowHandle);
        }
        catch (Exception ex)
        {
            ShowToast($"Couldn't open attachment: {ex.Message}");
        }
    }

    public async Task SaveAttachmentsAsync(long messageId, IntPtr windowHandle)
    {
        try
        {
            var picker = new FolderPicker
            {
                SuggestedStartLocation = PickerLocationId.Downloads,
            };
            picker.FileTypeFilter.Add("*");
            InitializeWithWindow.Initialize(picker, windowHandle);
            var folder = await picker.PickSingleFolderAsync();
            if (folder is null) return;

            if (!Platform.AttachmentSecurity.SupportsZoneIdentifier(folder.Path))
            {
                ShowToast($"Can't save attachments to {folder.Name}: that drive doesn't preserve Windows security origin markers (Zone.Identifier). Choose an NTFS folder.");
                return;
            }

            var saved = await Core.SaveAttachments(messageId, folder.Path);
            int blocked = 0;
            foreach (var savedPath in saved)
            {
                try
                {
                    Platform.AttachmentSecurity.SaveWithAttachmentManager(savedPath, Path.GetFileName(savedPath));
                }
                catch
                {
                    blocked++;
                    try { File.Delete(savedPath); } catch { }
                }
            }
            int kept = saved.Length - blocked;
            if (blocked > 0)
            {
                ShowToast($"Saved {kept} attachment{(kept == 1 ? "" : "s")} to {folder.Name}; Windows policy blocked {blocked}.");
            }
            else
            {
                ShowToast($"Saved {kept} attachment{(kept == 1 ? "" : "s")} to {folder.Name}");
            }
        }
        catch (Exception ex)
        {
            ShowToast($"Couldn't save attachments: {ex.Message}");
        }
    }

    public void ShowToast(string text, UndoTarget? undo = null, long? reviewDraftId = null, DateTimeOffset? countdownUntil = null)
    {
        var toast = new ToastMessage(Guid.NewGuid(), text, undo, reviewDraftId, countdownUntil);
        CurrentToast = toast;
        if (undo is not null) _lastUndo = undo;
        ToastChanged?.Invoke();

        _toastCts?.Cancel();
        var cts = new CancellationTokenSource();
        _toastCts = cts;
        var id = toast.Id;
        int ms = (int)(toast.DurationSeconds * 1000);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(ms, cts.Token);
                _dispatcher.TryEnqueue(() =>
                {
                    if (CurrentToast?.Id == id)
                    {
                        CurrentToast = null;
                        ToastChanged?.Invoke();
                    }
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    public void DismissToast()
    {
        _toastCts?.Cancel();
        if (CurrentToast is null) return;
        CurrentToast = null;
        ToastChanged?.Invoke();
    }

    // CoreListener implementation (called on Rust background threads)
    public void OnEvent(CoreEvent @event)
    {
        _dispatcher.TryEnqueue(() => HandleCoreEvent(@event));
    }

    private void HandleCoreEvent(CoreEvent ev)
    {
        switch (ev)
        {
            case CoreEvent.ListsChanged:
                ScheduleListsChangedRefresh();
                break;
            case CoreEvent.SyncStarted s:
                SyncingAccountIds.Add(s.AccountId);
                SyncStateChanged?.Invoke();
                break;
            case CoreEvent.SyncFinished s:
                SyncingAccountIds.Remove(s.AccountId);
                SyncErrors.Remove(s.AccountId);
                LastSynced = DateTimeOffset.Now;
                LastError = null;
                SyncStateChanged?.Invoke();
                break;
            case CoreEvent.SyncFailed s:
                SyncingAccountIds.Remove(s.AccountId);
                SyncErrors[s.AccountId] = s.Message;
                SyncStateChanged?.Invoke();
                break;
            case CoreEvent.NoticeEvent n:
                if (n.Notice is Notice.Badge b) BadgeCount = b.Count;
                break;
            case CoreEvent.ActionFailed a:
                ShowToast($"Couldn't sync that change: {a.Message}");
                break;
            case CoreEvent.AgentDraft d:
                ShowToast($"An agent wrote a draft: {(string.IsNullOrEmpty(d.Subject) ? "(no subject)" : d.Subject)}", reviewDraftId: d.DraftId);
                break;
            case CoreEvent.Woke w:
                ShowToast($"Back from snooze: {w.Subject}");
                break;
            case CoreEvent.NoReply r:
                ShowToast($"No reply yet: {r.Subject}");
                break;
            case CoreEvent.Sent s:
                ShowToast($"Sent: {(string.IsNullOrEmpty(s.Subject) ? "(no subject)" : s.Subject)}");
                break;
            case CoreEvent.SendFailed f:
                ShowToast($"{(f.GaveUp ? "Not sent" : "Not sent yet")}: {f.Message}");
                break;
            case CoreEvent.ResponsesFiled rf:
                ShowToast(rf.Text, rf.Tokens.Length > 0 ? new UndoTarget.Actions(rf.Tokens) : null);
                break;
            case CoreEvent.CalendarChanged:
                BumpList(fullReset: false);
                _ = RefreshOpenThreadAsync();
                break;
            case CoreEvent.CalendarNotice cn:
                ShowToast(cn.Message);
                break;
            case CoreEvent.CalendarOpFailed cf:
                ShowToast(cf.Message);
                break;
            case CoreEvent.RevokeFailed rf:
                ShowToast($"Jolta removed {rf.Address}, but Google still lists its access: {rf.Reason}. Remove Jolta at myaccount.google.com/connections.");
                break;
        }

        CoreEventReceived?.Invoke(ev);
    }

    private async Task RefreshOpenThreadAsync(bool forceEmit = false)
    {
        if (SelectedThreadId is not { } threadId || OpenThread?.ThreadId != threadId) return;
        long seq = Interlocked.Increment(ref _refreshSeq);
        try
        {
            var view = await Core.OpenThread(threadId, GraphiteTheme.ReaderBaseCss, UtcOffsetSeconds);
            if (seq != _refreshSeq || SelectedThreadId != threadId) return;
            if (!forceEmit && view.Html == OpenThread?.Html && view.TrustedImageMessages.SequenceEqual(OpenThread.TrustedImageMessages))
                return;
            OpenThread = view;
            OpenThreadChanged?.Invoke();
        }
        catch { }
    }

    private void ReloadAccountsSync()
    {
        try
        {
            var accounts = Core.Accounts().Select(a => new AccountSection(a, Core.Mailboxes(a.Id))).ToArray();
            var sections = Core.Sections();
            var snoozed = Core.Snoozed();
            var scheduled = Core.Scheduled();
            ApplyAccounts(accounts, sections, snoozed, scheduled);
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    private void ScheduleListsChangedRefresh()
    {
        // User-initiated list mutations (archive/trash/undo) apply immediately with zero delay.
        if (UserChangedList)
        {
            _listsChangedDebounceCts?.Cancel();
            ReloadAccountsAsync();
            BumpList(fullReset: false);
            _ = RefreshOpenThreadAsync();
            return;
        }

        // Coalesce rapid background sync bursts so the UI thread refreshes cleanly at most once per burst.
        _listsChangedDebounceCts?.Cancel();
        var cts = new CancellationTokenSource();
        _listsChangedDebounceCts = cts;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(250, cts.Token);
                if (cts.IsCancellationRequested) return;
                _dispatcher.TryEnqueue(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    ReloadAccountsAsync();
                    BumpList(fullReset: false);
                    _ = RefreshOpenThreadAsync();
                });
            }
            catch (OperationCanceledException) { }
        });
    }

    public void ReloadAccountsAsync()
    {
        if (Interlocked.CompareExchange(ref _accountsReloading, 1, 0) != 0)
        {
            _accountsReloadPending = true;
            return;
        }

        _ = Task.Run(() =>
        {
            try
            {
                var accounts = Core.Accounts().Select(a => new AccountSection(a, Core.Mailboxes(a.Id))).ToArray();
                var sections = Core.Sections();
                var snoozed = Core.Snoozed();
                var scheduled = Core.Scheduled();
                _dispatcher.TryEnqueue(() =>
                {
                    ApplyAccounts(accounts, sections, snoozed, scheduled);
                    FinishAccountsReload();
                });
            }
            catch (Exception ex)
            {
                _dispatcher.TryEnqueue(() =>
                {
                    LastError = ex.Message;
                    SyncStateChanged?.Invoke();
                    FinishAccountsReload();
                });
            }
        });
    }

    private void FinishAccountsReload()
    {
        Interlocked.Exchange(ref _accountsReloading, 0);
        if (_accountsReloadPending)
        {
            _accountsReloadPending = false;
            ReloadAccountsAsync();
        }
    }

    private void ApplyAccounts(AccountSection[] accounts, SectionInfo[] sections, SnoozeInfo[] snoozed, ScheduledInfo[] scheduled)
    {
        Accounts = accounts;
        AccountsLoaded = true;
        Sections = sections;
        Snoozed = snoozed;
        Scheduled = scheduled;
        if (ActiveSection is not null && !sections.Any(s => s.Id == ActiveSection.Id))
        {
            ActiveSection = null;
        }
        AccountsChanged?.Invoke();
    }

    private void FocusSync()
    {
        try
        {
            long? target = Source switch
            {
                ListSource.Mailbox m => m.Id,
                _ => Accounts.SelectMany(a => a.Mailboxes).FirstOrDefault(m => m.Role == "inbox" && !m.Synced)?.Id,
            };
            Core.FocusMailbox(target);
        }
        catch { }
    }

    private void StartEngineAndMcp()
    {
        try
        {
            bool started = Core.Start();
            Core.SetForeground(IsWindowActive);
            if (started)
            {
                StartMcp();
            }
            else
            {
                WaitForEngine();
            }
        }
        catch (Exception ex)
        {
            LastError = ex.Message;
        }
    }

    private static string SanitizePipeToken(string raw)
    {
        if (string.IsNullOrEmpty(raw)) return "";
        var chars = raw.Where(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_').ToArray();
        return new string(chars);
    }

    private string ComputeMcpPipePath()
    {
        // Matches crates/mcp-bridge/src/main.rs for the default data folder, and scopes
        // custom --data-dir folders by hashing the full normalized path so distinct custom
        // directories with the same leaf name never collide.
        var cleanUser = SanitizePipeToken(Environment.UserName);
        var basePipe = string.IsNullOrEmpty(cleanUser)
            ? @"\\.\pipe\jolta-mcp"
            : $@"\\.\pipe\jolta-mcp-{cleanUser}";

        var normData = Path.GetFullPath(DataDir).TrimEnd('\\');
        var defaultDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Jolta");
        bool isDefault = string.Equals(
            normData,
            Path.GetFullPath(defaultDir).TrimEnd('\\'),
            StringComparison.OrdinalIgnoreCase);
        if (isDefault)
        {
            return basePipe;
        }

        string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normData.ToLowerInvariant())))[..16];
        return $@"{basePipe}-{hash}";
    }

    private void StartMcp()
    {
        try
        {
            string pipePath = ComputeMcpPipePath();
            McpPipePath = pipePath;
            Core.StartMcp(pipePath, UtcOffsetSeconds);
            McpStatus = $"Listening on {pipePath}";
        }
        catch (Exception ex)
        {
            McpStatus = $"MCP off: {ex.Message}";
        }
    }

    private void WaitForEngine()
    {
        WaitingForEngine = true;
        SyncStateChanged?.Invoke();
        _engineWaitCts = new CancellationTokenSource();
        var token = _engineWaitCts.Token;
        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try { await Task.Delay(3000, token); } catch (OperationCanceledException) { return; }
                bool started;
                try { started = Core.Start(); }
                catch (Exception ex)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        WaitingForEngine = false;
                        ShowToast($"Jolta couldn't start syncing: {ex.Message}");
                        SyncStateChanged?.Invoke();
                    });
                    return;
                }
                if (started)
                {
                    _dispatcher.TryEnqueue(() =>
                    {
                        WaitingForEngine = false;
                        Core.SetForeground(IsWindowActive);
                        StartMcp();
                        SyncStateChanged?.Invoke();
                    });
                    return;
                }
            }
        });
    }

    private void BumpList(bool fullReset)
    {
        ListRevision++;
        ListChanged?.Invoke(fullReset);
    }

    public void Dispose()
    {
        _markReadCts?.Cancel();
        _toastCts?.Cancel();
        _engineWaitCts?.Cancel();
        _listsChangedDebounceCts?.Cancel();
        Core.Dispose();
    }
}
