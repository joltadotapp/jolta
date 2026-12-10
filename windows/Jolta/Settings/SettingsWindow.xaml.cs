using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Jolta.Calendar;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;

namespace Jolta.Settings;

/// <summary>
/// Graphite-styled WinUI 3 settings window with sidebar navigation across
/// General, Accounts, Calendar, Appearance, AI, and Agents (MCP).
/// All mail, account, calendar, AI, section, snippet, and MCP state delegates to <see cref="Core"/>.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly record struct NavDef(string Id, string Title, string Glyph);

    private static readonly NavDef[] Pages =
    [
        new("general", "General", "\uE713"),
        new("accounts", "Accounts", "\uE77B"),
        new("calendar", "Calendar", "\uE787"),
        new("appearance", "Appearance", "\uE790"),
        new("ai", "AI", "\uE945"),
        new("agents", "Agents (MCP)", "\uE950"),
    ];

    private static readonly (string Name, string Hex)[] CalendarSwatches =
    [
        ("Blue", "#4f6fae"),
        ("Green", "#3f8a5e"),
        ("Sand", "#8a7a5a"),
        ("Plum", "#9a5a8a"),
        ("Coral", "#c0504d"),
        ("Amber", "#d08a2e"),
        ("Teal", "#2e9aa8"),
        ("Indigo", "#7a6fd0"),
    ];

    private static readonly (string ShortLabel, string FullLabel)[] WorkingDayLabels =
    [
        ("Mon", "Monday"),
        ("Tue", "Tuesday"),
        ("Wed", "Wednesday"),
        ("Thu", "Thursday"),
        ("Fri", "Friday"),
        ("Sat", "Saturday"),
        ("Sun", "Sunday"),
    ];

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly Func<OAuthProvider, Task> _onOAuthSignIn;
    private readonly Func<long, Task> _onOAuthSignInAgain;
    private readonly Func<Task> _onAddImap;
    private readonly Func<long, Task>? _onConnectCalendar;
    private readonly Action? _onOpenAwaySheet;

    private string _currentPage = "general";

    // General page state
    private NotifySettings _notifySettings = new(NotifyScope.Important, true, BadgeScope.AllUnread);
    private string? _notifyError;
    private List<MailSender> _senders = [];
    private SenderChoice? _defaultSender;
    private string? _defaultSenderError;
    private List<SectionInfo> _sectionsSaved = [];
    private List<SectionInfo> _sectionsDraft = [];
    private string? _sectionsError;
    private string? _sectionsStatus;
    private List<SnippetInfo> _snippets = [];
    private long? _selectedSnippetId;
    private string _snippetNameDraft = "";
    private string _snippetBodyDraft = "";
    private string? _snippetsError;
    private string? _snippetsStatus;

    // Accounts page state
    private long? _selectedAccountId;
    private AccountSettingsInfo? _accountSettingsSaved;
    private AccountSettingsInfo? _accountSettingsDraft;
    private string _imapPasswordDraft = "";
    private string _smtpPasswordDraft = "";
    private string _signatureDraft = "";
    private string _signatureSaved = "";
    private List<AliasInfo> _aliases = [];
    private string _newAliasAddress = "";
    private string _newAliasName = "";
    private bool _accountBusy;
    private string? _accountError;
    private string? _accountStatus;
    private string? _aliasError;

    // Calendar page state
    private CalendarList _calendarList = new([], []);
    private readonly Dictionary<long, string> _calendarWorkingByAccount = new();
    private readonly Dictionary<long, (string Text, bool IsError)> _calendarAccountMessages = new();
    private string _newLocalCalendarName = "";
    private string _newLocalCalendarColor = CalendarSwatches[0].Hex;
    private (string Text, bool IsError)? _localCalendarStatus;
    private string _subscribeUrlDraft = "";
    private bool _subscribingCalendar;
    private (string Text, bool IsError)? _subscribeStatus;
    private long? _defaultCalendarId;
    private long _defaultEventLengthMinutes = 30;
    private bool _fileResponses;
    private string? _calendarDefaultsError;
    private WorkingHoursInfo? _workingHours;
    private bool _workingHoursCustom;
    private string? _workingHoursError;
    private string _zoomLinkSaved = "";
    private string _zoomLinkDraft = "";
    private string? _zoomLinkError;
    private string? _zoomLinkStatus;
    private List<AwayInfo> _awayAccounts = [];
    private readonly HashSet<long> _turningOffAwayIds = new();
    private (string Text, bool IsError)? _awayStatus;
    private string? _calendarLoadError;

    // AI page state
    private AiSettingsInfo? _aiSettings;
    private List<LocalModelInfo> _localModels = [];
    private string _aiProviderChoice = "off"; // "off" | "local" | "openai" | "anthropic" | "custom"
    private string _aiApiKeyDraft = "";
    private string _aiBaseUrlDraft = "";
    private string _aiModelDraft = "";
    private string? _aiError;
    private string? _aiStatus;
    private uint _aiBackgroundPending;
    private Microsoft.UI.Dispatching.DispatcherQueueTimer? _aiPendingTimer;
    private TextBlock? _aiSortStatusTitleText;

    // Agents (MCP) page state
    private bool _agentsPaused;
    private List<AgentInfo> _agents = [];
    private List<AuditInfo> _auditLog = [];
    private string _newAgentName = "";
    private bool _newAgentRead = true;
    private bool _newAgentOrganize;
    private bool _newAgentDraft = true;
    private string? _issuedToken;
    private string? _issuedAgentName;
    private string? _agentsError;
    private string? _agentsStatus;
    private bool _copiedMcpPath;
    private bool _copiedToken;
    private bool _copiedConfig;

    public SettingsWindow(
        AppModel model,
        ThemeStore themeStore,
        Func<OAuthProvider, Task> onOAuthSignIn,
        Func<long, Task> onOAuthSignInAgain,
        Func<Task> onAddImap,
        string? initialPage = null,
        Func<long, Task>? onConnectCalendar = null,
        Action? onOpenAwaySheet = null)
    {
        _model = model;
        _themeStore = themeStore;
        _onOAuthSignIn = onOAuthSignIn;
        _onOAuthSignInAgain = onOAuthSignInAgain;
        _onAddImap = onAddImap;
        _onConnectCalendar = onConnectCalendar;
        _onOpenAwaySheet = onOpenAwaySheet;

        // Ensure all Omarchy palettes are registered on the UI thread.
        _themeStore.RegisterPalettes(OmarchyPalettes.All);

        InitializeComponent();
        ConfigureWindowChrome();

        _themeStore.Changed += OnThemeChanged;
        _model.AccountsChanged += OnAccountsChanged;
        _model.SyncStateChanged += OnSyncStateChanged;
        _model.CoreEventReceived += OnCoreEventReceived;
        Closed += OnWindowClosed;

        SelectPage(initialPage ?? "general");
        ApplyTheme();
    }

    public void SelectPage(string page)
    {
        _currentPage = NormalizePage(page);
        if (_currentPage != "ai")
        {
            StopAiPendingPolling();
        }
        if (_currentPage == "general") LoadGeneralData();
        else if (_currentPage == "accounts") LoadAccountsData();
        else if (_currentPage == "calendar") LoadCalendarData(checkAway: true);
        else if (_currentPage == "ai") LoadAiData();
        else if (_currentPage == "agents") LoadAgentsData();

        RebuildNav();
        RebuildCurrentPage();
        UpdateAiPendingPolling();
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private static string NormalizePage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page)) return "general";
        return page.Trim().ToLowerInvariant() switch
        {
            "general" or "sections" or "snippets" or "notifications" => "general",
            "accounts" or "account" => "accounts",
            "calendar" or "calendars" or "working-hours" or "away" or "oof" => "calendar",
            "appearance" or "themes" or "theme" => "appearance",
            "ai" or "intelligence" => "ai",
            "agents" or "mcp" or "activity" => "agents",
            _ => "general",
        };
    }

    private void ConfigureWindowChrome()
    {
        Title = "Jolta Settings";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);
        AppWindow.Resize(new SizeInt32(940, 680));
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        StopAiPendingPolling();
        _themeStore.Changed -= OnThemeChanged;
        _model.AccountsChanged -= OnAccountsChanged;
        _model.SyncStateChanged -= OnSyncStateChanged;
        _model.CoreEventReceived -= OnCoreEventReceived;
    }

    private void OnThemeChanged()
    {
        ApplyTheme();
        RebuildNav();
        RebuildCurrentPage();
    }

    private void OnAccountsChanged()
    {
        if (_currentPage == "accounts")
        {
            LoadAccountsData();
            RebuildCurrentPage();
        }
        else if (_currentPage == "calendar")
        {
            LoadCalendarData();
            RebuildCurrentPage();
        }
        else if (_currentPage == "general")
        {
            LoadGeneralData();
            RebuildCurrentPage();
        }
    }

    private void OnSyncStateChanged()
    {
        if (_currentPage is "accounts" or "agents")
        {
            RebuildCurrentPage();
        }
    }

    private void OnCoreEventReceived(CoreEvent ev)
    {
        if (_currentPage == "agents" && ev is CoreEvent.AgentDraft or CoreEvent.ListsChanged)
        {
            LoadAgentsData();
            RebuildCurrentPage();
        }
        else if (_currentPage == "calendar" &&
            ev is CoreEvent.CalendarChanged or CoreEvent.CalendarSynced or CoreEvent.AwayChanged or CoreEvent.CalendarOpFailed)
        {
            LoadCalendarData();
            RebuildCurrentPage();
        }
        else if (_currentPage == "ai" && ev is CoreEvent.ModelChanged)
        {
            try { _localModels = _model.Core.LocalModels().ToList(); } catch { }
            RebuildCurrentPage();
        }
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Escape)
        {
            var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (focused is not TextBox and not PasswordBox and not ComboBox)
            {
                e.Handled = true;
                Close();
            }
        }
    }

    private void ApplyTheme()
    {
        var t = _themeStore.Active;
        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = t.BgBrush;

        SidebarGrid.Background = t.SideBrush;
        SidebarTitleText.Foreground = t.TextBrush;
        SidebarDivider.Background = t.Line2Brush;
        SidebarFooterBorder.BorderBrush = t.Line2Brush;
        SidebarFooterText.Foreground = t.Text3Brush;
        SidebarFooterText.Text = $"Theme: {t.Name}";

        ContentHostGrid.Background = t.BgBrush;
        TitleBarGrid.Background = t.BgBrush;
        TitleBarGrid.BorderBrush = t.Line2Brush;
        BreadcrumbRootText.Foreground = t.Text3Brush;
        BreadcrumbSlashText.Foreground = t.Text3Brush;
        BreadcrumbPageText.Foreground = t.TextBrush;

        var titleBar = AppWindow.TitleBar;
        titleBar.ButtonBackgroundColor = Colors.Transparent;
        titleBar.ButtonInactiveBackgroundColor = Colors.Transparent;
        titleBar.ButtonForegroundColor = t.Text2;
        titleBar.ButtonHoverForegroundColor = t.Text;
        titleBar.ButtonHoverBackgroundColor = t.HoverFill;
    }

    private void RebuildNav()
    {
        var t = _themeStore.Active;
        NavStack.Children.Clear();

        foreach (var item in Pages)
        {
            bool active = item.Id == _currentPage;
            if (active) BreadcrumbPageText.Text = item.Title;

            var grid = new Grid { Height = 32, Padding = new Thickness(0, 0, 10, 0) };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            if (active)
            {
                var caret = new Border
                {
                    Width = 2,
                    Height = 14,
                    CornerRadius = new CornerRadius(1),
                    Background = t.AccentBrush,
                    HorizontalAlignment = HorizontalAlignment.Left,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(2, 0, 0, 0),
                };
                Grid.SetColumn(caret, 0);
                grid.Children.Add(caret);
            }

            var icon = new TextBlock
            {
                Text = item.Glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13,
                Foreground = active ? t.TextBrush : t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
                HorizontalAlignment = HorizontalAlignment.Center,
            };
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);

            var label = new TextBlock
            {
                Text = item.Title,
                FontSize = 12.5,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal,
                Foreground = active ? t.TextBrush : t.Text2Brush,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 0, 0),
            };
            Grid.SetColumn(label, 2);
            grid.Children.Add(label);

            var rowBtn = new Button
            {
                Content = grid,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(2, 0, 0, 0),
                Background = active ? t.FocusFillBrush : t.TransparentBrush,
                BorderThickness = new Thickness(0),
                CornerRadius = new CornerRadius(6),
                Height = 32,
                UseSystemFocusVisuals = false,
                IsTabStop = false,
            };

            Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(rowBtn, item.Title);
            string targetId = item.Id;
            rowBtn.Click += (_, _) => SelectPage(targetId);
            NavStack.Children.Add(rowBtn);
        }
    }

    private void RebuildCurrentPage()
    {
        PageContainer.Children.Clear();
        switch (_currentPage)
        {
            case "general":
                BuildGeneralPage();
                break;
            case "accounts":
                BuildAccountsPage();
                break;
            case "calendar":
                BuildCalendarPage();
                break;
            case "appearance":
                BuildAppearancePage();
                break;
            case "ai":
                BuildAiPage();
                break;
            case "agents":
                BuildAgentsPage();
                break;
        }
    }

    // =========================================================================
    // MARK: - General Page
    // =========================================================================

    private void LoadGeneralData()
    {
        try
        {
            _notifySettings = _model.Core.NotifySettings();
            _notifyError = null;
        }
        catch (Exception ex)
        {
            _notifyError = ex.Message;
        }

        try
        {
            _senders = [.. _model.Core.Senders()];
            _defaultSender = _model.Core.DefaultSender();
            _defaultSenderError = null;
        }
        catch (Exception ex)
        {
            _senders = [];
            _defaultSender = null;
            _defaultSenderError = ex.Message;
        }

        try
        {
            _sectionsSaved = [.. _model.Core.Sections()];
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
        }
        catch (Exception ex)
        {
            _sectionsError = ex.Message;
        }

        try
        {
            _snippets = [.. _model.Core.Snippets()];
            if (_selectedSnippetId is null || !_snippets.Any(s => s.Id == _selectedSnippetId))
            {
                SelectSnippet(_snippets.FirstOrDefault()?.Id);
            }
            else
            {
                var cur = _snippets.First(s => s.Id == _selectedSnippetId);
                _snippetNameDraft = cur.Name;
                _snippetBodyDraft = cur.Body;
            }
            _snippetsError = null;
        }
        catch (Exception ex)
        {
            _snippetsError = ex.Message;
        }
    }

    private void SelectSnippet(long? id)
    {
        _selectedSnippetId = id;
        var found = _snippets.FirstOrDefault(s => s.Id == id);
        _snippetNameDraft = found?.Name ?? "";
        _snippetBodyDraft = found?.Body ?? "";
    }

    private void BuildGeneralPage()
    {
        var t = _themeStore.Active;

        // 1. Notifications
        var notifyRows = new List<UIElement>();

        var scopeCombo = MakeComboBox(
        [
            ("Important mail", NotifyScope.Important),
            ("All new mail", NotifyScope.AllNewMail),
            ("Only VIPs", NotifyScope.Vips),
            ("None", NotifyScope.Nothing),
        ], _notifySettings.Scope, scope => SaveNotifySettings(_notifySettings with { Scope = scope }));
        notifyRows.Add(MakeSettingRow("Notify me about", "Which new inbox mail gets a notification while Jolta runs.", scopeCombo));

        var soundToggle = MakeToggleSwitch(_notifySettings.Sound, on => SaveNotifySettings(_notifySettings with { Sound = on }));
        notifyRows.Add(MakeSettingRow("Play a sound", "At most once a minute. Bundled notifications stay silent.", soundToggle));

        var badgeCombo = MakeComboBox(
        [
            ("All unread", BadgeScope.AllUnread),
            ("Important unread", BadgeScope.ImportantUnread),
            ("None", BadgeScope.Nothing),
        ], _notifySettings.Badge, badge => SaveNotifySettings(_notifySettings with { Badge = badge }));
        notifyRows.Add(MakeSettingRow("Badge count", "Counts unread conversations in your inboxes.", badgeCombo));

        if (!string.IsNullOrEmpty(_notifyError))
        {
            notifyRows.Add(MakeMessageBlock(_notifyError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Notifications",
            notifyRows,
            footer: "Important mail includes VIPs, replies in conversations you wrote in, people you've emailed, and invitations."));

        // 2. Reading (Mark as read delay)
        var markReadCombo = MakeComboBox(
        [
            ("Immediately", MarkReadDelay.Immediate),
            ("After 1 second", MarkReadDelay.AfterOneSecond),
            ("Never", MarkReadDelay.Never),
        ], _model.MarkReadMode, mode =>
        {
            _model.MarkReadMode = mode;
        });

        PageContainer.Children.Add(MakeSection(
            "Reading",
            [MakeSettingRow("Mark as read", "How long a conversation stays open before it counts as read.", markReadCombo)],
            footer: "Replying to or forwarding a conversation always marks it read."));

        // 2b. Writing (New messages from + Default reply)
        var writingRows = new List<UIElement>();
        if (_senders.Count > 1)
        {
            var senderOptions = new List<(string Label, SenderChoice Value)>(_senders.Count);
            foreach (var sender in _senders)
            {
                string label = sender.Alias is not null
                    ? $"{sender.Address} (alias)"
                    : sender.Address;
                senderOptions.Add((label, new SenderChoice(sender.AccountId, sender.Alias)));
            }

            var selectedSender = senderOptions[0].Value;
            if (_defaultSender is { } savedDefault)
            {
                foreach (var opt in senderOptions)
                {
                    if (opt.Value.AccountId == savedDefault.AccountId &&
                        string.Equals(opt.Value.Alias, savedDefault.Alias, StringComparison.OrdinalIgnoreCase))
                    {
                        selectedSender = opt.Value;
                        break;
                    }
                }
            }

            var defaultSenderCombo = MakeComboBox(senderOptions, selectedSender, SaveDefaultSender);
            defaultSenderCombo.MinWidth = 220;
            writingRows.Add(MakeSettingRow(
                "New messages from",
                "In one account's folders, a new message is from that account. In the combined Inbox, Starred and other views that mix accounts, it is from this address.",
                defaultSenderCombo));

            if (!string.IsNullOrEmpty(_defaultSenderError))
            {
                writingRows.Add(MakeMessageBlock(_defaultSenderError, isError: true));
            }
        }

        var defaultReplyCombo = MakeComboBox(
        [
            ("Reply to sender", DefaultReplyMode.Reply),
            ("Reply to all", DefaultReplyMode.ReplyAll),
        ], _model.DefaultReplyMode, mode =>
        {
            _model.DefaultReplyMode = mode;
        });

        writingRows.Add(MakeSettingRow(
            "Default reply",
            "What R, the toolbar Reply button, and notification replies do. Press Shift+R for the other mode.",
            defaultReplyCombo));

        PageContainer.Children.Add(MakeSection("Writing", writingRows));

        // 3. Split-inbox Sections
        var addSectionBtn = MakeSmallButton("Add Section", () =>
        {
            long nextTempId = Math.Min(0, _sectionsDraft.Count > 0 ? _sectionsDraft.Min(s => s.Id) : 0) - 1;
            _sectionsDraft.Add(new SectionInfo(nextTempId, "New section", "from:"));
            _sectionsStatus = null;
            RebuildCurrentPage();
        });

        var sectionRows = new List<UIElement>();
        if (_sectionsDraft.Count == 0)
        {
            sectionRows.Add(MakeInfoRow("No sections", "The inbox shows one list. Add a section to split it into tabs."));
        }
        else
        {
            for (int i = 0; i < _sectionsDraft.Count; i++)
            {
                int idx = i;
                var sec = _sectionsDraft[idx];
                var rowGrid = new Grid { ColumnSpacing = 8 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameBox = MakeTextBox(sec.Name, "Section name");
                nameBox.TextChanged += (_, _) =>
                {
                    _sectionsDraft[idx] = _sectionsDraft[idx] with { Name = nameBox.Text };
                };
                Grid.SetColumn(nameBox, 0);
                rowGrid.Children.Add(nameBox);

                var queryBox = MakeTextBox(sec.Query, "from:, is:vip, is:newsletter…", mono: true);
                queryBox.TextChanged += (_, _) =>
                {
                    _sectionsDraft[idx] = _sectionsDraft[idx] with { Query = queryBox.Text };
                };
                Grid.SetColumn(queryBox, 1);
                rowGrid.Children.Add(queryBox);

                var removeBtn = MakeSmallButton("×", () =>
                {
                    _sectionsDraft.RemoveAt(idx);
                    _sectionsStatus = null;
                    RebuildCurrentPage();
                });
                ToolTipService.SetToolTip(removeBtn, "Remove section");
                Grid.SetColumn(removeBtn, 2);
                rowGrid.Children.Add(removeBtn);

                sectionRows.Add(MakeBlock(rowGrid));
            }
        }

        // Action footer inside sections card
        var secActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        secActions.Children.Add(MakePrimaryButton("Save Sections", SaveSections));
        secActions.Children.Add(MakeSmallButton("Revert", () =>
        {
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
            _sectionsStatus = null;
            RebuildCurrentPage();
        }));
        if (!string.IsNullOrEmpty(_sectionsStatus))
        {
            secActions.Children.Add(new TextBlock
            {
                Text = _sectionsStatus,
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        sectionRows.Add(MakeBlock(secActions));

        if (!string.IsNullOrEmpty(_sectionsError))
        {
            sectionRows.Add(MakeMessageBlock(_sectionsError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Inbox sections",
            sectionRows,
            accessory: addSectionBtn,
            footer: "Queries use the search language: from:, to:, subject:, has:attachment, has:list, is:unread, is:vip, is:newsletter, is:notification, is:invite, is:important."));

        // 4. Snippets
        var addSnippetBtn = MakeSmallButton("New Snippet", AddSnippet);
        var snippetRows = new List<UIElement>();
        if (_snippets.Count == 0)
        {
            snippetRows.Add(MakeInfoRow("No snippets yet", "Reusable text snippets for quick replies and directions."));
        }
        else
        {
            foreach (var snip in _snippets)
            {
                bool selected = snip.Id == _selectedSnippetId;
                var row = new Grid { ColumnSpacing = 10 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

                var title = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(snip.Name) ? "Untitled" : snip.Name,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = t.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(title, 0);
                row.Children.Add(title);

                string preview = OneLinePreview(snip.Body);
                var prev = new TextBlock
                {
                    Text = preview,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetColumn(prev, 1);
                row.Children.Add(prev);

                long sid = snip.Id;
                var pickBtn = new Button
                {
                    Content = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(14, 9, 14, 9),
                    Background = selected ? t.FocusFillBrush : t.TransparentBrush,
                    BorderBrush = selected ? t.AccentBrush : t.TransparentBrush,
                    BorderThickness = new Thickness(selected ? 2 : 0, 0, 0, 0),
                    CornerRadius = new CornerRadius(0),
                };
                pickBtn.Click += (_, _) =>
                {
                    SelectSnippet(sid);
                    _snippetsStatus = null;
                    _snippetsError = null;
                    RebuildCurrentPage();
                };
                snippetRows.Add(pickBtn);
            }
        }

        if (_selectedSnippetId is { } activeSnipId)
        {
            var editorPanel = new StackPanel { Spacing = 10 };

            var nameBox = MakeTextBox(_snippetNameDraft, "Snippet name");
            nameBox.TextChanged += (_, _) => _snippetNameDraft = nameBox.Text;
            editorPanel.Children.Add(MakeLabeledControl("Name", nameBox));

            var bodyBox = MakeMultilineTextBox(_snippetBodyDraft, "Snippet text ({first name}, {name}, {email})", height: 110);
            bodyBox.TextChanged += (_, _) => _snippetBodyDraft = bodyBox.Text;
            editorPanel.Children.Add(MakeLabeledControl("Body", bodyBox));

            var btnRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            btnRow.Children.Add(MakePrimaryButton("Save Snippet", () => SaveSelectedSnippet(activeSnipId)));
            btnRow.Children.Add(MakeDangerButton("Delete Snippet", () => _ = DeleteSelectedSnippetAsync(activeSnipId)));
            if (!string.IsNullOrEmpty(_snippetsStatus))
            {
                btnRow.Children.Add(new TextBlock
                {
                    Text = _snippetsStatus,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            editorPanel.Children.Add(btnRow);

            snippetRows.Add(MakeBlock(editorPanel));
        }

        if (!string.IsNullOrEmpty(_snippetsError))
        {
            snippetRows.Add(MakeMessageBlock(_snippetsError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Snippets",
            snippetRows,
            accessory: addSnippetBtn,
            footer: "{first name}, {name} and {email} fill in from the message's first recipient."));
    }

    private void SaveDefaultSender(SenderChoice choice)
    {
        try
        {
            _model.Core.SetDefaultSender(choice);
            _defaultSender = choice;
            _defaultSenderError = null;
        }
        catch (Exception ex)
        {
            _defaultSenderError = ex.Message;
            RebuildCurrentPage();
        }
    }

    private void SaveNotifySettings(NotifySettings next)
    {
        try
        {
            _model.Core.SetNotifySettings(next);
            _notifySettings = next;
            _notifyError = null;
        }
        catch (Exception ex)
        {
            _notifyError = ex.Message;
            RebuildCurrentPage();
        }
    }

    private void SaveSections()
    {
        try
        {
            _model.Core.SetSections(_sectionsDraft.ToArray());
            _sectionsSaved = [.. _model.Core.Sections()];
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
            _sectionsStatus = "Saved";
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _sectionsError = ex.Message;
            _sectionsStatus = null;
        }
        RebuildCurrentPage();
    }

    private void AddSnippet()
    {
        try
        {
            long id = _model.Core.SaveSnippet(new SnippetInfo(0, "New snippet", ""));
            _snippets = [.. _model.Core.Snippets()];
            SelectSnippet(id);
            _snippetsError = null;
            _snippetsStatus = "Added";
        }
        catch (Exception ex)
        {
            _snippetsError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void SaveSelectedSnippet(long id)
    {
        try
        {
            var updated = new SnippetInfo(id, _snippetNameDraft, _snippetBodyDraft);
            _model.Core.SaveSnippet(updated);
            _snippets = [.. _model.Core.Snippets()];
            SelectSnippet(id);
            _snippetsError = null;
            _snippetsStatus = "Saved";
        }
        catch (Exception ex)
        {
            _snippetsError = ex.Message;
            _snippetsStatus = null;
        }
        RebuildCurrentPage();
    }

    private async Task DeleteSelectedSnippetAsync(long id)
    {
        var snip = _snippets.FirstOrDefault(s => s.Id == id);
        string title = string.IsNullOrWhiteSpace(snip?.Name) ? "Untitled" : snip!.Name;
        if (!await ConfirmAsync(
                $"Delete \"{title}\"?",
                "The snippet is deleted permanently. Messages you already wrote with it keep its text.",
                "Delete Snippet"))
        {
            return;
        }

        try
        {
            _model.Core.DeleteSnippet(id);
            _snippets = [.. _model.Core.Snippets()];
            SelectSnippet(_snippets.FirstOrDefault()?.Id);
            _snippetsError = null;
            _snippetsStatus = null;
        }
        catch (Exception ex)
        {
            _snippetsError = ex.Message;
        }
        RebuildCurrentPage();
    }

    // =========================================================================
    // MARK: - Accounts Page
    // =========================================================================

    private void LoadAccountsData()
    {
        if (_model.Accounts.Count == 0)
        {
            _selectedAccountId = null;
            _accountSettingsSaved = null;
            _accountSettingsDraft = null;
            _aliases = [];
            return;
        }

        if (_selectedAccountId is null || !_model.Accounts.Any(a => a.Id == _selectedAccountId))
        {
            _selectedAccountId = _model.Accounts[0].Id;
        }

        LoadSelectedAccountDetails();
    }

    private void LoadSelectedAccountDetails()
    {
        if (_selectedAccountId is not { } accountId) return;

        try
        {
            var info = _model.Core.AccountSettings(accountId);
            _accountSettingsSaved = info;
            _accountSettingsDraft = info with { };
            _imapPasswordDraft = "";
            _smtpPasswordDraft = "";
            _accountError = null;
        }
        catch (Exception ex)
        {
            _accountSettingsSaved = null;
            _accountSettingsDraft = null;
            _accountError = ex.Message;
        }

        try
        {
            _signatureSaved = _model.Core.Signature(accountId);
            _signatureDraft = _signatureSaved;
        }
        catch
        {
            _signatureSaved = "";
            _signatureDraft = "";
        }

        try
        {
            _aliases = [.. _model.Core.Aliases(accountId)];
            _aliasError = null;
        }
        catch (Exception ex)
        {
            _aliases = [];
            _aliasError = ex.Message;
        }
    }

    private void BuildAccountsPage()
    {
        var t = _themeStore.Active;

        // Add account accessory buttons
        var addBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        addBar.Children.Add(MakeSmallButton("Add Google", () => _ = RunAccountActionAsync(() => _onOAuthSignIn(OAuthProvider.Google)), enabled: !_accountBusy));
        addBar.Children.Add(MakeSmallButton("Add Microsoft", () => _ = RunAccountActionAsync(() => _onOAuthSignIn(OAuthProvider.Microsoft)), enabled: !_accountBusy));
        addBar.Children.Add(MakeSmallButton("Add IMAP…", () => _ = RunAccountActionAsync(_onAddImap), enabled: !_accountBusy));

        var accountRows = new List<UIElement>();
        if (_model.Accounts.Count == 0)
        {
            accountRows.Add(MakeInfoRow("No accounts connected", "Add a Google, Microsoft 365, iCloud, or IMAP account to start syncing mail."));
        }
        else
        {
            foreach (var sec in _model.Accounts)
            {
                bool selected = sec.Id == _selectedAccountId;
                bool syncing = _model.SyncingAccountIds.Contains(sec.Id);
                bool hasErr = _model.SyncErrors.TryGetValue(sec.Id, out var syncErr);

                var rowGrid = new Grid { ColumnSpacing = 12 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var infoStack = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                infoStack.Children.Add(new TextBlock
                {
                    Text = sec.Account.Address,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = t.TextBrush,
                });

                string statusLabel = hasErr ? $"Sync error: {syncErr}" : syncing ? "Syncing…" : "Connected";
                infoStack.Children.Add(new TextBlock
                {
                    Text = $"{sec.Account.Provider} · {statusLabel}",
                    FontSize = 11.5,
                    Foreground = hasErr ? t.WarningTextBrush : t.Text3Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                });
                Grid.SetColumn(infoStack, 0);
                rowGrid.Children.Add(infoStack);

                var rowActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                long aid = sec.Id;
                if (!string.Equals(sec.Account.Kind, "imap", StringComparison.OrdinalIgnoreCase))
                {
                    rowActions.Children.Add(MakeSmallButton("Re-authenticate", () => _ = RunAccountActionAsync(() => _onOAuthSignInAgain(aid)), enabled: !_accountBusy));
                }
                rowActions.Children.Add(MakeDangerButton("Remove…", () => _ = RemoveAccountAsync(sec.Account), enabled: !_accountBusy));
                Grid.SetColumn(rowActions, 1);
                rowGrid.Children.Add(rowActions);

                var selectHost = new Border
                {
                    Child = rowGrid,
                    Padding = new Thickness(14, 10, 14, 10),
                    Background = selected ? t.FocusFillBrush : t.TransparentBrush,
                    BorderBrush = selected ? t.AccentBrush : t.TransparentBrush,
                    BorderThickness = new Thickness(selected ? 2 : 0, 0, 0, 0),
                };
                selectHost.PointerPressed += (_, _) =>
                {
                    if (_selectedAccountId == aid) return;
                    _selectedAccountId = aid;
                    _accountStatus = null;
                    _accountError = null;
                    LoadSelectedAccountDetails();
                    RebuildCurrentPage();
                };
                accountRows.Add(selectHost);
            }
        }

        PageContainer.Children.Add(MakeSection("Accounts", accountRows, accessory: addBar));

        // Selected account settings, signature, and aliases
        var activeSection = _model.Accounts.FirstOrDefault(a => a.Id == _selectedAccountId);
        if (activeSection is null) return;

        bool isImap = string.Equals(activeSection.Account.Kind, "imap", StringComparison.OrdinalIgnoreCase);

        if (_accountSettingsDraft is not null)
        {
            var detailRows = new List<UIElement>();
            detailRows.Add(MakeValueRow("Provider", activeSection.Account.Provider));

            var displayNameBox = MakeTextBox(_accountSettingsDraft.DisplayName, "Sender display name", width: 260);
            displayNameBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { DisplayName = displayNameBox.Text };
            detailRows.Add(MakeSettingRow("Display name", "Shown as the sender of your mail.", displayNameBox));

            if (isImap)
            {
                var addrBox = MakeTextBox(_accountSettingsDraft.Address, "you@example.com", width: 260);
                addrBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { Address = addrBox.Text };
                detailRows.Add(MakeSettingRow("Email address", null, addrBox));

                var imapHostBox = MakeTextBox(_accountSettingsDraft.ImapHost, "imap.example.com", width: 220, mono: true);
                imapHostBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { ImapHost = imapHostBox.Text };
                detailRows.Add(MakeSettingRow("IMAP server", $"Port {_accountSettingsDraft.ImapPort}", imapHostBox));

                var smtpHostBox = MakeTextBox(_accountSettingsDraft.SmtpHost, "smtp.example.com", width: 220, mono: true);
                smtpHostBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { SmtpHost = smtpHostBox.Text };
                detailRows.Add(MakeSettingRow("SMTP server", $"Port {_accountSettingsDraft.SmtpPort}", smtpHostBox));

                var passBox = MakePasswordBox("Unchanged", width: 220);
                passBox.Password = _imapPasswordDraft;
                passBox.PasswordChanged += (_, _) => _imapPasswordDraft = passBox.Password;
                detailRows.Add(MakeSettingRow("Password", "Leave blank to keep stored credential.", passBox));

                var verifyToggle = MakeToggleSwitch(_accountSettingsDraft.VerifyCerts, on =>
                {
                    _accountSettingsDraft = _accountSettingsDraft! with { VerifyCerts = on };
                });
                detailRows.Add(MakeSettingRow("Verify server certificates", "Require valid TLS certificates for IMAP and SMTP.", verifyToggle));
            }
            else
            {
                detailRows.Add(MakeValueRow("Email address", activeSection.Account.Address));
            }

            var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            saveRow.Children.Add(MakePrimaryButton(_accountBusy ? "Saving…" : "Save Account Settings", () => _ = SaveAccountSettingsAsync(activeSection.Id), enabled: !_accountBusy));
            saveRow.Children.Add(MakeSmallButton("Revert", () =>
            {
                if (_accountSettingsSaved is not null) _accountSettingsDraft = _accountSettingsSaved with { };
                _imapPasswordDraft = "";
                _smtpPasswordDraft = "";
                _accountError = null;
                _accountStatus = null;
                RebuildCurrentPage();
            }, enabled: !_accountBusy));
            if (!string.IsNullOrEmpty(_accountStatus))
            {
                saveRow.Children.Add(new TextBlock
                {
                    Text = _accountStatus,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            detailRows.Add(MakeBlock(saveRow));

            if (!string.IsNullOrEmpty(_accountError))
            {
                detailRows.Add(MakeMessageBlock(_accountError, isError: true));
            }

            PageContainer.Children.Add(MakeSection($"Settings · {activeSection.Account.Address}", detailRows));
        }
        else if (!string.IsNullOrEmpty(_accountError))
        {
            PageContainer.Children.Add(MakeSection($"Settings · {activeSection.Account.Address}", [MakeMessageBlock(_accountError, isError: true)]));
        }

        // Signature editor
        var sigStack = new StackPanel { Spacing = 8 };
        var sigBox = MakeMultilineTextBox(_signatureDraft, "Signature added below new messages, replies and forwards.", height: 88);
        sigBox.TextChanged += (_, _) => _signatureDraft = sigBox.Text;
        sigStack.Children.Add(sigBox);

        var sigActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sigActions.Children.Add(MakePrimaryButton("Save Signature", () => SaveSignature(activeSection.Id)));
        if (_signatureDraft != _signatureSaved)
        {
            sigActions.Children.Add(new TextBlock
            {
                Text = "Unsaved edits",
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        sigStack.Children.Add(sigActions);
        PageContainer.Children.Add(MakeSection(
            "Signature",
            [MakeBlock(sigStack)],
            footer: "Added below new messages, replies and forwards from this account."));

        // Aliases (Send mail as)
        var aliasRows = new List<UIElement>();
        foreach (var alias in _aliases)
        {
            var aliasGrid = new Grid { ColumnSpacing = 10 };
            aliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            aliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = string.IsNullOrWhiteSpace(alias.Name) ? alias.Address : $"{alias.Name} <{alias.Address}>",
                FontSize = 12.5,
                Foreground = t.TextBrush,
            });
            left.Children.Add(new TextBlock
            {
                Text = alias.FromProvider ? $"From {activeSection.Account.Provider}" : "Added by you",
                FontSize = 11,
                Foreground = t.Text3Brush,
            });
            Grid.SetColumn(left, 0);
            aliasGrid.Children.Add(left);

            long aliasId = alias.Id;
            var removeBtn = MakeSmallButton("Remove", () => RemoveAlias(aliasId));
            Grid.SetColumn(removeBtn, 1);
            aliasGrid.Children.Add(removeBtn);

            aliasRows.Add(MakeBlock(aliasGrid));
        }

        // Add alias row
        var addAliasGrid = new Grid { ColumnSpacing = 8 };
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var aliasAddrBox = MakeTextBox(_newAliasAddress, "alias@example.com");
        aliasAddrBox.TextChanged += (_, _) => _newAliasAddress = aliasAddrBox.Text;
        Grid.SetColumn(aliasAddrBox, 0);
        addAliasGrid.Children.Add(aliasAddrBox);

        var aliasNameBox = MakeTextBox(_newAliasName, "Name (optional)");
        aliasNameBox.TextChanged += (_, _) => _newAliasName = aliasNameBox.Text;
        Grid.SetColumn(aliasNameBox, 1);
        addAliasGrid.Children.Add(aliasNameBox);

        var addAliasBtn = MakeSmallButton("Add Alias", () => AddAlias(activeSection.Id));
        Grid.SetColumn(addAliasBtn, 2);
        addAliasGrid.Children.Add(addAliasBtn);

        aliasRows.Add(MakeBlock(addAliasGrid));

        if (!string.IsNullOrEmpty(_aliasError))
        {
            aliasRows.Add(MakeMessageBlock(_aliasError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Send mail as (Aliases)",
            aliasRows,
            footer: "Add addresses your provider lets this account send from. Replies use the address a message was sent to."));
    }

    private async Task RunAccountActionAsync(Func<Task> action)
    {
        _accountBusy = true;
        _accountError = null;
        _accountStatus = null;
        RebuildCurrentPage();
        try
        {
            await action();
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _accountError = ex.Message;
        }
        finally
        {
            _accountBusy = false;
            LoadAccountsData();
            RebuildCurrentPage();
        }
    }

    private async Task SaveAccountSettingsAsync(long accountId)
    {
        if (_accountSettingsDraft is null) return;
        _accountBusy = true;
        _accountError = null;
        _accountStatus = null;
        RebuildCurrentPage();

        try
        {
            string? pwd = string.IsNullOrEmpty(_imapPasswordDraft) ? null : _imapPasswordDraft;
            string? smtpPwd = string.IsNullOrEmpty(_smtpPasswordDraft) ? null : _smtpPasswordDraft;
            await _model.Core.SaveAccountSettings(accountId, _accountSettingsDraft, pwd, smtpPwd);
            _accountSettingsSaved = _accountSettingsDraft with { };
            _imapPasswordDraft = "";
            _smtpPasswordDraft = "";
            _accountStatus = "Saved";
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _accountError = ex.Message;
        }
        finally
        {
            _accountBusy = false;
            RebuildCurrentPage();
        }
    }

    private void SaveSignature(long accountId)
    {
        try
        {
            _model.Core.SetSignature(accountId, _signatureDraft);
            _signatureSaved = _signatureDraft;
            _accountError = null;
            _accountStatus = "Signature saved";
        }
        catch (Exception ex)
        {
            _accountError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void AddAlias(long accountId)
    {
        var addr = _newAliasAddress.Trim();
        if (!addr.Contains('@'))
        {
            _aliasError = "Enter a valid email address.";
            RebuildCurrentPage();
            return;
        }

        try
        {
            _model.Core.AddAlias(accountId, addr, _newAliasName.Trim());
            _newAliasAddress = "";
            _newAliasName = "";
            _aliasError = null;
            _aliases = [.. _model.Core.Aliases(accountId)];
        }
        catch (Exception ex)
        {
            _aliasError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void RemoveAlias(long aliasId)
    {
        if (_selectedAccountId is not { } accountId) return;
        try
        {
            _model.Core.RemoveAlias(aliasId);
            _aliasError = null;
            _aliases = [.. _model.Core.Aliases(accountId)];
        }
        catch (Exception ex)
        {
            _aliasError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private async Task RemoveAccountAsync(AccountInfo account)
    {
        if (!await ConfirmAsync(
                $"Remove {account.Address}?",
                "Mail stays on the server. Jolta deletes its local copy and stored credentials for this account.",
                "Remove Account"))
        {
            return;
        }

        try
        {
            _model.Core.RemoveAccount(account.Id);
            _selectedAccountId = null;
            _accountError = null;
            _accountStatus = null;
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _accountError = ex.Message;
        }
        LoadAccountsData();
        RebuildCurrentPage();
    }

    // =========================================================================
    // MARK: - Calendar Page
    // =========================================================================

    private void LoadCalendarData(bool checkAway = false)
    {
        try
        {
            _calendarList = _model.Core.Calendars();
            _calendarLoadError = null;
        }
        catch (Exception ex)
        {
            _calendarList = new([], []);
            _calendarLoadError = FormatCoreError(ex);
        }

        try
        {
            _defaultCalendarId = _model.Core.DefaultCalendar();
            _defaultEventLengthMinutes = _model.Core.DefaultEventLength();
            _fileResponses = _model.Core.FileResponses();
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
        }

        try
        {
            var custom = _model.Core.WorkingHours();
            _workingHoursCustom = custom is not null;
            _workingHours = custom ?? _model.Core.StandardWorkingHours();
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursCustom = false;
            _workingHours = new WorkingHoursInfo([true, true, true, true, true, false, false], 9 * 60, 17 * 60, TimeZoneInfo.Local.Id);
            _workingHoursError = FormatCoreError(ex);
        }

        try
        {
            string savedZoom = _model.Core.ZoomLink() ?? "";
            if (_zoomLinkDraft == _zoomLinkSaved)
            {
                _zoomLinkDraft = savedZoom;
            }
            _zoomLinkSaved = savedZoom;
        }
        catch (Exception ex)
        {
            _zoomLinkError = FormatCoreError(ex);
        }

        try
        {
            _awayAccounts = [.. _model.Core.AwayAccounts()];
        }
        catch (Exception ex)
        {
            _awayAccounts = [];
            _awayStatus = (FormatCoreError(ex), true);
        }

        if (checkAway)
        {
            try { _model.Core.CheckAway(); } catch { }
        }
    }

    private void BuildCalendarPage()
    {
        var t = _themeStore.Active;

        if (!string.IsNullOrEmpty(_calendarLoadError))
        {
            PageContainer.Children.Add(MakeSection("Calendar", [MakeMessageBlock(_calendarLoadError, isError: true)]));
        }

        // 1. Accounts & Calendars
        var accountRows = new List<UIElement>();
        if (_calendarList.Accounts.Length == 0)
        {
            accountRows.Add(MakeInfoRow("No accounts yet", "Add an account in Settings › Accounts, or subscribe to a calendar below."));
        }
        else
        {
            foreach (var acct in _calendarList.Accounts)
            {
                long accountId = acct.Account.Id;
                bool working = _calendarWorkingByAccount.TryGetValue(accountId, out var workingText);
                bool hasMsg = _calendarAccountMessages.TryGetValue(accountId, out var acctMsg);
                string detail = working
                    ? workingText!
                    : hasMsg
                        ? acctMsg.Text
                        : FormatCalendarAccountDetail(acct);
                bool detailErr = !working && hasMsg && acctMsg.IsError;

                var controls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                var captured = acct;
                if (acct.NeedsConsent && !acct.CalendarOn)
                {
                    controls.Children.Add(MakeSmallButton(
                        working ? "Connecting…" : "Connect Calendar",
                        () => _ = SetAccountCalendarEnabledAsync(captured, on: true),
                        enabled: !working));
                }

                var toggle = MakeToggleSwitch(
                    acct.CalendarOn,
                    on =>
                    {
                        if (on == captured.CalendarOn) return;
                        _ = SetAccountCalendarEnabledAsync(captured, on);
                    },
                    enabled: !working);
                controls.Children.Add(toggle);

                accountRows.Add(MakeSettingRow(acct.Account.Address, detail, controls, detailIsError: detailErr));
            }
        }

        PageContainer.Children.Add(MakeSection(
            "Accounts & Calendars",
            accountRows,
            footer: "Calendar is off for every account until you turn it on. Turning it off removes the account's calendars from Jolta; the server keeps them."));

        // Per-account synced calendar lists
        foreach (var acct in _calendarList.Accounts)
        {
            if (!acct.CalendarOn || acct.Calendars.Length == 0) continue;
            var rows = acct.Calendars.Select(BuildCalendarRow).ToList();
            PageContainer.Children.Add(MakeSection(acct.Account.Address, rows));
        }

        // Local calendars + "+ New Local Calendar" form
        var localCalendars = _calendarList.OtherCalendars.Where(c => c.Kind != CalendarKind.Webcal).ToList();
        var localRows = localCalendars.Select(BuildCalendarRow).ToList();
        localRows.Add(BuildNewLocalCalendarRow());
        PageContainer.Children.Add(MakeSection(
            "On this PC only",
            localRows,
            footer: "Events in a calendar on this PC stay here: they don't reach your phone or any server."));

        // 2. Calendar Subscriptions (webcal:// / https://)
        var subscriptions = _calendarList.OtherCalendars.Where(c => c.Kind == CalendarKind.Webcal).ToList();
        var subRows = new List<UIElement>();
        foreach (var sub in subscriptions)
        {
            subRows.Add(BuildCalendarRow(sub));
        }
        subRows.Add(BuildSubscribeCalendarRow());
        PageContainer.Children.Add(MakeSection(
            "Calendar Subscriptions",
            subRows,
            footer: "Subscriptions are read-only. Jolta checks webcal:// and https:// feeds for changes every few hours."));

        // 3. Working Hours & Defaults
        var defaultsRows = new List<UIElement>();
        var writable = _calendarList.Accounts
            .SelectMany(a => a.Calendars)
            .Concat(_calendarList.OtherCalendars)
            .Where(c => c.Writable)
            .ToList();

        var calOptions = new List<(string Label, long Value)>();
        if (_defaultCalendarId is null || !writable.Any(c => c.Id == _defaultCalendarId.Value))
        {
            calOptions.Add(("None", -1L));
        }
        foreach (var c in writable)
        {
            calOptions.Add((c.Name, c.Id));
        }
        long selectedCalId = _defaultCalendarId is { } defId && writable.Any(c => c.Id == defId) ? defId : -1L;
        var defaultCalCombo = MakeComboBox(calOptions, selectedCalId, SetDefaultCalendar);
        defaultCalCombo.IsEnabled = writable.Count > 0;
        defaultsRows.Add(MakeSettingRow(
            "Default calendar",
            "New events and double-clicks are created in this calendar.",
            defaultCalCombo));

        var durationValues = new List<long> { 15, 30, 45, 60, 90, 120 };
        if (_defaultEventLengthMinutes > 0 && !durationValues.Contains(_defaultEventLengthMinutes))
        {
            durationValues.Add(_defaultEventLengthMinutes);
            durationValues.Sort();
        }
        var durationOptions = durationValues
            .Select(m => (FormatEventLengthLabel(m), m))
            .ToList();
        var durationCombo = MakeComboBox(durationOptions, _defaultEventLengthMinutes, SetDefaultEventLength);
        defaultsRows.Add(MakeSettingRow(
            "Default event duration",
            "How long a new event lasts by default.",
            durationCombo));

        var fileResponsesToggle = MakeToggleSwitch(_fileResponses, SetFileResponses);
        defaultsRows.Add(MakeSettingRow(
            "File responses automatically",
            "Replies to your meetings that only say yes, no or maybe go to the archive. Replies with a note stay in the inbox.",
            fileResponsesToggle));

        if (!string.IsNullOrEmpty(_calendarDefaultsError))
        {
            defaultsRows.Add(MakeMessageBlock(_calendarDefaultsError, isError: true));
        }

        if (_workingHours is not null)
        {
            defaultsRows.Add(BuildWorkingHoursBlock(_workingHours));
        }

        PageContainer.Children.Add(MakeSection(
            "Working Hours & Defaults",
            defaultsRows,
            footer: "Find a time and Insert my availability suggest times inside these hours. Until you set them, Jolta uses your Outlook working hours on Microsoft 365, else Monday to Friday, 9:00 to 17:00."));

        // 4. Video Calls
        var videoRows = new List<UIElement>();
        var zoomControls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var zoomBox = MakeTextBox(_zoomLinkDraft, "https://zoom.us/j/…", width: 220, mono: true);
        var zoomSaveBtn = MakeSmallButton(
            "Save",
            SaveZoomLink,
            enabled: !string.Equals(_zoomLinkDraft.Trim(), _zoomLinkSaved, StringComparison.Ordinal));
        zoomBox.TextChanged += (_, _) =>
        {
            _zoomLinkDraft = zoomBox.Text;
            zoomSaveBtn.IsEnabled = !string.Equals(_zoomLinkDraft.Trim(), _zoomLinkSaved, StringComparison.Ordinal);
        };
        zoomBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter)
            {
                e.Handled = true;
                SaveZoomLink();
            }
        };
        zoomControls.Children.Add(zoomBox);
        zoomControls.Children.Add(zoomSaveBtn);
        if (!string.IsNullOrEmpty(_zoomLinkSaved))
        {
            zoomControls.Children.Add(MakeSmallButton("Clear", ClearZoomLink));
        }

        string zoomDetail = !string.IsNullOrEmpty(_zoomLinkError)
            ? _zoomLinkError
            : !string.IsNullOrEmpty(_zoomLinkStatus)
                ? _zoomLinkStatus
                : "Offered as Zoom in Add video call across every calendar.";
        videoRows.Add(MakeSettingRow(
            "Personal Zoom link",
            zoomDetail,
            zoomControls,
            detailIsError: !string.IsNullOrEmpty(_zoomLinkError)));

        videoRows.Add(MakeInfoRow(
            "Automatic meeting links",
            "Google Meet links are generated automatically on Google calendars and Microsoft Teams links on Microsoft 365 calendars when you add a video call."));

        PageContainer.Children.Add(MakeSection(
            "Video Calls",
            videoRows,
            footer: "Zoom suggests your personal link only for people you meet regularly: anyone who has it can join while you're in another meeting on it."));

        // 5. Out of Office
        var awayRows = new List<UIElement>();
        var openAwayBtn = MakeSmallButton("Set Out of Office…", OpenAwaySheet);
        awayRows.Add(MakeSettingRow(
            "Out of office & automatic replies",
            "Set automatic replies on Microsoft 365 and add an out-of-office event across your calendars.",
            openAwayBtn));

        if (_awayAccounts.Count == 0)
        {
            awayRows.Add(MakeInfoRow(
                "No Google or Microsoft 365 accounts",
                "Jolta reads automatic replies from Gmail and Microsoft 365 accounts."));
        }
        else
        {
            foreach (var row in _awayAccounts)
            {
                var captured = row;
                bool turningOff = _turningOffAwayIds.Contains(row.AccountId);

                var rightControls = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 8,
                    VerticalAlignment = VerticalAlignment.Center,
                };

                rightControls.Children.Add(MakeAwayStateBadge(row.State));

                if (row.State is AwayState.CalendarOff)
                {
                    var calAcct = _calendarList.Accounts.FirstOrDefault(a => a.Account.Id == row.AccountId);
                    if (calAcct is not null)
                    {
                        bool acctBusy = _calendarWorkingByAccount.ContainsKey(row.AccountId);
                        rightControls.Children.Add(MakeSmallButton(
                            acctBusy ? "Turning on…" : "Turn On Calendar",
                            () => _ = SetAccountCalendarEnabledAsync(calAcct, on: true),
                            enabled: !acctBusy));
                    }
                }
                else if (!row.Editable)
                {
                    string btnLabel = string.IsNullOrWhiteSpace(row.SettingsTitle) ? "Open Settings" : row.SettingsTitle;
                    rightControls.Children.Add(MakeSmallButton(btnLabel, () => OpenExternalUrl(captured.SettingsUrl)));
                }
                else if (row.State is AwayState.On)
                {
                    rightControls.Children.Add(MakeSmallButton(
                        turningOff ? "Turning off…" : "Turn Off",
                        () => _ = TurnOffAwayAsync(captured),
                        enabled: !turningOff));
                }
                else
                {
                    rightControls.Children.Add(MakeSmallButton("Edit…", OpenAwaySheet));
                }

                awayRows.Add(MakeSettingRow(row.Address, row.Detail, rightControls));
            }
        }

        if (_awayStatus is { } awayMsg)
        {
            awayRows.Add(MakeMessageBlock(awayMsg.Text, isError: awayMsg.IsError));
        }

        PageContainer.Children.Add(MakeSection(
            "Out of Office",
            awayRows,
            footer: "Jolta shows a banner over the mail list while automatic replies are on. On Microsoft 365 it sets and turns them off; Gmail's vacation responder opens in Gmail. Turning out of office off early also ends its events now."));
    }

    private UIElement BuildCalendarRow(CalendarInfo info)
    {
        var t = _themeStore.Active;
        long calId = info.Id;

        var rowGrid = new Grid
        {
            Padding = new Thickness(14, 10, 14, 10),
            ColumnSpacing = 12,
            MinHeight = 46,
        };
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Color swatch picker button
        var swatchBtn = MakeCalendarColorButton(info.Color, includeServerDefault: info.AccountId is not null, hex =>
        {
            RunCalendarMutation(() => _model.Core.SetCalendarColor(calId, hex));
        });
        Grid.SetColumn(swatchBtn, 0);
        rowGrid.Children.Add(swatchBtn);

        // Name + event/sync summary
        var meta = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        meta.Children.Add(new TextBlock
        {
            Text = info.Name,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
        });

        string summary;
        bool hasSyncErr = !string.IsNullOrWhiteSpace(info.SyncError);
        if (hasSyncErr)
        {
            summary = info.SyncError!;
        }
        else
        {
            summary = info.Events == 1 ? "1 event" : $"{info.Events} events";
            if (info.Synced is { } syncedUnix)
            {
                summary += $", synced {FormatTimestamp(syncedUnix)}";
            }
        }

        meta.Children.Add(new TextBlock
        {
            Text = summary,
            FontSize = 11.5,
            Foreground = hasSyncErr ? t.DangerTextBrush : t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        Grid.SetColumn(meta, 1);
        rowGrid.Children.Add(meta);

        // Right-side controls: Send-from (local), Show / Busy / Remind, Remove (local/feed)
        var right = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (info.Kind == CalendarKind.Local && _calendarList.Accounts.Length > 0)
        {
            var accounts = _calendarList.Accounts.Select(a => a.Account).ToList();
            var fromOptions = new List<(string Label, long Value)>();
            if (info.SendFrom is null || !accounts.Any(a => a.Id == info.SendFrom.Value))
            {
                fromOptions.Add(("Invitations from…", -1L));
            }
            foreach (var a in accounts)
            {
                fromOptions.Add((a.Address, a.Id));
            }
            long currentFrom = info.SendFrom is { } sf && accounts.Any(a => a.Id == sf) ? sf : -1L;
            var fromCombo = MakeComboBox(fromOptions, currentFrom, accId =>
            {
                if (accId >= 0)
                {
                    RunCalendarMutation(() => _model.Core.SetSendFrom(calId, accId));
                }
            });
            fromCombo.MinWidth = 140;
            fromCombo.MaxWidth = 180;
            ToolTipService.SetToolTip(fromCombo, "The account Jolta emails this calendar's guests from");
            right.Children.Add(fromCombo);
        }

        right.Children.Add(MakeCompactCheckBox("Show", info.Shown, "Show this calendar and sync it", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarShown(calId, on))));
        right.Children.Add(MakeCompactCheckBox("Busy", info.CountsAsBusy, "Counts as busy: its events block time", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarBusy(calId, on))));
        right.Children.Add(MakeCompactCheckBox("Remind", info.Notify, "Show reminders for this calendar's events", on =>
            RunCalendarMutation(() => _model.Core.SetCalendarNotify(calId, on))));

        if (info.AccountId is null)
        {
            var captured = info;
            var removeBtn = MakeDangerButton("Remove", () => _ = RemoveCalendarAsync(captured));
            ToolTipService.SetToolTip(removeBtn, "Remove this calendar");
            right.Children.Add(removeBtn);
        }

        Grid.SetColumn(right, 2);
        rowGrid.Children.Add(right);
        return rowGrid;
    }

    private UIElement BuildNewLocalCalendarRow()
    {
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var colorBtn = MakeCalendarColorButton(_newLocalCalendarColor, includeServerDefault: false, hex =>
        {
            if (!string.IsNullOrWhiteSpace(hex))
            {
                _newLocalCalendarColor = hex;
                RebuildCurrentPage();
            }
        });
        controls.Children.Add(colorBtn);

        var nameBox = MakeTextBox(_newLocalCalendarName, "Calendar name", width: 170);
        var createBtn = MakeSmallButton(
            "+ New Local Calendar",
            CreateLocalCalendar,
            enabled: !string.IsNullOrWhiteSpace(_newLocalCalendarName));
        nameBox.TextChanged += (_, _) =>
        {
            _newLocalCalendarName = nameBox.Text;
            createBtn.IsEnabled = !string.IsNullOrWhiteSpace(_newLocalCalendarName);
        };
        nameBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && !string.IsNullOrWhiteSpace(_newLocalCalendarName))
            {
                e.Handled = true;
                CreateLocalCalendar();
            }
        };

        controls.Children.Add(nameBox);
        controls.Children.Add(createBtn);

        string detail = _localCalendarStatus?.Text ?? "For private plans, or when you have no calendar account.";
        bool isErr = _localCalendarStatus?.IsError == true;
        return MakeSettingRow("New local calendar", detail, controls, detailIsError: isErr);
    }

    private UIElement BuildSubscribeCalendarRow()
    {
        var controls = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var urlBox = MakeTextBox(_subscribeUrlDraft, "webcal:// or https://…", width: 230, mono: true);
        urlBox.IsEnabled = !_subscribingCalendar;
        var subBtn = MakePrimaryButton(
            _subscribingCalendar ? "Subscribing…" : "Subscribe",
            () => _ = SubscribeCalendarAsync(),
            enabled: !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft));
        urlBox.TextChanged += (_, _) =>
        {
            _subscribeUrlDraft = urlBox.Text;
            subBtn.IsEnabled = !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft);
        };
        urlBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && !_subscribingCalendar && !string.IsNullOrWhiteSpace(_subscribeUrlDraft))
            {
                e.Handled = true;
                _ = SubscribeCalendarAsync();
            }
        };

        controls.Children.Add(urlBox);
        controls.Children.Add(subBtn);

        string detail = _subscribeStatus?.Text ?? "Add a webcal:// or https:// feed from a holiday, team, or sports calendar.";
        bool isErr = _subscribeStatus?.IsError == true;
        return MakeSettingRow("Subscribe to a calendar", detail, controls, detailIsError: isErr);
    }

    private UIElement BuildWorkingHoursBlock(WorkingHoursInfo hours)
    {
        var t = _themeStore.Active;
        var panel = new StackPanel { Spacing = 10 };

        panel.Children.Add(new TextBlock
        {
            Text = "Working days & hours",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        });

        // Working days checkboxes (Mon-Sun)
        var daysRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 12,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (int i = 0; i < WorkingDayLabels.Length; i++)
        {
            int dayIdx = i;
            bool isChecked = dayIdx < hours.Days.Length && hours.Days[dayIdx];
            var cb = MakeCompactCheckBox(
                WorkingDayLabels[dayIdx].ShortLabel,
                isChecked,
                WorkingDayLabels[dayIdx].FullLabel,
                on => ToggleWorkingDay(dayIdx, on));
            daysRow.Children.Add(cb);
        }
        panel.Children.Add(daysRow);

        // Start & End time selectors
        var timesRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = VerticalAlignment.Center,
        };
        timesRow.Children.Add(new TextBlock
        {
            Text = "Start",
            FontSize = 12,
            Foreground = t.Text2Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var startOptions = BuildTimeOfDayOptions(hours.Start, includeEndOfDay: false);
        var startCombo = MakeComboBox(startOptions, hours.Start, startMin =>
        {
            if (_workingHours is null || _workingHours.Start == startMin) return;
            SaveWorkingHours(_workingHours with { Start = startMin });
        });
        startCombo.MinWidth = 104;
        timesRow.Children.Add(startCombo);

        timesRow.Children.Add(new TextBlock
        {
            Text = "to",
            FontSize = 12,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
        });

        var endOptions = BuildTimeOfDayOptions(hours.End, includeEndOfDay: true);
        var endCombo = MakeComboBox(endOptions, hours.End, endMin =>
        {
            if (_workingHours is null || _workingHours.End == endMin) return;
            SaveWorkingHours(_workingHours with { End = endMin });
        });
        endCombo.MinWidth = 104;
        timesRow.Children.Add(endCombo);

        if (_workingHoursCustom)
        {
            timesRow.Children.Add(MakeSmallButton("Use Defaults", ResetWorkingHours));
        }

        panel.Children.Add(timesRow);

        string zoneText = string.IsNullOrWhiteSpace(hours.Zone) ? TimeZoneInfo.Local.Id : hours.Zone;
        string statusLine = !string.IsNullOrEmpty(_workingHoursError)
            ? _workingHoursError
            : _workingHoursCustom
                ? $"Custom working hours in {zoneText}."
                : $"Using defaults in {zoneText}.";
        panel.Children.Add(new TextBlock
        {
            Text = statusLine,
            FontSize = 11.5,
            Foreground = !string.IsNullOrEmpty(_workingHoursError) ? t.DangerTextBrush : t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        return MakeBlock(panel);
    }

    private Button MakeCalendarColorButton(string? currentHex, bool includeServerDefault, Action<string?> onPick)
    {
        var t = _themeStore.Active;
        var swatchRect = new Border
        {
            Width = 12,
            Height = 12,
            CornerRadius = new CornerRadius(3),
            Background = CalendarColorHelper.BarBrush(currentHex, t),
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(0.5),
        };

        var flyout = new MenuFlyout();
        foreach (var (name, hex) in CalendarSwatches)
        {
            string capturedHex = hex;
            var item = new MenuFlyoutItem { Text = $"{name} ({hex})" };
            item.Click += (_, _) => onPick(capturedHex);
            flyout.Items.Add(item);
        }

        if (includeServerDefault)
        {
            flyout.Items.Add(new MenuFlyoutSeparator());
            var resetItem = new MenuFlyoutItem { Text = "The Server's Color" };
            resetItem.Click += (_, _) => onPick(null);
            flyout.Items.Add(resetItem);
        }

        var btn = new Button
        {
            Content = swatchRect,
            Flyout = flyout,
            Width = 26,
            Height = 26,
            Padding = new Thickness(0),
            Background = t.TransparentBrush,
            BorderBrush = t.Line2Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(btn, "Calendar color");
        return btn;
    }

    private CheckBox MakeCompactCheckBox(string label, bool isChecked, string tooltip, Action<bool> onChanged)
    {
        var t = _themeStore.Active;
        var cb = new CheckBox
        {
            Content = label,
            IsChecked = isChecked,
            FontSize = 12,
            Foreground = t.Text2Brush,
            MinWidth = 0,
            MinHeight = 0,
            Padding = new Thickness(6, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
        };
        ToolTipService.SetToolTip(cb, tooltip);
        cb.Checked += (_, _) => onChanged(true);
        cb.Unchecked += (_, _) => onChanged(false);
        return cb;
    }

    private Border MakeAwayStateBadge(AwayState state)
    {
        var t = _themeStore.Active;
        var (text, fg) = state switch
        {
            AwayState.On => ("On", t.WarningTextBrush),
            AwayState.Later => ("Scheduled", t.AccentTextBrush),
            AwayState.CalendarOff => ("Calendar off", t.Text3Brush),
            AwayState.Unknown => ("Unknown", t.Text3Brush),
            _ => ("Off", t.Text3Brush),
        };
        return new Border
        {
            Background = t.KbdBrush,
            CornerRadius = new CornerRadius(4),
            Padding = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = text,
                FontSize = 10.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = fg,
            },
        };
    }

    private async Task SetAccountCalendarEnabledAsync(CalendarAccount account, bool on)
    {
        long id = account.Account.Id;
        if (_calendarWorkingByAccount.ContainsKey(id)) return;

        _calendarAccountMessages.Remove(id);
        _calendarWorkingByAccount[id] = on && account.NeedsConsent
            ? "Continue in your browser…"
            : on
                ? "Finding calendars…"
                : "Turning off…";
        RebuildCurrentPage();

        try
        {
            if (on && account.NeedsConsent)
            {
                if (_onConnectCalendar is not null)
                {
                    await _onConnectCalendar(id);
                }
                else
                {
                    await RunCalendarConsentDirectAsync(id);
                }
                _calendarAccountMessages[id] = ("Calendar is on. Jolta is syncing it.", false);
            }
            else
            {
                await _model.Core.SetCalendarEnabled(id, on);
                if (on)
                {
                    _calendarAccountMessages[id] = ("Calendar is on. Jolta is syncing it.", false);
                }
            }
        }
        catch (Exception ex)
        {
            _calendarAccountMessages[id] = (FormatCoreError(ex), true);
        }
        finally
        {
            _calendarWorkingByAccount.Remove(id);
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private async Task RunCalendarConsentDirectAsync(long accountId)
    {
        SignIn? session = null;
        try
        {
            session = await _model.Core.BeginCalendarConsent(accountId);
            string url = session.Url();
            if (!string.IsNullOrWhiteSpace(url))
            {
                OpenExternalUrl(url);
            }
            _ = await session.Finish();
        }
        finally
        {
            if (session is not null)
            {
                try { session.Dispose(); } catch { }
            }
        }
    }

    private void CreateLocalCalendar()
    {
        string name = _newLocalCalendarName.Trim();
        if (string.IsNullOrEmpty(name)) return;

        try
        {
            var created = _model.Core.NewCalendarHere(name, _newLocalCalendarColor);
            _newLocalCalendarName = "";
            _localCalendarStatus = ($"Created \"{created.Name}\".", false);
        }
        catch (Exception ex)
        {
            _localCalendarStatus = (FormatCoreError(ex), true);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private async Task SubscribeCalendarAsync()
    {
        string url = _subscribeUrlDraft.Trim();
        if (string.IsNullOrEmpty(url) || _subscribingCalendar) return;

        _subscribingCalendar = true;
        _subscribeStatus = null;
        RebuildCurrentPage();

        try
        {
            var info = await _model.Core.SubscribeCalendar(url);
            if (!string.IsNullOrWhiteSpace(info.SyncError))
            {
                _subscribeStatus = ($"Added {info.Name}, but the first download failed: {info.SyncError}", true);
            }
            else
            {
                string eventsLabel = info.Events == 1 ? "1 event" : $"{info.Events} events";
                _subscribeStatus = ($"Added {info.Name} with {eventsLabel}.", false);
            }
            _subscribeUrlDraft = "";
        }
        catch (Exception ex)
        {
            _subscribeStatus = (FormatCoreError(ex), true);
        }
        finally
        {
            _subscribingCalendar = false;
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private async Task RemoveCalendarAsync(CalendarInfo info)
    {
        string message = info.Kind == CalendarKind.Local
            ? "Its events are deleted. They exist only on this PC, so this can't be undone."
            : "Its events leave Jolta. You can subscribe again later.";
        if (!await ConfirmAsync($"Remove {info.Name}?", message, "Remove"))
        {
            return;
        }

        try
        {
            _model.Core.RemoveCalendar(info.Id);
            if (info.Kind == CalendarKind.Webcal) _subscribeStatus = null;
            else _localCalendarStatus = null;
        }
        catch (Exception ex)
        {
            string err = FormatCoreError(ex);
            if (info.Kind == CalendarKind.Webcal) _subscribeStatus = (err, true);
            else _localCalendarStatus = (err, true);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private void RunCalendarMutation(Action action)
    {
        try
        {
            action();
            _calendarLoadError = null;
        }
        catch (Exception ex)
        {
            _calendarLoadError = FormatCoreError(ex);
        }

        LoadCalendarData();
        RebuildCurrentPage();
    }

    private void SetDefaultCalendar(long calendarId)
    {
        if (calendarId < 0) return;
        try
        {
            _model.Core.SetDefaultCalendar(calendarId);
            _defaultCalendarId = calendarId;
            _calendarDefaultsError = null;
            LoadCalendarData();
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void SetDefaultEventLength(long minutes)
    {
        try
        {
            _model.Core.SetDefaultEventLength(minutes);
            _defaultEventLengthMinutes = minutes;
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void SetFileResponses(bool on)
    {
        try
        {
            _model.Core.SetFileResponses(on);
            _fileResponses = on;
            _calendarDefaultsError = null;
        }
        catch (Exception ex)
        {
            _calendarDefaultsError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void ToggleWorkingDay(int dayIndex, bool enabled)
    {
        if (_workingHours is null || dayIndex < 0 || dayIndex >= 7) return;
        var days = new bool[7];
        for (int i = 0; i < 7; i++)
        {
            days[i] = i < _workingHours.Days.Length && _workingHours.Days[i];
        }
        if (days[dayIndex] == enabled) return;
        days[dayIndex] = enabled;
        SaveWorkingHours(_workingHours with { Days = days });
    }

    private void SaveWorkingHours(WorkingHoursInfo next)
    {
        try
        {
            _model.Core.SetWorkingHours(next);
            _workingHours = next;
            _workingHoursCustom = true;
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void ResetWorkingHours()
    {
        try
        {
            _model.Core.SetWorkingHours(null);
            _workingHoursCustom = false;
            _workingHours = _model.Core.StandardWorkingHours();
            _workingHoursError = null;
        }
        catch (Exception ex)
        {
            _workingHoursError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void SaveZoomLink()
    {
        string typed = _zoomLinkDraft.Trim();
        try
        {
            _model.Core.SetZoomLink(string.IsNullOrEmpty(typed) ? null : typed);
            _zoomLinkSaved = _model.Core.ZoomLink() ?? "";
            _zoomLinkDraft = _zoomLinkSaved;
            _zoomLinkError = null;
            _zoomLinkStatus = string.IsNullOrEmpty(_zoomLinkSaved) ? "Zoom link cleared." : "Saved.";
        }
        catch (Exception ex)
        {
            _zoomLinkError = FormatCoreError(ex);
            _zoomLinkStatus = null;
        }
        RebuildCurrentPage();
    }

    private void ClearZoomLink()
    {
        _zoomLinkDraft = "";
        SaveZoomLink();
    }

    private void OpenAwaySheet()
    {
        if (_onOpenAwaySheet is not null)
        {
            _onOpenAwaySheet.Invoke();
            return;
        }
        _model.ShowToast("Open Out of Office from the main window or command palette.");
    }

    private async Task TurnOffAwayAsync(AwayInfo info)
    {
        if (!_turningOffAwayIds.Add(info.AccountId)) return;
        _awayStatus = null;
        RebuildCurrentPage();

        try
        {
            string toast = await _model.Core.TurnOffAway(info.AccountId);
            if (!string.IsNullOrWhiteSpace(toast))
            {
                _awayStatus = (toast, false);
            }
        }
        catch (Exception ex)
        {
            _awayStatus = (FormatCoreError(ex), true);
        }
        finally
        {
            _turningOffAwayIds.Remove(info.AccountId);
            LoadCalendarData();
            RebuildCurrentPage();
        }
    }

    private static string FormatCalendarAccountDetail(CalendarAccount acct)
    {
        if (acct.CalendarOn)
        {
            int shown = acct.Calendars.Count(c => c.Shown);
            return $"{acct.Account.Provider}. {shown} of {acct.Calendars.Length} calendars shown.";
        }
        if (acct.NeedsConsent)
        {
            string vendor = string.Equals(acct.Account.Kind, "gmail", StringComparison.OrdinalIgnoreCase)
                ? "Google"
                : "Microsoft";
            return $"{acct.Account.Provider}. Turning it on asks {vendor} for calendar access in your browser.";
        }
        return $"{acct.Account.Provider}. Uses the account's password for CalDAV.";
    }

    private static string FormatEventLengthLabel(long minutes) => minutes switch
    {
        60 => "1 hour",
        90 => "1.5 hours",
        120 => "2 hours",
        _ => $"{minutes} minutes",
    };

    private static List<(string Label, uint Value)> BuildTimeOfDayOptions(uint currentMinutes, bool includeEndOfDay)
    {
        var values = new List<uint>();
        uint max = includeEndOfDay ? 24u * 60u : 23u * 60u + 30u;
        for (uint m = 0; m <= max; m += 30)
        {
            values.Add(m);
        }
        if (currentMinutes <= 24u * 60u && !values.Contains(currentMinutes))
        {
            values.Add(currentMinutes);
            values.Sort();
        }
        return values.Select(m => ($"{m / 60:00}:{m % 60:00}", m)).ToList();
    }

    private static string FormatCoreError(Exception ex) => ex switch
    {
        CoreException.SignIn s => s.message,
        CoreException.Failed f => f.message,
        CoreException.Query q => q.message,
        CoreException.NotFound n => n.message,
        _ => ex.Message,
    };

    private static void OpenExternalUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return;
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

    // =========================================================================
    // MARK: - Appearance Page
    // =========================================================================

    private void BuildAppearancePage()
    {
        var t = _themeStore.Active;

        // 1. Theme mode (System / Dark / Light)
        var modeGrid = new Grid { ColumnSpacing = 8 };
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        modeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var modes = new (ThemeModePreference Pref, string Title, string Detail)[]
        {
            (ThemeModePreference.System, "System", "Match Windows light or dark"),
            (ThemeModePreference.Dark, "Dark", "Always use dark palette"),
            (ThemeModePreference.Light, "Light", "Always use light palette"),
        };

        for (int i = 0; i < modes.Length; i++)
        {
            var m = modes[i];
            var card = MakeChoiceCard(
                m.Title,
                m.Detail,
                selected: _themeStore.Preference == m.Pref,
                onClick: () => _themeStore.SetPreference(m.Pref));
            Grid.SetColumn(card, i);
            modeGrid.Children.Add(card);
        }

        PageContainer.Children.Add(MakeSection(
            "Mode",
            [MakeBlock(modeGrid)],
            footer: $"Active theme: {t.Name} ({(t.IsDark ? "Dark" : "Light")})."));

        // 2. Graphite + Omarchy Theme Palette Grid
        var paletteGrid = BuildPaletteGrid(_themeStore.AllPalettes);
        PageContainer.Children.Add(MakeSection(
            "Themes",
            [MakeBlock(paletteGrid)],
            footer: "Graphite and curated Omarchy palettes, settled for WCAG contrast across every surface."));

        // 3. Text Size
        var sizeGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 4; i++) sizeGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var sizes = new (ReadingSize Size, string Title, string Detail)[]
        {
            (ReadingSize.Small, "Small", "92%"),
            (ReadingSize.Standard, "Standard", "100%"),
            (ReadingSize.Large, "Large", "112%"),
            (ReadingSize.Larger, "Larger", "124%"),
        };

        for (int i = 0; i < sizes.Length; i++)
        {
            var s = sizes[i];
            var card = MakeChoiceCard(
                s.Title,
                s.Detail,
                selected: _themeStore.TextSize == s.Size,
                onClick: () => _themeStore.SetTextSize(s.Size));
            Grid.SetColumn(card, i);
            sizeGrid.Children.Add(card);
        }

        double previewPx = Math.Round(13.5 * ThemeStore.ScaleFactor(_themeStore.TextSize), 1);
        var previewText = new TextBlock
        {
            Text = "The quick brown fox jumps over the lazy dog. 09:42 · Inbox",
            FontSize = previewPx,
            Foreground = t.Text2Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        };

        PageContainer.Children.Add(MakeSection(
            "Text size",
            [MakeBlock(sizeGrid), MakeBlock(previewText)],
            footer: "Adjusts reading scale in conversations. Use Ctrl+ and Ctrl- to zoom an open conversation."));
    }

    private UIElement BuildPaletteGrid(IReadOnlyList<GraphiteTheme> palettes)
    {
        var t = _themeStore.Active;
        const int cols = 3;
        var grid = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        for (int c = 0; c < cols; c++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        }

        int rows = (palettes.Count + cols - 1) / cols;
        for (int r = 0; r < rows; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        for (int i = 0; i < palettes.Count; i++)
        {
            var palette = palettes[i];
            bool active = palette.Id == t.Id;

            var tileContent = new StackPanel { Spacing = 7 };

            // Color swatch bar (Side, Bg, Raise, Text, Accent)
            var swatchRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
            foreach (var swatchBrush in new[] { palette.SideBrush, palette.BgBrush, palette.RaiseBrush, palette.TextBrush, palette.AccentBrush })
            {
                swatchRow.Children.Add(new Ellipse
                {
                    Width = 12,
                    Height = 12,
                    Fill = swatchBrush,
                    Stroke = palette.LineBrush,
                    StrokeThickness = 1,
                });
            }
            tileContent.Children.Add(swatchRow);

            var labelRow = new Grid();
            labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            labelRow.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var nameText = new TextBlock
            {
                Text = palette.Name,
                FontSize = 12,
                FontWeight = active ? FontWeights.SemiBold : FontWeights.Medium,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            Grid.SetColumn(nameText, 0);
            labelRow.Children.Add(nameText);

            var modeTag = new TextBlock
            {
                Text = palette.IsDark ? "Dark" : "Light",
                FontSize = 10.5,
                Foreground = active ? t.AccentTextBrush : t.Text3Brush,
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(modeTag, 1);
            labelRow.Children.Add(modeTag);

            tileContent.Children.Add(labelRow);

            var pRef = palette;
            var btn = new Button
            {
                Content = tileContent,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(10, 9, 10, 9),
                Background = active ? t.FocusFillBrush : t.BgBrush,
                BorderBrush = active ? t.AccentBrush : t.LineBrush,
                BorderThickness = new Thickness(active ? 1.5 : 1),
                CornerRadius = new CornerRadius(7),
            };
            btn.Click += (_, _) => _themeStore.PickPalette(pRef);

            Grid.SetRow(btn, i / cols);
            Grid.SetColumn(btn, i % cols);
            grid.Children.Add(btn);
        }

        return grid;
    }

    // =========================================================================
    // MARK: - AI Page
    // =========================================================================

    private void LoadAiData()
    {
        try
        {
            _aiSettings = _model.Core.AiSettings();
            _localModels = _model.Core.LocalModels().ToList();
            _aiBackgroundPending = ReadAiBackgroundPending();
            _aiError = null;
            SyncAiDraftFromSettings();
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
    }

    private void SyncAiDraftFromSettings()
    {
        if (_aiSettings is null) return;
        _aiApiKeyDraft = "";
        if (_aiSettings.Provider is null)
        {
            _aiProviderChoice = "off";
            _aiBaseUrlDraft = "";
            _aiModelDraft = "";
        }
        else if (_aiSettings.Provider == AiProvider.Local)
        {
            _aiProviderChoice = "local";
            _aiBaseUrlDraft = "";
            _aiModelDraft = _aiSettings.LocalModel;
        }
        else if (_aiSettings.Provider == AiProvider.Anthropic)
        {
            _aiProviderChoice = "anthropic";
            _aiBaseUrlDraft = _aiSettings.AnthropicUrl;
            _aiModelDraft = _aiSettings.AnthropicModel;
        }
        else if (_aiSettings.Provider == AiProvider.OpenAi && !string.IsNullOrWhiteSpace(_aiSettings.OpenaiUrl))
        {
            _aiProviderChoice = "custom";
            _aiBaseUrlDraft = _aiSettings.OpenaiUrl;
            _aiModelDraft = _aiSettings.OpenaiModel;
        }
        else
        {
            _aiProviderChoice = "openai";
            _aiBaseUrlDraft = _aiSettings.OpenaiUrl;
            _aiModelDraft = _aiSettings.OpenaiModel;
        }
    }

    private void BuildAiPage()
    {
        var t = _themeStore.Active;

        // 1. Provider selector (Off / On this PC / OpenAI / Anthropic / Custom)
        var providerGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 5; i++) providerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var providers = new (string Key, string Title, string Detail)[]
        {
            ("off", "Off", "No AI calls"),
            ("local", "On this PC", "Private and free"),
            ("openai", "OpenAI", "Your API key"),
            ("anthropic", "Anthropic", "Your API key"),
            ("custom", "Custom", "Compatible API"),
        };

        for (int i = 0; i < providers.Length; i++)
        {
            var p = providers[i];
            var card = MakeChoiceCard(
                p.Title,
                p.Detail,
                selected: _aiProviderChoice == p.Key,
                onClick: () => PickAiProvider(p.Key));
            card.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetColumn(card, i);
            providerGrid.Children.Add(card);
        }

        string providerFooter = _aiProviderChoice switch
        {
            "off" => "AI is off. Jolta never sends mail to any model until you choose a provider.",
            "local" => "Runs on this PC via jolta-ai. Nothing you read or write leaves your device.",
            "openai" => "Jolta sends only the conversation you summarize, sort, or draft directly to OpenAI under your API key.",
            "anthropic" => "Jolta sends only the conversation you summarize, sort, or draft directly to Anthropic under your API key.",
            _ => "Connect an OpenAI-compatible endpoint such as Ollama, LM Studio, or an internal proxy.",
        };

        PageContainer.Children.Add(MakeSection("Provider", [MakeBlock(providerGrid)], footer: providerFooter));

        // 2a. Local Gemma 4 models section ("On this PC")
        if (_aiProviderChoice == "local" && _aiSettings is not null)
        {
            var modelRows = new List<UIElement>();
            for (int idx = 0; idx < _localModels.Count; idx++)
            {
                var m = _localModels[idx];
                bool chosen = string.Equals(_aiSettings.LocalModel, m.Id, StringComparison.OrdinalIgnoreCase)
                    || (string.IsNullOrEmpty(_aiSettings.LocalModel) && idx == 0);

                var rowGrid = new Grid { ColumnSpacing = 12 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var radioBtn = new Button
                {
                    Content = new TextBlock
                    {
                        Text = chosen ? "\uECCB" : "\uECCA",
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 15,
                        Foreground = chosen ? t.AccentBrush : t.Text3Brush,
                    },
                    Background = t.TransparentBrush,
                    BorderThickness = new Thickness(0),
                    Padding = new Thickness(2),
                    VerticalAlignment = VerticalAlignment.Center,
                    UseSystemFocusVisuals = false,
                    IsTabStop = false,
                };
                string modelId = m.Id;
                radioBtn.Click += (_, _) => SelectLocalModel(modelId);
                Grid.SetColumn(radioBtn, 0);
                rowGrid.Children.Add(radioBtn);

                var infoStack = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                titleRow.Children.Add(new TextBlock
                {
                    Text = m.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
                    Foreground = t.TextBrush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
                if (idx == 0)
                {
                    titleRow.Children.Add(new Border
                    {
                        Background = t.FocusFillBrush,
                        CornerRadius = new CornerRadius(9),
                        Padding = new Thickness(7, 1, 7, 1),
                        VerticalAlignment = VerticalAlignment.Center,
                        Child = new TextBlock
                        {
                            Text = "Recommended",
                            FontSize = 10.5,
                            FontWeight = FontWeights.Medium,
                            Foreground = t.Text2Brush,
                        },
                    });
                }
                infoStack.Children.Add(titleRow);

                infoStack.Children.Add(new TextBlock
                {
                    Text = m.Detail,
                    FontSize = 12,
                    Foreground = t.Text2Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                });

                bool isErrorState = m.State is ModelState.Failed;
                infoStack.Children.Add(new TextBlock
                {
                    Text = FormatLocalModelState(m),
                    FontSize = 11.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = isErrorState ? t.DangerTextBrush : t.Text3Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                });

                if (m.State is ModelState.Downloading dl && m.Size > 0)
                {
                    var progress = new ProgressBar
                    {
                        Minimum = 0,
                        Maximum = m.Size,
                        Value = Math.Min(dl.Done, m.Size),
                        MaxWidth = 340,
                        HorizontalAlignment = HorizontalAlignment.Left,
                        Margin = new Thickness(0, 4, 0, 0),
                    };
                    infoStack.Children.Add(progress);
                }

                Grid.SetColumn(infoStack, 1);
                rowGrid.Children.Add(infoStack);

                var actionPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 6,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                switch (m.State)
                {
                    case ModelState.NotDownloaded:
                    case ModelState.Failed:
                        actionPanel.Children.Add(MakePrimaryButton("Download", () => StartLocalModelDownload(modelId)));
                        break;
                    case ModelState.Paused:
                        actionPanel.Children.Add(MakePrimaryButton("Resume", () => StartLocalModelDownload(modelId)));
                        actionPanel.Children.Add(MakeSmallButton("Cancel", () => RemoveLocalModel(modelId)));
                        break;
                    case ModelState.Downloading:
                        actionPanel.Children.Add(MakeSmallButton("Pause", () => PauseLocalModelDownload(modelId)));
                        break;
                    case ModelState.Verifying:
                        actionPanel.Children.Add(new ProgressRing { Width = 18, Height = 18, IsActive = true });
                        break;
                    case ModelState.Ready:
                        actionPanel.Children.Add(MakeSmallButton("Remove", () => RemoveLocalModel(modelId)));
                        break;
                }
                Grid.SetColumn(actionPanel, 2);
                rowGrid.Children.Add(actionPanel);

                modelRows.Add(MakeBlock(rowGrid));
            }

            if (!string.IsNullOrEmpty(_aiError))
            {
                modelRows.Add(MakeMessageBlock(_aiError, isError: true));
            }

            PageContainer.Children.Add(MakeSection(
                "Model on this PC",
                modelRows,
                footer: "Models download from Hugging Face and are SHA-256 verified before first use. A model stays loaded for 5 minutes after last use, then frees its memory."));
        }
        // 2b. Remote provider credentials & model configuration
        else if (_aiProviderChoice != "off" && _aiSettings is not null)
        {
            var coreProvider = _aiProviderChoice == "anthropic" ? AiProvider.Anthropic : AiProvider.OpenAi;
            bool keySaved = coreProvider == AiProvider.Anthropic ? _aiSettings.AnthropicKeySaved : _aiSettings.OpenaiKeySaved;
            string defaultUrl = "";
            try { defaultUrl = _model.Core.AiDefaultUrl(coreProvider); } catch { }

            var configRows = new List<UIElement>();

            // API key row
            var keyPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var keyBox = MakePasswordBox(keySaved ? "•••••••• (saved — type to replace)" : (coreProvider == AiProvider.Anthropic ? "sk-ant-…" : "sk-…"), width: 240);
            keyBox.Password = _aiApiKeyDraft;
            keyBox.PasswordChanged += (_, _) => _aiApiKeyDraft = keyBox.Password;
            keyPanel.Children.Add(keyBox);
            if (keySaved)
            {
                keyPanel.Children.Add(MakeSmallButton("Remove Key", () => RemoveAiKey(coreProvider)));
            }
            string keyDetail = keySaved
                ? "An API key is saved in Windows Credential Manager. Enter a new key to replace it."
                : _aiProviderChoice == "custom"
                    ? "Optional for local servers (e.g. Ollama). Jolta never sends keys over plain http."
                    : "Stored locally in Windows Credential Manager.";
            configRows.Add(MakeSettingRow("API key", keyDetail, keyPanel));

            // Base URL row
            var urlBox = MakeTextBox(
                _aiBaseUrlDraft,
                _aiProviderChoice == "custom" ? "http://localhost:11434/v1" : defaultUrl,
                width: 260,
                mono: true);
            urlBox.TextChanged += (_, _) => _aiBaseUrlDraft = urlBox.Text;
            configRows.Add(MakeSettingRow(
                "Base URL",
                _aiProviderChoice == "custom" ? "Endpoint base URL for your compatible server." : "Leave blank to use the default provider URL.",
                urlBox));

            // Model row
            var modelBox = MakeTextBox(
                _aiModelDraft,
                coreProvider == AiProvider.Anthropic ? "claude-haiku-4-5" : "gpt-4o-mini",
                width: 260,
                mono: true);
            modelBox.TextChanged += (_, _) => _aiModelDraft = modelBox.Text;
            configRows.Add(MakeSettingRow("Model", "Model identifier to use for summaries, sorting, and drafts.", modelBox));

            // Save button row
            var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            saveRow.Children.Add(MakePrimaryButton("Save AI Settings", SaveAiSettings));
            if (!string.IsNullOrEmpty(_aiStatus))
            {
                saveRow.Children.Add(new TextBlock
                {
                    Text = _aiStatus,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            configRows.Add(MakeBlock(saveRow));

            if (!string.IsNullOrEmpty(_aiError))
            {
                configRows.Add(MakeMessageBlock(_aiError, isError: true));
            }

            string sectionTitle = _aiProviderChoice switch
            {
                "openai" => "OpenAI account",
                "anthropic" => "Anthropic account",
                _ => "Custom endpoint",
            };
            PageContainer.Children.Add(MakeSection(sectionTitle, configRows));
        }

        // 3. AI Features (Auto-sorting + live status / Needs reply section + Auto-summary + Write with AI)
        bool aiEnabled = _aiSettings?.Provider is not null && _aiProviderChoice != "off";
        bool sortsMail = _aiSettings?.SortsMail == true;
        var sortToggle = MakeToggleSwitch(sortsMail, on => ToggleAiSort(on), enabled: aiEnabled);
        var summaryToggle = MakeToggleSwitch(_aiSettings?.AutoSummary ?? false, on => ToggleAiSummary(on), enabled: aiEnabled);

        var featureRows = new List<UIElement>
        {
            MakeSettingRow(
                "Sort new mail",
                "Marks conversations waiting for your reply and files new mail by category for search and sections.",
                sortToggle),
        };

        _aiSortStatusTitleText = null;
        if (sortsMail)
        {
            _aiBackgroundPending = ReadAiBackgroundPending();
            SectionInfo[] currentSections;
            try
            {
                currentSections = _model.Core.Sections();
            }
            catch
            {
                currentSections = [];
            }

            bool hasNeedsReplySection = currentSections.Any(s =>
                s.Query.Contains("is:needs-reply", StringComparison.OrdinalIgnoreCase));

            featureRows.Add(MakeAiSortStatusRow(
                FormatAiSortStatusTitle(_aiBackgroundPending),
                hasNeedsReplySection
                    ? "Your inbox has a Needs reply section."
                    : "A section above the inbox with only the conversations that wait for you.",
                hasNeedsReplySection ? null : MakeSmallButton("Add Section", AddNeedsReplySection)));
        }

        featureRows.Add(MakeSettingRow(
            "Summarize long conversations as they open",
            "Automatically summarizes threads with three or more messages or one long message.",
            summaryToggle));

        var writeShortcutCap = new Border
        {
            Background = t.KbdBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 3, 8, 3),
            Child = new TextBlock
            {
                Text = "Ctrl+J",
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text2Brush,
            },
        };
        featureRows.Add(MakeSettingRow(
            "Write with AI",
            "Press Ctrl+J while writing and say what the message should say, or jot rough notes in the message first.",
            writeShortcutCap));

        PageContainer.Children.Add(MakeSection(
            "Features",
            featureRows,
            footer: aiEnabled ? null : "Choose a provider above to enable automatic sorting and summaries."));

        UpdateAiPendingPolling();
    }

    private void PickAiProvider(string choice)
    {
        _aiProviderChoice = choice;
        _aiError = null;
        _aiStatus = null;
        _aiApiKeyDraft = "";

        if (_aiSettings is null)
        {
            RebuildCurrentPage();
            return;
        }

        if (choice == "off")
        {
            try
            {
                var updated = _aiSettings with { Provider = null, SortMail = null };
                _model.Core.SetAiSettings(updated);
                _aiSettings = _model.Core.AiSettings();
                _aiStatus = "AI turned off";
            }
            catch (Exception ex)
            {
                _aiError = ex.Message;
            }
        }
        else if (choice == "local")
        {
            try
            {
                var updated = _aiSettings with { Provider = AiProvider.Local, SortMail = null };
                _model.Core.SetAiSettings(updated);
                _aiSettings = _model.Core.AiSettings();
                _localModels = _model.Core.LocalModels().ToList();
            }
            catch (Exception ex)
            {
                _aiError = ex.Message;
            }
        }
        else if (choice == "openai")
        {
            _aiBaseUrlDraft = "";
            _aiModelDraft = _aiSettings.OpenaiModel;
        }
        else if (choice == "anthropic")
        {
            _aiBaseUrlDraft = _aiSettings.AnthropicUrl;
            _aiModelDraft = _aiSettings.AnthropicModel;
        }
        else
        {
            _aiBaseUrlDraft = string.IsNullOrWhiteSpace(_aiSettings.OpenaiUrl) ? "http://localhost:11434/v1" : _aiSettings.OpenaiUrl;
            _aiModelDraft = _aiSettings.OpenaiModel;
        }

        RebuildCurrentPage();
    }

    private void SelectLocalModel(string modelId)
    {
        if (_aiSettings is null) return;
        try
        {
            var updated = _aiSettings with { Provider = AiProvider.Local, LocalModel = modelId };
            _model.Core.SetAiSettings(updated);
            _aiSettings = _model.Core.AiSettings();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void StartLocalModelDownload(string modelId)
    {
        try
        {
            if (_aiSettings is not null)
            {
                var updated = _aiSettings with { Provider = AiProvider.Local, LocalModel = modelId };
                _model.Core.SetAiSettings(updated);
                _aiSettings = _model.Core.AiSettings();
            }
            _model.Core.DownloadModel(modelId);
            _localModels = _model.Core.LocalModels().ToList();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void PauseLocalModelDownload(string modelId)
    {
        try
        {
            _model.Core.PauseDownload(modelId);
            _localModels = _model.Core.LocalModels().ToList();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void RemoveLocalModel(string modelId)
    {
        try
        {
            _model.Core.RemoveModel(modelId);
            _localModels = _model.Core.LocalModels().ToList();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private static string FormatLocalModelState(LocalModelInfo m)
    {
        string size = FormatByteCount(m.Size);
        return m.State switch
        {
            ModelState.NotDownloaded => $"{size} download · uses about {m.Memory} RAM while running",
            ModelState.Paused p => $"Paused at {FormatByteCount(p.Done)} of {size}",
            ModelState.Downloading d when d.BytesPerSecond > 0 =>
                $"{FormatByteCount(d.Done)} of {size} · {FormatByteCount((ulong)d.BytesPerSecond)}/s · {FormatDurationSeconds((m.Size > d.Done ? m.Size - d.Done : 0) / d.BytesPerSecond)}",
            ModelState.Downloading d => $"Downloading {FormatByteCount(d.Done)} of {size}…",
            ModelState.Verifying => "Verifying SHA-256 checksum…",
            ModelState.Ready => $"Downloaded · {size} on disk",
            ModelState.Failed f => f.Message,
            _ => size,
        };
    }

    private static string FormatByteCount(ulong bytes)
    {
        if (bytes >= 1_000_000_000UL) return $"{bytes / 1_000_000_000.0:0.0} GB";
        if (bytes >= 1_000_000UL) return $"{bytes / 1_000_000.0:0.0} MB";
        if (bytes >= 1_000UL) return $"{bytes / 1_000.0:0.0} KB";
        return $"{bytes} B";
    }

    private static string FormatDurationSeconds(double seconds)
    {
        int s = Math.Max(1, (int)Math.Ceiling(seconds));
        if (s < 60) return $"{s}s left";
        int m = s / 60;
        if (m < 60) return $"{m}m {s % 60}s left";
        return $"{m / 60}h {m % 60}m left";
    }

    private void SaveAiSettings()
    {
        if (_aiSettings is null) return;
        _aiError = null;
        _aiStatus = null;

        try
        {
            var provider = _aiProviderChoice switch
            {
                "anthropic" => (AiProvider?)AiProvider.Anthropic,
                "openai" or "custom" => AiProvider.OpenAi,
                _ => null,
            };

            string url = _aiBaseUrlDraft.Trim();
            string model = _aiModelDraft.Trim();

            var updated = provider switch
            {
                AiProvider.Anthropic => _aiSettings with
                {
                    Provider = AiProvider.Anthropic,
                    AnthropicUrl = url,
                    AnthropicModel = model,
                },
                AiProvider.OpenAi => _aiSettings with
                {
                    Provider = AiProvider.OpenAi,
                    OpenaiUrl = url,
                    OpenaiModel = model,
                },
                _ => _aiSettings with { Provider = null, SortMail = null },
            };

            _model.Core.SetAiSettings(updated);

            if (provider is { } activeProvider && !string.IsNullOrWhiteSpace(_aiApiKeyDraft))
            {
                _model.Core.SetAiKey(activeProvider, _aiApiKeyDraft.Trim());
                _aiApiKeyDraft = "";
            }

            _aiSettings = _model.Core.AiSettings();
            SyncAiDraftFromSettings();
            _aiStatus = "Saved";
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void RemoveAiKey(AiProvider provider)
    {
        try
        {
            _model.Core.SetAiKey(provider, "");
            _aiSettings = _model.Core.AiSettings();
            _aiError = null;
            _aiStatus = "API key removed";
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void ToggleAiSort(bool on)
    {
        if (_aiSettings is null) return;
        try
        {
            _model.Core.SetAiSettings(_aiSettings with { SortMail = on });
            _aiSettings = _model.Core.AiSettings();
            _aiBackgroundPending = ReadAiBackgroundPending();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private UIElement MakeAiSortStatusRow(string title, string detail, FrameworkElement? control)
    {
        var t = _themeStore.Active;
        var grid = new Grid
        {
            Padding = new Thickness(14, 10, 14, 10),
            ColumnSpacing = 16,
            MinHeight = 46,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var titleBlock = new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        };
        _aiSortStatusTitleText = titleBlock;
        left.Children.Add(titleBlock);
        left.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        if (control is not null)
        {
            control.VerticalAlignment = VerticalAlignment.Center;
            Grid.SetColumn(control, 1);
            grid.Children.Add(control);
        }

        return grid;
    }

    private void AddNeedsReplySection()
    {
        try
        {
            var existing = _model.Core.Sections();
            if (!existing.Any(s => s.Query.Contains("is:needs-reply", StringComparison.OrdinalIgnoreCase)))
            {
                var updated = existing.Concat([new SectionInfo(0, "Needs reply", "is:needs-reply")]).ToArray();
                _model.Core.SetSections(updated);
                _sectionsSaved = [.. _model.Core.Sections()];
                _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
                _model.ReloadAccountsAsync();
            }
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void UpdateAiPendingPolling()
    {
        bool shouldPoll = _currentPage == "ai" && _aiSettings?.SortsMail == true;
        if (!shouldPoll)
        {
            StopAiPendingPolling();
            return;
        }

        if (_aiPendingTimer is null)
        {
            _aiPendingTimer = DispatcherQueue.CreateTimer();
            _aiPendingTimer.Interval = TimeSpan.FromMilliseconds(1500);
            _aiPendingTimer.IsRepeating = true;
            _aiPendingTimer.Tick += OnAiPendingTimerTick;
        }

        if (!_aiPendingTimer.IsRunning)
        {
            _aiPendingTimer.Start();
        }
    }

    private void StopAiPendingPolling()
    {
        _aiPendingTimer?.Stop();
        _aiSortStatusTitleText = null;
    }

    private void OnAiPendingTimerTick(Microsoft.UI.Dispatching.DispatcherQueueTimer sender, object args)
    {
        if (_currentPage != "ai" || _aiSettings?.SortsMail != true)
        {
            StopAiPendingPolling();
            return;
        }

        uint pending = ReadAiBackgroundPending();
        if (pending != _aiBackgroundPending)
        {
            _aiBackgroundPending = pending;
            if (_aiSortStatusTitleText is not null)
            {
                _aiSortStatusTitleText.Text = FormatAiSortStatusTitle(pending);
            }
        }
    }

    private uint ReadAiBackgroundPending()
    {
        try
        {
            return _model.Core.AiBackgroundPending();
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatAiSortStatusTitle(uint pending) =>
        pending > 0
            ? $"Sorting {pending} message{(pending == 1 ? "" : "s")}…"
            : "Needs reply section";

    private void ToggleAiSummary(bool on)
    {
        if (_aiSettings is null) return;
        try
        {
            _model.Core.SetAiSettings(_aiSettings with { AutoSummary = on });
            _aiSettings = _model.Core.AiSettings();
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
            RebuildCurrentPage();
        }
    }

    // =========================================================================
    // MARK: - Agents (MCP) Page
    // =========================================================================

    // In MSIX, use the stable AppExecutionAlias so agent configs survive app updates.
    private string McpHelperPath => Platform.WindowsNotifier.IsPackaged
        ? "jolta-mcp.exe"
        : System.IO.Path.Combine(AppContext.BaseDirectory, "jolta-mcp.exe");

    private void LoadAgentsData()
    {
        try
        {
            _agentsPaused = _model.Core.AgentsPaused();
            _agents = [.. _model.Core.Agents()];
            _auditLog = [.. _model.Core.AuditLog(50)];
            _agentsError = null;
        }
        catch (Exception ex)
        {
            _agentsError = ex.Message;
        }
    }

    private void BuildAgentsPage()
    {
        var t = _themeStore.Active;

        // 1. MCP Server status, helper path & global pause
        var mcpRows = new List<UIElement>();
        mcpRows.Add(MakeValueRow("MCP pipe status", _model.McpStatus));

        var pathPanel = new StackPanel { Spacing = 8 };
        var pathHeader = new Grid { ColumnSpacing = 12 };
        pathHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pathDesc = new StackPanel { Spacing = 2 };
        pathDesc.Children.Add(new TextBlock { Text = "MCP helper binary", FontSize = 13, FontWeight = FontWeights.Medium, Foreground = t.TextBrush });
        pathDesc.Children.Add(new TextBlock { Text = "Use this command path in your MCP client configuration.", FontSize = 11.5, Foreground = t.Text3Brush });
        Grid.SetColumn(pathDesc, 0);
        pathHeader.Children.Add(pathDesc);

        var copyPathBtn = MakeSmallButton(_copiedMcpPath ? "Copied" : "Copy Path", () =>
        {
            CopyToClipboard(McpHelperPath);
            _copiedMcpPath = true;
            RebuildCurrentPage();
        });
        Grid.SetColumn(copyPathBtn, 1);
        pathHeader.Children.Add(copyPathBtn);
        pathPanel.Children.Add(pathHeader);

        pathPanel.Children.Add(MakeMonoCodeBox(McpHelperPath));
        mcpRows.Add(MakeBlock(pathPanel));

        var pauseToggle = MakeToggleSwitch(_agentsPaused, SetAgentsPaused);
        mcpRows.Add(MakeSettingRow("Pause all agents", "Refuses every agent request until you turn this off.", pauseToggle));

        PageContainer.Children.Add(MakeSection(
            "MCP Server",
            mcpRows,
            footer: "Agents connect over Jolta's local MCP pipe with a token. They never see passwords, cannot send mail, and every call is logged below."));

        // 2. One-time token reveal banner (when an agent was just added or re-paired)
        if (!string.IsNullOrEmpty(_issuedToken))
        {
            string snippet = BuildMcpConfigSnippet(McpHelperPath, _issuedToken, _model.McpPipePath);
            var tokenPanel = new StackPanel { Spacing = 10 };
            tokenPanel.Children.Add(new TextBlock
            {
                Text = $"One-time token for {_issuedAgentName ?? "agent"} — Jolta stores only a hash and cannot show this token again.",
                FontSize = 12,
                Foreground = t.WarningTextBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
            tokenPanel.Children.Add(MakeMonoCodeBox(_issuedToken));
            tokenPanel.Children.Add(new TextBlock
            {
                Text = "MCP configuration snippet (mcpServers):",
                FontSize = 11.5,
                Foreground = t.Text2Brush,
            });
            tokenPanel.Children.Add(MakeMonoCodeBox(snippet));

            var tokenBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            tokenBtns.Children.Add(MakePrimaryButton(_copiedToken ? "Copied Token" : "Copy Token", () =>
            {
                CopyToClipboard(_issuedToken);
                _copiedToken = true;
                RebuildCurrentPage();
            }));
            tokenBtns.Children.Add(MakeSmallButton(_copiedConfig ? "Copied Config" : "Copy MCP Config", () =>
            {
                CopyToClipboard(snippet);
                _copiedConfig = true;
                RebuildCurrentPage();
            }));
            tokenBtns.Children.Add(MakeSmallButton("Dismiss", () =>
            {
                _issuedToken = null;
                _issuedAgentName = null;
                _copiedToken = false;
                _copiedConfig = false;
                RebuildCurrentPage();
            }));
            tokenPanel.Children.Add(tokenBtns);

            PageContainer.Children.Add(MakeSection("New Agent Token", [MakeBlock(tokenPanel)]));
        }

        // 3. Add Agent inline form
        var addForm = new StackPanel { Spacing = 10 };
        var agentNameBox = MakeTextBox(_newAgentName, "Claude Code");
        agentNameBox.TextChanged += (_, _) => _newAgentName = agentNameBox.Text;
        addForm.Children.Add(MakeLabeledControl("Agent name", agentNameBox));

        var grantsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        grantsPanel.Children.Add(MakeGrantCheckBox("read", "Read & search mail", _newAgentRead, v => _newAgentRead = v));
        grantsPanel.Children.Add(MakeGrantCheckBox("organize", "Archive, file & snooze", _newAgentOrganize, v => _newAgentOrganize = v));
        grantsPanel.Children.Add(MakeGrantCheckBox("draft", "Write drafts for review", _newAgentDraft, v => _newAgentDraft = v));
        addForm.Children.Add(MakeLabeledControl("Grants", grantsPanel));

        var addActionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addActionRow.Children.Add(MakePrimaryButton("Add Agent", AddAgent));
        if (!string.IsNullOrEmpty(_agentsStatus))
        {
            addActionRow.Children.Add(new TextBlock
            {
                Text = _agentsStatus,
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        addForm.Children.Add(addActionRow);

        if (!string.IsNullOrEmpty(_agentsError))
        {
            addForm.Children.Add(new TextBlock
            {
                Text = _agentsError,
                FontSize = 12,
                Foreground = t.DangerTextBrush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }

        PageContainer.Children.Add(MakeSection("Add Agent", [MakeBlock(addForm)]));

        // 4. Connected & pending agents list
        var agentRows = new List<UIElement>();
        if (_agents.Count == 0)
        {
            agentRows.Add(MakeInfoRow("No agents yet", "Add an agent above to generate a one-time pairing token."));
        }
        else
        {
            foreach (var agent in _agents)
            {
                var rowGrid = new Grid { ColumnSpacing = 12 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                titleRow.Children.Add(new TextBlock
                {
                    Text = agent.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = t.TextBrush,
                });

                string badgeText = !agent.Paired ? "unpaired" : agent.State;
                titleRow.Children.Add(new Border
                {
                    Background = t.KbdBrush,
                    CornerRadius = new CornerRadius(4),
                    Padding = new Thickness(6, 1, 6, 1),
                    Child = new TextBlock
                    {
                        Text = badgeText,
                        FontSize = 10.5,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = agent.State == "pending" || !agent.Paired ? t.WarningTextBrush : t.Text2Brush,
                    },
                });
                left.Children.Add(titleRow);

                string grantsDesc = agent.Grants.Length == 0 ? "none" : string.Join(", ", agent.Grants);
                string seenDesc = agent.LastSeen > 0 ? $" · last seen {FormatTimestamp(agent.LastSeen)}" : "";
                left.Children.Add(new TextBlock
                {
                    Text = !agent.Paired
                        ? "Needs pairing again with a token"
                        : agent.State == "approved"
                            ? $"Grants: {grantsDesc}{seenDesc}"
                            : agent.State == "pending"
                                ? $"Requested: {grantsDesc}"
                                : $"Revoked{seenDesc}",
                    FontSize = 11.5,
                    Foreground = !agent.Paired ? t.WarningTextBrush : t.Text3Brush,
                });
                Grid.SetColumn(left, 0);
                rowGrid.Children.Add(left);

                var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
                var captured = agent;
                if (string.Equals(agent.State, "pending", StringComparison.OrdinalIgnoreCase))
                {
                    actions.Children.Add(MakePrimaryButton("Approve", () => DecideAgent(captured, approve: true)));
                    actions.Children.Add(MakeDangerButton("Deny", () => DecideAgent(captured, approve: false)));
                }
                else if (agent.Paired && string.Equals(agent.State, "approved", StringComparison.OrdinalIgnoreCase))
                {
                    actions.Children.Add(MakeDangerButton("Revoke", () => DecideAgent(captured, approve: false)));
                }
                else
                {
                    actions.Children.Add(MakeSmallButton("Pair Again", () => PairAgentAgain(captured)));
                }
                Grid.SetColumn(actions, 1);
                rowGrid.Children.Add(actions);

                agentRows.Add(MakeBlock(rowGrid));
            }
        }

        PageContainer.Children.Add(MakeSection("Connected Agents", agentRows));

        // 5. Recent Audit Log (Core.AuditLog(50))
        var refreshAuditBtn = MakeSmallButton("Refresh", () =>
        {
            LoadAgentsData();
            RebuildCurrentPage();
        });

        var auditRows = new List<UIElement>();
        if (_auditLog.Count == 0)
        {
            auditRows.Add(MakeInfoRow("No activity yet", "Agent tool calls appear here as they happen."));
        }
        else
        {
            foreach (var entry in _auditLog)
            {
                var stack = new StackPanel { Spacing = 3 };
                var top = new Grid { ColumnSpacing = 8 };
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var agentName = new TextBlock
                {
                    Text = entry.Agent,
                    FontSize = 12.5,
                    FontWeight = FontWeights.SemiBold,
                    Foreground = t.TextBrush,
                };
                Grid.SetColumn(agentName, 0);
                top.Children.Add(agentName);

                var toolName = new TextBlock
                {
                    Text = entry.Tool,
                    FontSize = 12,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text2Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(toolName, 1);
                top.Children.Add(toolName);

                var when = new TextBlock
                {
                    Text = FormatTimestamp(entry.At),
                    FontSize = 11,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text3Brush,
                };
                Grid.SetColumn(when, 2);
                top.Children.Add(when);
                stack.Children.Add(top);

                if (!string.IsNullOrWhiteSpace(entry.Summary))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = entry.Summary,
                        FontSize = 11.5,
                        FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                        Foreground = t.Text3Brush,
                        TextTrimming = TextTrimming.CharacterEllipsis,
                    });
                }

                if (!string.Equals(entry.Outcome, "ok", StringComparison.OrdinalIgnoreCase))
                {
                    stack.Children.Add(new TextBlock
                    {
                        Text = entry.Outcome,
                        FontSize = 11.5,
                        Foreground = t.WarningTextBrush,
                        TextWrapping = TextWrapping.WrapWholeWords,
                    });
                }

                auditRows.Add(MakeBlock(stack));
            }
        }

        PageContainer.Children.Add(MakeSection(
            "Recent Audit Log",
            auditRows,
            accessory: refreshAuditBtn,
            footer: "Showing up to the 50 most recent agent requests."));
    }

    private void SetAgentsPaused(bool paused)
    {
        try
        {
            _model.Core.SetAgentsPaused(paused);
            _agentsPaused = paused;
            _agentsError = null;
        }
        catch (Exception ex)
        {
            _agentsError = ex.Message;
            RebuildCurrentPage();
        }
    }

    private void AddAgent()
    {
        var name = _newAgentName.Trim();
        if (string.IsNullOrEmpty(name))
        {
            _agentsError = "Enter an agent name.";
            RebuildCurrentPage();
            return;
        }

        var grants = new List<string>(3);
        if (_newAgentRead) grants.Add("read");
        if (_newAgentOrganize) grants.Add("organize");
        if (_newAgentDraft) grants.Add("draft");

        try
        {
            string token = _model.Core.AddAgent(name, grants.ToArray());
            _issuedToken = token;
            _issuedAgentName = name;
            _copiedToken = false;
            _copiedConfig = false;
            _newAgentName = "";
            _agentsError = null;
            _agentsStatus = null;
            LoadAgentsData();
        }
        catch (Exception ex)
        {
            _agentsError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void DecideAgent(AgentInfo agent, bool approve)
    {
        try
        {
            string[] grants = approve
                ? (agent.Grants.Length > 0 ? agent.Grants : ["read"])
                : [];
            _model.Core.DecideAgent(agent.Id, approve, grants);
            _agentsError = null;
            LoadAgentsData();
        }
        catch (Exception ex)
        {
            _agentsError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private void PairAgentAgain(AgentInfo agent)
    {
        try
        {
            string[] grants = agent.Grants.Length > 0 ? agent.Grants : ["read", "draft"];
            string token = _model.Core.PairAgent(agent.Id, grants);
            _issuedToken = token;
            _issuedAgentName = agent.Name;
            _copiedToken = false;
            _copiedConfig = false;
            _agentsError = null;
            LoadAgentsData();
        }
        catch (Exception ex)
        {
            _agentsError = ex.Message;
        }
        RebuildCurrentPage();
    }

    private static string BuildMcpConfigSnippet(string helperPath, string token, string? pipePath)
    {
        var env = new Dictionary<string, string>
        {
            ["JOLTA_MCP_TOKEN"] = token,
        };
        if (!string.IsNullOrWhiteSpace(pipePath))
        {
            env["JOLTA_MCP_SOCKET"] = pipePath;
        }
        var payload = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["jolta"] = new
                {
                    command = helperPath,
                    env,
                },
            },
        };
        return JsonSerializer.Serialize(payload, new JsonSerializerOptions { WriteIndented = true });
    }

    // =========================================================================
    // MARK: - Shared Graphite Building Blocks
    // =========================================================================

    private UIElement MakeSection(string title, IReadOnlyList<UIElement> rows, FrameworkElement? accessory = null, string? footer = null)
    {
        var t = _themeStore.Active;
        var section = new StackPanel { Spacing = 8 };

        var header = new Grid { Margin = new Thickness(2, 0, 2, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 14,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(heading, 0);
        header.Children.Add(heading);

        if (accessory is not null)
        {
            Grid.SetColumn(accessory, 1);
            header.Children.Add(accessory);
        }
        section.Children.Add(header);

        var cardStack = new StackPanel { Spacing = 0 };
        for (int i = 0; i < rows.Count; i++)
        {
            if (i > 0)
            {
                cardStack.Children.Add(new Border
                {
                    Height = 1,
                    Background = t.Line2Brush,
                });
            }
            cardStack.Children.Add(rows[i]);
        }

        var card = new Border
        {
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(8),
            Child = cardStack,
        };
        section.Children.Add(card);

        if (!string.IsNullOrWhiteSpace(footer))
        {
            section.Children.Add(new TextBlock
            {
                Text = footer,
                FontSize = 11.5,
                Foreground = t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
                Margin = new Thickness(2, 0, 2, 0),
            });
        }

        return section;
    }

    private UIElement MakeSettingRow(string title, string? detail, FrameworkElement control, bool detailIsError = false)
    {
        var t = _themeStore.Active;
        var grid = new Grid
        {
            Padding = new Thickness(14, 10, 14, 10),
            ColumnSpacing = 16,
            MinHeight = 46,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        left.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        });
        if (!string.IsNullOrWhiteSpace(detail))
        {
            left.Children.Add(new TextBlock
            {
                Text = detail,
                FontSize = 11.5,
                Foreground = detailIsError ? t.DangerTextBrush : t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }
        Grid.SetColumn(left, 0);
        grid.Children.Add(left);

        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, 1);
        grid.Children.Add(control);
        return grid;
    }

    private UIElement MakeValueRow(string title, string value)
    {
        var t = _themeStore.Active;
        var val = new TextBlock
        {
            Text = value,
            FontSize = 12.5,
            Foreground = t.Text2Brush,
            IsTextSelectionEnabled = true,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth = 360,
        };
        return MakeSettingRow(title, null, val);
    }

    private UIElement MakeInfoRow(string title, string detail)
    {
        var t = _themeStore.Active;
        var stack = new StackPanel { Padding = new Thickness(14, 12, 14, 12), Spacing = 2 };
        stack.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.Text2Brush,
        });
        stack.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        return stack;
    }

    private static UIElement MakeBlock(UIElement content) => new Border
    {
        Padding = new Thickness(14, 11, 14, 11),
        Child = content,
    };

    private UIElement MakeMessageBlock(string message, bool isError)
    {
        var t = _themeStore.Active;
        return MakeBlock(new TextBlock
        {
            Text = message,
            FontSize = 12,
            Foreground = isError ? t.DangerTextBrush : t.Text2Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
    }

    private UIElement MakeLabeledControl(string label, UIElement control)
    {
        var t = _themeStore.Active;
        var stack = new StackPanel { Spacing = 4 };
        stack.Children.Add(new TextBlock
        {
            Text = label,
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = t.Text2Brush,
        });
        stack.Children.Add(control);
        return stack;
    }

    private Button MakeChoiceCard(string title, string detail, bool selected, Action onClick)
    {
        var t = _themeStore.Active;
        var content = new StackPanel { Spacing = 3 };
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
        });
        content.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11,
            Foreground = t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var btn = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(11, 9, 11, 9),
            Background = selected ? t.FocusFillBrush : t.BgBrush,
            BorderBrush = selected ? t.AccentBrush : t.LineBrush,
            BorderThickness = new Thickness(selected ? 1.5 : 1),
            CornerRadius = new CornerRadius(7),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private UIElement MakeMonoCodeBox(string text)
    {
        var t = _themeStore.Active;
        return new Border
        {
            Background = t.BgBrush,
            BorderBrush = t.Line2Brush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8, 10, 8),
            Child = new TextBlock
            {
                Text = text,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.Text2Brush,
                IsTextSelectionEnabled = true,
                TextWrapping = TextWrapping.Wrap,
            },
        };
    }

    private ComboBox MakeComboBox<T>(IReadOnlyList<(string Label, T Value)> options, T selected, Action<T> onChanged)
        where T : notnull
    {
        var t = _themeStore.Active;
        var combo = new ComboBox
        {
            MinWidth = 170,
            FontSize = 12.5,
            Background = t.BgBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.TextBrush,
            CornerRadius = new CornerRadius(5),
        };
        combo.Resources["ComboBoxBorderBrushFocused"] = t.AccentBrush;

        int selectedIdx = 0;
        for (int i = 0; i < options.Count; i++)
        {
            combo.Items.Add(new ComboBoxItem { Content = options[i].Label, Tag = options[i].Value });
            if (EqualityComparer<T>.Default.Equals(options[i].Value, selected))
            {
                selectedIdx = i;
            }
        }
        combo.SelectedIndex = selectedIdx;
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is ComboBoxItem { Tag: T value })
            {
                onChanged(value);
            }
        };
        return combo;
    }

    private ToggleSwitch MakeToggleSwitch(bool isOn, Action<bool> onToggled, bool enabled = true)
    {
        var t = _themeStore.Active;
        var sw = new ToggleSwitch
        {
            IsOn = isOn,
            IsEnabled = enabled,
            OnContent = "",
            OffContent = "",
            MinWidth = 0,
        };
        sw.Resources["ToggleSwitchFillOn"] = t.AccentBrush;
        sw.Resources["ToggleSwitchFillOnPointerOver"] = t.AccentBrush;
        sw.Resources["ToggleSwitchFillOnPressed"] = t.AccentBrush;
        sw.Toggled += (_, _) => onToggled(sw.IsOn);
        return sw;
    }

    private TextBox MakeTextBox(string text, string placeholder, double? width = null, bool mono = false)
    {
        var t = _themeStore.Active;
        var box = new TextBox
        {
            Text = text,
            PlaceholderText = placeholder,
            FontSize = 12.5,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(9, 4, 9, 4),
            Background = t.BgBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.TextBrush,
            CornerRadius = new CornerRadius(5),
        };
        if (width is { } w) box.Width = w;
        if (mono) box.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        return box;
    }

    private TextBox MakeMultilineTextBox(string text, string placeholder, double height)
    {
        var t = _themeStore.Active;
        var box = new TextBox
        {
            Text = text,
            PlaceholderText = placeholder,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.Wrap,
            FontSize = 12.5,
            Height = height,
            Padding = new Thickness(9, 7, 9, 7),
            Background = t.BgBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.TextBrush,
            CornerRadius = new CornerRadius(5),
        };
        box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        return box;
    }

    private PasswordBox MakePasswordBox(string placeholder, double width)
    {
        var t = _themeStore.Active;
        var box = new PasswordBox
        {
            PlaceholderText = placeholder,
            FontSize = 12.5,
            Width = width,
            Height = 30,
            MinHeight = 30,
            Padding = new Thickness(9, 4, 9, 4),
            Background = t.BgBrush,
            BorderBrush = t.LineBrush,
            Foreground = t.TextBrush,
            CornerRadius = new CornerRadius(5),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        };
        box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        return box;
    }

    private CheckBox MakeGrantCheckBox(string grant, string label, bool isChecked, Action<bool> onChange)
    {
        var t = _themeStore.Active;
        var cb = new CheckBox
        {
            Content = $"{label} ({grant})",
            IsChecked = isChecked,
            FontSize = 12,
            Foreground = t.Text2Brush,
            MinWidth = 0,
        };
        cb.Checked += (_, _) => onChange(true);
        cb.Unchecked += (_, _) => onChange(false);
        return cb;
    }

    private Button MakePrimaryButton(string label, Action onClick, bool enabled = true)
    {
        var t = _themeStore.Active;
        var btn = new Button
        {
            Content = label,
            IsEnabled = enabled,
            FontSize = 12,
            FontWeight = FontWeights.SemiBold,
            Height = 28,
            Padding = new Thickness(12, 0, 12, 0),
            Background = t.TextBrush,
            Foreground = t.BgBrush,
            BorderBrush = t.TextBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button MakeSmallButton(string label, Action onClick, bool enabled = true)
    {
        var t = _themeStore.Active;
        var btn = new Button
        {
            Content = label,
            IsEnabled = enabled,
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Background = t.BgBrush,
            Foreground = t.TextBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Button MakeDangerButton(string label, Action onClick, bool enabled = true)
    {
        var t = _themeStore.Active;
        var btn = new Button
        {
            Content = label,
            IsEnabled = enabled,
            FontSize = 12,
            Height = 28,
            Padding = new Thickness(10, 0, 10, 0),
            Background = t.BgBrush,
            Foreground = t.DangerTextBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
        };
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private async Task<bool> ConfirmAsync(string title, string message, string actionLabel)
    {
        var t = _themeStore.Active;
        var dialog = new ContentDialog
        {
            Title = title,
            Content = message,
            PrimaryButtonText = actionLabel,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Close,
            RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light,
            XamlRoot = RootGrid.XamlRoot,
        };
        var result = await dialog.ShowAsync();
        return result == ContentDialogResult.Primary;
    }

    private static void CopyToClipboard(string text)
    {
        var pkg = new DataPackage();
        pkg.SetText(text);
        Clipboard.SetContent(pkg);
    }

    private static string OneLinePreview(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        return string.Join(' ', text.Split(['\r', '\n', '\t'], StringSplitOptions.RemoveEmptyEntries));
    }

    private static string FormatTimestamp(long unix)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        var now = DateTimeOffset.Now;
        if (dt.Date == now.Date) return dt.ToString("HH:mm", CultureInfo.CurrentCulture);
        if (dt.Year == now.Year) return dt.ToString("d MMM HH:mm", CultureInfo.CurrentCulture);
        return dt.ToString("dd/MM/yy HH:mm", CultureInfo.CurrentCulture);
    }
}
