using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Windows.System;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    private static readonly SectionInfo[] DefaultInboxSections =
    [
        new(0, "VIP", "is:vip"),
        new(0, "Newsletters", "is:newsletter"),
        new(0, "Notifications", "is:notification"),
    ];

    // Sections page state
    private List<SectionInfo> _sectionsSaved = [];
    private List<SectionInfo> _sectionsDraft = [];
    private string? _sectionsError;
    private string? _sectionsStatus;

    // VIPs page state
    private List<string> _vips = [];
    private string _newVipAddress = "";
    private string? _vipsError;

    // Snippets page state
    private List<SnippetInfo> _snippets = [];
    private long? _selectedSnippetId;
    private string _snippetNameDraft = "";
    private string _snippetBodyDraft = "";
    private string? _snippetsError;
    private string? _snippetsStatus;

    // =========================================================================
    // MARK: - Inbox › Sections Page
    // =========================================================================

    private void LoadSectionsData()
    {
        try
        {
            _sectionsSaved = [.. _model.Core.Sections()];
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
        }
        catch (Exception ex)
        {
            _sectionsError = FormatCoreError(ex);
        }
    }

    private void BuildSectionsPage()
    {
        var t = _themeStore.Active;

        var addSectionBtn = MakeSmallButton("Add Section", () =>
        {
            long nextTempId = Math.Min(0, _sectionsDraft.Count > 0 ? _sectionsDraft.Min(s => s.Id) : 0) - 1;
            _sectionsDraft.Add(new SectionInfo(nextTempId, "New section", "from:"));
            _sectionsStatus = null;
            RebuildCurrentPage();
        });

        var sectionRows = new List<UIElement>
        {
            // Built-in first tab always present in split inbox
            MakeSettingRow(
                "Everything",
                "Always shown as the first tab in the inbox.",
                new TextBlock
                {
                    Text = "in:inbox",
                    FontSize = 12,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text3Brush,
                }),
        };

        if (_sectionsDraft.Count == 0)
        {
            sectionRows.Add(MakeInfoRow("No custom sections", "The inbox shows one list. Add a section to split it into tabs."));
        }
        else
        {
            for (int i = 0; i < _sectionsDraft.Count; i++)
            {
                int idx = i;
                var sec = _sectionsDraft[idx];
                var rowGrid = new Grid { ColumnSpacing = 8 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var nameBox = MakeTextBox(sec.Name, "Name");
                nameBox.TextChanged += (_, _) =>
                {
                    _sectionsDraft[idx] = _sectionsDraft[idx] with { Name = nameBox.Text };
                    _sectionsStatus = null;
                };
                Grid.SetColumn(nameBox, 0);
                rowGrid.Children.Add(nameBox);

                var queryBox = MakeTextBox(sec.Query, "from:, is:vip, is:newsletter…", mono: true);
                queryBox.TextChanged += (_, _) =>
                {
                    _sectionsDraft[idx] = _sectionsDraft[idx] with { Query = queryBox.Text };
                    _sectionsStatus = null;
                };
                Grid.SetColumn(queryBox, 1);
                rowGrid.Children.Add(queryBox);

                var controls = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 4, VerticalAlignment = VerticalAlignment.Center };

                var upBtn = MakeSmallButton("↑", () => MoveSection(idx, -1), enabled: idx > 0);
                upBtn.Padding = new Thickness(7, 0, 7, 0);
                ToolTipService.SetToolTip(upBtn, "Move up");
                controls.Children.Add(upBtn);

                var downBtn = MakeSmallButton("↓", () => MoveSection(idx, 1), enabled: idx < _sectionsDraft.Count - 1);
                downBtn.Padding = new Thickness(7, 0, 7, 0);
                ToolTipService.SetToolTip(downBtn, "Move down");
                controls.Children.Add(downBtn);

                var removeBtn = MakeSmallButton("×", () =>
                {
                    _sectionsDraft.RemoveAt(idx);
                    _sectionsStatus = null;
                    RebuildCurrentPage();
                });
                removeBtn.Padding = new Thickness(8, 0, 8, 0);
                ToolTipService.SetToolTip(removeBtn, "Remove this section");
                controls.Children.Add(removeBtn);

                Grid.SetColumn(controls, 2);
                rowGrid.Children.Add(controls);

                sectionRows.Add(MakeBlock(rowGrid));
            }
        }

        // Action bar inside card: Save, Revert, Reset to Defaults
        var secActions = new Grid { ColumnSpacing = 8 };
        secActions.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        secActions.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var leftActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        leftActions.Children.Add(MakePrimaryButton("Save", SaveSections));
        leftActions.Children.Add(MakeSmallButton("Revert", () =>
        {
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
            _sectionsStatus = null;
            RebuildCurrentPage();
        }));
        if (!string.IsNullOrEmpty(_sectionsStatus))
        {
            leftActions.Children.Add(new TextBlock
            {
                Text = _sectionsStatus,
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        Grid.SetColumn(leftActions, 0);
        secActions.Children.Add(leftActions);

        var resetBtn = MakeSmallButton("Reset to Defaults", ResetSectionsToDefaults);
        Grid.SetColumn(resetBtn, 1);
        secActions.Children.Add(resetBtn);

        sectionRows.Add(MakeBlock(secActions));

        if (!string.IsNullOrEmpty(_sectionsError))
        {
            sectionRows.Add(MakeMessageBlock(_sectionsError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Inbox sections",
            sectionRows,
            accessory: addSectionBtn,
            footer: "Each section is a tab over the inbox showing the conversations its query matches. Queries use the search language: from:, to:, subject:, has:attachment, has:list, is:unread, is:vip, is:newsletter, is:notification, is:invite, is:important."));
    }

    private void MoveSection(int index, int delta)
    {
        int target = index + delta;
        if (index < 0 || index >= _sectionsDraft.Count || target < 0 || target >= _sectionsDraft.Count) return;
        (_sectionsDraft[index], _sectionsDraft[target]) = (_sectionsDraft[target], _sectionsDraft[index]);
        _sectionsStatus = null;
        RebuildCurrentPage();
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
            _sectionsError = FormatCoreError(ex);
            _sectionsStatus = null;
        }
        RebuildCurrentPage();
    }

    private void ResetSectionsToDefaults()
    {
        try
        {
            _model.Core.SetSections(DefaultInboxSections);
            _sectionsSaved = [.. _model.Core.Sections()];
            _sectionsDraft = _sectionsSaved.Select(s => s with { }).ToList();
            _sectionsError = null;
            _sectionsStatus = "Reset to defaults";
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _sectionsError = FormatCoreError(ex);
            _sectionsStatus = null;
        }
        RebuildCurrentPage();
    }

    // =========================================================================
    // MARK: - Inbox › VIPs Page
    // =========================================================================

    private void LoadVipsData()
    {
        try
        {
            _vips = [.. _model.Core.Vips()];
            _vipsError = null;
        }
        catch (Exception ex)
        {
            _vips = [];
            _vipsError = FormatCoreError(ex);
        }
    }

    private void BuildVipsPage()
    {
        var t = _themeStore.Active;
        var rows = new List<UIElement>();

        foreach (var vip in _vips)
        {
            string address = vip;
            var rowGrid = new Grid { ColumnSpacing = 10 };
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var sealIcon = new TextBlock
            {
                Text = "\uE735",
                FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                FontSize = 13,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(sealIcon, 0);
            rowGrid.Children.Add(sealIcon);

            var addrText = new TextBlock
            {
                Text = address,
                FontSize = 13,
                Foreground = t.TextBrush,
                VerticalAlignment = VerticalAlignment.Center,
                TextTrimming = TextTrimming.CharacterEllipsis,
                IsTextSelectionEnabled = true,
            };
            Grid.SetColumn(addrText, 1);
            rowGrid.Children.Add(addrText);

            var removeBtn = MakeSmallButton("Remove", () => SetVipAddress(address, isVip: false));
            Grid.SetColumn(removeBtn, 2);
            rowGrid.Children.Add(removeBtn);

            rows.Add(MakeBlock(rowGrid));
        }

        // Add VIP row
        var addGrid = new Grid { ColumnSpacing = 10 };
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var addrBox = MakeTextBox(_newVipAddress, "name@example.com");
        var addBtn = MakeSmallButton("Add VIP", AddVipFromDraft, enabled: _newVipAddress.Contains('@'));

        addrBox.TextChanged += (_, _) =>
        {
            _newVipAddress = addrBox.Text;
            addBtn.IsEnabled = _newVipAddress.Contains('@');
        };
        addrBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _newVipAddress.Contains('@'))
            {
                e.Handled = true;
                AddVipFromDraft();
            }
        };

        Grid.SetColumn(addrBox, 0);
        addGrid.Children.Add(addrBox);
        Grid.SetColumn(addBtn, 1);
        addGrid.Children.Add(addBtn);
        rows.Add(MakeBlock(addGrid));

        if (!string.IsNullOrEmpty(_vipsError))
        {
            rows.Add(MakeMessageBlock(_vipsError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "VIPs",
            rows,
            footer: "Mail from a VIP has a seal in front of the sender's name and shows in the VIP section. Press ! on a conversation to add or remove its sender."));
    }

    private void AddVipFromDraft()
    {
        string typed = _newVipAddress.Trim();
        if (!typed.Contains('@')) return;
        _newVipAddress = "";
        SetVipAddress(typed, isVip: true);
    }

    private void SetVipAddress(string address, bool isVip)
    {
        try
        {
            _model.Core.SetVips([address], isVip);
            _vipsError = null;
        }
        catch (Exception ex)
        {
            _vipsError = FormatCoreError(ex);
        }
        LoadVipsData();
        RebuildCurrentPage();
    }

    // =========================================================================
    // MARK: - Writing › Snippets Page
    // =========================================================================

    private void LoadSnippetsData()
    {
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
            _snippetsError = FormatCoreError(ex);
        }
    }

    private void SelectSnippet(long? id)
    {
        _selectedSnippetId = id;
        var found = _snippets.FirstOrDefault(s => s.Id == id);
        _snippetNameDraft = found?.Name ?? "";
        _snippetBodyDraft = found?.Body ?? "";
    }

    private void BuildSnippetsPage()
    {
        var t = _themeStore.Active;

        var addSnippetBtn = MakeSmallButton("+ New Snippet", AddSnippet);
        var snippetRows = new List<UIElement>();
        if (_snippets.Count == 0)
        {
            snippetRows.Add(MakeInfoRow(
                "No snippets yet",
                "Snippets are text you reuse while writing, like a thank-you or directions."));
        }
        else
        {
            foreach (var snip in _snippets)
            {
                bool selected = snip.Id == _selectedSnippetId;
                var row = new Grid { ColumnSpacing = 12 };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var title = new TextBlock
                {
                    Text = string.IsNullOrWhiteSpace(snip.Name) ? "Untitled" : snip.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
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

                if (selected)
                {
                    var editGlyph = new TextBlock
                    {
                        Text = "\uE70F",
                        FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"),
                        FontSize = 12,
                        Foreground = t.Text2Brush,
                        VerticalAlignment = VerticalAlignment.Center,
                    };
                    Grid.SetColumn(editGlyph, 2);
                    row.Children.Add(editGlyph);
                }

                long sid = snip.Id;
                var pickBtn = new Button
                {
                    Content = row,
                    HorizontalAlignment = HorizontalAlignment.Stretch,
                    HorizontalContentAlignment = HorizontalAlignment.Stretch,
                    Padding = new Thickness(16, 10, 16, 10),
                    Background = selected ? t.FocusFillBrush : t.TransparentBrush,
                    BorderThickness = new Thickness(0),
                    CornerRadius = new CornerRadius(0),
                };
                pickBtn.Resources["ButtonBackgroundPointerOver"] = new SolidColorBrush(selected ? t.FocusFill : t.HoverFill);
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

        if (!string.IsNullOrEmpty(_snippetsError) && _selectedSnippetId is null)
        {
            snippetRows.Add(MakeMessageBlock(_snippetsError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Snippets",
            snippetRows,
            accessory: addSnippetBtn,
            footer: "Press Ctrl+; while writing to insert one at the cursor."));

        // Edit snippet card
        if (_selectedSnippetId is { } activeSnipId)
        {
            var deleteBtn = MakeDangerButton("Delete…", () => _ = DeleteSelectedSnippetAsync(activeSnipId));
            var editRows = new List<UIElement>();

            var nameBox = MakeTextBox(_snippetNameDraft, "Snippet name", width: 260);
            nameBox.TextChanged += (_, _) =>
            {
                _snippetNameDraft = nameBox.Text;
                _snippetsStatus = null;
            };
            editRows.Add(MakeSettingRow("Name", "What you type to find it.", nameBox));

            var bodyStack = new StackPanel { Spacing = 10 };
            var bodyBox = MakeMultilineTextBox(
                _snippetBodyDraft,
                "Reusable text ({first name}, {name}, {email})",
                height: 160);
            bodyBox.TextChanged += (_, _) =>
            {
                _snippetBodyDraft = bodyBox.Text;
                _snippetsStatus = null;
            };
            bodyStack.Children.Add(bodyBox);

            var actionRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            actionRow.Children.Add(MakePrimaryButton("Save Snippet", () => SaveSelectedSnippet(activeSnipId)));
            if (!string.IsNullOrEmpty(_snippetsStatus))
            {
                actionRow.Children.Add(new TextBlock
                {
                    Text = _snippetsStatus,
                    FontSize = 12,
                    Foreground = t.Text3Brush,
                    VerticalAlignment = VerticalAlignment.Center,
                });
            }
            bodyStack.Children.Add(actionRow);

            editRows.Add(MakeBlock(bodyStack));

            if (!string.IsNullOrEmpty(_snippetsError))
            {
                editRows.Add(MakeMessageBlock(_snippetsError, isError: true));
            }

            PageContainer.Children.Add(MakeSection(
                "Edit snippet",
                editRows,
                accessory: deleteBtn,
                footer: "{first name}, {name} and {email} fill in from the message's first recipient."));
        }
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
            _snippetsError = FormatCoreError(ex);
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
            _snippetsError = FormatCoreError(ex);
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
                "The snippet is deleted for good. Messages you wrote with it keep its text.",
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
            _snippetsError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }
}
