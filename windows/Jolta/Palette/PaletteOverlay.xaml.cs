using System.Globalization;
using static Jolta.Palette.PaletteSearch;
using JoltaFFI;
using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace Jolta.Palette;

/// <summary>
/// Graphite command palette, snooze/move/label/theme pickers, and filterable
/// two-column keyboard shortcuts sheet, mirroring apple/Jolta/Palette.swift.
/// </summary>
public sealed partial class PaletteOverlay : UserControl
{
    private sealed record PaletteItem(
        string Id,
        string Title,
        string IconGlyph,
        Action Run,
        string Detail = "",
        string? Keys = null,
        string? SearchAliases = null,
        GraphiteTheme? Theme = null,
        bool KeepsOpen = false,
        bool Checked = false);

    private sealed record ShortcutEntry(string Group, string[] Keys, string Title);

    private sealed class RowVisual
    {
        public required Border Root { get; init; }
        public required Polygon FocusCaret { get; init; }
        public required List<(Border Box, TextBlock Label)> KeyCaps { get; init; }
        public required PaletteItem Item { get; init; }
    }

    private static readonly ShortcutEntry[] AllShortcuts =
    [
        // Navigation
        new("Navigation", ["J"], "Next Conversation"),
        new("Navigation", ["K"], "Previous Conversation"),
        new("Navigation", ["Shift+J"], "Extend Selection Down"),
        new("Navigation", ["Shift+K"], "Extend Selection Up"),
        new("Navigation", ["Enter"], "Open Conversation"),
        new("Navigation", ["Space"], "Scroll Conversation Down"),
        new("Navigation", ["Shift+Space"], "Scroll Conversation Up"),
        new("Navigation", ["Tab"], "Next Inbox Section / Scope"),
        new("Navigation", ["Shift+Tab"], "Previous Inbox Section"),
        new("Navigation", ["/"], "Search Mail"),
        new("Navigation", ["Ctrl+F"], "Find in Conversation"),
        new("Navigation", ["Esc"], "Close / Clear Selection"),

        // Triage & Actions
        new("Triage & Actions", ["E"], "Archive"),
        new("Triage & Actions", ["#"], "Move to Trash"),
        new("Triage & Actions", ["U"], "Mark Read or Unread"),
        new("Triage & Actions", ["S"], "Star or Unstar"),
        new("Triage & Actions", ["H"], "Snooze…"),
        new("Triage & Actions", ["V"], "Move to Folder…"),
        new("Triage & Actions", ["L"], "Label…"),
        new("Triage & Actions", ["X"], "Select or Deselect Conversation"),
        new("Triage & Actions", ["!"], "Mark Sender as VIP or Not"),
        new("Triage & Actions", ["Ctrl+U"], "Unsubscribe and Archive"),
        new("Triage & Actions", ["Z"], "Undo Last Action"),
        new("Triage & Actions", ["D"], "Save Attachments…"),

        // Compose & Messages
        new("Compose & Messages", ["C"], "New Message / Resume Draft"),
        new("Compose & Messages", ["Ctrl+N"], "New Message"),
        new("Compose & Messages", ["R"], "Reply (or Reply All per Settings)"),
        new("Compose & Messages", ["Shift+R"], "Alternate Reply (Sender / All)"),
        new("Compose & Messages", ["A"], "Reply All"),
        new("Compose & Messages", ["F"], "Forward"),
        new("Compose & Messages", ["Ctrl+J"], "Summarize Conversation"),

        // Go To
        new("Go To", ["G", "I"], "Go to Inbox"),
        new("Go To", ["G", "S"], "Go to Starred"),
        new("Go To", ["G", "H"], "Go to Snoozed"),
        new("Go To", ["G", "T"], "Go to Sent"),
        new("Go To", ["G", "D"], "Go to Drafts"),
        new("Go To", ["G", "E"], "Go to Archive"),

        // View & Window
        new("View & Window", ["Ctrl+K"], "Command Palette"),
        new("View & Window", ["?"], "Keyboard Shortcuts"),
        new("View & Window", ["Ctrl+Shift+S"], "Toggle Sidebar"),
        new("View & Window", ["Ctrl+Shift+T"], "Toggle Dark / Light"),
        new("View & Window", ["Ctrl++"], "Zoom Reader In"),
        new("View & Window", ["Ctrl+-"], "Zoom Reader Out"),
        new("View & Window", ["Ctrl+0"], "Reset Reader Zoom"),
    ];

    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action<MailCommand>? _runCommand;
    private Action? _onClosed;

    private string _mode = "commands";
    private bool _isOpen;
    private int _selectedIndex;
    private bool _suppressFilterEvent;
    private bool _committedTheme;
    private List<PaletteItem> _visibleItems = [];
    private List<RowVisual> _rowVisuals = [];
    private LabelChoice[] _cachedLabels = [];
    private long? _labelThreadId;
    private Point? _lastPointerPos;
    private readonly SolidColorBrush _filterText = new();
    private readonly SolidColorBrush _filterPlaceholder = new();

    public bool IsOpen => _isOpen;

    public PaletteOverlay()
    {
        InitializeComponent();
        // The focused TextBox keeps the brush it resolved when focus entered.
        var transparent = new SolidColorBrush(Microsoft.UI.Colors.Transparent);
        FilterBox.Foreground = _filterText;
        FilterBox.Resources["TextControlForeground"] = _filterText;
        FilterBox.Resources["TextControlForegroundPointerOver"] = _filterText;
        FilterBox.Resources["TextControlForegroundFocused"] = _filterText;
        FilterBox.Resources["TextControlPlaceholderForeground"] = _filterPlaceholder;
        FilterBox.Resources["TextControlPlaceholderForegroundPointerOver"] = _filterPlaceholder;
        FilterBox.Resources["TextControlPlaceholderForegroundFocused"] = _filterPlaceholder;
        FilterBox.Resources["TextControlBackground"] = transparent;
        FilterBox.Resources["TextControlBackgroundPointerOver"] = transparent;
        FilterBox.Resources["TextControlBackgroundFocused"] = transparent;
        FilterBox.Resources["TextControlBorderBrush"] = transparent;
        FilterBox.Resources["TextControlBorderBrushPointerOver"] = transparent;
        FilterBox.Resources["TextControlBorderBrushFocused"] = transparent;
        SizeChanged += (_, _) =>
        {
            if (_isOpen && _mode == "themes")
            {
                FitThemePanel();
                ScrollSelectedIntoView();
            }
        };
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Action<MailCommand> runCommand, Action onClosed)
    {
        _model = model;
        _themeStore = themeStore;
        _runCommand = runCommand;
        _onClosed = onClosed;
        ApplyTheme();
    }

    public void Open(string mode)
    {
        if (_model is null || _themeStore is null) return;

        var normalized = NormalizeMode(mode);

        // End any stale theme preview if switching away from themes mode.
        if (_isOpen && _mode == "themes" && normalized != "themes")
        {
            _themeStore.EndPreview();
        }

        // Validate thread-dependent pickers before opening, matching macOS behavior.
        if (normalized == "snooze" || normalized == "move" || normalized == "label")
        {
            long? targetId = ActiveThreadId();
            if (targetId is null)
            {
                _model.ShowToast("Select a conversation first");
                if (_isOpen) Close();
                return;
            }

            if (normalized == "label")
            {
                try
                {
                    _cachedLabels = _model.Core.ThreadLabels(targetId.Value);
                    _labelThreadId = targetId.Value;
                }
                catch (Exception ex)
                {
                    _model.ShowToast(ex.Message);
                    if (_isOpen) Close();
                    return;
                }
            }
        }

        _mode = normalized;
        _isOpen = true;
        _committedTheme = false;
        _selectedIndex = 0;
        _lastPointerPos = null;

        Visibility = Visibility.Visible;

        bool isHelp = _mode == "help";
        PalettePanel.Visibility = isHelp ? Visibility.Collapsed : Visibility.Visible;
        HelpPanel.Visibility = isHelp ? Visibility.Visible : Visibility.Collapsed;

        _suppressFilterEvent = true;
        try
        {
            FilterBox.Text = "";
            HelpFilterBox.Text = "";
        }
        finally
        {
            _suppressFilterEvent = false;
        }

        ConfigureModeChrome();
        ApplyTheme();

        if (isHelp)
        {
            RebuildHelpSheet();
            FocusTextBox(HelpFilterBox);
        }
        else
        {
            RebuildList();
            FocusTextBox(FilterBox);
        }
    }

    public void Close()
    {
        if (!_isOpen) return;

        bool wasThemes = _mode == "themes";
        _isOpen = false;
        _visibleItems.Clear();
        _rowVisuals.Clear();
        ItemsStack.Children.Clear();
        Visibility = Visibility.Collapsed;
        PalettePanel.Visibility = Visibility.Collapsed;
        HelpPanel.Visibility = Visibility.Collapsed;

        if (wasThemes && !_committedTheme)
        {
            _themeStore?.EndPreview();
        }
        _committedTheme = false;

        _onClosed?.Invoke();
    }

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (!_isOpen) return false;

        bool ctrl = KeyRouter.IsKeyDown(VirtualKey.Control);
        bool shift = KeyRouter.IsKeyDown(VirtualKey.Shift);
        bool alt = KeyRouter.IsKeyDown(VirtualKey.Menu);

        if (e.Key == VirtualKey.Escape)
        {
            e.Handled = true;
            Close();
            return true;
        }

        if (ctrl && !alt && e.Key == VirtualKey.K)
        {
            e.Handled = true;
            if (_mode == "commands")
            {
                Close();
            }
            else
            {
                Open("commands");
            }
            return true;
        }

        if (_mode == "help")
        {
            if (e.Key == (VirtualKey)191 && shift && string.IsNullOrEmpty(HelpFilterBox.Text))
            {
                e.Handled = true;
                Close();
                return true;
            }
            if (e.Key == VirtualKey.Down && !ctrl && !alt)
            {
                HelpScrollViewer.ChangeView(null, HelpScrollViewer.VerticalOffset + 48, null);
                e.Handled = true;
                return true;
            }
            if (e.Key == VirtualKey.Up && !ctrl && !alt)
            {
                HelpScrollViewer.ChangeView(null, Math.Max(0, HelpScrollViewer.VerticalOffset - 48), null);
                e.Handled = true;
                return true;
            }
            if (e.Key == VirtualKey.PageDown)
            {
                HelpScrollViewer.ChangeView(null, HelpScrollViewer.VerticalOffset + 240, null);
                e.Handled = true;
                return true;
            }
            if (e.Key == VirtualKey.PageUp)
            {
                HelpScrollViewer.ChangeView(null, Math.Max(0, HelpScrollViewer.VerticalOffset - 240), null);
                e.Handled = true;
                return true;
            }

            // Swallow from KeyRouter so background mail shortcuts never fire while help is open,
            // while leaving e.Handled = false so HelpFilterBox receives typing naturally.
            return true;
        }

        // List navigation: Down / Ctrl+N, Up / Ctrl+P, Enter, Backspace in empty themes mode
        if ((e.Key == VirtualKey.Down && !alt) || (ctrl && !alt && !shift && e.Key == VirtualKey.N))
        {
            e.Handled = true;
            MoveSelection(1);
            return true;
        }

        if ((e.Key == VirtualKey.Up && !alt) || (ctrl && !alt && !shift && e.Key == VirtualKey.P))
        {
            e.Handled = true;
            MoveSelection(-1);
            return true;
        }

        if (e.Key == VirtualKey.Enter && !alt)
        {
            e.Handled = true;
            ExecuteSelected();
            return true;
        }

        if (e.Key == VirtualKey.Back && !ctrl && !alt && _mode == "themes" && string.IsNullOrEmpty(FilterBox.Text))
        {
            e.Handled = true;
            Open("commands");
            return true;
        }

        // Keep all other keys out of KeyRouter while the overlay is modal,
        // allowing FilterBox to process typing and text-editing chords normally.
        return true;
    }

    public void ApplyTheme()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        OverlayRoot.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;

        byte backdropAlpha = _mode == "themes" ? (byte)0 : (byte)0x61;
        Backdrop.Background = new SolidColorBrush(Color.FromArgb(backdropAlpha, 0, 0, 0));

        // Command/picker panel
        PalettePanel.Background = t.RaiseBrush;
        PalettePanel.BorderBrush = t.LineBrush;

        HeaderGrid.BorderBrush = t.Line2Brush;
        HeaderIcon.Foreground = t.Text3Brush;
        _filterText.Color = t.Text;
        _filterPlaceholder.Color = t.Text3;
        ContextSubjectText.Foreground = t.Text3Brush;

        PaletteFooterGrid.BorderBrush = t.Line2Brush;
        RebuildPaletteFooter(t);

        // Help panel
        HelpPanel.Background = t.RaiseBrush;
        HelpPanel.BorderBrush = t.LineBrush;
        HelpHeaderGrid.BorderBrush = t.Line2Brush;
        HelpTitleText.Foreground = t.TextBrush;
        HelpFilterBox.Background = t.BgBrush;
        HelpFilterBox.BorderBrush = t.LineBrush;
        HelpFilterBox.Foreground = t.TextBrush;
        HelpFilterBox.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
        HelpFooterGrid.BorderBrush = t.Line2Brush;
        RebuildHelpFooter(t);

        if (!_isOpen) return;

        if (_mode == "help")
        {
            RebuildHelpSheet();
        }
        else
        {
            // Re-render row visuals with the updated theme brushes without disturbing selection or preview loop.
            RenderListItems();
        }
    }

    // MARK: - Mode Chrome & Focus

    private void FitThemePanel()
    {
        PalettePanel.Width = Math.Clamp(ActualWidth - 16, 0, 252);
        PalettePanel.MaxHeight = Math.Max(0, ActualHeight - 16);
    }

    private void ConfigureModeChrome()
    {
        bool themes = _mode == "themes";
        PalettePanel.HorizontalAlignment = themes ? HorizontalAlignment.Left : HorizontalAlignment.Center;
        PalettePanel.Margin = themes ? new Thickness(8) : new Thickness(24, 92, 24, 24);
        ListScrollViewer.MaxHeight = themes ? 620 : 380;
        PaletteFooterHints.Spacing = themes ? 8 : 14;
        if (themes)
            FitThemePanel();
        else
        {
            PalettePanel.Width = 560;
            PalettePanel.MaxHeight = double.PositiveInfinity;
        }

        (string placeholder, string glyph) = _mode switch
        {
            "snooze" => ("Snooze until… tomorrow 9am, mon, in 2h", "\uE823"),
            "move" => ("Move to folder", "\uE8B7"),
            "label" => ("Add or remove a label", "\uE8EC"),
            "themes" => ("Search by theme or mode", "\uE790"),
            _ => ("Type a command, mailbox or section", "\uE721"),
        };

        FilterBox.PlaceholderText = placeholder;
        HeaderIcon.Text = glyph;

        bool showSubject = _mode is "snooze" or "move" or "label";
        var subject = _model?.CursorRow?.Subject ?? _model?.OpenThread?.Subject;
        if (showSubject && !string.IsNullOrWhiteSpace(subject))
        {
            ContextSubjectText.Text = subject;
            ContextSubjectText.Visibility = Visibility.Visible;
        }
        else
        {
            ContextSubjectText.Text = "";
            ContextSubjectText.Visibility = Visibility.Collapsed;
        }
    }

    private void FocusTextBox(TextBox box)
    {
        box.Focus(FocusState.Programmatic);
        DispatcherQueue?.TryEnqueue(() =>
        {
            if (_isOpen)
            {
                box.Focus(FocusState.Programmatic);
            }
        });
    }

    private static string NormalizeMode(string? mode) => (mode ?? "commands").Trim().ToLowerInvariant() switch
    {
        "snooze" => "snooze",
        "move" => "move",
        "label" => "label",
        "themes" or "theme" => "themes",
        "help" or "shortcuts" => "help",
        _ => "commands",
    };

    private long? ActiveThreadId()
    {
        if (_model is null) return null;
        if (_model.CursorRow is { } row) return row.ThreadId;
        if (_model.SelectedThreadId is { } sel) return sel;
        if (_model.SelectedThreadIds.Count > 0) return _model.SelectedThreadIds[0];
        return null;
    }

    private bool HasActiveThread() => ActiveThreadId() is not null;

    private bool ActiveAccountHasLabels()
    {
        if (_model?.CursorRow is not { } row) return false;
        return _model.Accounts.FirstOrDefault(a => a.Id == row.AccountId)?.Account.HasLabels == true;
    }

    // MARK: - Item Builders

    private List<PaletteItem> BuildItems(string query)
    {
        var trimmed = query.Trim();

        if (_mode == "snooze")
        {
            return BuildSnoozeItems(trimmed);
        }

        if (_mode == "themes") return BuildThemeItems(trimmed);

        List<PaletteItem> all = _mode switch
        {
            "move" => BuildMoveItems(),
            "label" => BuildLabelItems(),
            _ => BuildCommandItems(),
        };

        if (string.IsNullOrEmpty(trimmed))
        {
            return all;
        }

        string needle = Fold(trimmed);
        var scored = new List<(int Score, int Order, PaletteItem Item)>();
        for (int i = 0; i < all.Count; i++)
        {
            var item = all[i];
            int? best = ScoreMatch(Fold(item.Title), needle);
            if (!string.IsNullOrEmpty(item.SearchAliases))
            {
                int? aliasScore = ScoreMatch(Fold(item.SearchAliases), needle);
                if (aliasScore is not null && (best is null || aliasScore > best))
                {
                    best = aliasScore - 10;
                }
            }
            if (!string.IsNullOrEmpty(item.Detail))
            {
                int? detailScore = ScoreMatch(Fold(item.Detail), needle);
                if (detailScore is not null && (best is null || detailScore - 60 > best))
                {
                    best = detailScore - 60;
                }
            }
            if (best is { } s)
            {
                scored.Add((s, i, item));
            }
        }

        scored.Sort((a, b) =>
        {
            int cmp = b.Score.CompareTo(a.Score);
            return cmp != 0 ? cmp : a.Order.CompareTo(b.Order);
        });

        var result = scored.Select(x => x.Item).ToList();

        if (_mode == "commands" && _model is not null)
        {
            var searchText = trimmed;
            result.Add(new PaletteItem(
                Id: "search-fallback",
                Title: $"Search for “{searchText}”",
                IconGlyph: "\uE721",
                Run: () =>
                {
                    _model.SetSource(new ListSource.AllMail());
                    _model.SetSearch(searchText);
                }));
        }

        return result;
    }

    private List<PaletteItem> BuildCommandItems()
    {
        var items = new List<PaletteItem>();
        if (_model is null || _themeStore is null || _runCommand is null) return items;

        bool hasThread = HasActiveThread();
        bool hasLabels = ActiveAccountHasLabels();
        var run = _runCommand;
        var model = _model;
        var themeStore = _themeStore;

        // Primary compose & search
        items.Add(new PaletteItem("compose", "New Message", "\uE70F", () => run(MailCommand.Compose), Keys: "C", SearchAliases: "Compose Write"));
        items.Add(new PaletteItem("search", "Search Mail", "\uE721", () => run(MailCommand.Search), Keys: "/"));

        // Conversation actions
        if (hasThread)
        {
            items.Add(new PaletteItem("archive", "Archive", "\uE7B8", () => run(MailCommand.Archive), Keys: "E"));
            items.Add(new PaletteItem("trash", "Move to Trash", "\uE74D", () => run(MailCommand.Trash), Keys: "#", SearchAliases: "Trash Delete"));
            items.Add(new PaletteItem("toggle-read", "Mark Read or Unread", "\uE715", () => run(MailCommand.ToggleRead), Keys: "U", SearchAliases: "Toggle Read Unread"));
            items.Add(new PaletteItem("star", "Star or Unstar", "\uE734", () => run(MailCommand.Star), Keys: "S", SearchAliases: "Star Flag"));
            items.Add(new PaletteItem("snooze", "Snooze…", "\uE823", () => Open("snooze"), Keys: "H", KeepsOpen: true));
            items.Add(new PaletteItem("move", "Move to…", "\uE8B7", () => Open("move"), Keys: "V", SearchAliases: "Move Folder", KeepsOpen: true));
            if (hasLabels)
            {
                items.Add(new PaletteItem("label", "Label…", "\uE8EC", () => Open("label"), Keys: "L", KeepsOpen: true));
            }
            bool defaultAll = _model?.DefaultReplyMode == DefaultReplyMode.ReplyAll;
            items.Add(new PaletteItem(
                "reply",
                defaultAll ? "Reply All" : "Reply",
                defaultAll ? "\uE8C2" : "\uE97A",
                () => run(MailCommand.Reply),
                Keys: "R"));
            items.Add(new PaletteItem(
                "reply-alt",
                defaultAll ? "Reply to Sender" : "Reply All",
                defaultAll ? "\uE97A" : "\uE8C2",
                () => run(MailCommand.AlternateReply),
                Keys: defaultAll ? "Shift+R" : "A"));
            items.Add(new PaletteItem("forward", "Forward", "\uE72A", () => run(MailCommand.Forward), Keys: "F"));
            items.Add(new PaletteItem("toggle-vip", "Toggle VIP", "\uE735", () => run(MailCommand.ToggleVip), Keys: "!", SearchAliases: "Mark Sender as VIP"));
            items.Add(new PaletteItem("unsubscribe", "Unsubscribe", "\uE8F8", () => run(MailCommand.Unsubscribe), Keys: "Ctrl+U", SearchAliases: "Unsubscribe and Archive"));
            items.Add(new PaletteItem("find", "Find in Conversation", "\uE721", () => run(MailCommand.Find), Keys: "Ctrl+F"));
            items.Add(new PaletteItem("save-attachments", "Save Attachments…", "\uE896", () => run(MailCommand.SaveAttachments), Keys: "D"));
            items.Add(new PaletteItem("select", "Select or Deselect Conversation", "\uE73A", () => run(MailCommand.Select), Keys: "X"));
        }

        items.Add(new PaletteItem("undo", "Undo", "\uE7A7", () => run(MailCommand.Undo), Keys: "Z"));

        // Navigation destinations
        items.Add(new PaletteItem("go-inbox", "Go to Inbox", "\uE896", () => run(MailCommand.GoInbox), Keys: "G I"));
        items.Add(new PaletteItem("go-starred", "Go to Starred", "\uE734", () => run(MailCommand.GoStarred), Keys: "G S", SearchAliases: "Starred"));
        items.Add(new PaletteItem("go-snoozed", "Go to Snoozed", "\uE823", () => run(MailCommand.GoSnoozed), Keys: "G H", SearchAliases: "Snoozed"));
        items.Add(new PaletteItem("go-sent", "Go to Sent", "\uE724", () => run(MailCommand.GoSent), Keys: "G T", SearchAliases: "Sent"));
        items.Add(new PaletteItem("go-drafts", "Go to Drafts", "\uE70F", () => run(MailCommand.GoDrafts), Keys: "G D", SearchAliases: "Drafts"));
        items.Add(new PaletteItem("go-archive", "Go to Archive", "\uE7B8", () => run(MailCommand.GoArchive), Keys: "G E", SearchAliases: "Archive"));

        // Split-inbox sections
        foreach (var sec in model.Sections)
        {
            var captured = sec;
            items.Add(new PaletteItem(
                Id: $"section-{sec.Id}",
                Title: $"Show {sec.Name}",
                IconGlyph: "\uE8A9",
                Run: () =>
                {
                    model.SetSource(new ListSource.UnifiedInbox());
                    model.SetSection(captured);
                },
                Detail: sec.Query));
        }

        // Account mailboxes
        foreach (var acc in model.Accounts)
        {
            foreach (var box in acc.Mailboxes)
            {
                var capturedBox = box;
                items.Add(new PaletteItem(
                    Id: $"box-{box.Id}",
                    Title: $"Go to {box.Name}",
                    IconGlyph: RoleGlyph(box.Role),
                    Run: () =>
                    {
                        model.SetSearch("");
                        model.SetSource(new ListSource.Mailbox(capturedBox.Id, capturedBox.Name));
                    },
                    Detail: acc.Title));
            }
        }

        // List, scheduling, AI, theme, window, sync, help
        items.Add(new PaletteItem("summarize", "Summarize Conversation", "\uE945", () => run(MailCommand.Summarize), Keys: "Ctrl+J", SearchAliases: "AI Summary"));
        items.Add(new PaletteItem("find-time", "Find a Time…", "\uE787", () => run(MailCommand.FindTime), SearchAliases: "Availability Schedule Meeting"));
        items.Add(new PaletteItem("book-hold", "Book Held Time", "\uE787", () => run(MailCommand.BookHold), Keys: "B", SearchAliases: "Holds Calendar"));
        items.Add(new PaletteItem("quick-create", "Quick Create Event…", "\uE710", () => run(MailCommand.QuickCreate), Keys: "Q", SearchAliases: "New Meeting Calendar"));
        items.Add(new PaletteItem("go-to-date", "Go to Date…", "\uE787", () => run(MailCommand.GoToDate), Keys: "G", SearchAliases: "Jump Date Calendar"));
        items.Add(new PaletteItem("out-of-office", "Out of Office…", "\uE708", () => run(MailCommand.OutOfOffice), SearchAliases: "Away Vacation Auto Reply"));
        items.Add(new PaletteItem("focus-time", "Focus Time…", "\uE708", () => run(MailCommand.FocusTime), SearchAliases: "Block Focus Calendar"));
        items.Add(new PaletteItem("toggle-day-panel", "Toggle Today Panel", "\uE787", () => run(MailCommand.ToggleDayPanel), Keys: "Shift+C", SearchAliases: "Today Calendar Sidebar"));
        items.Add(new PaletteItem("mode-mail", "Switch to Mail", "\uE715", () => run(MailCommand.ModeMail), Keys: "Ctrl+1"));
        items.Add(new PaletteItem("mode-calendar", "Switch to Calendar", "\uE787", () => run(MailCommand.ModeCalendar), Keys: "Ctrl+2"));
        items.Add(new PaletteItem("open-settings", "Open Settings", "\uE713", () => run(MailCommand.OpenSettings), Keys: "Ctrl+,", SearchAliases: "Preferences"));
        items.Add(new PaletteItem("calendar-settings", "Calendar Settings", "\uE787", () => model.RequestSettings("calendar"), SearchAliases: "Working Hours Subscriptions Zoom"));
        items.Add(new PaletteItem("mark-all-read", "Mark All as Read", "\uE8C3", () => model.MarkAllRead(), Detail: model.Source.Title));
        items.Add(new PaletteItem("switch-theme", "Switch Theme…", "\uE790", () => Open("themes"), SearchAliases: "Change Theme Palette Appearance", KeepsOpen: true));
        items.Add(new PaletteItem("toggle-theme", "Toggle Dark/Light", "\uE793", () => run(MailCommand.ToggleTheme), Keys: "Ctrl+Shift+T", SearchAliases: "Dark Light Mode"));

        if (themeStore.Preference != ThemeModePreference.System)
        {
            items.Add(new PaletteItem(
                Id: "match-system",
                Title: "Match Windows Appearance",
                IconGlyph: "\uE793",
                Run: () =>
                {
                    themeStore.SetPreference(ThemeModePreference.System);
                    model.ShowToast($"Matching Windows appearance ({themeStore.LightPalette.Name} / {themeStore.DarkPalette.Name})");
                }));
        }

        items.Add(new PaletteItem("toggle-sidebar", "Toggle Sidebar", "\uE700", () => run(MailCommand.ToggleSidebar), Keys: "Ctrl+Shift+S"));
        items.Add(new PaletteItem("zoom-in", "Zoom Reader In", "\uE8A3", () => run(MailCommand.ZoomIn), Keys: "Ctrl++"));
        items.Add(new PaletteItem("zoom-out", "Zoom Reader Out", "\uE71F", () => run(MailCommand.ZoomOut), Keys: "Ctrl+-"));
        items.Add(new PaletteItem("zoom-reset", "Reset Reader Zoom", "\uE72C", () => run(MailCommand.ZoomReset), Keys: "Ctrl+0"));
        items.Add(new PaletteItem("sync-now", "Sync Now", "\uE895", () => model.Core.SyncNow()));
        items.Add(new PaletteItem("help", "Keyboard Shortcuts", "\uE765", () => Open("help"), Keys: "?", SearchAliases: "Help Keys", KeepsOpen: true));

        return items;
    }

    private List<PaletteItem> BuildSnoozeItems(string typed)
    {
        var items = new List<PaletteItem>();
        if (_model is null) return items;

        var model = _model;
        int utcOffset = model.UtcOffsetSeconds;

        // 1. Natural language time parsing via Rust Core
        if (!string.IsNullOrWhiteSpace(typed))
        {
            try
            {
                long? parsed = model.Core.ParseTime(typed, utcOffset);
                if (parsed is { } until)
                {
                    string when = FormatSnoozeWhen(until);
                    items.Add(new PaletteItem(
                        Id: "snooze-typed",
                        Title: $"Snooze until {when}",
                        IconGlyph: "\uE823",
                        Run: () => model.Act(new ThreadAction.Snooze(until), $"Snoozed until {when}")));
                }
            }
            catch
            {
                // Ignore parse errors and fall through to presets
            }
        }

        // 2. Presets from Rust Core
        try
        {
            var presets = model.Core.SnoozePresets(utcOffset);
            foreach (var preset in presets)
            {
                string when = FormatSnoozeWhen(preset.At);
                if (!string.IsNullOrEmpty(typed) &&
                    !preset.Label.Contains(typed, StringComparison.OrdinalIgnoreCase) &&
                    !when.Contains(typed, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                long until = preset.At;
                string label = when;
                items.Add(new PaletteItem(
                    Id: $"snooze-preset-{preset.Label}",
                    Title: preset.Label,
                    IconGlyph: "\uE823",
                    Run: () => model.Act(new ThreadAction.Snooze(until), $"Snoozed until {label}"),
                    Detail: when));
            }
        }
        catch
        {
            // Core presets unavailable; leave any parsed result intact
        }

        return items;
    }

    private List<PaletteItem> BuildMoveItems()
    {
        var items = new List<PaletteItem>();
        if (_model is null) return items;

        var model = _model;
        long? cursorAccountId = model.CursorRow?.AccountId;

        IEnumerable<AccountSection> targetAccounts = cursorAccountId is { } aid
            ? model.Accounts.Where(a => a.Id == aid)
            : model.Accounts;

        var accountList = targetAccounts.ToList();
        if (accountList.Count == 0)
        {
            accountList = model.Accounts.ToList();
        }

        bool multiAccount = accountList.Count > 1;
        foreach (var acc in accountList)
        {
            foreach (var box in acc.Mailboxes)
            {
                if (string.Equals(box.Role, "snoozed", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(box.Role, "drafts", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var captured = box;
                string detail = multiAccount
                    ? (string.IsNullOrEmpty(box.Role) ? acc.Title : $"{acc.Title} · {box.Role}")
                    : (box.Role ?? "");

                items.Add(new PaletteItem(
                    Id: $"move-{box.Id}",
                    Title: box.Name,
                    IconGlyph: RoleGlyph(box.Role),
                    Run: () => model.Act(new ThreadAction.MoveTo(captured.Id), $"Moved to {captured.Name}"),
                    Detail: detail));
            }
        }

        return items;
    }

    private List<PaletteItem> BuildLabelItems()
    {
        var items = new List<PaletteItem>();
        if (_model is null || _labelThreadId is not { } threadId) return items;

        var model = _model;
        foreach (var label in _cachedLabels)
        {
            var captured = label;
            items.Add(new PaletteItem(
                Id: $"label-{label.MailboxId}",
                Title: label.Name,
                IconGlyph: "\uE8EC",
                Checked: label.Applied,
                Run: () =>
                {
                    if (captured.Applied)
                    {
                        model.Act(new ThreadAction.RemoveLabel(captured.MailboxId), $"Removed {captured.Name}", threadId);
                    }
                    else
                    {
                        model.Act(new ThreadAction.AddLabel(captured.MailboxId), $"Labelled {captured.Name}", threadId);
                    }
                }));
        }

        return items;
    }

    private List<PaletteItem> BuildThemeItems(string query)
    {
        var items = new List<PaletteItem>();
        if (_model is null || _themeStore is null) return items;

        var model = _model;
        var themeStore = _themeStore;

        if (query.Length == 0)
        {
            items.Add(new PaletteItem(
                Id: "themes-back",
                Title: "Back to Commands",
                IconGlyph: "\uE76B",
                Run: () => Open("commands"),
                KeepsOpen: true));

            if (themeStore.Preference != ThemeModePreference.System)
            {
                items.Add(new PaletteItem(
                    Id: "themes-match-system",
                    Title: "Match Windows Appearance",
                    IconGlyph: "\uE793",
                    Run: () =>
                    {
                        _committedTheme = true;
                        themeStore.SetPreference(ThemeModePreference.System);
                        model.ShowToast($"Matching Windows appearance ({themeStore.LightPalette.Name} / {themeStore.DarkPalette.Name})");
                    }));
            }
        }

        foreach (var palette in ThemeChoice.Options(themeStore.AllPalettes, query))
        {
            bool isCurrent =
                (themeStore.Preference == ThemeModePreference.Dark && themeStore.DarkPalette.Id == palette.Id) ||
                (themeStore.Preference == ThemeModePreference.Light && themeStore.LightPalette.Id == palette.Id) ||
                (themeStore.Preference == ThemeModePreference.System &&
                 (themeStore.DarkPalette.Id == palette.Id || themeStore.LightPalette.Id == palette.Id));

            items.Add(new PaletteItem(
                Id: $"theme-{palette.Id}",
                Title: palette.Name,
                IconGlyph: "\uE790",
                Theme: palette,
                Checked: isCurrent,
                Run: () =>
                {
                    _committedTheme = true;
                    themeStore.PickPalette(palette);
                    model.ShowToast(themeStore.Preference == ThemeModePreference.System
                        ? $"Using {palette.Name} in Windows {(palette.IsDark ? "dark" : "light")} mode"
                        : $"Always using {palette.Name}. Choose Match Windows in Settings to switch automatically.");
                }));
        }

        return items;
    }

    // MARK: - List Rendering & Selection

    private void RebuildList()
    {
        _visibleItems = BuildItems(FilterBox.Text);

        if (_mode == "themes" && _themeStore is not null && string.IsNullOrWhiteSpace(FilterBox.Text))
        {
            string activeId = _themeStore.SavedPalette.Id;
            int idx = _visibleItems.FindIndex(item => item.Theme?.Id == activeId);
            _selectedIndex = idx >= 0 ? idx : 0;
        }
        else
        {
            _selectedIndex = _visibleItems.Count > 0 ? Math.Clamp(_selectedIndex, 0, _visibleItems.Count - 1) : -1;
        }

        RenderListItems();
        UpdateThemePreviewForSelection();
        ScrollSelectedIntoView();
    }

    private void RenderListItems()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        ItemsStack.Children.Clear();
        _rowVisuals.Clear();

        if (_visibleItems.Count == 0)
        {
            string emptyText = _mode switch
            {
                "snooze" => "Try “tomorrow”, “mon 9am” or “in 3 days”",
                "label" when string.IsNullOrWhiteSpace(FilterBox.Text) => "This account has no labels yet. Make them in Gmail.",
                _ => "No matches",
            };

            ItemsStack.Children.Add(new TextBlock
            {
                Text = emptyText,
                FontSize = 13,
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
                Margin = new Thickness(16, 22, 16, 22),
            });
            return;
        }

        for (int i = 0; i < _visibleItems.Count; i++)
        {
            var item = _visibleItems[i];
            int capturedIndex = i;
            bool selected = i == _selectedIndex;

            if (item.Theme is { } theme && (i == 0 || _visibleItems[i - 1].Theme?.IsDark != theme.IsDark))
            {
                ItemsStack.Children.Add(new TextBlock
                {
                    Text = theme.IsDark ? "Dark" : "Light",
                    Foreground = t.Text2Brush,
                    FontWeight = FontWeights.SemiBold,
                    FontSize = 12,
                    Margin = new Thickness(12, 9, 0, 3),
                });
            }

            var visual = CreateRowVisual(item, selected, t);
            // Scrolling to the saved theme can put a different row under a stationary pointer.
            if (_mode != "themes") visual.Root.PointerEntered += SelectUnderPointer;
            visual.Root.PointerMoved += SelectUnderPointer;
            void SelectUnderPointer(object sender, PointerRoutedEventArgs args)
            {
                var pt = args.GetCurrentPoint(OverlayRoot).Position;
                if (_lastPointerPos is { } prev && Math.Abs(prev.X - pt.X) < 1 && Math.Abs(prev.Y - pt.Y) < 1)
                {
                    return;
                }
                _lastPointerPos = pt;
                if (_selectedIndex != capturedIndex)
                {
                    SetSelection(capturedIndex, scroll: false);
                }
            }
            visual.Root.PointerPressed += (_, args) =>
            {
                args.Handled = true;
                _selectedIndex = capturedIndex;
                ExecuteSelected();
            };

            _rowVisuals.Add(visual);
            ItemsStack.Children.Add(visual.Root);
        }
    }

    private RowVisual CreateRowVisual(PaletteItem item, bool selected, GraphiteTheme t)
    {
        var grid = new Grid { Height = item.Theme is null ? 36 : 41 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(10) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(item.Theme is null ? 24 : 52) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Orange focus caret on leading edge (strictly for keyboard focus)
        var caret = new Polygon
        {
            Points = [new Point(0, 0), new Point(5, 4), new Point(0, 8)],
            Fill = t.AccentBrush,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(1, 0, 0, 0),
            Visibility = selected ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetColumn(caret, 0);
        grid.Children.Add(caret);

        if (item.Theme is { } theme)
        {
            var preview = ThemePreview.Inbox(theme, t);
            Grid.SetColumn(preview, 1);
            grid.Children.Add(preview);
        }
        else
        {
            var icon = new TextBlock
            {
                Text = item.IconGlyph,
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 12.5,
                Foreground = t.Text3Brush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(icon, 1);
            grid.Children.Add(icon);
        }

        // Title + optional muted detail
        var title = new TextBlock
        {
            Text = item.Title,
            FontSize = 13,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        FrameworkElement titleContent = title;
        if (!string.IsNullOrEmpty(item.Detail))
        {
            var titlePanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };
            titlePanel.Children.Add(title);
            titlePanel.Children.Add(new TextBlock
            {
                Text = item.Detail,
                FontSize = 12,
                Foreground = t.Text3Brush,
                TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center,
            });
            titleContent = titlePanel;
        }
        titleContent.Margin = new Thickness(6, 0, 10, 0);
        Grid.SetColumn(titleContent, 2);
        grid.Children.Add(titleContent);

        // Trailing checkmark and/or shortcut keycaps
        var trailing = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0),
        };

        if (item.Checked)
        {
            trailing.Children.Add(new TextBlock
            {
                Text = "\uE73E",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                Foreground = t.Text2Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }

        var keyCaps = new List<(Border Box, TextBlock Label)>();
        if (!string.IsNullOrEmpty(item.Keys))
        {
            var capRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
            foreach (var token in item.Keys.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                var (box, label) = CreateKeyCap(token, selected, t);
                keyCaps.Add((box, label));
                capRow.Children.Add(box);
            }
            trailing.Children.Add(capRow);
        }

        Grid.SetColumn(trailing, 3);
        grid.Children.Add(trailing);

        var root = new Border
        {
            Child = grid,
            CornerRadius = new CornerRadius(7),
            Background = selected ? t.FocusFillBrush : t.TransparentBrush,
            Padding = new Thickness(2, 0, 0, 0),
        };

        return new RowVisual
        {
            Root = root,
            FocusCaret = caret,
            KeyCaps = keyCaps,
            Item = item,
        };
    }

    private static (Border Box, TextBlock Label) CreateKeyCap(string key, bool focused, GraphiteTheme t)
    {
        var label = new TextBlock
        {
            Text = key,
            FontSize = 10.5,
            FontWeight = FontWeights.Medium,
            FontFamily = new FontFamily("Cascadia Mono, Consolas, Segoe UI"),
            Foreground = focused ? t.AccentTextBrush : t.KbdTextBrush,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };

        var box = new Border
        {
            Child = label,
            MinWidth = 18,
            Height = 18,
            Padding = new Thickness(5, 0, 5, 0),
            CornerRadius = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Background = focused ? t.TransparentBrush : t.KbdBrush,
            BorderBrush = focused ? t.AccentBrush : t.TransparentBrush,
            VerticalAlignment = VerticalAlignment.Center,
        };

        return (box, label);
    }

    private void MoveSelection(int delta)
    {
        if (_visibleItems.Count == 0) return;
        int next = _selectedIndex < 0
            ? 0
            : Math.Clamp(_selectedIndex + delta, 0, _visibleItems.Count - 1);
        SetSelection(next, scroll: true);
    }

    private void SetSelection(int nextIndex, bool scroll)
    {
        if (nextIndex < 0 || nextIndex >= _visibleItems.Count) return;
        int prev = _selectedIndex;
        if (prev == nextIndex) return;

        _selectedIndex = nextIndex;
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        if (prev >= 0 && prev < _rowVisuals.Count)
        {
            UpdateRowSelectionVisual(_rowVisuals[prev], selected: false, t);
        }
        if (nextIndex >= 0 && nextIndex < _rowVisuals.Count)
        {
            UpdateRowSelectionVisual(_rowVisuals[nextIndex], selected: true, t);
        }

        UpdateThemePreviewForSelection();

        if (scroll)
        {
            ScrollSelectedIntoView();
        }
    }

    private static void UpdateRowSelectionVisual(RowVisual row, bool selected, GraphiteTheme t)
    {
        row.Root.Background = selected ? t.FocusFillBrush : t.TransparentBrush;
        row.FocusCaret.Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
        foreach (var (box, label) in row.KeyCaps)
        {
            box.Background = selected ? t.TransparentBrush : t.KbdBrush;
            box.BorderBrush = selected ? t.AccentBrush : t.TransparentBrush;
            label.Foreground = selected ? t.AccentTextBrush : t.KbdTextBrush;
        }
    }

    private void ScrollSelectedIntoView()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _rowVisuals.Count) return;
        _rowVisuals[_selectedIndex].Root.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = false,
            VerticalAlignmentRatio = 0.5,
        });
    }

    private void UpdateThemePreviewForSelection()
    {
        if (_mode != "themes" || _themeStore is null) return;
        if (_selectedIndex >= 0 && _selectedIndex < _visibleItems.Count && _visibleItems[_selectedIndex].Theme is { } theme)
        {
            _themeStore.StartPreview(theme);
        }
        else
        {
            _themeStore.EndPreview();
        }
        RebuildPaletteFooter(_themeStore.Active);
    }

    private void ExecuteSelected()
    {
        if (_selectedIndex < 0 || _selectedIndex >= _visibleItems.Count) return;
        var item = _visibleItems[_selectedIndex];
        if (!item.KeepsOpen)
        {
            if (item.Theme is not null || item.Id == "themes-match-system")
            {
                // Commit theme change before Close so Close won't revert via EndPreview.
                item.Run();
                Close();
                return;
            }
            Close();
        }
        item.Run();
    }

    // MARK: - Help Overlay (?)

    private void RebuildHelpSheet()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;
        HelpContentStack.Children.Clear();

        string filter = HelpFilterBox.Text.Trim();
        var matched = AllShortcuts.Where(entry =>
            string.IsNullOrEmpty(filter) ||
            entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            entry.Group.Contains(filter, StringComparison.OrdinalIgnoreCase) ||
            string.Join(' ', entry.Keys).Contains(filter, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (matched.Count == 0)
        {
            HelpContentStack.Children.Add(new TextBlock
            {
                Text = $"No shortcut matches “{filter}”",
                FontSize = 13,
                Foreground = t.Text3Brush,
                Margin = new Thickness(0, 10, 0, 10),
            });
            return;
        }

        foreach (var group in matched.GroupBy(e => e.Group))
        {
            var section = new StackPanel { Spacing = 8 };
            section.Children.Add(new TextBlock
            {
                Text = group.Key.ToUpperInvariant(),
                FontSize = 10.5,
                FontWeight = FontWeights.SemiBold,
                CharacterSpacing = 60,
                Foreground = t.Text3Brush,
            });

            var entries = group.ToList();
            int rows = (entries.Count + 1) / 2;
            var grid = new Grid { ColumnSpacing = 28, RowSpacing = 7 };
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            for (int r = 0; r < rows; r++)
            {
                grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                int row = i % rows;
                int col = i / rows;

                var itemGrid = new Grid();
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                itemGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var titleText = new TextBlock
                {
                    Text = entry.Title,
                    FontSize = 12.5,
                    Foreground = t.Text2Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 10, 0),
                };
                Grid.SetColumn(titleText, 0);
                itemGrid.Children.Add(titleText);

                var keysPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    Spacing = 4,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                foreach (var k in entry.Keys)
                {
                    var (box, _) = CreateKeyCap(k, focused: false, t);
                    keysPanel.Children.Add(box);
                }
                Grid.SetColumn(keysPanel, 1);
                itemGrid.Children.Add(keysPanel);

                Grid.SetRow(itemGrid, row);
                Grid.SetColumn(itemGrid, col);
                grid.Children.Add(itemGrid);
            }

            section.Children.Add(grid);
            HelpContentStack.Children.Add(section);
        }
    }

    // MARK: - Footers

    private void RebuildPaletteFooter(GraphiteTheme t)
    {
        PaletteFooterHints.Children.Clear();
        if (_mode == "themes" && _themeStore is { } store)
        {
            var item = _selectedIndex >= 0 && _selectedIndex < _visibleItems.Count ? _visibleItems[_selectedIndex] : null;
            var action = item?.Id switch
            {
                "themes-back" => "Back to commands",
                "themes-match-system" => "Match Windows",
                _ when item?.Theme is { } theme =>
                    ThemeChoice.Pick(store.Preference, store.IsSystemDark, theme.IsDark) == ThemeModePreference.System
                        ? theme.IsDark ? "Use in dark mode" : "Use in light mode"
                        : "Use in both modes",
                _ => null,
            };
            if (action is not null) PaletteFooterHints.Children.Add(MakeFooterHint(["↵"], action, t));
            PaletteFooterHints.Children.Add(MakeFooterHint(["Esc"], "Cancel", t));
            return;
        }

        PaletteFooterHints.Children.Add(MakeFooterHint(["↑", "↓"], "select", t));
        PaletteFooterHints.Children.Add(MakeFooterHint(["↵"], "run", t));
        PaletteFooterHints.Children.Add(MakeFooterHint(["Esc"], "close", t));
    }

    private void RebuildHelpFooter(GraphiteTheme t)
    {
        HelpFooterHints.Children.Clear();
        HelpFooterHints.Children.Add(MakeFooterHint(["Type"], "filter", t));
        HelpFooterHints.Children.Add(MakeFooterHint(["Esc"], "close", t));
    }

    private static StackPanel MakeFooterHint(string[] keys, string caption, GraphiteTheme t)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        foreach (var k in keys)
        {
            var (box, _) = CreateKeyCap(k, focused: false, t);
            panel.Children.Add(box);
        }
        panel.Children.Add(new TextBlock
        {
            Text = caption,
            FontSize = 11.5,
            Foreground = t.Text3Brush,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 0, 0),
        });
        return panel;
    }

    // MARK: - Helpers & Event Handlers

    private void OnBackdropPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        e.Handled = true;
        Close();
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressFilterEvent || !_isOpen || _mode == "help") return;
        _selectedIndex = 0;
        RebuildList();
    }

    private void OnHelpFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressFilterEvent || !_isOpen || _mode != "help") return;
        RebuildHelpSheet();
    }

    private static string FormatSnoozeWhen(long unix)
    {
        var dt = DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime();
        return dt.ToString("ddd d MMM HH:mm", CultureInfo.CurrentCulture);
    }

    private static string RoleGlyph(string? role) => (role ?? "").ToLowerInvariant() switch
    {
        "inbox" => "\uE896",
        "sent" => "\uE724",
        "drafts" => "\uE70F",
        "archive" => "\uE7B8",
        "trash" => "\uE74D",
        "spam" => "\uE7BA",
        "snoozed" => "\uE823",
        _ => "\uE8B7",
    };
}
