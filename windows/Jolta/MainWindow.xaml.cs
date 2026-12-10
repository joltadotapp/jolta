using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Jolta.Accounts;
using Jolta.Calendar;
using Jolta.Compose;
using Jolta.Palette;
using Jolta.Platform;
using Jolta.Reader;
using Jolta.Scheduling;
using Jolta.Settings;
using Jolta.State;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.Graphics;
using Windows.System;
using WinRT.Interop;

namespace Jolta;

public sealed partial class MainWindow : Window
{
    public AppModel Model { get; }
    public ThemeStore ThemeStore { get; }
    public KeyRouter KeyRouter { get; }
    public OAuthCoordinator OAuth { get; }

    private readonly UiPrefs _prefs;
    private readonly PagedThreadSource _source;
    private readonly ReaderController _reader;
    private TrayIconController? _tray;
    private WindowsNotifier? _notifier;
    private CalendarReminderScheduler? _reminderScheduler;
    private PowerWatcher? _powerWatcher;
    private WindowsUpdater? _updater;
    private SettingsWindow? _settingsWindow;

    private bool _calendarMode;
    private bool _showsDayPanel;
    private bool _singleColumn;
    private bool _readerUpInSingleColumn;
    private bool _sidebarFits = true;
    private bool _dayPanelFits = true;
    private double _preferredListWidth = UiPrefs.DefaultListWidth;
    private bool _draggingResizer;
    private double _resizerDragStartX;
    private double _resizerDragStartWidth;
    private double _readerPointerX;
    private double _readerPointerY;
    private bool _hasReaderPointer;

    private int _focusedIndex = -1;
    private bool _reportedLaunch;
    private bool _firstOpenRecorded;
    private bool _accountsCollapsed;
    private long _renderSeq;
    private long? _renderedThreadId;
    private int _lastRenderedHtmlLen;
    private readonly List<long> _unseenReplyIds = new();
    private Stopwatch? _lastOpenSw;
    private double _lastCoreMs;
    private Task? _currentRenderTask;
    private string? _lastSidebarSignature;
    private string? _lastHeaderTabsSignature;
    private readonly List<string> _timings = new();

    private IntPtr _mainHwnd;
    private uint _currentProcessId;
    private IntPtr _keyboardHookHandle;
    private LowLevelKeyboardProc? _keyboardHookProc;
    private RectInt32[] _lastPassthroughRects = [];

    public MainWindow()
    {
        InitializeComponent();

        var opts = LaunchOptions.Current;
        _prefs = UiPrefs.Load(opts.DataDir);
        _preferredListWidth = _prefs.ListWidth;

        ThemeStore = new ThemeStore();
        ThemeStore.AttachDispatcher(DispatcherQueue);
        ThemeStore.RegisterPalettes(OmarchyPalettes.All);
        ThemeStore.ApplySavedPrefs(_prefs.ThemePreference, _prefs.DarkPaletteId, _prefs.LightPaletteId, _prefs.TextSize);

        ConfigureWindowChrome();

        Model = new AppModel(DispatcherQueue, ThemeStore, opts);
        Model.MarkReadMode = _prefs.MarkReadMode;
        Model.DefaultReplyMode = _prefs.DefaultReplyMode;
        if (_prefs.SidebarCollapsed) Model.ToggleSidebar();
        RestoreSavedSortForCurrentSource();
        RecordTiming($"core_open_ms={Model.CoreOpenMs:F2}");

        OAuth = new OAuthCoordinator(Model);
        _reader = new ReaderController(ReaderWebView, Model.Core, ThemeStore.Active);
        _reader.ExtraMenuItemsProvider = BuildReaderExtraMenuItems;

        _source = new PagedThreadSource(Model.Core, Model.Query, Model.Sort, ThemeStore.Active);
        ThreadListView.ItemsSource = _source;

        // Initialize all integrated feature controls
        PaletteControl.Initialize(Model, ThemeStore, OnMailCommand, OnModalOverlayClosed);
        WelcomeControl.Initialize(Model, ThemeStore, OAuth);
        ComposeControl.Initialize(Model, ThemeStore, () => WindowNative.GetWindowHandle(this), OnComposeClosed);
        CalendarModeControl.Initialize(Model, ThemeStore);
        DayPanelControl.Initialize(CalendarModeControl.CalendarModel, ThemeStore, occ =>
        {
            SetCalendarMode(true);
            CalendarModeControl.RevealEvent(occ);
        });
        InboxZeroControl.ComposeClicked += StartNewCompose;

        // Initialize Section 1 & 2 controls (State, Reader, Scheduling)
        AiSummaryControl.Initialize(Model, ThemeStore);
        AwayStripControl.Initialize(Model, ThemeStore, info => _ = ShowAwaySheetAsync(info.AccountId));
        HoldsLineControl.Initialize(Model, ThemeStore, OpenCalendarEditorWithDraft);
        RsvpPopoverControl.Initialize(Model, ThemeStore, OpenCalendarEditorWithDraft);
        FindTimeControl.Initialize(Model, ThemeStore, OnModalOverlayClosed);
        QuickCreateControl.Initialize(
            Model,
            ThemeStore,
            onDraftCreated: OpenCalendarEditorWithDraft,
            onDatePicked: date =>
            {
                SetCalendarMode(true);
                CalendarModeControl.CalendarModel.GoToDate(date);
            },
            onClosed: OnModalOverlayClosed);

        KeyRouter = new KeyRouter
        {
            OverlayKeyHandler = HandleOverlayAndModeKeys,
            IsTextInputFocused = () =>
                SearchBox.FocusState != FocusState.Unfocused ||
                FindBox.FocusState != FocusState.Unfocused ||
                KeyRouter.IsElementTextInput(FocusManager.GetFocusedElement(Content.XamlRoot)),
        };

        WireEvents();

        // Start platform integration (notifications, tray, calendar reminders, wake-from-sleep)
        if (opts.LeakCheckDonePath is null && !opts.ScrollTest)
        {
            StartPlatformIntegration();
        }

        if (!string.IsNullOrEmpty(opts.InitialQuery))
        {
            SearchBox.Text = opts.InitialQuery;
        }

        if (_prefs.ShowsDayPanel)
        {
            _showsDayPanel = true;
        }

        ApplyResponsiveLayout(_prefs.WindowWidth);
        RebuildSidebar();
        RefreshListHeaderAndTabs();
        RefreshSyncFooter();
        AwayStripControl.Reload();
        UpdateWorkspaceVisibility();
        UpdateCalendarMeetingDot();
        UpdateSearchBoxHints();
        ApplyTheme();

        if (_source.Count > 0)
        {
            SetFocusRow(0, scrollIntoView: false, autoOpen: false);
        }
        else
        {
            UpdateEmptyStates();
        }

        RefreshReaderToolbarState();

        RootGrid.Loaded += OnRootLoaded;
        RootGrid.LayoutUpdated += OnRootLayoutUpdated;
        Activated += OnWindowActivated;
        Closed += OnWindowClosed;
    }

    public static Visibility ClipVisibilityForRow(ThreadRow row) =>
        row.HasAttachments && row.Invitation is null ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility InvitationIconVisibilityForRow(ThreadRow row) =>
        row.Invitation is not null ? Visibility.Visible : Visibility.Collapsed;

    private void StartPlatformIntegration()
    {
        try
        {
            _tray = new TrayIconController(this);
            _tray.OpenRequested += () => _tray.ShowWindow();
            _tray.SyncNowRequested += () => Model.Core.SyncNow();
            _tray.NewMessageRequested += () =>
            {
                _tray.ShowWindow();
                StartNewCompose();
            };

            _notifier = new WindowsNotifier(Model, DispatcherQueue, _tray);
            _notifier.OpenThreadRequested += threadId =>
            {
                _tray?.ShowWindow();
                SetCalendarMode(false);
                if (threadId is { } tid)
                {
                    _ = Model.OpenThreadAsync(tid);
                }
            };
            _notifier.ReplyRequested += threadId =>
            {
                _tray?.ShowWindow();
                SetCalendarMode(false);
                OpenReplyCompose(Model.PrimaryReplyMode, threadId);
            };
            _notifier.Start(subscribeToModelEvents: true);

            _reminderScheduler = new CalendarReminderScheduler(Model, DispatcherQueue);
            _reminderScheduler.OpenEventRequested += rem =>
            {
                _tray?.ShowWindow();
                SetCalendarMode(true);
                CalendarModeControl.CalendarModel.RevealEvent(rem.EventId, rem.Time);
            };
            _reminderScheduler.JoinMeetingRequested += rem =>
            {
                if (!string.IsNullOrWhiteSpace(rem.JoinUrl))
                {
                    SchedulingHelpers.OpenExternalUrl(rem.JoinUrl);
                }
            };
            _reminderScheduler.Start();

            Program.AttachNotificationConsumer(args =>
            {
                if (_reminderScheduler?.TryHandleNotificationActivation(args) != true)
                {
                    _notifier?.HandleActivation(args);
                }
            });

            _powerWatcher = new PowerWatcher(DispatcherQueue, () =>
            {
                try { Model.Core.SyncNow(); } catch { }
                try { Model.Core.CheckAway(); } catch { }
                _reminderScheduler?.Refresh();
            }, Model.Core);

            _updater = new WindowsUpdater(DispatcherQueue, () =>
            {
                Close();
            });
            _updater.BackgroundUpdateFound += ver =>
            {
                Model.ShowToast($"Jolta {ver} is available — open Settings › About to update");
            };
            if (!Model.NeedsAccount)
            {
                _updater.StartBackgroundChecks();
            }
        }
        catch
        {
            // Never block window startup if platform hooks fail in sandboxed/headless runs.
        }
    }

    private void WireEvents()
    {
        ThemeStore.Changed += () =>
        {
            ApplyTheme();
            PersistPrefs();
        };
        KeyRouter.CommandInvoked += OnMailCommand;

        Model.AccountsChanged += () =>
        {
            RebuildSidebar();
            RefreshListHeaderAndTabs();
            RefreshSyncFooter();
            UpdateWorkspaceVisibility();
        };

        Model.ListChanged += OnModelListChanged;
        Model.OpenThreadChanged += () => _currentRenderTask = RenderOpenThreadAsync();
        Model.SyncStateChanged += RefreshSyncFooter;
        Model.ToastChanged += RefreshToast;
        Model.FindRequested += OpenFindBar;
        Model.ReaderScrollRequested += pages => _ = _reader.ScrollPagesAsync(pages);
        Model.ZoomChanged += OnZoomChanged;
        Model.SidebarToggled += () =>
        {
            ApplyResponsiveLayout(RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : _prefs.WindowWidth);
            PersistPrefs();
        };
        Model.PrefsChanged += () =>
        {
            RefreshReaderToolbarState();
            PersistPrefs();
        };
        ComposeControl.AsideChanged += RefreshDraftAsideBar;
        CalendarModeControl.CalendarModel.TodayChanged += UpdateCalendarMeetingDot;
        CalendarModeControl.CalendarModel.ClockTicked += UpdateCalendarMeetingDot;

        Model.PaletteRequested += OpenPalette;
        Model.SettingsRequested += OpenSettingsWindow;
        Model.ComposeRequested += OpenComposeWithData;
        Model.CoreEventReceived += ev =>
        {
            CalendarModeControl.CalendarModel.HandleCoreEvent(ev);
            if (ev is CoreEvent.HoldsChanged or CoreEvent.ListsChanged or CoreEvent.CalendarChanged)
            {
                if (Model.OpenThread is { } open) HoldsLineControl.RefreshForThread(open.ThreadId);
            }
            if (ev is CoreEvent.AwayChanged)
            {
                AwayStripControl.Reload();
            }
        };

        // Calendar Mode -> Scheduling sheets
        CalendarModeControl.QuickCreateRequested += () => OpenQuickCreate("quickEvent");
        CalendarModeControl.GoToDateRequested += () => OpenQuickCreate("goToDate");
        CalendarModeControl.FocusTimeRequested += () => _ = ShowFocusSheetAsync();
        CalendarModeControl.OutOfOfficeRequested += () => _ = ShowAwaySheetAsync();
        CalendarModeControl.FindTimeForEditorRequested += draft =>
        {
            long accountId = CalendarModeControl.CalendarModel.Calendars
                .FirstOrDefault(c => c.Id == draft.CalendarId)?.AccountId
                ?? Model.Accounts.FirstOrDefault()?.Id
                ?? 0;
            if (accountId <= 0)
            {
                Model.ShowToast("Add an account first to find available times");
                return;
            }
            var emails = draft.People.Select(a => a.Address).Where(a => !string.IsNullOrWhiteSpace(a)).ToArray();
            OverlayHostGrid.Visibility = Visibility.Visible;
            FindTimeControl.Visibility = Visibility.Visible;
            FindTimeControl.OpenForPeople(accountId, emails, string.IsNullOrWhiteSpace(draft.Room) ? null : draft.Room, (slot, room) =>
            {
                var updated = draft with
                {
                    Time = new OccurrenceTime.Timed(slot.Start, slot.End),
                    Room = string.IsNullOrWhiteSpace(room) ? draft.Room : room,
                    RoomName = string.IsNullOrWhiteSpace(room) ? draft.RoomName : "",
                };
                OpenCalendarEditorWithDraft(updated);
            });
        };

        _reader.AttachmentClicked += (msgId, idx) => _ = Model.OpenAttachmentAsync(msgId, idx, WindowNative.GetWindowHandle(this));
        _reader.SaveAllAttachmentsClicked += msgId => _ = Model.SaveAttachmentsAsync(msgId, WindowNative.GetWindowHandle(this));
        _reader.RsvpClicked += (msgId, action) => RsvpPopoverControl.HandleRsvpAction(msgId, action);
        _reader.ReplyMessageClicked += (msgId, mode) => OpenReplyMessageCompose(mode, msgId);
        _reader.ExternalLinkClicked += uri => _ = ConfirmAndOpenExternalLinkAsync(uri);
        _reader.JoinMeetingClicked += uri => _ = ConfirmAndOpenExternalLinkAsync(uri);
        _reader.WebView2RuntimeMissing += () => DispatcherQueue.TryEnqueue(() => _ = PromptInstallWebView2Async());
        _reader.HoveredLinkChanged += UpdateLinkPreview;
        ReaderPaneGrid.AddHandler(UIElement.PointerMovedEvent, new PointerEventHandler(OnReaderPanePointerMoved), handledEventsToo: true);
    }

    private IReadOnlyList<(string Label, Action Handler)> BuildReaderExtraMenuItems()
    {
        var items = new List<(string Label, Action Handler)>();
        if (Model.OpenThread is not { } view) return items;

        uint blocked = Model.BlockedRemoteImageCount(view);
        bool hasSender = !string.IsNullOrEmpty(view.ImageSender);
        if (blocked > 0)
        {
            items.Add(("Load Images", () => Model.LoadImagesForOpenThread()));
            if (hasSender)
            {
                var sender = view.ImageSender;
                items.Add(($"Always Load Images from {sender}", () => Model.TrustImageSender(sender, true)));
            }
        }
        else if (hasSender && view.TrustedImageMessages.Length > 0)
        {
            var sender = view.ImageSender;
            items.Add(($"Stop Loading Images from {sender}", () => Model.TrustImageSender(sender, false)));
        }
        return items;
    }

    private bool HandleOverlayAndModeKeys(KeyRoutedEventArgs e)
    {
        if (PaletteControl.IsOpen)
        {
            return PaletteControl.HandlePreviewKeyDown(e);
        }
        if (FindTimeControl.IsOpen)
        {
            return FindTimeControl.HandlePreviewKeyDown(e);
        }
        if (QuickCreateControl.IsOpen)
        {
            return QuickCreateControl.HandlePreviewKeyDown(e);
        }
        if (RsvpPopoverControl.IsOpen)
        {
            return RsvpPopoverControl.HandlePreviewKeyDown(e);
        }
        if (ComposeControl.IsOpen && !_calendarMode)
        {
            return ComposeControl.HandlePreviewKeyDown(e);
        }
        if (_calendarMode)
        {
            bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
            if (ctrl && (e.Key is VirtualKey.Number1 or VirtualKey.Number2 or VirtualKey.K or (VirtualKey)188 ||
                         (e.Key == VirtualKey.T && KeyRouter.IsKeyDown(VirtualKey.Shift))))
            {
                return false;
            }
            return CalendarModeControl.HandlePreviewKeyDown(e);
        }
        return false;
    }

    private void ConfigureWindowChrome()
    {
        Title = "Jolta";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarDragLayer);
        _mainHwnd = WindowNative.GetWindowHandle(this);
        _currentProcessId = (uint)Environment.ProcessId;
        AppWindow.Resize(new SizeInt32(_prefs.WindowWidth, _prefs.WindowHeight));
        AppWindow.Closing += OnAppWindowClosing;
    }

    private void OnRootLayoutUpdated(object? sender, object e)
    {
        UpdateTitleBarPassthroughRegions();
    }

    private void UpdateTitleBarPassthroughRegions()
    {
        if (RootGrid.XamlRoot is null) return;
        double scale = RootGrid.XamlRoot.RasterizationScale;
        if (scale <= 0) scale = 1.0;

        var rects = new List<RectInt32>(8);
        if (OverlayHostGrid.Visibility == Visibility.Visible)
        {
            int w = (int)Math.Ceiling(Math.Max(0, RootGrid.ActualWidth - 148) * scale);
            int h = (int)Math.Ceiling(44 * scale);
            if (w > 0 && h > 0) rects.Add(new RectInt32(0, 0, w, h));
        }
        else
        {
            TryAddPassthrough(rects, ModeSwitcherPanel, scale);
            if (!Model.NeedsAccount && !_calendarMode)
            {
                TryAddPassthrough(rects, SortButton, scale);
                TryAddPassthrough(rects, SearchBoxBorder, scale);
                if (ReaderContentHost.Visibility == Visibility.Visible)
                {
                    TryAddPassthrough(rects, BackToListButton, scale);
                    TryAddPassthrough(rects, ReaderToolbarActionsPanel, scale);
                    TryAddPassthrough(rects, ReaderToolbarUtilitiesPanel, scale);
                }
                else if (ComposeControl.Visibility == Visibility.Visible)
                {
                    TryAddPassthrough(rects, ComposeControl.TitleBarPassthroughElement, scale);
                }
            }
        }

        var next = rects.ToArray();
        if (PassthroughEqual(_lastPassthroughRects, next)) return;
        _lastPassthroughRects = next;

        try
        {
            var nonClient = InputNonClientPointerSource.GetForWindowId(AppWindow.Id);
            nonClient.SetRegionRects(NonClientRegionKind.Passthrough, next);
        }
        catch { }
    }

    private static void TryAddPassthrough(List<RectInt32> rects, FrameworkElement element, double scale)
    {
        if (element.Visibility != Visibility.Visible || element.ActualWidth <= 0 || element.ActualHeight <= 0) return;
        try
        {
            var pt = element.TransformToVisual(null).TransformPoint(default);
            int x = (int)Math.Floor(pt.X * scale);
            int y = (int)Math.Floor(pt.Y * scale);
            int w = (int)Math.Ceiling(element.ActualWidth * scale);
            int h = (int)Math.Ceiling(element.ActualHeight * scale);
            if (w > 0 && h > 0 && y < (int)Math.Ceiling(48 * scale))
            {
                rects.Add(new RectInt32(x, y, w, h));
            }
        }
        catch { }
    }

    private static bool PassthroughEqual(RectInt32[] a, RectInt32[] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].X != b[i].X || a[i].Y != b[i].Y || a[i].Width != b[i].Width || a[i].Height != b[i].Height)
            {
                return false;
            }
        }
        return true;
    }

    private void OnAppWindowClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        if (!ComposeControl.FlushDraftBeforeClose(out var saveError))
        {
            args.Cancel = true;
            if (ComposeControl.IsAside)
            {
                ResumeAsideCompose();
            }
            Model.ShowToast($"Couldn't save draft before closing: {saveError}");
        }
    }

    public void BringToFront()
    {
        if (_tray is not null)
        {
            _tray.ShowWindow();
        }
        else
        {
            Activate();
        }
    }

    public void OpenMailtoCompose(Uri uri)
    {
        if (!string.Equals(uri.Scheme, "mailto", StringComparison.OrdinalIgnoreCase)) return;
        if (Model.NeedsAccount)
        {
            Model.ShowToast("Add an account before composing a message.");
            return;
        }

        var (to, cc, bcc, subject, body) = ParseMailtoUri(uri);
        long? mailboxId = Model.Source is ListSource.Mailbox m ? m.Id : null;
        ComposeData data;
        try
        {
            data = Model.Core.NewCompose(mailboxId);
        }
        catch
        {
            data = ComposeHelpers.Blank;
        }

        string mergedBody = string.IsNullOrEmpty(body)
            ? data.Body
            : string.IsNullOrEmpty(data.Body)
                ? body
                : $"{body}\n\n{data.Body}";

        data = data with
        {
            To = to,
            Cc = cc,
            Bcc = bcc,
            Subject = subject,
            Body = mergedBody,
        };
        OpenComposeWithData(data);
    }

    private static (string To, string Cc, string Bcc, string Subject, string Body) ParseMailtoUri(Uri uri)
    {
        var toList = new List<string>();
        var ccList = new List<string>();
        var bccList = new List<string>();
        string subject = "";
        string body = "";

        string raw = uri.OriginalString;
        int colonIdx = raw.IndexOf(':');
        string rest = colonIdx >= 0 ? raw[(colonIdx + 1)..] : "";
        int qIdx = rest.IndexOf('?');
        string pathPart = qIdx >= 0 ? rest[..qIdx] : rest;
        string queryPart = qIdx >= 0 ? rest[(qIdx + 1)..] : "";

        static string DecodeRfc6068(string s) => Uri.UnescapeDataString(s);

        if (!string.IsNullOrWhiteSpace(pathPart))
        {
            foreach (var addr in DecodeRfc6068(pathPart).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!string.IsNullOrWhiteSpace(addr)) toList.Add(addr);
            }
        }

        if (!string.IsNullOrEmpty(queryPart))
        {
            foreach (var pair in queryPart.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = pair.IndexOf('=');
                if (eq <= 0) continue;
                string key = DecodeRfc6068(pair[..eq]).Trim().ToLowerInvariant();
                string val = DecodeRfc6068(pair[(eq + 1)..]);
                switch (key)
                {
                    case "to":
                        foreach (var a in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            toList.Add(a);
                        break;
                    case "cc":
                        foreach (var a in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            ccList.Add(a);
                        break;
                    case "bcc":
                        foreach (var a in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                            bccList.Add(a);
                        break;
                    case "subject":
                        subject = val;
                        break;
                    case "body":
                        body = val;
                        break;
                }
            }
        }

        return (string.Join(", ", toList), string.Join(", ", ccList), string.Join(", ", bccList), subject, body);
    }

    // MARK: - Responsive Layout & Draggable Column Resizer

    private void OnRootSizeChanged(object sender, SizeChangedEventArgs e)
    {
        ApplyResponsiveLayout(e.NewSize.Width);
    }

    private void ApplyResponsiveLayout(double width)
    {
        if (width <= 0) return;

        bool single = width < 760;
        bool sidebarFits = width >= 960;
        bool dayPanelFits = width >= 1160;

        bool wasSingle = _singleColumn;
        _singleColumn = single;
        _sidebarFits = sidebarFits;
        _dayPanelFits = dayPanelFits;

        if (!single && wasSingle)
        {
            _readerUpInSingleColumn = false;
        }

        bool showSidebar = !single && sidebarFits && !Model.SidebarCollapsed;
        bool showDayPanel = !single && dayPanelFits && _showsDayPanel;

        SidebarCol.Width = showSidebar ? new GridLength(212) : new GridLength(0);
        Divider1Col.Width = showSidebar ? new GridLength(1) : new GridLength(0);

        DayPanelDividerCol.Width = showDayPanel ? new GridLength(1) : new GridLength(0);
        DayPanelCol.Width = showDayPanel ? new GridLength(300) : new GridLength(0);
        DayPanelDivider.Visibility = showDayPanel ? Visibility.Visible : Visibility.Collapsed;
        DayPanelHostGrid.Visibility = showDayPanel ? Visibility.Visible : Visibility.Collapsed;
        DayPanelControl.Visibility = showDayPanel ? Visibility.Visible : Visibility.Collapsed;

        double listWidth;
        double readerWidth;
        bool showReaderInSingle = single && (_readerUpInSingleColumn || ComposeControl.IsOpen);

        if (single)
        {
            ListCol.Width = showReaderInSingle ? new GridLength(0) : new GridLength(1, GridUnitType.Star);
            Divider2Col.Width = new GridLength(0);
            ReaderCol.Width = showReaderInSingle ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            BackToListButton.Visibility = showReaderInSingle && !ComposeControl.IsOpen ? Visibility.Visible : Visibility.Collapsed;
            listWidth = showReaderInSingle ? 0 : width;
            readerWidth = showReaderInSingle ? width : 0;
        }
        else
        {
            double sideW = showSidebar ? 213 : 0;
            double panelW = showDayPanel ? 301 : 0;
            double minReader = showDayPanel ? 340 : 420;
            double maxList = Math.Max(320, width - sideW - panelW - 5 - minReader);
            double clampedList = Math.Clamp(_preferredListWidth, 320, Math.Min(900, maxList));
            ListCol.Width = new GridLength(clampedList);
            Divider2Col.Width = new GridLength(5);
            ReaderCol.Width = new GridLength(1, GridUnitType.Star);
            BackToListButton.Visibility = Visibility.Collapsed;
            listWidth = clampedList;
            readerWidth = Math.Max(0, width - sideW - panelW - 5 - clampedList);
        }

        // Align 44px column headers with ModeSwitcher (left) and Windows caption buttons (right).
        double scale = RootGrid.XamlRoot?.RasterizationScale ?? 1.0;
        if (scale <= 0) scale = 1.0;
        double captionInset = Math.Max(148, (AppWindow.TitleBar.RightInset / scale) + 12);

        double listLeftPad = showSidebar ? 28 : 82;
        double listRightPad = single && !showReaderInSingle ? captionInset : 20;
        ListHeaderGrid.Padding = new Thickness(listLeftPad, 0, listRightPad, 0);

        double readerLeftPad = single && showReaderInSingle ? 82 : 21;
        double readerRightPad = showDayPanel ? 16 : captionInset;
        ReaderToolbarGrid.Padding = new Thickness(readerLeftPad, 0, readerRightPad, 0);
        ComposeControl.SetCaptionInset(showDayPanel ? 18 : captionInset, single && showReaderInSingle ? 82 : 28);

        UpdateModeSwitcherPlacement(showSidebar);
        UpdateListHeaderAndFooterResponsiveness(listWidth > 0 ? listWidth : ListPaneGrid.ActualWidth);
        RefreshReaderToolbarState(readerWidth > 0 ? readerWidth : ReaderPaneGrid.ActualWidth);
        UpdateTitleBarPassthroughRegions();
    }

    private void UpdateModeSwitcherPlacement(bool? showSidebarOverride = null)
    {
        if (Model.NeedsAccount)
        {
            ModeSwitcherPanel.Visibility = Visibility.Collapsed;
            return;
        }

        ModeSwitcherPanel.Visibility = Visibility.Visible;
        if (_calendarMode)
        {
            ModeSwitcherPanel.Margin = new Thickness(148, 0, 0, 0);
        }
        else
        {
            bool showSidebar = showSidebarOverride ?? (!_singleColumn && _sidebarFits && !Model.SidebarCollapsed);
            ModeSwitcherPanel.Margin = showSidebar ? new Thickness(148, 0, 0, 0) : new Thickness(14, 0, 0, 0);
        }
    }

    private void OnListPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        UpdateListHeaderAndFooterResponsiveness(e.NewSize.Width);
    }

    private void UpdateListHeaderAndFooterResponsiveness(double listWidth)
    {
        if (listWidth <= 0) return;

        double available = listWidth - ListHeaderGrid.Padding.Left - ListHeaderGrid.Padding.Right;
        ListUnreadText.Visibility = !string.IsNullOrEmpty(ListUnreadText.Text) && available >= 320
            ? Visibility.Visible
            : Visibility.Collapsed;
        SortButton.Visibility = available >= 250 ? Visibility.Visible : Visibility.Collapsed;
        SearchBoxBorder.Width = available < 270 ? 124 : available < 340 ? 150 : 176;

        bool wideFooter = listWidth >= 430;
        KeyFooterReplyHint.Visibility = wideFooter ? Visibility.Visible : Visibility.Collapsed;
        KeyFooterUndoHint.Visibility = wideFooter ? Visibility.Visible : Visibility.Collapsed;
        TabStripHintPanel.Visibility = listWidth >= 360 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnReaderPaneSizeChanged(object sender, SizeChangedEventArgs e)
    {
        RefreshReaderToolbarState(e.NewSize.Width);
    }

    private void OnListResizerPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        Divider2.Width = 3;
        Divider2.Background = ThemeStore.Active.Text3Brush;
    }

    private void OnListResizerPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (_draggingResizer) return;
        Divider2.Width = 1;
        Divider2.Background = ThemeStore.Active.LineBrush;
    }

    private void OnListResizerPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        if (_singleColumn) return;
        _draggingResizer = true;
        _resizerDragStartX = e.GetCurrentPoint(RootGrid).Position.X;
        _resizerDragStartWidth = ListCol.ActualWidth > 0 ? ListCol.ActualWidth : _preferredListWidth;
        ListResizer.CapturePointer(e.Pointer);
        Divider2.Width = 3;
        Divider2.Background = ThemeStore.Active.AccentBrush;
        e.Handled = true;
    }

    private void OnListResizerPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingResizer) return;
        double dx = e.GetCurrentPoint(RootGrid).Position.X - _resizerDragStartX;
        _preferredListWidth = Math.Clamp(_resizerDragStartWidth + dx, 320, 900);
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        e.Handled = true;
    }

    private void OnListResizerPointerReleased(object sender, PointerRoutedEventArgs e)
    {
        if (!_draggingResizer) return;
        _draggingResizer = false;
        ListResizer.ReleasePointerCapture(e.Pointer);
        Divider2.Width = 1;
        Divider2.Background = ThemeStore.Active.LineBrush;
        PersistPrefs();
        e.Handled = true;
    }

    private void OnListResizerDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        _preferredListWidth = UiPrefs.DefaultListWidth;
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        PersistPrefs();
        e.Handled = true;
    }

    private void OnBackToListClick(object sender, RoutedEventArgs e)
    {
        if (_singleColumn && _readerUpInSingleColumn)
        {
            _readerUpInSingleColumn = false;
            ApplyResponsiveLayout(RootGrid.ActualWidth);
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    // MARK: - Mode Switching & Overlays

    private void SetCalendarMode(bool calendar)
    {
        if (PaletteControl.IsOpen) PaletteControl.Close();
        if (FindTimeControl.IsOpen) FindTimeControl.Close();
        if (QuickCreateControl.IsOpen) QuickCreateControl.Close();
        if (_calendarMode == calendar) return;
        _calendarMode = calendar;
        UpdateWorkspaceVisibility();
        UpdateModeSwitcherPlacement();
        UpdateCalendarMeetingDot();
        StyleModeButtons();
        UpdateTitleBarPassthroughRegions();
        if (calendar)
        {
            CalendarModeControl.CalendarModel.Refresh();
        }
        else
        {
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private NextMeetingRecord? GetMeetingSoon()
    {
        if (_calendarMode) return null;
        if (CalendarModeControl.CalendarModel.NextMeeting is not { } next) return null;
        long nowUnix = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        return next.Start - 5 * 60 <= nowUnix && nowUnix < next.End ? next : null;
    }

    private void UpdateCalendarMeetingDot()
    {
        bool showDot = GetMeetingSoon() is not null;
        CalendarMeetingDot.Fill = ThemeStore.Active.AccentBrush;
        CalendarMeetingDot.Visibility = showDot ? Visibility.Visible : Visibility.Collapsed;
        ToolTipService.SetToolTip(
            CalendarModeButton,
            showDot ? "Calendar (Ctrl+2), a meeting is starting" : "Calendar (Ctrl+2)");
    }

    private void ToggleDayPanel()
    {
        _showsDayPanel = !_showsDayPanel;
        ApplyResponsiveLayout(RootGrid.ActualWidth > 0 ? RootGrid.ActualWidth : _prefs.WindowWidth);
        if (_showsDayPanel)
        {
            DayPanelControl.Refresh();
        }
        StyleModeButtons();
        PersistPrefs();
    }

    private void UpdateWorkspaceVisibility()
    {
        bool needsAccount = Model.NeedsAccount;
        WelcomeWorkspaceGrid.Visibility = needsAccount ? Visibility.Visible : Visibility.Collapsed;
        WelcomeControl.Visibility = needsAccount ? Visibility.Visible : Visibility.Collapsed;
        CalendarWorkspaceGrid.Visibility = !needsAccount && _calendarMode ? Visibility.Visible : Visibility.Collapsed;
        CalendarModeControl.Visibility = !needsAccount && _calendarMode ? Visibility.Visible : Visibility.Collapsed;
        MailWorkspaceGrid.Visibility = !needsAccount && !_calendarMode ? Visibility.Visible : Visibility.Collapsed;

        bool isInboxZero =
            !needsAccount &&
            !_calendarMode &&
            !ComposeControl.IsOpen &&
            _source.Count == 0 &&
            string.IsNullOrWhiteSpace(Model.SearchText) &&
            Model.ActiveSection is null &&
            Model.Source is ListSource.UnifiedInbox &&
            Model.Accounts.Count > 0;

        InboxZeroControl.Visibility = isInboxZero ? Visibility.Visible : Visibility.Collapsed;
        UpdateModeSwitcherPlacement();
        UpdateTitleBarPassthroughRegions();
    }

    private void OpenPalette(string mode)
    {
        FindTimeControl.Close();
        QuickCreateControl.Close();
        OverlayHostGrid.Visibility = Visibility.Visible;
        PaletteControl.Open(mode);
    }

    private void OpenQuickCreate(string mode)
    {
        PaletteControl.Close();
        FindTimeControl.Close();
        OverlayHostGrid.Visibility = Visibility.Visible;
        QuickCreateControl.Visibility = Visibility.Visible;
        QuickCreateControl.Open(mode);
    }

    private void OpenFindTimeFromContext()
    {
        PaletteControl.Close();
        QuickCreateControl.Close();
        OverlayHostGrid.Visibility = Visibility.Visible;
        FindTimeControl.Visibility = Visibility.Visible;

        if (Model.OpenThread is { } thread)
        {
            FindTimeControl.OpenForThread(thread.ThreadId, OpenCalendarEditorWithDraft);
        }
        else if (Model.Accounts.FirstOrDefault() is { } acc)
        {
            FindTimeControl.OpenForPeople(acc.Id, [], null, (slot, room) =>
            {
                var calId = CalendarModeControl.CalendarModel.Calendars.FirstOrDefault(c => c.Writable)?.Id ?? 0;
                if (calId > 0)
                {
                    try
                    {
                        var draft = Model.Core.NewDraft(calId, new OccurrenceTime.Timed(slot.Start, slot.End));
                        if (!string.IsNullOrWhiteSpace(room)) draft = draft with { Room = room, RoomName = "" };
                        OpenCalendarEditorWithDraft(draft);
                    }
                    catch (Exception ex) { Model.ShowToast(ex.Message); }
                }
            });
        }
        else
        {
            OnModalOverlayClosed();
            Model.ShowToast("Add an account first to find available times");
        }
    }

    private void OnModalOverlayClosed()
    {
        if (!PaletteControl.IsOpen && !FindTimeControl.IsOpen && !QuickCreateControl.IsOpen)
        {
            OverlayHostGrid.Visibility = Visibility.Collapsed;
            FindTimeControl.Visibility = Visibility.Collapsed;
            QuickCreateControl.Visibility = Visibility.Collapsed;
            if (!ComposeControl.IsOpen && !_calendarMode)
            {
                ThreadListView.Focus(FocusState.Programmatic);
            }
        }
    }

    private void OpenCalendarEditorWithDraft(EventDraft draft)
    {
        SetCalendarMode(true);
        CalendarModeControl.OpenEditorWithDraft(draft);
    }

    private async Task ShowAwaySheetAsync(long? accountId = null)
    {
        var dialog = new AwaySheetDialog(
            Model,
            ThemeStore,
            accountId,
            onOpenCalendarSettings: () => OpenSettingsWindow("calendar"))
        {
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
        if (dialog.Changed)
        {
            AwayStripControl.Reload();
            if (!string.IsNullOrEmpty(dialog.ResultToast))
            {
                Model.ShowToast(dialog.ResultToast);
            }
        }
    }

    private async Task ShowFocusSheetAsync()
    {
        var dialog = new FocusSheetDialog(Model, ThemeStore, saved =>
        {
            CalendarModeControl.CalendarModel.Refresh();
            Model.ShowToast(saved.Message);
        })
        {
            XamlRoot = Content.XamlRoot,
        };
        await dialog.ShowAsync();
    }

    private bool _webView2PromptShown;

    private async Task PromptInstallWebView2Async()
    {
        if (_webView2PromptShown || RootGrid.XamlRoot is null) return;
        _webView2PromptShown = true;

        const string downloadUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";
        var dialog = new ContentDialog
        {
            Title = "Microsoft Edge WebView2 Runtime required",
            Content = "Jolta needs the Microsoft Edge WebView2 Runtime to display messages on Windows 10. Install it, then restart Jolta.",
            PrimaryButtonText = "Download WebView2",
            CloseButtonText = "Close",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            try
            {
                Process.Start(new ProcessStartInfo(downloadUrl) { UseShellExecute = true });
            }
            catch { }
        }
    }

    private void StartNewCompose()
    {
        if (Model.NeedsAccount) return;
        SetCalendarMode(false);
        ReaderContentHost.Visibility = Visibility.Collapsed;
        ComposeControl.Visibility = Visibility.Visible;
        ComposeControl.StartNew();
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
    }

    private void ResumeAsideCompose()
    {
        if (!ComposeControl.IsAside)
        {
            StartNewCompose();
            return;
        }
        SetCalendarMode(false);
        ReaderContentHost.Visibility = Visibility.Collapsed;
        ComposeControl.Resume();
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
    }

    private void OpenComposeWithData(ComposeData data)
    {
        SetCalendarMode(false);
        ReaderContentHost.Visibility = Visibility.Collapsed;
        ComposeControl.Visibility = Visibility.Visible;
        ComposeControl.Open(data);
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
    }

    private async void OpenReplyCompose(ReplyMode mode, long? threadId = null)
    {
        var target = threadId ?? Model.SelectedThreadId ?? Model.CursorRow?.ThreadId;
        if (target is not { } tid) return;
        SetCalendarMode(false);
        ReaderContentHost.Visibility = Visibility.Collapsed;
        ComposeControl.Visibility = Visibility.Visible;
        await ComposeControl.StartReplyAsync(mode, tid);
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
    }

    private async void OpenReplyMessageCompose(ReplyMode mode, long messageId)
    {
        SetCalendarMode(false);
        ReaderContentHost.Visibility = Visibility.Collapsed;
        ComposeControl.Visibility = Visibility.Visible;
        await ComposeControl.StartReplyMessageAsync(mode, messageId);
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
    }

    private void RefreshDraftAsideBar()
    {
        bool aside = ComposeControl.IsAside;
        if (aside)
        {
            DraftAsideSubjectText.Text = ComposeControl.DraftSubjectDisplay;
            DraftAsideBar.Visibility = Visibility.Visible;
            if (ReaderContentHost.Visibility != Visibility.Visible)
            {
                ReaderContentHost.Visibility = Visibility.Visible;
                ApplyResponsiveLayout(RootGrid.ActualWidth);
                UpdateWorkspaceVisibility();
                ThreadListView.Focus(FocusState.Programmatic);
            }
        }
        else
        {
            DraftAsideBar.Visibility = Visibility.Collapsed;
        }
    }

    private void RefreshReaderToolbarState(double? readerWidthOverride = null)
    {
        var t = ThemeStore.Active;
        bool hasContext = Model.OpenThread is not null || Model.IsMultiSelection;
        ReaderToolbarActionsPanel.Visibility = hasContext ? Visibility.Visible : Visibility.Collapsed;

        bool unread = (Model.CursorRow?.UnreadCount ?? 0) > 0;
        ReaderReadIcon.Text = unread ? "\uE8C3" : "\uE715";
        ReaderReadLabel.Text = unread ? "Read" : "Unread";
        ToolTipService.SetToolTip(ReaderReadButton, unread ? "Mark as Read (U)" : "Mark as Unread (U)");
        AutomationProperties.SetName(ReaderReadButton, unread ? "Mark as Read" : "Mark as Unread");

        bool starred = Model.CursorRow?.Flagged == true;
        ReaderStarIcon.Text = starred ? "\uE735" : "\uE734";
        ReaderStarIcon.Foreground = starred ? t.StarBrush : t.Text2Brush;
        ReaderStarLabel.Text = starred ? "Unstar" : "Star";
        ToolTipService.SetToolTip(ReaderStarButton, starred ? "Unstar (S)" : "Star (S)");
        AutomationProperties.SetName(ReaderStarButton, starred ? "Unstar" : "Star");

        bool singleThread = !Model.IsMultiSelection;
        ReaderToolbarSep.Visibility = singleThread ? Visibility.Visible : Visibility.Collapsed;
        ReaderReplyButton.Visibility = singleThread ? Visibility.Visible : Visibility.Collapsed;
        ReaderForwardButton.Visibility = singleThread ? Visibility.Visible : Visibility.Collapsed;

        bool defaultAll = Model.DefaultReplyMode == DefaultReplyMode.ReplyAll;
        ReaderReplyIcon.Text = defaultAll ? "\uE8C2" : "\uE97A";
        ReaderReplyLabel.Text = defaultAll ? "Reply All" : "Reply";
        ToolTipService.SetToolTip(
            ReaderReplyButton,
            defaultAll ? "Reply to all (R) · Shift+R for sender only" : "Reply to sender (R) · Shift+R for Reply All");
        AutomationProperties.SetName(ReaderReplyButton, defaultAll ? "Reply All" : "Reply");

        // Responsive macOS ReaderColumn.toolbar shedding:
        // reply titles -> position -> K/J -> triage titles.
        double readerWidth = readerWidthOverride ?? (ReaderPaneGrid.ActualWidth > 0 ? ReaderPaneGrid.ActualWidth : 640);
        double avail = readerWidth - ReaderToolbarGrid.Padding.Left - ReaderToolbarGrid.Padding.Right;

        bool showTriageTitles;
        bool showReplyTitles;
        bool showPosition;
        bool showJK;
        if (avail >= 810)
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (true, true, true, true);
        }
        else if (avail >= 700)
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (true, false, true, true);
        }
        else if (avail >= 635)
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (true, false, false, true);
        }
        else if (avail >= 575)
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (true, false, false, false);
        }
        else if (avail >= 450)
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (false, false, true, true);
        }
        else
        {
            (showTriageTitles, showReplyTitles, showPosition, showJK) = (false, false, false, false);
        }

        var triageVis = showTriageTitles ? Visibility.Visible : Visibility.Collapsed;
        ReaderArchiveLabel.Visibility = triageVis;
        ReaderTrashLabel.Visibility = triageVis;
        ReaderReadLabel.Visibility = triageVis;
        ReaderStarLabel.Visibility = triageVis;

        var replyVis = showReplyTitles ? Visibility.Visible : Visibility.Collapsed;
        ReaderReplyLabel.Visibility = replyVis;
        ReaderForwardLabel.Visibility = replyVis;

        bool hasPosition = showPosition && _source.Count > 0 && _focusedIndex >= 0 && !Model.IsMultiSelection;
        ReaderPositionText.Text = hasPosition ? $"{_focusedIndex + 1} of {_source.Count:N0}" : "";
        ReaderPositionText.Visibility = hasPosition ? Visibility.Visible : Visibility.Collapsed;

        bool hasJK = showJK && Model.OpenThread is not null;
        ReaderNavKeysPanel.Visibility = hasJK ? Visibility.Visible : Visibility.Collapsed;

        ReaderUtilitiesSep.Visibility = (hasPosition || hasJK || ReaderZoomBadge.Visibility == Visibility.Visible)
            ? Visibility.Visible
            : Visibility.Collapsed;

        UpdateTitleBarPassthroughRegions();
    }

    private void OnReaderPanePointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var pos = e.GetCurrentPoint(ReaderPaneGrid).Position;
        _readerPointerX = pos.X;
        _readerPointerY = pos.Y;
        _hasReaderPointer = true;
        if (LinkPreviewBar.Visibility == Visibility.Visible)
        {
            UpdateLinkPreviewAlignment();
        }
    }

    private void UpdateLinkPreview(ReaderLinkPreview? preview)
    {
        if (preview is null || ComposeControl.IsOpen || _calendarMode)
        {
            LinkPreviewBar.Visibility = Visibility.Collapsed;
            return;
        }

        TrySampleReaderCursorPosition();
        UpdateLinkPreviewAlignment();

        var t = ThemeStore.Active;
        LinkPreviewText.Inlines.Clear();
        if (!string.IsNullOrEmpty(preview.Prefix))
        {
            LinkPreviewText.Inlines.Add(new Run { Text = preview.Prefix, Foreground = t.Text3Brush });
        }
        if (!string.IsNullOrEmpty(preview.Host))
        {
            LinkPreviewText.Inlines.Add(new Run
            {
                Text = preview.Host,
                Foreground = t.TextBrush,
                FontWeight = FontWeights.SemiBold,
            });
        }
        if (!string.IsNullOrEmpty(preview.Suffix))
        {
            LinkPreviewText.Inlines.Add(new Run { Text = preview.Suffix, Foreground = t.Text3Brush });
        }
        LinkPreviewBar.Visibility = Visibility.Visible;
    }

    private void UpdateLinkPreviewAlignment()
    {
        double w = ReaderPaneGrid.ActualWidth;
        double h = ReaderPaneGrid.ActualHeight;
        bool inBottomLeft = _hasReaderPointer
            && h > 0
            && w > 0
            && _readerPointerY > h - 72
            && _readerPointerX < w * 0.6;
        var desired = inBottomLeft ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        if (LinkPreviewBar.HorizontalAlignment != desired)
        {
            LinkPreviewBar.HorizontalAlignment = desired;
        }
    }

    private void TrySampleReaderCursorPosition()
    {
        if (ReaderPaneGrid.XamlRoot is null) return;
        if (!GetCursorPos(out var pt)) return;
        IntPtr hwnd = WindowNative.GetWindowHandle(this);
        if (hwnd == IntPtr.Zero || !ScreenToClient(hwnd, ref pt)) return;

        double scale = ReaderPaneGrid.XamlRoot.RasterizationScale;
        if (scale <= 0) scale = 1.0;

        var origin = ReaderPaneGrid.TransformToVisual(null).TransformPoint(default);
        double x = pt.X / scale - origin.X;
        double y = pt.Y / scale - origin.Y;
        if (x >= 0 && y >= 0 && x <= ReaderPaneGrid.ActualWidth && y <= ReaderPaneGrid.ActualHeight)
        {
            _readerPointerX = x;
            _readerPointerY = y;
            _hasReaderPointer = true;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ScreenToClient(IntPtr hWnd, ref NativePoint lpPoint);

    private void OnComposeClosed()
    {
        ComposeControl.Visibility = Visibility.Collapsed;
        DraftAsideBar.Visibility = Visibility.Collapsed;
        ReaderContentHost.Visibility = Visibility.Visible;
        ApplyResponsiveLayout(RootGrid.ActualWidth);
        UpdateWorkspaceVisibility();
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OpenSettingsWindow(string? page = null)
    {
        if (_settingsWindow is not null)
        {
            if (!string.IsNullOrEmpty(page)) _settingsWindow.SelectPage(page);
            _settingsWindow.Activate();
            return;
        }

        _settingsWindow = new SettingsWindow(
            Model,
            ThemeStore,
            onOAuthSignIn: async provider => await OAuth.SignInAsync(provider),
            onOAuthSignInAgain: async accId => await OAuth.SignInAgainAsync(accId),
            onAddImap: async () =>
            {
                var dlg = new AddImapDialog(Model, ThemeStore) { XamlRoot = Content.XamlRoot };
                await dlg.ShowAsync();
            },
            initialPage: page,
            onConnectCalendar: async accId => await OAuth.ConnectCalendarAsync(accId),
            onOpenAwaySheet: () => DispatcherQueue.TryEnqueue(() => _ = ShowAwaySheetAsync()),
            updater: _updater);
        _settingsWindow.Closed += (_, _) =>
        {
            _settingsWindow = null;
            PersistPrefs();
        };
        _settingsWindow.Activate();
    }

    // MARK: - Preferences Persistence

    private void RestoreSavedSortForCurrentSource()
    {
        if (_prefs.ListSorts.TryGetValue(Model.Source.Query, out var saved) && !string.IsNullOrWhiteSpace(saved))
        {
            bool reversed = saved.StartsWith('-');
            var keyName = saved.TrimStart('-');
            var key = keyName switch
            {
                "sender" => SortKey.Sender,
                "subject" => SortKey.Subject,
                _ => SortKey.Date,
            };
            Model.SetSort(new ListSort(key, reversed));
        }
    }

    private void PersistPrefs()
    {
        if (LaunchOptions.Current.LeakCheckDonePath is not null) return;
        try
        {
            _prefs.ThemePreference = ThemeStore.Preference;
            _prefs.DarkPaletteId = ThemeStore.DarkPalette.Id;
            _prefs.LightPaletteId = ThemeStore.LightPalette.Id;
            _prefs.TextSize = ThemeStore.TextSize;
            _prefs.MarkReadMode = Model.MarkReadMode;
            _prefs.DefaultReplyMode = Model.DefaultReplyMode;
            _prefs.SidebarCollapsed = Model.SidebarCollapsed;
            _prefs.ShowsDayPanel = _showsDayPanel;
            _prefs.ListWidth = _preferredListWidth;

            var sortName = Model.Sort.Key switch
            {
                SortKey.Sender => "sender",
                SortKey.Subject => "subject",
                _ => "date",
            };
            _prefs.ListSorts[Model.Source.Query] = (Model.Sort.Reversed ? "-" : "") + sortName;

            var size = AppWindow.Size;
            if (size.Width >= 640 && size.Height >= 480)
            {
                _prefs.WindowWidth = size.Width;
                _prefs.WindowHeight = size.Height;
            }
            _prefs.Save(Model.DataDir);
        }
        catch { }
    }

    // MARK: - Theme

    private static void StyleQuietButton(Button btn, GraphiteTheme t, bool active = false, bool muted = false)
    {
        btn.Background = active ? t.FocusFillBrush : t.TransparentBrush;
        btn.BorderBrush = t.TransparentBrush;
        btn.BorderThickness = new Thickness(0);
        btn.Foreground = active ? t.TextBrush : (muted ? t.Text3Brush : t.Text2Brush);
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(active ? t.FocusFill : t.HoverFill);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
    }

    private static void StyleSecondaryButton(Button btn, GraphiteTheme t)
    {
        btn.Background = t.KbdBrush;
        btn.BorderBrush = t.LineBrush;
        btn.Foreground = t.TextBrush;
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonForegroundPointerOver"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonForegroundPressed"] = new SolidColorBrush(t.Text);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(t.Line);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(t.Line);
    }

    private void StyleModeButtons()
    {
        var t = ThemeStore.Active;
        StyleQuietButton(MailModeButton, t, active: !_calendarMode, muted: true);
        StyleQuietButton(CalendarModeButton, t, active: _calendarMode, muted: true);
        StyleQuietButton(DayPanelButton, t, active: _showsDayPanel, muted: false);
        UpdateCalendarMeetingDot();
    }

    private void ApplyTheme()
    {
        var t = ThemeStore.Active;

        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = t.BgBrush;

        WordmarkText.Foreground = t.TextBrush;
        CalendarWordmarkText.Foreground = t.TextBrush;
        WelcomeWordmarkText.Foreground = t.TextBrush;
        CalendarTopBarGrid.Background = t.SideBrush;
        CalendarTopBarGrid.BorderBrush = t.Line2Brush;
        WelcomeTopBarGrid.Background = t.BgBrush;

        SearchBoxBorder.Background = t.RaiseBrush;
        SearchBoxBorder.BorderBrush = SearchBox.FocusState != FocusState.Unfocused ? t.AccentBrush : t.LineBrush;
        SearchIconGlyph.Foreground = t.Text3Brush;
        SearchBox.Foreground = t.TextBrush;
        SearchBox.Resources["TextControlForegroundPlaceholder"] = t.Text3Brush;
        StyleQuietButton(SearchClearButton, t, muted: true);

        foreach (var btn in new[]
        {
            BackToListButton,
            ReaderArchiveButton, ReaderTrashButton, ReaderReadButton, ReaderStarButton,
            ReaderReplyButton, ReaderForwardButton,
            ComposeButton, SettingsButton,
            UnsubscribeButton, AlwaysLoadImagesButton,
            ToastUndoButton, ToastReviewButton,
            DraftAsideDiscardButton,
        })
        {
            StyleQuietButton(btn, t);
        }
        StyleQuietButton(SortButton, t, muted: true);
        StyleModeButtons();

        SidebarGrid.Background = t.SideBrush;
        SidebarHeaderGrid.Background = t.SideBrush;
        SyncFooterGrid.Background = t.SideBrush;
        SyncFooterGrid.BorderBrush = t.Line2Brush;
        StyleSecondaryButton(SyncRetryButton, t);

        Divider1.Background = t.Line2Brush;
        Divider2.Background = _draggingResizer ? t.AccentBrush : t.Line2Brush;
        DayPanelDivider.Background = t.Line2Brush;
        DayPanelCaptionSpacer.Background = t.SideBrush;
        DayPanelCaptionSpacer.BorderBrush = t.Line2Brush;

        ListPaneGrid.Background = t.BgBrush;
        ListHeaderGrid.Background = t.BgBrush;
        ListHeaderGrid.BorderBrush = t.Line2Brush;
        ListTitleText.Foreground = t.TextBrush;
        ListUnreadText.Foreground = t.Text3Brush;
        SortLabelText.Foreground = t.Text3Brush;
        SortArrowText.Foreground = t.Text3Brush;

        TabStripGrid.Background = t.BgBrush;
        TabStripGrid.BorderBrush = t.Line2Brush;
        TabStripHint.Foreground = t.Text3Brush;

        KeyFooterGrid.Background = t.BgBrush;
        KeyFooterGrid.BorderBrush = t.Line2Brush;
        KeyFooterMoveText.Foreground = t.Text3Brush;
        KeyFooterArchiveText.Foreground = t.Text3Brush;
        KeyFooterReplyText.Foreground = t.Text3Brush;
        KeyFooterUndoText.Foreground = t.Text3Brush;
        KeyFooterCommandsText.Foreground = t.Text3Brush;

        ListEmptyTitle.Foreground = t.Text3Brush;
        ListEmptySub.Foreground = t.Text3Brush;

        ToastBanner.Background = t.RaiseBrush;
        ToastBanner.BorderBrush = t.LineBrush;
        ToastText.Foreground = t.TextBrush;

        ReaderPaneGrid.Background = t.ReaderBrush;
        ReaderToolbarGrid.Background = t.ReaderBrush;
        ReaderToolbarGrid.BorderBrush = t.Line2Brush;
        ReaderToolbarSep.Background = t.LineBrush;
        ReaderUtilitiesSep.Background = t.LineBrush;
        ReaderPositionText.Foreground = t.Text3Brush;
        ReaderZoomBadge.Foreground = t.AccentTextBrush;

        ReaderHeaderGrid.Background = t.ReaderBrush;
        ReaderSubjectText.Foreground = t.TextBrush;
        ReaderMsgCountText.Foreground = t.Text3Brush;

        LinkPreviewBar.Background = t.RaiseBrush;
        LinkPreviewBar.BorderBrush = t.LineBrush;

        DraftAsideBar.Background = t.ReaderBrush;
        DraftAsideBar.BorderBrush = t.Line2Brush;
        DraftAsideIcon.Foreground = t.Text3Brush;
        DraftAsideSubjectText.Foreground = t.Text2Brush;
        StyleSecondaryButton(DraftAsideResumeButton, t);

        RemoteImagesIcon.Foreground = t.Text3Brush;
        RemoteImagesText.Foreground = t.Text2Brush;
        StyleSecondaryButton(LoadImagesButton, t);

        FindBar.Background = t.RaiseBrush;
        FindBar.BorderBrush = t.LineBrush;
        FindBox.Background = t.BgBrush;
        FindBox.BorderBrush = t.LineBrush;
        FindBox.Foreground = t.TextBrush;
        FindBox.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        FindStatusText.Foreground = t.Text3Brush;
        foreach (var btn in new[] { FindPrevButton, FindNextButton, FindCloseButton })
        {
            StyleSecondaryButton(btn, t);
        }

        NewRepliesPillButton.Background = t.TextBrush;
        NewRepliesPillButton.Foreground = t.BgBrush;

        ReaderEmptyTitle.Foreground = Model.OpenFailure is not null || Model.IsMultiSelection ? t.Text2Brush : t.Text3Brush;
        ReaderEmptySub.Foreground = Model.OpenFailure is not null ? t.DangerTextBrush : t.Text3Brush;
        ReaderEmptyKeyHintText.Foreground = t.Text3Brush;
        StyleSecondaryButton(ReaderRetryButton, t);

        KeyCapControl.ApplyThemeRecursive(RootGrid, t);
        RefreshReaderToolbarState();

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = t.Text2;
        titleBar.ButtonHoverForegroundColor = t.Text;
        titleBar.ButtonHoverBackgroundColor = t.HoverFill;

        _lastSidebarSignature = null;
        _lastHeaderTabsSignature = null;
        RebuildSidebar();
        RefreshListHeaderAndTabs();
        RefreshSyncFooter();
        _source.SetTheme(t);
        _ = _reader.ApplyThemeAsync(t, ThemeStore.TextSize);

        // Propagate theme to all feature controls
        PaletteControl.ApplyTheme();
        InboxZeroControl.ApplyTheme(t);
        WelcomeControl.ApplyTheme();
        ComposeControl.ApplyTheme();
        CalendarModeControl.ApplyTheme();
        DayPanelControl.ApplyTheme();
        AiSummaryControl.ApplyTheme();
        AwayStripControl.ApplyTheme();
        HoldsLineControl.ApplyTheme();
        RsvpPopoverControl.ApplyTheme();
        FindTimeControl.ApplyTheme();
        QuickCreateControl.ApplyTheme();
    }

    // MARK: - Sidebar

    private void RebuildSidebar()
    {
        var t = ThemeStore.Active;
        var sig = BuildSidebarSignature(t.Id);
        if (sig == _lastSidebarSignature) return;
        _lastSidebarSignature = sig;

        SidebarNavPanel.Children.Clear();

        SidebarNavPanel.Children.Add(MakeNavRow(
            title: "Inbox",
            count: Model.UnreadCount("in:inbox"),
            selected: Model.Source is ListSource.UnifiedInbox,
            onClick: () => SwitchSource(new ListSource.UnifiedInbox()),
            contextList: new ListSource.UnifiedInbox()));

        SidebarNavPanel.Children.Add(MakeNavRow(
            title: "Starred",
            count: 0,
            selected: Model.Source is ListSource.Starred,
            onClick: () => SwitchSource(new ListSource.Starred())));

        SidebarNavPanel.Children.Add(MakeNavRow(
            title: "All Mail",
            count: 0,
            selected: Model.Source is ListSource.AllMail,
            onClick: () => SwitchSource(new ListSource.AllMail())));

        var roles = Model.Roles;
        if (roles.Count > 0)
        {
            SidebarNavPanel.Children.Add(MakeSectionLabel("MAILBOXES"));
            foreach (var role in roles)
            {
                var roleSource = new ListSource.Role(role);
                int unread = role == "drafts" ? 0 : Model.UnreadCount($"in:{role}");
                SidebarNavPanel.Children.Add(MakeNavRow(
                    title: roleSource.Title,
                    count: unread,
                    selected: Equals(Model.Source, roleSource),
                    onClick: () => SwitchSource(roleSource),
                    contextList: roleSource));
            }
        }

        if (Model.Scheduled.Count > 0)
        {
            SidebarNavPanel.Children.Add(MakeSectionLabel("SCHEDULED"));
            foreach (var s in Model.Scheduled)
            {
                var captured = s;
                var title = string.IsNullOrEmpty(s.Subject) ? "(no subject)" : s.Subject;
                SidebarNavPanel.Children.Add(MakeNavRow(
                    title: title,
                    count: 0,
                    selected: false,
                    onClick: () =>
                    {
                        SetCalendarMode(false);
                        ReaderContentHost.Visibility = Visibility.Collapsed;
                        ComposeControl.Visibility = Visibility.Visible;
                        ComposeControl.OpenScheduled(captured);
                        UpdateWorkspaceVisibility();
                    },
                    timePrefix: GraphiteTheme.WakeDate(s.SendAt)));
            }
        }

        if (Model.Snoozed.Count > 0)
        {
            SidebarNavPanel.Children.Add(MakeSectionLabel("NEXT TO WAKE"));
            foreach (var s in Model.Snoozed.Take(5))
            {
                var threadId = s.ThreadId;
                SidebarNavPanel.Children.Add(MakeNavRow(
                    title: string.IsNullOrEmpty(s.Subject) ? "(no subject)" : s.Subject,
                    count: 0,
                    selected: Model.Source is ListSource.Role { RoleName: "snoozed" } && Model.SelectedThreadId == threadId,
                    onClick: () =>
                    {
                        SwitchSource(new ListSource.Role("snoozed"));
                        _ = Model.OpenThreadAsync(threadId);
                    },
                    timePrefix: GraphiteTheme.WakeDate(s.WakeAt)));
            }
        }

        if (Model.Accounts.Count > 0)
        {
            int accountUnread = Model.Accounts
                .SelectMany(a => a.Mailboxes)
                .Where(m => !m.Hidden && (m.Role is null || m.Role == "inbox"))
                .Sum(m => (int)m.Unread);

            var accHeaderBtn = new Button
            {
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Background = t.TransparentBrush,
                BorderThickness = new Thickness(0),
                Padding = new Thickness(8, 12, 8, 4),
                IsTabStop = false,
            };
            var accHeaderGrid = new Grid();
            accHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            accHeaderGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var accLabel = new TextBlock
            {
                Text = _accountsCollapsed ? "ACCOUNTS ▸" : "ACCOUNTS ▾",
                FontSize = 10,
                FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
                CharacterSpacing = 60,
                Foreground = t.Text3Brush,
            };
            accHeaderGrid.Children.Add(accLabel);
            if (_accountsCollapsed && accountUnread > 0)
            {
                var badge = new TextBlock
                {
                    Text = accountUnread.ToString("N0"),
                    FontSize = 10.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text3Brush,
                };
                Grid.SetColumn(badge, 1);
                accHeaderGrid.Children.Add(badge);
            }
            accHeaderBtn.Content = accHeaderGrid;
            accHeaderBtn.Click += (_, _) =>
            {
                _accountsCollapsed = !_accountsCollapsed;
                _lastSidebarSignature = null;
                RebuildSidebar();
            };
            SidebarNavPanel.Children.Add(accHeaderBtn);

            if (!_accountsCollapsed)
            {
                foreach (var acc in Model.Accounts)
                {
                    var folders = acc.Mailboxes.Where(m => m.Role is null || m.Role == "inbox").ToArray();
                    var hidden = folders.Where(m => m.Hidden).ToArray();

                    var headerGrid = new Grid { Margin = new Thickness(8, 4, 8, 2), Height = 24 };
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                    headerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                    var addrText = new TextBlock
                    {
                        Text = acc.Title,
                        FontSize = 12,
                        FontWeight = Microsoft.UI.Text.FontWeights.Medium,
                        Foreground = t.TextBrush,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    headerGrid.Children.Add(addrText);

                    var provText = new TextBlock
                    {
                        Text = Model.SyncingAccountIds.Contains(acc.Id) ? "syncing…" : acc.Account.Provider,
                        FontSize = 10.5,
                        Foreground = t.Text3Brush,
                        VerticalAlignment = VerticalAlignment.Center,
                        Margin = new Thickness(6, 0, 0, 0),
                    };
                    Grid.SetColumn(provText, 1);
                    headerGrid.Children.Add(provText);

                    if (hidden.Length > 0)
                    {
                        var flyout = new MenuFlyout();
                        var sub = new MenuFlyoutSubItem { Text = "Show Hidden Folder" };
                        foreach (var hb in hidden)
                        {
                            var captured = hb;
                            var item = new MenuFlyoutItem { Text = hb.Name };
                            item.Click += (_, _) => Model.SetMailboxHidden(captured, false);
                            sub.Items.Add(item);
                        }
                        flyout.Items.Add(sub);
                        headerGrid.ContextFlyout = flyout;
                    }

                    SidebarNavPanel.Children.Add(headerGrid);

                    foreach (var box in folders.Where(m => !m.Hidden))
                    {
                        var boxSource = new ListSource.Mailbox(box.Id, box.Name);
                        SidebarNavPanel.Children.Add(MakeNavRow(
                            title: box.Name,
                            count: (int)box.Unread,
                            selected: Equals(Model.Source, boxSource),
                            onClick: () => SwitchSource(boxSource),
                            indent: 14,
                            contextList: boxSource,
                            hideableMailbox: box.Role != "inbox" ? box : null));
                    }
                }
            }
        }
    }

    private string BuildSidebarSignature(string themeId)
    {
        var sb = new System.Text.StringBuilder(256);
        sb.Append(themeId).Append('|').Append(Model.Source.Query).Append('|').Append(_accountsCollapsed ? '1' : '0')
          .Append("|in:").Append(Model.UnreadCount("in:inbox"));
        foreach (var r in Model.Roles)
        {
            sb.Append('|').Append(r).Append(':').Append(r == "drafts" ? 0 : Model.UnreadCount($"in:{r}"));
        }
        sb.Append("|sch:").Append(Model.Scheduled.Count);
        foreach (var s in Model.Scheduled) sb.Append(',').Append(s.Token).Append(':').Append(s.SendAt);
        sb.Append("|snz:").Append(Model.Snoozed.Count);
        foreach (var s in Model.Snoozed.Take(5)) sb.Append(',').Append(s.ThreadId).Append(':').Append(s.WakeAt);
        sb.Append("|acc:");
        foreach (var a in Model.Accounts)
        {
            sb.Append(a.Id).Append(Model.SyncingAccountIds.Contains(a.Id) ? "*" : "").Append('[');
            foreach (var m in a.Mailboxes)
            {
                if (m.Role is null || m.Role == "inbox")
                {
                    sb.Append(m.Id).Append(':').Append(m.Hidden ? 'H' : 'V').Append(':').Append(m.Unread).Append(',');
                }
            }
            sb.Append(']');
        }
        return sb.ToString();
    }

    private TextBlock MakeSectionLabel(string text) => new()
    {
        Text = text,
        FontSize = 10,
        FontWeight = Microsoft.UI.Text.FontWeights.SemiBold,
        CharacterSpacing = 60,
        Foreground = ThemeStore.Active.Text3Brush,
        Margin = new Thickness(8, 12, 8, 4),
    };

    private Button MakeNavRow(
        string title,
        int count,
        bool selected,
        Action onClick,
        double indent = 0,
        string? timePrefix = null,
        ListSource? contextList = null,
        MailboxInfo? hideableMailbox = null)
    {
        var t = ThemeStore.Active;
        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        if (!string.IsNullOrEmpty(timePrefix))
        {
            var timeBlock = new TextBlock
            {
                Text = timePrefix,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                Width = 52,
            };
            grid.Children.Add(timeBlock);
        }

        var label = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = selected ? Microsoft.UI.Text.FontWeights.Medium : Microsoft.UI.Text.FontWeights.Normal,
            Foreground = selected ? t.TextBrush : t.Text2Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(label, 1);
        grid.Children.Add(label);

        if (count > 0)
        {
            var badge = new TextBlock
            {
                Text = count.ToString("N0"),
                FontSize = 11,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = selected ? t.Text2Brush : t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            Grid.SetColumn(badge, 2);
            grid.Children.Add(badge);
        }

        var btn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Height = 28,
            Padding = new Thickness(10 + indent, 0, 10, 0),
            CornerRadius = new CornerRadius(5),
            BorderThickness = new Thickness(0),
            Background = selected ? t.FocusFillBrush : t.TransparentBrush,
            IsTabStop = false,
        };
        btn.Click += (_, _) =>
        {
            onClick();
            ThreadListView.Focus(FocusState.Programmatic);
        };

        if (contextList is not null || hideableMailbox is not null)
        {
            var flyout = new MenuFlyout();
            if (contextList is not null)
            {
                var markAll = new MenuFlyoutItem { Text = "Mark All as Read" };
                markAll.Click += (_, _) => Model.MarkAllRead(contextList);
                flyout.Items.Add(markAll);

                if (Model.TrashFolders(contextList).Length > 0)
                {
                    var emptyItem = new MenuFlyoutItem { Text = "Empty Trash…" };
                    emptyItem.Click += (_, _) => _ = ConfirmAndEmptyTrashAsync(contextList);
                    flyout.Items.Add(emptyItem);
                }
            }
            if (hideableMailbox is not null)
            {
                if (flyout.Items.Count > 0) flyout.Items.Add(new MenuFlyoutSeparator());
                var hideItem = new MenuFlyoutItem { Text = "Hide Folder" };
                hideItem.Click += (_, _) => Model.SetMailboxHidden(hideableMailbox, true);
                flyout.Items.Add(hideItem);
            }
            btn.ContextFlyout = flyout;
        }

        return btn;
    }

    private void SwitchSource(ListSource source)
    {
        SetCalendarMode(false);
        if (!string.IsNullOrEmpty(SearchBox.Text))
        {
            SearchBox.Text = "";
        }
        Model.SetSearch("");
        Model.SetSource(source);
        RestoreSavedSortForCurrentSource();
    }

    private void RefreshSyncFooter()
    {
        var t = ThemeStore.Active;
        if (Model.SyncErrors.Count > 0)
        {
            var first = Model.SyncErrors.OrderBy(kv => kv.Key).First();
            var name = Model.Accounts.FirstOrDefault(a => a.Id == first.Key)?.Title ?? "An account";
            var more = Model.SyncErrors.Count > 1 ? $" (+{Model.SyncErrors.Count - 1})" : "";
            SyncStatusDot.Fill = t.WarningTextBrush;
            SyncStatusText.Text = $"{name} can't sync{more}";
            SyncStatusText.Foreground = t.Text2Brush;
            SyncErrorDetail.Text = first.Value;
            SyncErrorDetail.Foreground = t.Text3Brush;
            SyncErrorRow.Visibility = Visibility.Visible;
        }
        else if (!string.IsNullOrEmpty(Model.LastError))
        {
            SyncStatusDot.Fill = t.DangerTextBrush;
            SyncStatusText.Text = "Jolta couldn't read its data";
            SyncStatusText.Foreground = t.Text2Brush;
            SyncErrorDetail.Text = Model.LastError;
            SyncErrorDetail.Foreground = t.Text3Brush;
            SyncErrorRow.Visibility = Visibility.Visible;
        }
        else
        {
            SyncErrorRow.Visibility = Visibility.Collapsed;
            SyncStatusDot.Fill = Model.SyncingAccountIds.Count > 0 ? t.AccentBrush : t.Text2Brush;
            SyncStatusText.Foreground = t.Text3Brush;
            SyncStatusText.Text =
                Model.WaitingForEngine ? "Another program is syncing…" :
                Model.SyncingAccountIds.Count > 0 ? "Syncing…" :
                Model.LastSynced is { } dt ? $"Synced {dt.ToLocalTime():HH:mm}" :
                Model.Accounts.Count == 0 ? "No accounts yet" : "Up to date";
        }
    }

    // MARK: - List Header, Split Sections & Search Scope

    private void RefreshListHeaderAndTabs()
    {
        bool searching = !string.IsNullOrWhiteSpace(Model.SearchText);
        int unread = Model.UnreadCount(Model.Query);

        var sig = new System.Text.StringBuilder(160);
        sig.Append(ThemeStore.Active.Id).Append('|').Append(searching ? "S" : Model.Source.Title)
           .Append('|').Append(unread).Append('|').Append(Model.Sort.Key).Append(':').Append(Model.Sort.Reversed)
           .Append('|').Append(Model.ShowsSections ? "sec" : Model.ShowsSearchScope ? "scope" : "none");
        if (Model.ShowsSections)
        {
            sig.Append("|all:").Append(Model.ActiveSection is null).Append(':').Append(Model.UnreadCount("in:inbox"));
            foreach (var sec in Model.Sections)
            {
                sig.Append('|').Append(sec.Id).Append(':').Append(Model.ActiveSection?.Id == sec.Id)
                   .Append(':').Append(Model.UnreadCount($"in:inbox {sec.Query}"));
            }
        }
        else if (Model.ShowsSearchScope)
        {
            var q = Model.SearchText.Trim();
            sig.Append('|').Append(Model.SearchScope)
               .Append(':').Append(Model.UnreadCount(JoltaFfiMethods.SearchWithin("", q)))
               .Append(':').Append(Model.UnreadCount(JoltaFfiMethods.SearchWithin(Model.Source.Query, q)));
        }

        string sigStr = sig.ToString();
        if (sigStr == _lastHeaderTabsSignature)
        {
            return;
        }
        _lastHeaderTabsSignature = sigStr;

        ListTitleText.Text = searching ? "Search" : Model.Source.Title;
        ListUnreadText.Text = unread > 0 ? $"{unread:N0} unread" : "";

        SortLabelText.Text = Model.Sort.Key switch
        {
            SortKey.Sender => "Sender",
            SortKey.Subject => "Subject",
            _ => "Date",
        };
        SortArrowText.Text = Model.Sort.Reversed ? "↑" : "↓";

        TabStripTabs.Children.Clear();
        if (Model.ShowsSections)
        {
            TabStripGrid.Visibility = Visibility.Visible;
            TabStripHint.Text = "next";
            TabStripTabs.Children.Add(MakeStripTab(
                name: "Everything",
                unread: Model.UnreadCount("in:inbox"),
                selected: Model.ActiveSection is null,
                onClick: () => Model.SetSection(null)));

            foreach (var sec in Model.Sections)
            {
                var captured = sec;
                TabStripTabs.Children.Add(MakeStripTab(
                    name: sec.Name,
                    unread: Model.UnreadCount($"in:inbox {sec.Query}"),
                    selected: Model.ActiveSection?.Id == sec.Id,
                    onClick: () => Model.SetSection(captured)));
            }
        }
        else if (Model.ShowsSearchScope)
        {
            TabStripGrid.Visibility = Visibility.Visible;
            TabStripHint.Text = "switch";
            var q = Model.SearchText.Trim();
            TabStripTabs.Children.Add(MakeStripTab(
                name: "All mail",
                unread: Model.UnreadCount(JoltaFfiMethods.SearchWithin("", q)),
                selected: Model.SearchScope == SearchScope.AllMail,
                onClick: () => Model.SetSearchScope(SearchScope.AllMail)));
            TabStripTabs.Children.Add(MakeStripTab(
                name: Model.Source.Title,
                unread: Model.UnreadCount(JoltaFfiMethods.SearchWithin(Model.Source.Query, q)),
                selected: Model.SearchScope == SearchScope.List,
                onClick: () => Model.SetSearchScope(SearchScope.List)));
        }
        else
        {
            TabStripGrid.Visibility = Visibility.Collapsed;
        }

        // Avoid double hairline when TabStripGrid draws its own bottom divider.
        ListHeaderGrid.BorderThickness = TabStripGrid.Visibility == Visibility.Visible
            ? new Thickness(0)
            : new Thickness(0, 0, 0, 1);

        UpdateListHeaderAndFooterResponsiveness(ListPaneGrid.ActualWidth);
    }

    private Button MakeStripTab(string name, int unread, bool selected, Action onClick)
    {
        var t = ThemeStore.Active;
        var root = new Grid();

        // Hover pill behind text, clear of the bottom underline (matching macOS SectionTab).
        var hoverPill = new Border
        {
            CornerRadius = new CornerRadius(6),
            Background = t.TransparentBrush,
            Margin = new Thickness(2, 2, 2, 5),
            IsHitTestVisible = false,
        };
        root.Children.Add(hoverPill);

        var contentGrid = new Grid
        {
            Margin = new Thickness(9, 0, 9, 0),
        };

        var labelPanel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 5,
            Margin = new Thickness(0, 6, 0, 8),
        };
        var nameBlock = new TextBlock
        {
            Text = name,
            FontSize = 13,
            FontWeight = selected ? FontWeights.Medium : FontWeights.Normal,
            Foreground = selected ? t.TextBrush : t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        labelPanel.Children.Add(nameBlock);
        if (unread > 0)
        {
            labelPanel.Children.Add(new TextBlock
            {
                Text = unread.ToString("N0"),
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        contentGrid.Children.Add(labelPanel);

        var underline = new Border
        {
            Height = 1.5,
            VerticalAlignment = VerticalAlignment.Bottom,
            Background = selected ? t.Text2Brush : t.TransparentBrush,
            IsHitTestVisible = false,
        };
        contentGrid.Children.Add(underline);
        root.Children.Add(contentGrid);

        var btn = new Button
        {
            Content = root,
            Padding = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            BorderThickness = new Thickness(0),
            Background = t.TransparentBrush,
            IsTabStop = false,
        };
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Microsoft.UI.Colors.Transparent);

        if (!selected)
        {
            btn.PointerEntered += (_, _) =>
            {
                hoverPill.Background = t.HoverFillBrush;
                nameBlock.Foreground = t.Text2Brush;
            };
            btn.PointerExited += (_, _) =>
            {
                hoverPill.Background = t.TransparentBrush;
                nameBlock.Foreground = t.Text3Brush;
            };
        }

        btn.Click += (_, _) =>
        {
            onClick();
            ThreadListView.Focus(FocusState.Programmatic);
        };
        return btn;
    }

    private void OnModelListChanged(bool fullReset)
    {
        int prevAnchor = Math.Max(0, _focusedIndex);
        long? prevThreadId = Model.SelectedThreadId;
        bool userChanged = Model.UserChangedList;
        Model.UserChangedList = false;

        var scrollViewer = !fullReset ? FindDescendant<ScrollViewer>(ThreadListView) : null;
        double savedScrollY = scrollViewer?.VerticalOffset ?? 0;

        bool didReset;
        if (fullReset)
        {
            _source.Reload(Model.Query, Model.Sort);
            didReset = true;
        }
        else
        {
            didReset = _source.RefreshInPlace();
        }
        Model.ListCount = _source.Count;

        RefreshListHeaderAndTabs();
        UpdateEmptyStates();
        UpdateWorkspaceVisibility();

        if (_source.Count == 0)
        {
            _focusedIndex = -1;
            _source.ClearPicked();
            Model.CloseThread();
            RefreshReaderToolbarState();
            return;
        }

        if (fullReset)
        {
            _source.ClearPicked();
            SetFocusRow(0, scrollIntoView: true, autoOpen: false);
        }
        else
        {
            int nextIndex = -1;
            if (prevThreadId is { } tid)
            {
                try
                {
                    var pos = Model.Core.ListPositions(Model.Query, Model.Sort, [tid]);
                    if (pos.Length > 0) nextIndex = (int)pos[0];
                }
                catch { }
            }
            if (nextIndex >= 0)
            {
                SetFocusRow(nextIndex, scrollIntoView: false, autoOpen: false);
            }
            else if (userChanged)
            {
                int clamped = Math.Clamp(prevAnchor, 0, _source.Count - 1);
                SetFocusRow(clamped, scrollIntoView: true, autoOpen: true);
            }
            else if (prevAnchor < _source.Count)
            {
                SetFocusRow(prevAnchor, scrollIntoView: false, autoOpen: false);
            }

            if (didReset && scrollViewer is not null && savedScrollY > 0)
            {
                DispatcherQueue.TryEnqueue(() =>
                    scrollViewer.ChangeView(null, savedScrollY, null, disableAnimation: true));
            }
        }

        RefreshReaderToolbarState();
    }

    private void UpdateEmptyStates()
    {
        bool empty = _source.Count == 0;
        ListEmptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        if (empty)
        {
            bool searching = !string.IsNullOrWhiteSpace(Model.SearchText);
            ListEmptyTitle.Text = searching ? $"No matches for \u201c{Model.SearchText.Trim()}\u201d" : "No conversations";
            ListEmptySub.Text = searching && IsNaturalLanguageSearch(Model.SearchText)
                ? "Press Ctrl+J in the search field to search with AI."
                : "";
            ListEmptySub.Visibility = string.IsNullOrEmpty(ListEmptySub.Text) ? Visibility.Collapsed : Visibility.Visible;
        }

        if (Model.OpenThread is null && !Model.IsMultiSelection && Model.OpenFailure is null)
        {
            ReaderEmptyState.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    // MARK: - Lifecycle & Benchmarks

    private async void OnRootLoaded(object sender, RoutedEventArgs e)
    {
        InstallWebViewKeyboardHook();
        UpdateTitleBarPassthroughRegions();

        if (!Model.NeedsAccount)
        {
            ThreadListView.Focus(FocusState.Programmatic);
        }

        if (!_reportedLaunch)
        {
            _reportedLaunch = true;
            EventHandler<object>? onFrame = null;
            onFrame = (_, _) =>
            {
                CompositionTarget.Rendering -= onFrame;
                var managedMs = Program.LaunchClock.Elapsed.TotalMilliseconds;
                var wallMs = (DateTime.Now - Process.GetCurrentProcess().StartTime).TotalMilliseconds;
                RecordTiming($"launch_to_first_rows wall_ms={wallMs:F1} managed_ms={managedMs:F1} threads={_source.Count} pages_fetched={_source.PagesFetched}");
            };
            CompositionTarget.Rendering += onFrame;
        }

        var opts = LaunchOptions.Current;
        if (opts.MailtoUri is not null)
        {
            OpenMailtoCompose(opts.MailtoUri);
        }
        if (opts.OpenFirst && _source.Count > 0)
        {
            await OpenFocusedThreadAsync();

            if (opts.LeakCheckDonePath is not null)
            {
                await Task.Delay(2000);
                var status = _reader.LastLoadSucceeded ? "finished" : "failed";
                var summary = $"{status} html_chars={_lastRenderedHtmlLen} blocked={_reader.BlockedRequestCount} cid_served={_reader.CidServedCount}";
                RecordTiming($"leak_check={summary}");
                FlushTimings();
                await File.WriteAllTextAsync(opts.LeakCheckDonePath, summary + Environment.NewLine);
                Close();
                return;
            }
        }
        else if (!Model.NeedsAccount)
        {
            _ = _reader.EnsureInitializedAsync();
        }

        if (opts.ScrollTest && _source.Count > 0)
        {
            await Task.Delay(500);
            await RunScrollTestAsync();
            FlushTimings();
            Close();
            return;
        }

        if (opts.AutoExitMs > 0)
        {
            await Task.Delay(opts.AutoExitMs);
            RecordMemorySample("auto_exit");
            FlushTimings();
            Close();
        }
    }

    private void OnWindowActivated(object sender, WindowActivatedEventArgs args)
    {
        bool active = args.WindowActivationState != WindowActivationState.Deactivated;
        Model.SetWindowActive(active);
        if (active)
        {
            _notifier?.FlushPendingToast();
            try { Model.Core.CheckAway(); } catch { }
        }
    }

    // MARK: - Selection & Opening Threads

    private void SetFocusRow(int index, bool scrollIntoView = true, bool autoOpen = false)
    {
        if (_source.Count == 0) return;
        index = Math.Clamp(index, 0, _source.Count - 1);
        _focusedIndex = index;
        _source.SetFocusedIndex(index);
        if (_source.GetItem(index) is { } item)
        {
            Model.CursorRow = item.Row;
            if (scrollIntoView)
            {
                ThreadListView.ScrollIntoView(item, ScrollIntoViewAlignment.Default);
            }
            if (autoOpen && _source.PickedThreadIds.Count <= 1)
            {
                _ = OpenFocusedThreadAsync();
            }
        }
        RefreshReaderToolbarState();
    }

    private async Task OpenFocusedThreadAsync()
    {
        if (_focusedIndex < 0 || _focusedIndex >= _source.Count) return;
        var item = _source.GetItem(_focusedIndex);
        if (item is null) return;

        if (Model.ShowsDrafts)
        {
            ReaderContentHost.Visibility = Visibility.Collapsed;
            ComposeControl.Visibility = Visibility.Visible;
            await ComposeControl.OpenDraftForThreadAsync(item.ThreadId);
            ApplyResponsiveLayout(RootGrid.ActualWidth);
            UpdateWorkspaceVisibility();
            return;
        }

        if (_singleColumn && !_readerUpInSingleColumn)
        {
            _readerUpInSingleColumn = true;
            ApplyResponsiveLayout(RootGrid.ActualWidth);
        }

        var totalSw = Stopwatch.StartNew();
        _lastOpenSw = totalSw;
        var coreSw = Stopwatch.StartNew();
        var view = await Model.OpenThreadAsync(item.ThreadId);
        coreSw.Stop();
        _lastCoreMs = coreSw.Elapsed.TotalMilliseconds;

        if (view is null) return;
        if (_currentRenderTask is { } renderTask)
        {
            await renderTask;
        }
    }

    private async Task RenderOpenThreadAsync()
    {
        long seq = Interlocked.Increment(ref _renderSeq);
        var t = ThemeStore.Active;

        if (Model.IsMultiSelection)
        {
            _renderedThreadId = null;
            _unseenReplyIds.Clear();
            NewRepliesPillButton.Visibility = Visibility.Collapsed;
            AiSummaryControl.OnThreadOpened(null);
            HoldsLineControl.RefreshForThread(null);
            RsvpPopoverControl.Dismiss();

            ReaderHeaderGrid.Visibility = Visibility.Collapsed;
            ReaderWebView.Visibility = Visibility.Collapsed;
            ReaderEmptyState.Visibility = Visibility.Visible;
            ReaderEmptyKeyHintRow.Visibility = Visibility.Collapsed;
            ReaderRetryButton.Visibility = Visibility.Collapsed;
            ReaderEmptyTitle.FontSize = 15;
            ReaderEmptyTitle.FontWeight = FontWeights.Medium;
            ReaderEmptyTitle.Foreground = t.Text2Brush;
            ReaderEmptyTitle.Text = $"{Model.SelectedThreadIds.Count} conversations selected";
            ReaderEmptySub.Foreground = t.Text3Brush;
            ReaderEmptySub.Text = "Archive, Trash, Unread, Star and VIP (!) act on all of them.";
            ReaderEmptySub.Visibility = Visibility.Visible;
            RefreshReaderToolbarState();
            return;
        }

        if (Model.OpenFailure is { } err)
        {
            _renderedThreadId = null;
            _unseenReplyIds.Clear();
            NewRepliesPillButton.Visibility = Visibility.Collapsed;
            AiSummaryControl.OnThreadOpened(null);
            HoldsLineControl.RefreshForThread(null);
            RsvpPopoverControl.Dismiss();

            ReaderHeaderGrid.Visibility = Visibility.Collapsed;
            ReaderWebView.Visibility = Visibility.Collapsed;
            ReaderEmptyState.Visibility = Visibility.Visible;
            ReaderEmptyKeyHintRow.Visibility = Visibility.Collapsed;
            ReaderRetryButton.Visibility = Visibility.Visible;
            ReaderEmptyTitle.FontSize = 15;
            ReaderEmptyTitle.FontWeight = FontWeights.Medium;
            ReaderEmptyTitle.Foreground = t.Text2Brush;
            ReaderEmptyTitle.Text = "Jolta couldn't open this conversation";
            ReaderEmptySub.Foreground = t.DangerTextBrush;
            ReaderEmptySub.Text = err;
            ReaderEmptySub.Visibility = Visibility.Visible;
            RefreshReaderToolbarState();
            return;
        }

        if (Model.OpenThread is not { } view)
        {
            _renderedThreadId = null;
            _unseenReplyIds.Clear();
            NewRepliesPillButton.Visibility = Visibility.Collapsed;
            AiSummaryControl.OnThreadOpened(null);
            HoldsLineControl.RefreshForThread(null);
            RsvpPopoverControl.Dismiss();

            ReaderHeaderGrid.Visibility = Visibility.Collapsed;
            ReaderWebView.Visibility = Visibility.Collapsed;
            ReaderEmptyState.Visibility = _source.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ReaderEmptyKeyHintRow.Visibility = Visibility.Visible;
            ReaderRetryButton.Visibility = Visibility.Collapsed;
            ReaderEmptyTitle.FontSize = 13;
            ReaderEmptyTitle.FontWeight = FontWeights.Normal;
            ReaderEmptyTitle.Foreground = t.Text3Brush;
            ReaderEmptyTitle.Text = "No conversation open";
            ReaderEmptySub.Visibility = Visibility.Collapsed;
            RefreshReaderToolbarState();
            return;
        }

        bool isNewThread = _renderedThreadId != view.ThreadId;
        _renderedThreadId = view.ThreadId;
        _lastRenderedHtmlLen = view.Html.Length;

        ReaderHeaderGrid.Visibility = Visibility.Visible;
        ReaderSubjectText.Text = string.IsNullOrEmpty(view.Subject) ? "(no subject)" : view.Subject;
        ReaderEmptyState.Visibility = Visibility.Collapsed;
        ReaderWebView.Visibility = Visibility.Visible;

        bool hasMultiMsg = view.MessageCount > 1;
        ReaderMsgCountText.Text = hasMultiMsg ? $"{view.MessageCount} messages" : "";
        ReaderMsgCountText.Visibility = hasMultiMsg ? Visibility.Visible : Visibility.Collapsed;
        UnsubscribeButton.Visibility = view.MailingList ? Visibility.Visible : Visibility.Collapsed;
        ReaderSubMetaRow.Visibility = hasMultiMsg || view.MailingList ? Visibility.Visible : Visibility.Collapsed;
        RefreshReaderToolbarState();

        uint blockedCount = Model.BlockedRemoteImageCount(view);
        if (blockedCount > 0)
        {
            RemoteImagesBanner.Visibility = Visibility.Visible;
            RemoteImagesText.Text = blockedCount == 1
                ? "1 remote image blocked"
                : $"{blockedCount} remote images blocked";
            if (!string.IsNullOrEmpty(view.ImageSender))
            {
                AlwaysLoadImagesButton.Content = $"Always from {view.ImageSender}";
                AlwaysLoadImagesButton.Visibility = Visibility.Visible;
            }
            else
            {
                AlwaysLoadImagesButton.Visibility = Visibility.Collapsed;
            }
        }
        else
        {
            RemoteImagesBanner.Visibility = Visibility.Collapsed;
        }

        if (isNewThread)
        {
            _unseenReplyIds.Clear();
            NewRepliesPillButton.Visibility = Visibility.Collapsed;
            RsvpPopoverControl.Dismiss();
            AiSummaryControl.OnThreadOpened(view);
        }
        HoldsLineControl.RefreshForThread(view.ThreadId);

        var allowed = Model.AllowedRemoteImageMessages(view);
        double webMs;
        if (!isNewThread && _reader.LastLoadSucceeded)
        {
            var sw = Stopwatch.StartNew();
            var belowViewport = await _reader.UpdateHtmlInPlaceAsync(view.Html, allowed);
            sw.Stop();
            webMs = sw.Elapsed.TotalMilliseconds;
            if (seq != _renderSeq) return;
            if (belowViewport.Length > 0)
            {
                foreach (var id in belowViewport)
                {
                    if (!_unseenReplyIds.Contains(id)) _unseenReplyIds.Add(id);
                }
                UpdateNewRepliesPill(view);
            }
        }
        else
        {
            webMs = await _reader.ShowHtmlAsync(
                view.Html,
                ThemeStore.Active,
                ThemeStore.TextSize,
                allowed,
                isNewThread ? view.StartMessageId : null);
            if (seq != _renderSeq) return;
        }

        if (_reader.LastLoadSucceeded)
        {
            Model.ConversationShown(view.ThreadId, view.Messages.Select(m => m.Id).ToArray());
        }

        double totalMs = _lastOpenSw?.Elapsed.TotalMilliseconds ?? webMs;
        _lastOpenSw?.Stop();
        string kind = _firstOpenRecorded ? "subsequent_open" : "first_open";
        _firstOpenRecorded = true;

        RecordTiming($"{kind}_ms={totalMs:F2} core_ms={_lastCoreMs:F2} dom_ms={_reader.LastDomContentLoadedMs:F2} web_ms={webMs:F2} thread_id={view.ThreadId} html_len={view.Html.Length}");
        RecordMemorySample(kind);
    }

    private void UpdateNewRepliesPill(ThreadView view)
    {
        if (_unseenReplyIds.Count == 0)
        {
            NewRepliesPillButton.Visibility = Visibility.Collapsed;
            return;
        }
        if (_unseenReplyIds.Count == 1)
        {
            var sender = view.Messages.FirstOrDefault(m => m.Id == _unseenReplyIds[0])?.From;
            NewRepliesPillButton.Content = string.IsNullOrWhiteSpace(sender)
                ? "New reply ↓"
                : $"New reply from {sender} ↓";
        }
        else
        {
            NewRepliesPillButton.Content = $"{_unseenReplyIds.Count} new replies ↓";
        }
        NewRepliesPillButton.Visibility = Visibility.Visible;
    }

    private async void OnNewRepliesPillClick(object sender, RoutedEventArgs e)
    {
        if (_unseenReplyIds.Count == 0) return;
        long first = _unseenReplyIds[0];
        _unseenReplyIds.Clear();
        NewRepliesPillButton.Visibility = Visibility.Collapsed;
        await _reader.RevealMessageAsync(first, smooth: true);
    }

    // MARK: - Keyboard Commands

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        KeyRouter.HandlePreviewKeyDown(e);
    }

    private async void RunAiSearchFromSearchBoxAsync()
    {
        var query = SearchBox.Text.Trim();
        if (string.IsNullOrEmpty(query)) return;
        var translated = await AiSummaryBar.SearchWithAiAsync(Model, query);
        if (!string.IsNullOrWhiteSpace(translated))
        {
            SearchBox.Text = translated;
            SetCalendarMode(false);
            Model.SetSearch(translated);
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private void OnMailCommand(MailCommand cmd)
    {
        switch (cmd)
        {
            case MailCommand.Next:
                SetFocusRow(_focusedIndex + 1, scrollIntoView: true, autoOpen: false);
                break;
            case MailCommand.Previous:
                SetFocusRow(_focusedIndex - 1, scrollIntoView: true, autoOpen: false);
                break;
            case MailCommand.ExtendNext:
                ExtendPick(1);
                break;
            case MailCommand.ExtendPrevious:
                ExtendPick(-1);
                break;
            case MailCommand.Open:
                if (_focusedIndex < 0 && _source.Count > 0) SetFocusRow(0);
                _ = OpenFocusedThreadAsync();
                break;
            case MailCommand.Select:
                TogglePickCurrentRow();
                break;
            case MailCommand.Search:
                SearchBox.Focus(FocusState.Keyboard);
                SearchBox.SelectAll();
                break;
            case MailCommand.Find:
                Model.RequestFind();
                break;
            case MailCommand.ScrollDown:
                Model.RequestReaderScroll(1);
                break;
            case MailCommand.ScrollUp:
                Model.RequestReaderScroll(-1);
                break;
            case MailCommand.Archive:
                Model.Act(new ThreadAction.Archive(), "Archived");
                break;
            case MailCommand.Trash:
                Model.Act(new ThreadAction.Trash(), "Moved to Trash");
                break;
            case MailCommand.ToggleRead:
                Model.ToggleRead();
                break;
            case MailCommand.Star:
                Model.ToggleStar();
                break;
            case MailCommand.ToggleVip:
                Model.ToggleVip();
                break;
            case MailCommand.Unsubscribe:
                _ = Model.UnsubscribeAsync();
                break;
            case MailCommand.Summarize:
                if (SearchBox.FocusState != FocusState.Unfocused)
                {
                    RunAiSearchFromSearchBoxAsync();
                }
                else
                {
                    AiSummaryControl.SummarizeNow();
                }
                break;
            case MailCommand.BookHold:
                HoldsLineControl.BookCurrentHold();
                break;
            case MailCommand.FindTime:
                OpenFindTimeFromContext();
                break;
            case MailCommand.QuickCreate:
                OpenQuickCreate("quickEvent");
                break;
            case MailCommand.GoToDate:
                OpenQuickCreate("goToDate");
                break;
            case MailCommand.OutOfOffice:
                _ = ShowAwaySheetAsync();
                break;
            case MailCommand.FocusTime:
                _ = ShowFocusSheetAsync();
                break;
            case MailCommand.Undo:
                Model.Undo();
                break;
            case MailCommand.Compose:
                if (ComposeControl.IsAside) ResumeAsideCompose();
                else StartNewCompose();
                break;
            case MailCommand.NewMessage:
                StartNewCompose();
                break;
            case MailCommand.Reply:
                OpenReplyCompose(Model.PrimaryReplyMode);
                break;
            case MailCommand.AlternateReply:
                OpenReplyCompose(Model.AlternateReplyMode);
                break;
            case MailCommand.ReplyAll:
                OpenReplyCompose(ReplyMode.ReplyAll);
                break;
            case MailCommand.Forward:
                OpenReplyCompose(ReplyMode.Forward);
                break;
            case MailCommand.SaveAttachments:
                if (Model.OpenThread?.FilesMessageId is { } fmid)
                {
                    _ = Model.SaveAttachmentsAsync(fmid, WindowNative.GetWindowHandle(this));
                }
                else
                {
                    Model.ShowToast("No attachments in this conversation");
                }
                break;
            case MailCommand.NextSection:
                if (Model.ShowsSearchScope) Model.ToggleSearchScope();
                else Model.NextSection(backwards: false);
                break;
            case MailCommand.PrevSection:
                if (Model.ShowsSearchScope) Model.ToggleSearchScope();
                else Model.NextSection(backwards: true);
                break;
            case MailCommand.ZoomIn:
                Model.ZoomReader(1);
                break;
            case MailCommand.ZoomOut:
                Model.ZoomReader(-1);
                break;
            case MailCommand.ZoomReset:
                Model.ZoomReader(null);
                break;
            case MailCommand.ToggleSidebar:
                Model.ToggleSidebar();
                break;
            case MailCommand.ToggleTheme:
                ThemeStore.ToggleDarkLight();
                break;
            case MailCommand.ModeMail:
                SetCalendarMode(false);
                break;
            case MailCommand.ModeCalendar:
                SetCalendarMode(true);
                break;
            case MailCommand.ToggleDayPanel:
                ToggleDayPanel();
                break;
            case MailCommand.OpenSettings:
                OpenSettingsWindow();
                break;
            case MailCommand.GoInbox:
                SwitchSource(new ListSource.UnifiedInbox());
                break;
            case MailCommand.GoStarred:
                SwitchSource(new ListSource.Starred());
                break;
            case MailCommand.GoSnoozed:
                SwitchSource(new ListSource.Role("snoozed"));
                break;
            case MailCommand.GoSent:
                SwitchSource(new ListSource.Role("sent"));
                break;
            case MailCommand.GoDrafts:
                SwitchSource(new ListSource.Role("drafts"));
                break;
            case MailCommand.GoArchive:
                SwitchSource(new ListSource.Role("archive"));
                break;
            case MailCommand.CommandPalette:
                OpenPalette("commands");
                break;
            case MailCommand.Snooze:
                OpenPalette("snooze");
                break;
            case MailCommand.Move:
                OpenPalette("move");
                break;
            case MailCommand.Label:
                OpenPalette("label");
                break;
            case MailCommand.Help:
                OpenPalette("help");
                break;
            case MailCommand.Escape:
                HandleEscape();
                break;
        }
    }

    private void TogglePickCurrentRow()
    {
        if (_focusedIndex < 0 || _focusedIndex >= _source.Count) return;
        _source.TogglePickedAt(_focusedIndex);
        if (_source.PickedThreadIds.Count > 1)
        {
            Model.SelectMultiple(_source.PickedThreadIds);
        }
        else if (_source.PickedThreadIds.Count == 0 && _source.GetItem(_focusedIndex) is { } cur)
        {
            Model.SelectedThreadIds.Clear();
            Model.SelectedThreadIds.Add(cur.ThreadId);
            _ = OpenFocusedThreadAsync();
        }
    }

    private void ExtendPick(int delta)
    {
        if (_focusedIndex < 0 || _source.Count == 0) return;
        if (_source.GetItem(_focusedIndex) is { } cur && !_source.PickedThreadIds.Contains(cur.ThreadId))
        {
            _source.TogglePickedAt(_focusedIndex);
        }
        int next = Math.Clamp(_focusedIndex + delta, 0, _source.Count - 1);
        SetFocusRow(next, scrollIntoView: true, autoOpen: false);
        if (_source.GetItem(next) is { } nextItem && !_source.PickedThreadIds.Contains(nextItem.ThreadId))
        {
            _source.TogglePickedAt(next);
        }
        if (_source.PickedThreadIds.Count > 1)
        {
            Model.SelectMultiple(_source.PickedThreadIds);
        }
    }

    private void HandleEscape()
    {
        if (FindBar.Visibility == Visibility.Visible)
        {
            CloseFindBar();
            return;
        }
        if (SearchBox.FocusState != FocusState.Unfocused)
        {
            if (!string.IsNullOrEmpty(SearchBox.Text))
            {
                SearchBox.Text = "";
                Model.SetSearch("");
            }
            UpdateSearchBoxHints();
            ThreadListView.Focus(FocusState.Programmatic);
            return;
        }
        if (_source.PickedThreadIds.Count > 0)
        {
            _source.ClearPicked();
            if (_source.GetItem(_focusedIndex) is { } cur)
            {
                Model.SelectedThreadIds.Clear();
                Model.SelectedThreadIds.Add(cur.ThreadId);
                _ = OpenFocusedThreadAsync();
            }
            return;
        }
        if (_singleColumn && _readerUpInSingleColumn)
        {
            _readerUpInSingleColumn = false;
            ApplyResponsiveLayout(RootGrid.ActualWidth);
            ThreadListView.Focus(FocusState.Programmatic);
            return;
        }
        if (ComposeControl.IsAside)
        {
            ComposeControl.CloseAndSave();
            return;
        }
        ThreadListView.Focus(FocusState.Programmatic);
    }

    // MARK: - Find in Conversation (Ctrl+F)

    private void OpenFindBar()
    {
        if (Model.OpenThread is null || ComposeControl.IsOpen || _calendarMode) return;
        FindBar.Visibility = Visibility.Visible;
        FindBox.Focus(FocusState.Programmatic);
        FindBox.SelectAll();
    }

    private void CloseFindBar()
    {
        FindBar.Visibility = Visibility.Collapsed;
        FindStatusText.Visibility = Visibility.Collapsed;
        _ = _reader.FindAsync("", backwards: false);
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private async void RunFind(bool backwards)
    {
        var q = FindBox.Text;
        if (string.IsNullOrEmpty(q))
        {
            FindStatusText.Visibility = Visibility.Collapsed;
            await _reader.FindAsync("", backwards: false);
            return;
        }
        bool found = await _reader.FindAsync(q, backwards);
        if (FindBox.Text == q)
        {
            FindStatusText.Visibility = found ? Visibility.Collapsed : Visibility.Visible;
        }
    }

    private void OnFindTextChanged(object sender, TextChangedEventArgs e) => RunFind(backwards: false);
    private void OnFindPrevClick(object sender, RoutedEventArgs e) => RunFind(backwards: true);
    private void OnFindNextClick(object sender, RoutedEventArgs e) => RunFind(backwards: false);
    private void OnFindCloseClick(object sender, RoutedEventArgs e) => CloseFindBar();

    private void OnFindKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            RunFind(backwards: KeyRouter.IsKeyDown(VirtualKey.Shift));
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            CloseFindBar();
        }
    }

    // MARK: - Zoom, Toast, Link Confirmation, Context Menus

    private void OnZoomChanged(double zoom)
    {
        _ = _reader.SetZoomAsync(zoom);
        if (Math.Abs(zoom - 1.0) < 0.01)
        {
            ReaderZoomBadge.Visibility = Visibility.Collapsed;
        }
        else
        {
            ReaderZoomBadge.Text = $"{Math.Round(zoom * 100):0}%";
            ReaderZoomBadge.Visibility = Visibility.Visible;
        }
        RefreshReaderToolbarState();
    }

    private void RefreshToast()
    {
        if (Model.CurrentToast is { } toast)
        {
            ToastText.Text = toast.RenderText();
            ToastUndoButton.Visibility = toast.Undo is not null ? Visibility.Visible : Visibility.Collapsed;
            ToastReviewButton.Visibility = toast.ReviewDraftId is not null ? Visibility.Visible : Visibility.Collapsed;
            ToastBanner.Visibility = Visibility.Visible;
        }
        else
        {
            ToastBanner.Visibility = Visibility.Collapsed;
        }
    }

    private async Task ConfirmAndOpenExternalLinkAsync(string uri)
    {
        var dialog = new ContentDialog
        {
            Title = "Open this link?",
            Content = new TextBlock
            {
                Text = uri,
                TextWrapping = TextWrapping.Wrap,
                IsTextSelectionEnabled = true,
                FontSize = 12.5,
            },
            PrimaryButtonText = "Open",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
            XamlRoot = Content.XamlRoot,
            RequestedTheme = ThemeStore.Active.IsDark ? ElementTheme.Dark : ElementTheme.Light,
        };

        var result = await dialog.ShowAsync();
        if (result == ContentDialogResult.Primary)
        {
            try
            {
                Process.Start(new ProcessStartInfo(uri) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Model.ShowToast($"Couldn't open link: {ex.Message}");
            }
        }
    }

    private async Task ConfirmAndEmptyTrashAsync(ListSource list)
    {
        var dialog = new ContentDialog
        {
            Title = "Empty Trash?",
            Content = "Everything in Trash will be deleted for good, here and on the server. You can't undo this.",
            PrimaryButtonText = "Empty Trash",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            XamlRoot = Content.XamlRoot,
            RequestedTheme = ThemeStore.Active.IsDark ? ElementTheme.Dark : ElementTheme.Light,
        };
        if (await dialog.ShowAsync() == ContentDialogResult.Primary)
        {
            Model.EmptyTrash(list);
        }
    }

    private void OnThreadListRightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        if ((e.OriginalSource as FrameworkElement)?.DataContext is not ThreadItem item) return;
        int idx = _source.IndexOf(item);
        bool inSelection = _source.PickedThreadIds.Contains(item.ThreadId) || idx == _focusedIndex;
        long? targetId = inSelection && Model.IsMultiSelection ? null : item.ThreadId;

        var flyout = new MenuFlyout();
        AddFlyoutItem(flyout, "Archive (E)", () => Model.Act(new ThreadAction.Archive(), "Archived", targetId));
        AddFlyoutItem(flyout, "Move to Trash (#)", () => Model.Act(new ThreadAction.Trash(), "Moved to Trash", targetId));
        AddFlyoutItem(flyout, item.IsUnread ? "Mark as Read (U)" : "Mark as Unread (U)", () =>
            Model.Act(
                item.IsUnread ? new ThreadAction.MarkRead() : new ThreadAction.MarkUnread(),
                item.IsUnread ? "Marked read" : "Marked unread",
                targetId));
        AddFlyoutItem(flyout, item.Row.Flagged ? "Unstar (S)" : "Star (S)", () =>
            Model.Act(
                item.Row.Flagged ? new ThreadAction.Unflag() : new ThreadAction.Flag(),
                item.Row.Flagged ? "Unstarred" : "Starred",
                targetId));
        flyout.Items.Add(new MenuFlyoutSeparator());
        AddFlyoutItem(flyout, "Snooze… (H)", () => { if (!inSelection && idx >= 0) SetFocusRow(idx, false); OpenPalette("snooze"); });
        AddFlyoutItem(flyout, "Move to… (V)", () => { if (!inSelection && idx >= 0) SetFocusRow(idx, false); OpenPalette("move"); });
        AddFlyoutItem(flyout, "Label… (L)", () => { if (!inSelection && idx >= 0) SetFocusRow(idx, false); OpenPalette("label"); });
        flyout.Items.Add(new MenuFlyoutSeparator());
        bool defaultAll = Model.DefaultReplyMode == DefaultReplyMode.ReplyAll;
        AddFlyoutItem(flyout, defaultAll ? "Reply All (R)" : "Reply (R)", () => OpenReplyCompose(Model.PrimaryReplyMode, item.ThreadId));
        AddFlyoutItem(flyout, defaultAll ? "Reply to Sender (Shift+R)" : "Reply All (Shift+R)", () => OpenReplyCompose(Model.AlternateReplyMode, item.ThreadId));
        flyout.ShowAt(ThreadListView, e.GetPosition(ThreadListView));
    }

    private static void AddFlyoutItem(MenuFlyout flyout, string text, Action action)
    {
        var mi = new MenuFlyoutItem { Text = text };
        mi.Click += (_, _) => action();
        flyout.Items.Add(mi);
    }

    // MARK: - UI Event Handlers

    private static bool IsNaturalLanguageSearch(string? text)
    {
        var trimmed = (text ?? "").Trim();
        return trimmed.Contains(' ') && !trimmed.Contains(':');
    }

    private void UpdateSearchBoxHints()
    {
        var t = ThemeStore.Active;
        bool focused = SearchBox.FocusState != FocusState.Unfocused;
        string text = SearchBox.Text ?? "";
        SearchBoxBorder.BorderBrush = focused ? t.AccentBrush : t.LineBrush;
        SearchSlashCap.Visibility = !focused ? Visibility.Visible : Visibility.Collapsed;
        SearchAiCap.Visibility = focused && IsNaturalLanguageSearch(text) ? Visibility.Visible : Visibility.Collapsed;
        SearchClearButton.Visibility = !string.IsNullOrEmpty(text) ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnSearchGotFocus(object sender, RoutedEventArgs e) => UpdateSearchBoxHints();
    private void OnSearchLostFocus(object sender, RoutedEventArgs e) => UpdateSearchBoxHints();

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        SearchBox.Text = "";
        Model.SetSearch("");
        UpdateSearchBoxHints();
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OnSearchKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            SetCalendarMode(false);
            Model.SetSearch(SearchBox.Text.Trim());
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateSearchBoxHints();
        if (string.IsNullOrEmpty(SearchBox.Text) && !string.IsNullOrEmpty(Model.SearchText))
        {
            Model.SetSearch("");
        }
    }

    private void OnThreadRowPointerEntered(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid && grid.FindName("RowHoverPill") is Border pill)
        {
            if (grid.DataContext is ThreadItem item && (item.IsFocused || item.IsPicked))
            {
                pill.Background = ThemeStore.Active.TransparentBrush;
            }
            else
            {
                pill.Background = ThemeStore.Active.HoverFillBrush;
            }
        }
    }

    private void OnThreadRowPointerExited(object sender, PointerRoutedEventArgs e)
    {
        if (sender is Grid grid && grid.FindName("RowHoverPill") is Border pill)
        {
            pill.Background = ThemeStore.Active.TransparentBrush;
        }
    }

    private void OnSortOptionClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuFlyoutItem { Tag: string tag })
        {
            var parts = tag.Split(':');
            if (parts.Length == 2)
            {
                var key = parts[0] switch
                {
                    "sender" => SortKey.Sender,
                    "subject" => SortKey.Subject,
                    _ => SortKey.Date,
                };
                bool reversed = parts[1] == "asc";
                Model.SetSort(new ListSort(key, reversed));
                PersistPrefs();
            }
        }
    }

    private void OnThreadItemClick(object sender, ItemClickEventArgs e)
    {
        if (ComposeControl.IsOpen)
        {
            ComposeControl.SetAside();
        }
        int idx = _source.IndexOf(e.ClickedItem);
        if (idx >= 0)
        {
            _source.ClearPicked();
            SetFocusRow(idx, scrollIntoView: false, autoOpen: true);
            ThreadListView.Focus(FocusState.Programmatic);
        }
    }

    private void OnReaderArchiveClick(object sender, RoutedEventArgs e)
    {
        Model.Act(new ThreadAction.Archive(), "Archived");
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OnReaderTrashClick(object sender, RoutedEventArgs e)
    {
        Model.Act(new ThreadAction.Trash(), "Moved to Trash");
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OnReaderToggleReadClick(object sender, RoutedEventArgs e)
    {
        Model.ToggleRead();
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OnReaderStarClick(object sender, RoutedEventArgs e)
    {
        Model.ToggleStar();
        ThreadListView.Focus(FocusState.Programmatic);
    }

    private void OnReaderReplyClick(object sender, RoutedEventArgs e) => OpenReplyCompose(Model.PrimaryReplyMode);
    private void OnReaderForwardClick(object sender, RoutedEventArgs e) => OpenReplyCompose(ReplyMode.Forward);
    private void OnDraftAsideResumeClick(object sender, RoutedEventArgs e) => ResumeAsideCompose();
    private void OnDraftAsideDiscardClick(object sender, RoutedEventArgs e) => ComposeControl.DiscardActiveOrAside();

    private void OnThreadListGotFocus(object sender, RoutedEventArgs e) => _source.SetListHasKeyboard(true);
    private void OnThreadListLostFocus(object sender, RoutedEventArgs e) => _source.SetListHasKeyboard(false);

    private void OnMailModeClick(object sender, RoutedEventArgs e) => SetCalendarMode(false);

    private void OnCalendarModeClick(object sender, RoutedEventArgs e)
    {
        var meeting = GetMeetingSoon();
        SetCalendarMode(true);
        if (meeting is not null)
        {
            CalendarModeControl.CalendarModel.RevealEvent(
                meeting.EventId,
                new OccurrenceTime.Timed(meeting.Start, meeting.End));
        }
    }

    private void OnComposeButtonClick(object sender, RoutedEventArgs e) => StartNewCompose();
    private void OnToggleDayPanelClick(object sender, RoutedEventArgs e) => ToggleDayPanel();
    private void OnOpenSettingsClick(object sender, RoutedEventArgs e) => OpenSettingsWindow();
    private void OnSyncNowClick(object sender, RoutedEventArgs e) => Model.Core.SyncNow();
    private void OnToastUndoClick(object sender, RoutedEventArgs e) => Model.Undo();
    private void OnToastReviewClick(object sender, RoutedEventArgs e)
    {
        if (Model.CurrentToast?.ReviewDraftId is { } did)
        {
            SetCalendarMode(false);
            ReaderContentHost.Visibility = Visibility.Collapsed;
            ComposeControl.Visibility = Visibility.Visible;
            ComposeControl.OpenDraftById(did);
            ApplyResponsiveLayout(RootGrid.ActualWidth);
            UpdateWorkspaceVisibility();
        }
    }
    private void OnUnsubscribeClick(object sender, RoutedEventArgs e) => _ = Model.UnsubscribeAsync();
    private void OnLoadImagesClick(object sender, RoutedEventArgs e) => Model.LoadImagesForOpenThread();
    private void OnAlwaysLoadImagesClick(object sender, RoutedEventArgs e)
    {
        if (Model.OpenThread is { ImageSender: { Length: > 0 } senderAddr })
        {
            Model.TrustImageSender(senderAddr, trusted: true);
        }
    }

    private void OnReaderRetryClick(object sender, RoutedEventArgs e)
    {
        if (Model.SelectedThreadId is { } tid)
        {
            _ = Model.OpenThreadAsync(tid);
        }
    }

    // MARK: - Scroll Benchmark & Telemetry

    private async Task RunScrollTestAsync()
    {
        var scrollViewer = FindDescendant<ScrollViewer>(ThreadListView);
        if (scrollViewer is null)
        {
            RecordTiming("scroll_test=error_no_scrollviewer");
            return;
        }

        int totalRows = _source.Count;
        const int steps = 200;
        int stride = Math.Max(1, totalRows / steps);
        var times = new List<double>(steps);
        var sw = new Stopwatch();

        for (int s = 0; s < steps; s++)
        {
            int targetRow = Math.Min(totalRows - 1, s * stride);
            sw.Restart();
            scrollViewer.ChangeView(null, targetRow * 40.0, null, disableAnimation: true);
            ThreadListView.UpdateLayout();
            var frameTcs = new TaskCompletionSource<bool>();
            EventHandler<object>? onFrame = null;
            onFrame = (_, _) =>
            {
                CompositionTarget.Rendering -= onFrame;
                frameTcs.TrySetResult(true);
            };
            CompositionTarget.Rendering += onFrame;
            await frameTcs.Task;
            sw.Stop();
            times.Add(sw.Elapsed.TotalMilliseconds);
        }

        times.Sort();
        double Pct(double q) => times[Math.Min(times.Count - 1, (int)Math.Round((times.Count - 1) * q))];
        RecordTiming($"scroll_test rows={totalRows} steps={times.Count} p50_ms={Pct(0.50):F2} p95_ms={Pct(0.95):F2} p99_ms={Pct(0.99):F2} max_ms={times[^1]:F2} pages_fetched={_source.PagesFetched} cached_pages={_source.CachedPageCount}");
        RecordMemorySample("after_scroll_test");
    }

    private static T? FindDescendant<T>(DependencyObject root) where T : DependencyObject
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) return match;
            var nested = FindDescendant<T>(child);
            if (nested is not null) return nested;
        }
        return null;
    }

    private void RecordMemorySample(string label)
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            self.Refresh();
            double appWs = self.WorkingSet64 / (1024.0 * 1024.0);
            double appPriv = self.PrivateMemorySize64 / (1024.0 * 1024.0);
            RecordTiming($"mem_{label} app_ws_mb={appWs:F1} app_private_mb={appPriv:F1} pid={self.Id}");
        }
        catch { }
    }

    private void RecordTiming(string line)
    {
        _timings.Add(line);
        FlushTimings();
    }

    private void FlushTimings()
    {
        var path = LaunchOptions.Current.TimingLogPath;
        if (string.IsNullOrEmpty(path)) return;
        try { File.WriteAllLines(path, _timings); } catch { }
    }

    // MARK: - WebView2 Single-Key & Chord Shortcut Hook

    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int VK_SHIFT = 0x10;
    private const int VK_CONTROL = 0x11;
    private const int VK_MENU = 0x12;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;

    private delegate IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public int cbSize;
        public int flags;
        public IntPtr hwndActive;
        public IntPtr hwndFocus;
        public IntPtr hwndCapture;
        public IntPtr hwndMenuOwner;
        public IntPtr hwndMoveSize;
        public IntPtr hwndCaret;
        public NativeRect rcCaret;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, IntPtr hMod, uint dwThreadId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hhk);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsChild(IntPtr hWndParent, IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr GetModuleHandle(string? lpModuleName);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern short GetAsyncKeyState(int vKey);

    private void InstallWebViewKeyboardHook()
    {
        if (_keyboardHookHandle != IntPtr.Zero) return;
        _keyboardHookProc = OnLowLevelKeyboardProc;
        IntPtr hMod = GetModuleHandle(null);
        _keyboardHookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _keyboardHookProc, hMod, 0);
    }

    private void UninstallWebViewKeyboardHook()
    {
        if (_keyboardHookHandle != IntPtr.Zero)
        {
            UnhookWindowsHookEx(_keyboardHookHandle);
            _keyboardHookHandle = IntPtr.Zero;
        }
        _keyboardHookProc = null;
    }

    private bool IsReaderWebViewFocused()
    {
        if (_mainHwnd == IntPtr.Zero) return false;
        if (GetForegroundWindow() != _mainHwnd) return false;
        if (ReaderWebView.Visibility != Visibility.Visible ||
            ReaderContentHost.Visibility != Visibility.Visible ||
            ComposeControl.IsOpen ||
            _calendarMode ||
            Model.NeedsAccount ||
            OverlayHostGrid.Visibility == Visibility.Visible ||
            RsvpPopoverControl.IsOpen ||
            SearchBox.FocusState != FocusState.Unfocused ||
            FindBox.FocusState != FocusState.Unfocused)
        {
            return false;
        }

        if (RootGrid.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0)
        {
            return false;
        }

        if (ReaderWebView.FocusState != FocusState.Unfocused)
        {
            return true;
        }

        var gui = new GuiThreadInfo { cbSize = Marshal.SizeOf<GuiThreadInfo>() };
        if (!GetGUIThreadInfo(0, ref gui) || gui.hwndFocus == IntPtr.Zero)
        {
            return false;
        }

        IntPtr focused = gui.hwndFocus;
        if (!IsChild(_mainHwnd, focused))
        {
            return false;
        }

        _ = GetWindowThreadProcessId(focused, out uint focusPid);
        if (focusPid != _currentProcessId)
        {
            return true;
        }

        var cls = new StringBuilder(64);
        int len = GetClassName(focused, cls, cls.Capacity);
        if (len > 0 && cls.ToString().StartsWith("Chrome_", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private IntPtr OnLowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
    {
        if (nCode >= 0 && (wParam == (IntPtr)WM_KEYDOWN || wParam == (IntPtr)WM_SYSKEYDOWN))
        {
            try
            {
                if (IsReaderWebViewFocused())
                {
                    int vkCode = Marshal.ReadInt32(lParam);
                    bool win = ((GetAsyncKeyState(VK_LWIN) | GetAsyncKeyState(VK_RWIN)) & 0x8000) != 0;
                    if (win)
                    {
                        return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
                    }
                    bool ctrl = (GetAsyncKeyState(VK_CONTROL) & 0x8000) != 0;
                    bool shift = (GetAsyncKeyState(VK_SHIFT) & 0x8000) != 0;
                    bool alt = (GetAsyncKeyState(VK_MENU) & 0x8000) != 0;

                    if (KeyRouter.TryHandleWebViewKey(
                        (VirtualKey)vkCode,
                        ctrl,
                        shift,
                        alt,
                        allowTabSection: Model.ShowsSections || Model.ShowsSearchScope,
                        out var command))
                    {
                        if (command is { } cmd)
                        {
                            DispatcherQueue.TryEnqueue(() => DispatchWebViewCommand(cmd));
                        }
                        return (IntPtr)1;
                    }
                }
            }
            catch { }
        }
        return CallNextHookEx(_keyboardHookHandle, nCode, wParam, lParam);
    }

    private void DispatchWebViewCommand(MailCommand cmd)
    {
        if (cmd is not (MailCommand.ScrollDown or MailCommand.ScrollUp or MailCommand.ZoomIn or MailCommand.ZoomOut or MailCommand.ZoomReset
            or MailCommand.Search or MailCommand.Find or MailCommand.Compose or MailCommand.NewMessage
            or MailCommand.Reply or MailCommand.AlternateReply or MailCommand.ReplyAll or MailCommand.Forward))
        {
            ThreadListView.Focus(FocusState.Programmatic);
        }
        OnMailCommand(cmd);
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        UninstallWebViewKeyboardHook();
        RootGrid.LayoutUpdated -= OnRootLayoutUpdated;
        ComposeControl.FlushDraftBeforeClose(out _);
        PersistPrefs();
        RecordMemorySample("close");
        FlushTimings();
        _settingsWindow?.Close();
        _updater?.Dispose();
        _powerWatcher?.Dispose();
        Program.UnregisterAppNotifications();
        _reminderScheduler?.Dispose();
        _notifier?.Dispose();
        _tray?.Dispose();
        CalendarModeControl.CalendarModel.Dispose();
        Model.Dispose();
        _reader.CleanupUserData();
    }
}
