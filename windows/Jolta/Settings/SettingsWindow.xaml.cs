using System.Globalization;
using System.Text.Json;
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
/// General, Accounts, Appearance, AI, and Agents (MCP).
/// All mail, account, AI, section, snippet, and MCP state delegates to <see cref="Core"/>.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly record struct NavDef(string Id, string Title, string Glyph);

    private static readonly NavDef[] Pages =
    [
        new("general", "General", "\uE713"),
        new("accounts", "Accounts", "\uE77B"),
        new("appearance", "Appearance", "\uE790"),
        new("ai", "AI", "\uE945"),
        new("agents", "Agents (MCP)", "\uE950"),
    ];

    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private readonly Func<OAuthProvider, Task> _onOAuthSignIn;
    private readonly Func<long, Task> _onOAuthSignInAgain;
    private readonly Func<Task> _onAddImap;

    private string _currentPage = "general";

    // General page state
    private NotifySettings _notifySettings = new(NotifyScope.Important, true, BadgeScope.AllUnread);
    private string? _notifyError;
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

    // AI page state
    private AiSettingsInfo? _aiSettings;
    private string _aiProviderChoice = "off"; // "off" | "openai" | "anthropic" | "custom"
    private string _aiApiKeyDraft = "";
    private string _aiBaseUrlDraft = "";
    private string _aiModelDraft = "";
    private string? _aiError;
    private string? _aiStatus;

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
        string? initialPage = null)
    {
        _model = model;
        _themeStore = themeStore;
        _onOAuthSignIn = onOAuthSignIn;
        _onOAuthSignInAgain = onOAuthSignInAgain;
        _onAddImap = onAddImap;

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
        if (_currentPage == "general") LoadGeneralData();
        else if (_currentPage == "accounts") LoadAccountsData();
        else if (_currentPage == "ai") LoadAiData();
        else if (_currentPage == "agents") LoadAgentsData();

        RebuildNav();
        RebuildCurrentPage();
        PageScrollViewer.ChangeView(null, 0, null, disableAnimation: true);
    }

    private static string NormalizePage(string? page)
    {
        if (string.IsNullOrWhiteSpace(page)) return "general";
        return page.Trim().ToLowerInvariant() switch
        {
            "general" or "sections" or "snippets" or "notifications" => "general",
            "accounts" or "account" => "accounts",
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

        // 1. Provider selector (Off / OpenAI / Anthropic / Custom)
        var providerGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 4; i++) providerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var providers = new (string Key, string Title, string Detail)[]
        {
            ("off", "Off", "No AI calls"),
            ("openai", "OpenAI", "Your API key"),
            ("anthropic", "Anthropic", "Your API key"),
            ("custom", "Custom", "OpenAI-compatible"),
        };

        for (int i = 0; i < providers.Length; i++)
        {
            var p = providers[i];
            var card = MakeChoiceCard(
                p.Title,
                p.Detail,
                selected: _aiProviderChoice == p.Key,
                onClick: () => PickAiProvider(p.Key));
            Grid.SetColumn(card, i);
            providerGrid.Children.Add(card);
        }

        string providerFooter = _aiProviderChoice switch
        {
            "off" => "AI is off. Jolta never sends mail to any model until you choose a provider.",
            "openai" => "Jolta sends only the conversation you summarize, sort, or draft directly to OpenAI under your API key.",
            "anthropic" => "Jolta sends only the conversation you summarize, sort, or draft directly to Anthropic under your API key.",
            _ => "Connect an OpenAI-compatible endpoint such as Ollama, LM Studio, or an internal proxy.",
        };

        PageContainer.Children.Add(MakeSection("Provider", [MakeBlock(providerGrid)], footer: providerFooter));

        // 2. Provider credentials & model configuration
        if (_aiProviderChoice != "off" && _aiSettings is not null)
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

        // 3. AI Features (Auto-sorting + Auto-summary toggles)
        bool aiEnabled = _aiSettings?.Provider is not null && _aiProviderChoice != "off";
        var sortToggle = MakeToggleSwitch(_aiSettings?.SortsMail ?? false, on => ToggleAiSort(on), enabled: aiEnabled);
        var summaryToggle = MakeToggleSwitch(_aiSettings?.AutoSummary ?? false, on => ToggleAiSummary(on), enabled: aiEnabled);

        PageContainer.Children.Add(MakeSection(
            "Features",
            [
                MakeSettingRow(
                    "Sort new mail",
                    "Marks conversations waiting for your reply and files new mail by category for search and sections.",
                    sortToggle),
                MakeSettingRow(
                    "Summarize long conversations as they open",
                    "Automatically summarizes threads with three or more messages or one long message.",
                    summaryToggle),
            ],
            footer: aiEnabled ? null : "Choose a provider above to enable automatic sorting and summaries."));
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
            _aiError = null;
        }
        catch (Exception ex)
        {
            _aiError = ex.Message;
            RebuildCurrentPage();
        }
    }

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

    private string McpHelperPath => System.IO.Path.Combine(AppContext.BaseDirectory, "jolta-mcp.exe");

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
            string snippet = BuildMcpConfigSnippet(McpHelperPath, _issuedToken);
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

    private static string BuildMcpConfigSnippet(string helperPath, string token)
    {
        var payload = new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["jolta"] = new
                {
                    command = helperPath,
                    env = new Dictionary<string, string>
                    {
                        ["JOLTA_MCP_TOKEN"] = token,
                    },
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

    private UIElement MakeSettingRow(string title, string? detail, FrameworkElement control)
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
                Foreground = t.Text3Brush,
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
