using System.Diagnostics;
using System.Globalization;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Windows.ApplicationModel.DataTransfer;
using Windows.Graphics;
using Windows.System;
using Windows.UI.Core;

namespace Jolta.Settings;

/// <summary>
/// macOS-parity Graphite WinUI 3 settings window with a grouped, searchable 236px sidebar
/// and centered 680px card-based pages. All mail, account, calendar, AI, section, VIP,
/// snippet, and MCP state delegates to <see cref="Core"/>.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private sealed record SettingsNavItem(
        string Id,
        string Title,
        string Glyph,
        string[] Rows,
        string Keywords)
    {
        public bool Matches(string needle)
        {
            if (Title.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            if (Keywords.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            foreach (var row in Rows)
            {
                if (row.Contains(needle, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }
    }

    private sealed record SettingsNavGroup(string? Title, IReadOnlyList<SettingsNavItem> Items);

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly Func<OAuthProvider, Task> _onOAuthSignIn;
    private readonly Func<long, Task> _onOAuthSignInAgain;
    private readonly Func<Task> _onAddImap;
    private readonly Func<long, Task>? _onConnectCalendar;
    private readonly Action? _onOpenAwaySheet;
    private readonly Platform.WindowsUpdater? _updater;

    private string _currentPage = "general";
    private string _searchQuery = "";
    private int _markedSearchIndex;
    private bool _searchFocused;
    private bool _sidebarKeyboardFocused;
    private Border? _selectedNavCaret;

    public SettingsWindow(
        AppModel model,
        ThemeStore themeStore,
        Func<OAuthProvider, Task> onOAuthSignIn,
        Func<long, Task> onOAuthSignInAgain,
        Func<Task> onAddImap,
        string? initialPage = null,
        Func<long, Task>? onConnectCalendar = null,
        Action? onOpenAwaySheet = null,
        Platform.WindowsUpdater? updater = null)
    {
        _model = model;
        _themeStore = themeStore;
        _onOAuthSignIn = onOAuthSignIn;
        _onOAuthSignInAgain = onOAuthSignInAgain;
        _onAddImap = onAddImap;
        _onConnectCalendar = onConnectCalendar;
        _onOpenAwaySheet = onOpenAwaySheet;
        _updater = updater;

        // Ensure all Omarchy palettes are registered on the UI thread.
        _themeStore.RegisterPalettes(OmarchyPalettes.All);

        InitializeComponent();
        ConfigureWindowChrome();

        _themeStore.Changed += OnThemeChanged;
        _model.AccountsChanged += OnAccountsChanged;
        _model.SyncStateChanged += OnSyncStateChanged;
        _model.CoreEventReceived += OnCoreEventReceived;
        if (_updater is not null)
        {
            _updater.StateChanged += OnUpdaterStateChanged;
        }
        Closed += OnWindowClosed;

        SelectPage(initialPage ?? "general");
        ApplyTheme();
    }

    public void SelectPage(string page)
    {
        SelectPageInternal(page, focusSidebar: false);
    }

    private void SelectPageInternal(string page, bool focusSidebar)
    {
        _currentPage = NormalizePage(page);
        if (_currentPage != "ai")
        {
            StopAiPendingPolling();
        }

        if (_currentPage == "general") LoadGeneralData();
        else if (TryParseAccountPage(_currentPage, out long accountId)) LoadAccountPageData(accountId);
        else if (_currentPage == "calendar") LoadCalendarData(checkAway: true);
        else if (_currentPage == "sections") LoadSectionsData();
        else if (_currentPage == "vips") LoadVipsData();
        else if (_currentPage == "snippets") LoadSnippetsData();
        else if (_currentPage == "ai") LoadAiData();
        else if (_currentPage == "agents") LoadAgentsData();
        else if (_currentPage == "activity") LoadActivityData();

        if (focusSidebar)
        {
            _sidebarKeyboardFocused = true;
        }

        RebuildNav();
        RebuildCurrentPage();
        UpdateAiPendingPolling();
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private string NormalizePage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page)) return "general";
        string trimmed = page.Trim();

        if (trimmed.StartsWith("account:", StringComparison.OrdinalIgnoreCase))
        {
            string rawId = trimmed["account:".Length..].Trim();
            if (long.TryParse(rawId, NumberStyles.Integer, CultureInfo.InvariantCulture, out long id))
            {
                return $"account:{id}";
            }
        }

        return trimmed.ToLowerInvariant() switch
        {
            "general" or "notifications" => "general",
            "appearance" or "themes" or "theme" => "appearance",
            "accounts" or "account" => _model.Accounts.Count > 0 ? $"account:{_model.Accounts[0].Id}" : "accounts",
            "calendar" or "calendars" or "working-hours" or "away" or "oof" => "calendar",
            "sections" or "inbox-sections" => "sections",
            "vips" or "vip" => "vips",
            "snippets" => "snippets",
            "ai" or "intelligence" => "ai",
            "agents" or "mcp" => "agents",
            "activity" or "audit" => "activity",
            "about" => "about",
            _ => "general",
        };
    }

    private static bool TryParseAccountPage(string pageId, out long accountId)
    {
        if (pageId.StartsWith("account:", StringComparison.OrdinalIgnoreCase) &&
            long.TryParse(pageId["account:".Length..], NumberStyles.Integer, CultureInfo.InvariantCulture, out accountId))
        {
            return true;
        }
        accountId = 0;
        return false;
    }

    private void ConfigureWindowChrome()
    {
        Title = "Jolta Settings";
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(TitleBarGrid);
        AppWindow.Resize(new SizeInt32(960, 680));
    }

    private void OnWindowClosed(object sender, WindowEventArgs args)
    {
        StopAiPendingPolling();
        _themeStore.Changed -= OnThemeChanged;
        _model.AccountsChanged -= OnAccountsChanged;
        _model.SyncStateChanged -= OnSyncStateChanged;
        _model.CoreEventReceived -= OnCoreEventReceived;
        if (_updater is not null)
        {
            _updater.StateChanged -= OnUpdaterStateChanged;
        }
    }

    private void OnUpdaterStateChanged(Platform.UpdateState _)
    {
        if (_currentPage == "about")
        {
            RebuildCurrentPage();
        }
    }

    private void OnThemeChanged()
    {
        ApplyTheme();
        RebuildNav();
        RebuildCurrentPage();
    }

    private void OnAccountsChanged()
    {
        if (_currentPage == "accounts" && _model.Accounts.Count > 0)
        {
            SelectPage($"account:{_model.Accounts[0].Id}");
            return;
        }

        RebuildNav();

        if (TryParseAccountPage(_currentPage, out long accountId))
        {
            RefreshAccountMailboxes(accountId);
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
        else if (_currentPage == "sections")
        {
            LoadSectionsData();
            RebuildCurrentPage();
        }
    }

    private void OnSyncStateChanged()
    {
        if (TryParseAccountPage(_currentPage, out _) || _currentPage is "agents" or "activity")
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
        else if (_currentPage == "activity" && ev is CoreEvent.AgentDraft or CoreEvent.ListsChanged)
        {
            LoadActivityData();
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
        else if (_currentPage == "vips" && ev is CoreEvent.ListsChanged)
        {
            LoadVipsData();
            RebuildCurrentPage();
        }
    }

    // =========================================================================
    // MARK: - Search & Keyboard Navigation
    // =========================================================================

    private static bool IsCtrlDown()
    {
        var state = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control);
        return state.HasFlag(CoreVirtualKeyStates.Down);
    }

    private void OnRootPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.F && IsCtrlDown())
        {
            e.Handled = true;
            SidebarSearchBox.Focus(FocusState.Programmatic);
            SidebarSearchBox.SelectAll();
            return;
        }

        if (RootGrid.XamlRoot is { } xr && VisualTreeHelper.GetOpenPopupsForXamlRoot(xr).Count > 0)
        {
            return;
        }

        if (e.Key == VirtualKey.Escape)
        {
            if (!string.IsNullOrEmpty(_searchQuery))
            {
                e.Handled = true;
                ClearSearch(focusSidebar: true);
                return;
            }

            if (_searchFocused)
            {
                e.Handled = true;
                SidebarScrollViewer.Focus(FocusState.Programmatic);
                return;
            }

            var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (focused is not TextBox and not PasswordBox and not ComboBox)
            {
                e.Handled = true;
                Close();
            }
            return;
        }

        if (e.Key is VirtualKey.Up or VirtualKey.Down)
        {
            var focused = FocusManager.GetFocusedElement(RootGrid.XamlRoot);
            if (focused is not TextBox and not PasswordBox and not ComboBox)
            {
                e.Handled = true;
                _sidebarKeyboardFocused = true;
                StepNavigation(e.Key == VirtualKey.Up ? -1 : 1);
            }
        }
    }

    private void OnSidebarSearchPreviewKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Down)
        {
            e.Handled = true;
            StepNavigation(1);
        }
        else if (e.Key == VirtualKey.Up)
        {
            e.Handled = true;
            StepNavigation(-1);
        }
        else if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            OpenMarkedSearchMatch();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            ClearSearch(focusSidebar: true);
        }
    }

    private void OnSidebarSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        _searchQuery = SidebarSearchBox.Text ?? "";
        _markedSearchIndex = 0;
        UpdateSearchBoxVisuals();
        RebuildNav();
    }

    private void OnSidebarSearchGotFocus(object sender, RoutedEventArgs e)
    {
        _searchFocused = true;
        _sidebarKeyboardFocused = false;
        UpdateSearchBoxVisuals();
        UpdateSidebarFocusIndicator();
    }

    private void OnSidebarSearchLostFocus(object sender, RoutedEventArgs e)
    {
        _searchFocused = false;
        UpdateSearchBoxVisuals();
    }

    private void OnSearchClearClick(object sender, RoutedEventArgs e)
    {
        ClearSearch(focusSidebar: false);
        SidebarSearchBox.Focus(FocusState.Programmatic);
    }

    private void OnSidebarListGotFocus(object sender, RoutedEventArgs e)
    {
        if (!_sidebarKeyboardFocused)
        {
            _sidebarKeyboardFocused = true;
            UpdateSidebarFocusIndicator();
        }
    }

    private void OnSidebarListLostFocus(object sender, RoutedEventArgs e)
    {
        if (_sidebarKeyboardFocused)
        {
            _sidebarKeyboardFocused = false;
            UpdateSidebarFocusIndicator();
        }
    }

    private void UpdateSidebarFocusIndicator()
    {
        if (_selectedNavCaret is not null && string.IsNullOrEmpty(_searchQuery.Trim()))
        {
            _selectedNavCaret.Visibility = _sidebarKeyboardFocused
                ? Visibility.Visible
                : Visibility.Collapsed;
        }
    }

    private void ClearSearch(bool focusSidebar)
    {
        _searchQuery = "";
        _markedSearchIndex = 0;
        if (SidebarSearchBox.Text.Length > 0)
        {
            SidebarSearchBox.Text = "";
        }
        UpdateSearchBoxVisuals();
        if (focusSidebar)
        {
            _sidebarKeyboardFocused = true;
            SidebarScrollViewer.Focus(FocusState.Programmatic);
        }
        RebuildNav();
    }

    private void StepNavigation(int delta)
    {
        string needle = _searchQuery.Trim();
        if (string.IsNullOrEmpty(needle))
        {
            var allItems = BuildNavGroups().SelectMany(g => g.Items).ToList();
            if (allItems.Count == 0) return;
            int idx = allItems.FindIndex(i => i.Id == _currentPage);
            if (idx < 0) idx = 0;
            int next = Math.Clamp(idx + delta, 0, allItems.Count - 1);
            SelectPageInternal(allItems[next].Id, focusSidebar: true);
        }
        else
        {
            var matches = GetFilteredNavItems(needle);
            if (matches.Count == 0) return;
            _markedSearchIndex = Math.Clamp(_markedSearchIndex + delta, 0, matches.Count - 1);
            if (!_searchFocused)
            {
                SelectPageInternal(matches[_markedSearchIndex].Id, focusSidebar: true);
            }
            else
            {
                RebuildNav();
            }
        }
    }

    private void OpenMarkedSearchMatch()
    {
        string needle = _searchQuery.Trim();
        if (string.IsNullOrEmpty(needle)) return;
        var matches = GetFilteredNavItems(needle);
        if (_markedSearchIndex >= 0 && _markedSearchIndex < matches.Count)
        {
            SelectPageInternal(matches[_markedSearchIndex].Id, focusSidebar: false);
        }
    }

    private void UpdateSearchBoxVisuals()
    {
        var t = _themeStore.Active;
        bool hasText = !string.IsNullOrEmpty(_searchQuery);
        SearchBoxBorder.Background = t.RaiseBrush;
        SearchBoxBorder.BorderBrush = _searchFocused ? t.AccentBrush : t.LineBrush;
        SearchIconText.Foreground = _searchFocused ? t.Text2Brush : t.Text3Brush;
        SearchKeyCap.Visibility = !_searchFocused && !hasText ? Visibility.Visible : Visibility.Collapsed;
        SearchClearButton.Visibility = hasText ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetSidebarStatus(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            SidebarFooterBorder.Visibility = Visibility.Collapsed;
            SidebarFooterText.Text = "";
        }
        else
        {
            SidebarFooterText.Text = message;
            SidebarFooterBorder.Visibility = Visibility.Visible;
        }
    }

    // =========================================================================
    // MARK: - Sidebar Groups & Search Index (matching macOS SettingsWindow.swift)
    // =========================================================================

    private static string ProviderGlyph(string provider) => provider switch
    {
        "Google" => "\uE774",
        "Microsoft 365" => "\uE731",
        "iCloud" => "\uE753",
        _ => "\uE715",
    };

    private List<SettingsNavGroup> BuildNavGroups()
    {
        var accountItems = _model.Accounts.Select(a => new SettingsNavItem(
            Id: $"account:{a.Id}",
            Title: a.Title,
            Glyph: ProviderGlyph(a.Account.Provider),
            Rows:
            [
                "Account", "Provider", "Name", "Email address", "Send mail as", "Signature",
                "Incoming mail (IMAP)", "Outgoing mail (SMTP)", "Server", "Port", "Security",
                "Username", "Password", "Sign in with", "Verify server certificates", "Sign-in",
                "Folders in the sidebar", "Remove this account",
            ],
            Keywords: $"{a.Account.Address} {a.Account.DisplayName} {a.Account.Provider} imap smtp folders hide show sign in again alias aliases from sender remove")).ToList();

        return
        [
            new(null,
            [
                new(
                    Id: "general",
                    Title: "General",
                    Glyph: "\uE713",
                    Rows:
                    [
                        "Notifications", "Notify me about", "Play a sound", "Taskbar badge",
                        "Reading", "Mark as read",
                        "Writing", "New messages from", "Default reply",
                    ],
                    Keywords: "banners new mail vip important unread read seen badge default sender reply all"),
                new(
                    Id: "appearance",
                    Title: "Appearance",
                    Glyph: "\uE790",
                    Rows: ["Theme", "Match Windows", "Always use one theme", "Light", "Dark", "Text", "Reading text size"],
                    Keywords: "themes mode dark light graphite omarchy colors swatches font size small default large zoom"),
            ]),
            new("Accounts", accountItems),
            new("Calendar",
            [
                new(
                    Id: "calendar",
                    Title: "Calendar",
                    Glyph: "\uE787",
                    Rows:
                    [
                        "Accounts", "On this PC only", "New calendar on this PC", "Subscriptions",
                        "Add a calendar subscription", "New events", "Default calendar", "Default length",
                        "Zoom", "Zoom personal link", "Invitations", "File responses automatically",
                        "Out of office", "Set Out of Office", "Working hours",
                    ],
                    Keywords: "calendars google microsoft caldav icloud feed webcal holidays color busy reminders notifications replies archive automatic replies oof video call meeting availability find a time"),
            ]),
            new("Inbox",
            [
                new(
                    Id: "sections",
                    Title: "Sections",
                    Glyph: "\uE8A9",
                    Rows: ["Inbox sections", "Everything"],
                    Keywords: "split inbox tabs query newsletters notifications needs reply reset defaults"),
                new(
                    Id: "vips",
                    Title: "VIPs",
                    Glyph: "\uE734",
                    Rows: ["VIPs", "Add VIP"],
                    Keywords: "vip important senders people seal star"),
            ]),
            new("Writing",
            [
                new(
                    Id: "snippets",
                    Title: "Snippets",
                    Glyph: "\uE8D2",
                    Rows: ["Snippets", "Edit snippet", "Name"],
                    Keywords: "templates canned replies text shortcut"),
            ]),
            new("Intelligence",
            [
                new(
                    Id: "ai",
                    Title: "AI",
                    Glyph: "\uE945",
                    Rows:
                    [
                        "Model", "On this PC", "Model on this PC", "OpenAI", "Anthropic", "Custom",
                        "API key", "Base URL", "Features", "Sort new mail", "Needs reply section",
                        "Summarize long conversations as they open", "Write with AI",
                    ],
                    Keywords: "summary summaries draft gemma local claude gpt download ollama lm studio advanced categories"),
            ]),
            new("Agents",
            [
                new(
                    Id: "agents",
                    Title: "Agents",
                    Glyph: "\uE950",
                    Rows: ["Agents", "Pause all agents", "Connect an agent", "Connected agents", "MCP helper binary"],
                    Keywords: "mcp claude grants revoke allow path token pipe"),
                new(
                    Id: "activity",
                    Title: "Activity",
                    Glyph: "\uE81C",
                    Rows: ["Recent activity"],
                    Keywords: "audit log history requests mcp tools"),
            ]),
            new(null,
            [
                new(
                    Id: "about",
                    Title: "About",
                    Glyph: "\uE946",
                    Rows: ["Jolta", "Version", "Updates", "Data folder"],
                    Keywords: "open in explorer folder path version update"),
            ]),
        ];
    }

    private List<SettingsNavItem> GetFilteredNavItems(string needle)
    {
        return BuildNavGroups()
            .SelectMany(g => g.Items)
            .Where(item => item.Matches(needle))
            .ToList();
    }

    private void ApplyTheme()
    {
        var t = _themeStore.Active;
        RootGrid.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RootGrid.Background = t.BgBrush;

        SidebarGrid.Background = t.SideBrush;
        SidebarTitleText.Foreground = t.TextBrush;
        SidebarDivider.Background = t.Line2Brush;
        SidebarFooterText.Foreground = t.Text3Brush;

        // Style borderless search input inside rounded SearchBoxBorder
        SidebarSearchBox.Foreground = t.TextBrush;
        SidebarSearchBox.Resources["TextControlForeground"] = new SolidColorBrush(t.Text);
        SidebarSearchBox.Resources["TextControlForegroundFocused"] = new SolidColorBrush(t.Text);
        SidebarSearchBox.Resources["TextControlPlaceholderForeground"] = new SolidColorBrush(t.Text3);
        SidebarSearchBox.Resources["TextControlPlaceholderForegroundFocused"] = new SolidColorBrush(t.Text3);
        SidebarSearchBox.Resources["TextControlPlaceholderForegroundPointerOver"] = new SolidColorBrush(t.Text3);
        SidebarSearchBox.Resources["TextControlBackground"] = new SolidColorBrush(Colors.Transparent);
        SidebarSearchBox.Resources["TextControlBackgroundPointerOver"] = new SolidColorBrush(Colors.Transparent);
        SidebarSearchBox.Resources["TextControlBackgroundFocused"] = new SolidColorBrush(Colors.Transparent);
        SidebarSearchBox.Resources["TextControlBorderBrush"] = new SolidColorBrush(Colors.Transparent);
        SidebarSearchBox.Resources["TextControlBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        SidebarSearchBox.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(Colors.Transparent);

        SearchKeyCap.Background = t.KbdBrush;
        SearchKeyCap.BorderBrush = t.LineBrush;
        SearchKeyCapText.Foreground = t.KbdTextBrush;
        SearchClearIcon.Foreground = t.Text3Brush;
        UpdateSearchBoxVisuals();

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
        _selectedNavCaret = null;
        NavStack.Children.Clear();

        var groups = BuildNavGroups();
        var activeItem = groups.SelectMany(g => g.Items).FirstOrDefault(i => i.Id == _currentPage);
        BreadcrumbPageText.Text = activeItem?.Title ?? (_currentPage == "accounts" ? "Accounts" : "General");

        string needle = _searchQuery.Trim();
        if (string.IsNullOrEmpty(needle))
        {
            for (int gIdx = 0; gIdx < groups.Count; gIdx++)
            {
                var group = groups[gIdx];
                if (group.Title is not null)
                {
                    NavStack.Children.Add(MakeSidebarGroupLabel(group.Title));
                }
                else
                {
                    NavStack.Children.Add(new Border { Height = gIdx == 0 ? 8 : 14 });
                }

                foreach (var item in group.Items)
                {
                    bool selected = item.Id == _currentPage;
                    NavStack.Children.Add(MakeNavRow(
                        item.Glyph,
                        item.Title,
                        selected: selected,
                        marked: selected && _sidebarKeyboardFocused,
                        onClick: () => SelectPageInternal(item.Id, focusSidebar: false)));
                }

                if (group.Title == "Accounts")
                {
                    NavStack.Children.Add(BuildAddAccountSidebarButton());
                }
            }
        }
        else
        {
            NavStack.Children.Add(new Border { Height = 8 });
            var matches = GetFilteredNavItems(needle);
            if (_markedSearchIndex >= matches.Count) _markedSearchIndex = 0;

            for (int i = 0; i < matches.Count; i++)
            {
                int idx = i;
                var item = matches[i];
                bool selected = idx == _markedSearchIndex;
                NavStack.Children.Add(MakeNavRow(
                    item.Glyph,
                    item.Title,
                    selected: selected,
                    marked: selected,
                    onClick: () =>
                    {
                        _markedSearchIndex = idx;
                        SelectPageInternal(item.Id, focusSidebar: false);
                    }));
            }

            if (matches.Count == 0)
            {
                NavStack.Children.Add(new TextBlock
                {
                    Text = $"No settings match \"{_searchQuery}\"",
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    TextWrapping = TextWrapping.WrapWholeWords,
                    Margin = new Thickness(10, 10, 10, 10),
                });
            }
        }
    }

    private TextBlock MakeSidebarGroupLabel(string title)
    {
        var t = _themeStore.Active;
        return new TextBlock
        {
            Text = title,
            FontSize = 11,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.Text3Brush,
            Margin = new Thickness(10, 16, 10, 5),
        };
    }

    private UIElement MakeNavRow(string glyph, string title, bool selected, bool marked, Action onClick)
    {
        var t = _themeStore.Active;

        var grid = new Grid { Height = 28 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        if (selected)
        {
            var caret = new Border
            {
                Width = 2.5,
                Height = 12,
                CornerRadius = new CornerRadius(1.25),
                Background = t.AccentBrush,
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(1.5, 0, 0, 0),
                Visibility = marked ? Visibility.Visible : Visibility.Collapsed,
            };
            Grid.SetColumn(caret, 0);
            grid.Children.Add(caret);
            _selectedNavCaret = caret;
        }

        var icon = new TextBlock
        {
            Text = glyph,
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 12.5,
            Foreground = selected ? t.TextBrush : t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(icon, 1);
        grid.Children.Add(icon);

        var label = new TextBlock
        {
            Text = title,
            FontSize = 12.5,
            FontWeight = selected ? FontWeights.Medium : FontWeights.Normal,
            Foreground = selected ? t.TextBrush : t.Text2Brush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        var rowBtn = new Button
        {
            Content = grid,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2, 0, 2, 0),
            Background = selected ? t.FocusFillBrush : t.TransparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Height = 28,
            UseSystemFocusVisuals = true,
            IsTabStop = true,
        };

        rowBtn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(selected ? t.FocusFill : t.HoverFill);
        rowBtn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        rowBtn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        rowBtn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Colors.Transparent);

        ToolTipService.SetToolTip(rowBtn, title);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(rowBtn, title);
        rowBtn.Click += (_, _) => onClick();
        return rowBtn;
    }

    private UIElement BuildAddAccountSidebarButton()
    {
        var t = _themeStore.Active;

        var flyout = new MenuFlyout();

        var googleItem = new MenuFlyoutItem { Text = "Google Account…" };
        googleItem.Click += (_, _) => _ = AddAccountFromSidebarAsync(() => _onOAuthSignIn(OAuthProvider.Google));
        flyout.Items.Add(googleItem);

        var msItem = new MenuFlyoutItem { Text = "Microsoft 365 Account…" };
        msItem.Click += (_, _) => _ = AddAccountFromSidebarAsync(() => _onOAuthSignIn(OAuthProvider.Microsoft));
        flyout.Items.Add(msItem);

        var imapItem = new MenuFlyoutItem { Text = "IMAP Account…" };
        imapItem.Click += (_, _) => _ = AddAccountFromSidebarAsync(_onAddImap);
        flyout.Items.Add(imapItem);

        var grid = new Grid { Height = 28 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(8) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var plusIcon = new TextBlock
        {
            Text = _accountBusy ? "\uE823" : "\uE710",
            FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Center,
        };
        Grid.SetColumn(plusIcon, 1);
        grid.Children.Add(plusIcon);

        var label = new TextBlock
        {
            Text = _accountBusy ? "Signing in…" : "Add Account",
            FontSize = 12.5,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 0, 8, 0),
        };
        Grid.SetColumn(label, 2);
        grid.Children.Add(label);

        var btn = new Button
        {
            Content = grid,
            Flyout = flyout,
            IsEnabled = !_accountBusy,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Padding = new Thickness(2, 0, 2, 0),
            Background = t.TransparentBrush,
            BorderThickness = new Thickness(0),
            CornerRadius = new CornerRadius(8),
            Height = 28,
            UseSystemFocusVisuals = true,
            IsTabStop = true,
        };

        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(t.HoverFill);
        btn.Resources["ButtonBackgroundPressed"] = new SolidColorBrush(t.FocusFill);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(Colors.Transparent);
        btn.Resources["ButtonBorderBrushPressed"] = new SolidColorBrush(Colors.Transparent);
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(btn, "Add Account");
        return btn;
    }

    private async Task AddAccountFromSidebarAsync(Func<Task> action)
    {
        var beforeIds = _model.Accounts.Select(a => a.Id).ToHashSet();
        _accountBusy = true;
        SetSidebarStatus(null);
        RebuildNav();
        try
        {
            await action();
            _model.ReloadAccountsAsync();
            // Check core directly so we can jump straight to the newly added account page.
            var after = _model.Core.Accounts();
            var added = after.FirstOrDefault(a => !beforeIds.Contains(a.Id));
            if (added is not null)
            {
                SetSidebarStatus($"Added {added.Address}. Jolta is syncing it now.");
                SelectPage($"account:{added.Id}");
            }
        }
        catch (Exception ex)
        {
            SetSidebarStatus(FormatCoreError(ex));
        }
        finally
        {
            _accountBusy = false;
            RebuildNav();
            if (TryParseAccountPage(_currentPage, out _) || _currentPage == "accounts")
            {
                RebuildCurrentPage();
            }
        }
    }

    private void RebuildCurrentPage()
    {
        PageContainer.Children.Clear();

        if (TryParseAccountPage(_currentPage, out long accountId))
        {
            BuildAccountPage(accountId);
            return;
        }

        switch (_currentPage)
        {
            case "general":
                BuildGeneralPage();
                break;
            case "appearance":
                BuildAppearancePage();
                break;
            case "accounts":
                BuildEmptyAccountsPage();
                break;
            case "calendar":
                BuildCalendarPage();
                break;
            case "sections":
                BuildSectionsPage();
                break;
            case "vips":
                BuildVipsPage();
                break;
            case "snippets":
                BuildSnippetsPage();
                break;
            case "ai":
                BuildAiPage();
                break;
            case "agents":
                BuildAgentsPage();
                break;
            case "activity":
                BuildActivityPage();
                break;
            case "about":
                BuildAboutPage();
                break;
            default:
                BuildGeneralPage();
                break;
        }
    }

    // =========================================================================
    // MARK: - Shared macOS-Parity Graphite Building Blocks
    // =========================================================================

    private UIElement MakeSection(string title, IReadOnlyList<UIElement> rows, FrameworkElement? accessory = null, string? footer = null)
    {
        var t = _themeStore.Active;
        var section = new StackPanel { Spacing = 10 };

        var header = new Grid { Margin = new Thickness(4, 0, 4, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var heading = new TextBlock
        {
            Text = title,
            FontSize = 15,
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
                    Background = t.LineBrush,
                });
            }
            cardStack.Children.Add(rows[i]);
        }

        var card = new Border
        {
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(12),
            Child = cardStack,
        };
        section.Children.Add(card);

        if (!string.IsNullOrWhiteSpace(footer))
        {
            section.Children.Add(new TextBlock
            {
                Text = footer,
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
                Margin = new Thickness(4, 0, 4, 0),
            });
        }

        return section;
    }

    private UIElement MakeSettingRow(
        string title,
        string? detail,
        FrameworkElement? control,
        bool detailIsError = false,
        bool detailIsWarning = false)
    {
        var t = _themeStore.Active;
        var grid = new Grid
        {
            Padding = new Thickness(16, 11, 16, 11),
            ColumnSpacing = 20,
            MinHeight = 48,
        };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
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
                FontSize = 12,
                Foreground = detailIsError
                    ? t.DangerTextBrush
                    : detailIsWarning
                        ? t.WarningTextBrush
                        : t.Text3Brush,
                TextWrapping = TextWrapping.WrapWholeWords,
            });
        }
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

    private UIElement MakeValueRow(string title, string value)
    {
        var t = _themeStore.Active;
        var val = new TextBlock
        {
            Text = value,
            FontSize = 13,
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
        var stack = new StackPanel { Padding = new Thickness(16, 12, 16, 12), Spacing = 3, MinHeight = 48, VerticalAlignment = VerticalAlignment.Center };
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
            FontSize = 12,
            Foreground = t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });
        return stack;
    }

    private static UIElement MakeBlock(UIElement content) => new Border
    {
        Padding = new Thickness(16, 11, 16, 11),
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
            FontSize = 12,
            FontWeight = FontWeights.Medium,
            Foreground = t.Text2Brush,
        });
        stack.Children.Add(control);
        return stack;
    }

    private Button MakeChoiceCard(string title, string detail, bool selected, Action onClick, string? glyph = null)
    {
        var t = _themeStore.Active;
        var content = new StackPanel { Spacing = 5 };
        if (!string.IsNullOrEmpty(glyph))
        {
            content.Children.Add(new TextBlock
            {
                Text = glyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 14,
                Foreground = selected ? t.TextBrush : t.Text2Brush,
            });
        }
        content.Children.Add(new TextBlock
        {
            Text = title,
            FontSize = 13,
            FontWeight = FontWeights.SemiBold,
            Foreground = t.TextBrush,
        });
        content.Children.Add(new TextBlock
        {
            Text = detail,
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            TextWrapping = TextWrapping.WrapWholeWords,
        });

        var btn = new Button
        {
            Content = content,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            HorizontalContentAlignment = HorizontalAlignment.Left,
            VerticalContentAlignment = VerticalAlignment.Top,
            Padding = new Thickness(11, 10, 11, 10),
            Background = selected ? t.FocusFillBrush : t.BgBrush,
            BorderBrush = selected ? t.Text3Brush : t.LineBrush,
            BorderThickness = new Thickness(selected ? 1.5 : 1),
            CornerRadius = new CornerRadius(8),
        };
        btn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(selected ? t.FocusFill : t.HoverFill);
        btn.Resources["ButtonBorderBrushPointerOver"] = new SolidColorBrush(selected ? t.Text3 : t.Line);
        btn.Click += (_, _) => onClick();
        return btn;
    }

    private Border MakeKeyCap(string keyText)
    {
        var t = _themeStore.Active;
        return new Border
        {
            Background = t.KbdBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(8, 3, 8, 3),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = keyText,
                FontSize = 11.5,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Foreground = t.KbdTextBrush,
            },
        };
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
            CornerRadius = new CornerRadius(6),
        };
        combo.Resources["ComboBoxBorderBrushFocused"] = new SolidColorBrush(t.Accent);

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
        sw.Resources["ToggleSwitchFillOn"] = new SolidColorBrush(t.Accent);
        sw.Resources["ToggleSwitchFillOnPointerOver"] = new SolidColorBrush(t.Accent);
        sw.Resources["ToggleSwitchFillOnPressed"] = new SolidColorBrush(t.Accent);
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
            CornerRadius = new CornerRadius(6),
        };
        if (width is { } w) box.Width = w;
        if (mono) box.FontFamily = new FontFamily("Cascadia Mono, Consolas");
        box.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(t.Accent);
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
            CornerRadius = new CornerRadius(6),
        };
        box.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(t.Accent);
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
            CornerRadius = new CornerRadius(6),
            FontFamily = new FontFamily("Cascadia Mono, Consolas"),
        };
        box.Resources["TextControlBorderBrushFocused"] = new SolidColorBrush(t.Accent);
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
            CornerRadius = new CornerRadius(6),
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
            CornerRadius = new CornerRadius(6),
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
            CornerRadius = new CornerRadius(6),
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
}
