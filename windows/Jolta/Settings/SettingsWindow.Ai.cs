using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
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

    // =========================================================================
    // MARK: - Intelligence › AI Page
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
            _aiError = FormatCoreError(ex);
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

        // 1. Model provider selector (Off / On this PC / OpenAI / Anthropic / Custom)
        var providerGrid = new Grid { ColumnSpacing = 8 };
        for (int i = 0; i < 5; i++) providerGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var providers = new (string Key, string Title, string Detail, string Glyph)[]
        {
            ("off", "Off", "No summaries or drafts", "\uF140"),
            ("local", "On this PC", "Private and free", "\uE7F8"),
            ("openai", "OpenAI", "Your API key", "\uE753"),
            ("anthropic", "Anthropic", "Your API key", "\uE753"),
            ("custom", "Custom", "Compatible API", "\uE90F"),
        };

        for (int i = 0; i < providers.Length; i++)
        {
            var p = providers[i];
            var card = MakeChoiceCard(
                p.Title,
                p.Detail,
                selected: _aiProviderChoice == p.Key,
                onClick: () => PickAiProvider(p.Key),
                glyph: p.Glyph);
            card.VerticalAlignment = VerticalAlignment.Stretch;
            Grid.SetColumn(card, i);
            providerGrid.Children.Add(card);
        }

        string providerFooter = _aiProviderChoice switch
        {
            "off" => "AI is off. Jolta never reads your mail with a model until you choose one.",
            "local" => "Runs on this PC via jolta-ai. Nothing you read or write leaves it.",
            "openai" => "Jolta sends the conversation you summarize or reply to from this PC straight to OpenAI, under your account and its API terms. It never passes through a server of Jolta's.",
            "anthropic" => "Jolta sends the conversation you summarize or reply to from this PC straight to Anthropic, under your account and its API terms. It never passes through a server of Jolta's.",
            _ => "Connect an OpenAI-compatible endpoint such as Ollama, LM Studio, or an internal proxy.",
        };

        PageContainer.Children.Add(MakeSection("Model", [MakeBlock(providerGrid)], footer: providerFooter));

        // 2a. Local Gemma 4 models ("Model on this PC")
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
                        Foreground = chosen ? t.TextBrush : t.Text3Brush,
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
                        actionPanel.Children.Add(MakeSmallButton("Download", () => StartLocalModelDownload(modelId)));
                        break;
                    case ModelState.Paused:
                        actionPanel.Children.Add(MakeSmallButton("Resume", () => StartLocalModelDownload(modelId)));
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
                footer: "Models come from Hugging Face and are checked before first use. A model stays loaded for 5 minutes after it was last used, then gives its memory back."));
        }
        // 2b. Remote API provider config
        else if (_aiProviderChoice != "off" && _aiSettings is not null)
        {
            var coreProvider = _aiProviderChoice == "anthropic" ? AiProvider.Anthropic : AiProvider.OpenAi;
            bool keySaved = coreProvider == AiProvider.Anthropic ? _aiSettings.AnthropicKeySaved : _aiSettings.OpenaiKeySaved;
            string defaultUrl = "";
            try { defaultUrl = _model.Core.AiDefaultUrl(coreProvider); } catch { }

            var configRows = new List<UIElement>();

            var keyPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, VerticalAlignment = VerticalAlignment.Center };
            var keyBox = MakePasswordBox(
                keySaved ? "•••••••• (saved — type to replace)" : (coreProvider == AiProvider.Anthropic ? "sk-ant-…" : "sk-…"),
                width: 240);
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

            var urlBox = MakeTextBox(
                _aiBaseUrlDraft,
                _aiProviderChoice == "custom" ? "http://localhost:11434/v1" : defaultUrl,
                width: 260,
                mono: true);
            urlBox.TextChanged += (_, _) => _aiBaseUrlDraft = urlBox.Text;
            configRows.Add(MakeSettingRow(
                "API address",
                _aiProviderChoice == "custom"
                    ? "Endpoint base URL for your compatible server."
                    : "Leave blank to use the default provider URL.",
                urlBox));

            var modelBox = MakeTextBox(
                _aiModelDraft,
                coreProvider == AiProvider.Anthropic ? "claude-haiku-4-5" : "gpt-4o-mini",
                width: 260,
                mono: true);
            modelBox.TextChanged += (_, _) => _aiModelDraft = modelBox.Text;
            configRows.Add(MakeSettingRow("Model", "Model identifier to use for summaries, sorting, and drafts.", modelBox));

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

        // 3. Features card
        bool aiEnabled = _aiSettings?.Provider is not null && _aiProviderChoice != "off";
        bool sortsMail = _aiSettings?.SortsMail == true;
        var sortToggle = MakeToggleSwitch(sortsMail, on => ToggleAiSort(on), enabled: aiEnabled);
        var summaryToggle = MakeToggleSwitch(_aiSettings?.AutoSummary ?? false, on => ToggleAiSummary(on), enabled: aiEnabled);

        var featureRows = new List<UIElement>
        {
            MakeSettingRow(
                "Sort new mail",
                "Marks conversations that wait for your reply and files new mail by category, for search and sections: is:needs-reply, category:work, category:finance.",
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
            "Three or more messages, or one long one. Summaries are kept and catch up when replies arrive. Ctrl+J summarizes any conversation.",
            summaryToggle));

        featureRows.Add(MakeSettingRow(
            "Write with AI",
            "Press Ctrl+J while writing and say what the message should say, or jot rough notes in the message first.",
            MakeKeyCap("Ctrl+J")));

        var featuresSection = MakeSection(
            "Features",
            featureRows,
            footer: aiEnabled ? null : "Choose a provider above to enable automatic sorting and summaries.");
        if (!aiEnabled && featuresSection is FrameworkElement fe)
        {
            fe.Opacity = 0.6;
        }
        PageContainer.Children.Add(featuresSection);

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
                _aiError = FormatCoreError(ex);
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
                _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private UIElement MakeAiSortStatusRow(string title, string detail, FrameworkElement? control)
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
            FontSize = 12,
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
            _aiError = FormatCoreError(ex);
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
            _aiError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }
}
