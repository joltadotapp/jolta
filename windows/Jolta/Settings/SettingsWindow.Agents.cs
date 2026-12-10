using System.Text.Json;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    // Agents & Activity page state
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
    private string? _activityError;
    private bool _copiedMcpPath;
    private bool _copiedToken;
    private bool _copiedConfig;

    // In MSIX, use the stable AppExecutionAlias so agent configs survive app updates.
    private string McpHelperPath => Platform.WindowsNotifier.IsPackaged
        ? "jolta-mcp.exe"
        : Path.Combine(AppContext.BaseDirectory, "jolta-mcp.exe");

    // =========================================================================
    // MARK: - Agents › Agents Page
    // =========================================================================

    private void LoadAgentsData()
    {
        try
        {
            _agentsPaused = _model.Core.AgentsPaused();
            _agents = [.. _model.Core.Agents()];
            _agentsError = null;
        }
        catch (Exception ex)
        {
            _agentsError = FormatCoreError(ex);
        }
    }

    private void BuildAgentsPage()
    {
        var t = _themeStore.Active;

        // 1. Agents card (Pause all agents + MCP status + helper path + Connect an agent form)
        var mcpRows = new List<UIElement>();

        var pauseToggle = MakeToggleSwitch(_agentsPaused, SetAgentsPaused);
        mcpRows.Add(MakeSettingRow(
            "Pause all agents",
            "Refuses every agent request until you turn this off.",
            pauseToggle));

        mcpRows.Add(MakeValueRow("MCP pipe status", _model.McpStatus));

        var pathPanel = new StackPanel { Spacing = 8 };
        var pathHeader = new Grid { ColumnSpacing = 12 };
        pathHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        pathHeader.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var pathDesc = new StackPanel { Spacing = 2 };
        pathDesc.Children.Add(new TextBlock
        {
            Text = "MCP helper binary",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        });
        pathDesc.Children.Add(new TextBlock
        {
            Text = "Use this command path in your MCP client configuration.",
            FontSize = 12,
            Foreground = t.Text3Brush,
        });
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

        // Connect an agent inline form
        var addForm = new StackPanel { Spacing = 10 };
        addForm.Children.Add(new TextBlock
        {
            Text = "Connect an agent",
            FontSize = 13,
            FontWeight = FontWeights.Medium,
            Foreground = t.TextBrush,
        });

        var agentNameBox = MakeTextBox(_newAgentName, "Claude Code");
        agentNameBox.TextChanged += (_, _) => _newAgentName = agentNameBox.Text;
        addForm.Children.Add(MakeLabeledControl("Agent name", agentNameBox));

        var grantsPanel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 18 };
        grantsPanel.Children.Add(MakeGrantCheckBox("read", "Read & search mail", _newAgentRead, v => _newAgentRead = v));
        grantsPanel.Children.Add(MakeGrantCheckBox("organize", "Archive, file & snooze", _newAgentOrganize, v => _newAgentOrganize = v));
        grantsPanel.Children.Add(MakeGrantCheckBox("draft", "Write drafts for review", _newAgentDraft, v => _newAgentDraft = v));
        addForm.Children.Add(MakeLabeledControl("Permissions", grantsPanel));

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

        mcpRows.Add(MakeBlock(addForm));

        PageContainer.Children.Add(MakeSection(
            "Agents",
            mcpRows,
            footer: "Agents connect through Jolta's MCP server. They never see your passwords, everything they do is logged under Activity, and they cannot send mail: drafts wait in Jolta for you."));

        // 2. One-time token reveal banner (when an agent was just added or paired again)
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
                FontSize = 12,
                Foreground = t.Text2Brush,
            });
            tokenPanel.Children.Add(MakeMonoCodeBox(snippet));

            var tokenBtns = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
            tokenBtns.Children.Add(MakePrimaryButton(_copiedConfig ? "Copied Config" : "Copy MCP Config", () =>
            {
                CopyToClipboard(snippet);
                _copiedConfig = true;
                RebuildCurrentPage();
            }));
            tokenBtns.Children.Add(MakeSmallButton(_copiedToken ? "Copied Token" : "Copy Token", () =>
            {
                CopyToClipboard(_issuedToken);
                _copiedToken = true;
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

            PageContainer.Children.Add(MakeSection("New agent token", [MakeBlock(tokenPanel)]));
        }

        // 3. Connected agents card
        var agentRows = new List<UIElement>();
        if (_agents.Count == 0)
        {
            agentRows.Add(MakeInfoRow("No agents yet", "Add an agent above to get the configuration it connects with."));
        }
        else
        {
            foreach (var agent in _agents)
            {
                var rowGrid = new Grid { ColumnSpacing = 12 };
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

                var left = new StackPanel { Spacing = 3, VerticalAlignment = VerticalAlignment.Center };
                var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
                titleRow.Children.Add(new TextBlock
                {
                    Text = agent.Name,
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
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

                string grantsDesc = agent.Grants.Length == 0 ? "nothing" : string.Join(", ", agent.Grants);
                string seenDesc = agent.LastSeen > 0 ? $" · last seen {FormatTimestamp(agent.LastSeen)}" : "";
                left.Children.Add(new TextBlock
                {
                    Text = !agent.Paired
                        ? "Needs pairing again: Jolta now tells agents apart by a token."
                        : agent.State == "approved"
                            ? $"Allowed: {grantsDesc}{seenDesc}"
                            : agent.State == "pending"
                                ? $"Requested: {grantsDesc}"
                                : $"Revoked{seenDesc}",
                    FontSize = 12,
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
                    actions.Children.Add(MakeSmallButton("Revoke", () => DecideAgent(captured, approve: false)));
                }
                else
                {
                    actions.Children.Add(MakeSmallButton("Pair Again…", () => PairAgentAgain(captured)));
                }
                Grid.SetColumn(actions, 1);
                rowGrid.Children.Add(actions);

                agentRows.Add(MakeBlock(rowGrid));
            }
        }

        PageContainer.Children.Add(MakeSection("Connected agents", agentRows));
    }

    // =========================================================================
    // MARK: - Agents › Activity Page (dedicated macOS ActivitySettings parity)
    // =========================================================================

    private void LoadActivityData()
    {
        try
        {
            _auditLog = [.. _model.Core.AuditLog(200)];
            _activityError = null;
        }
        catch (Exception ex)
        {
            _auditLog = [];
            _activityError = FormatCoreError(ex);
        }
    }

    private void BuildActivityPage()
    {
        var t = _themeStore.Active;

        var refreshBtn = MakeSmallButton("Refresh", () =>
        {
            LoadActivityData();
            RebuildCurrentPage();
        });

        var auditRows = new List<UIElement>();
        if (!string.IsNullOrEmpty(_activityError))
        {
            auditRows.Add(MakeMessageBlock(_activityError, isError: true));
        }

        if (_auditLog.Count == 0)
        {
            auditRows.Add(MakeInfoRow("Nothing yet", "Agent requests appear here as they happen."));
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
                    FontSize = 13,
                    FontWeight = FontWeights.Medium,
                    Foreground = t.TextBrush,
                };
                Grid.SetColumn(agentName, 0);
                top.Children.Add(agentName);

                var toolName = new TextBlock
                {
                    Text = entry.Tool,
                    FontSize = 12.5,
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    Foreground = t.Text2Brush,
                    TextTrimming = TextTrimming.CharacterEllipsis,
                };
                Grid.SetColumn(toolName, 1);
                top.Children.Add(toolName);

                var when = new TextBlock
                {
                    Text = FormatTimestamp(entry.At),
                    FontSize = 11.5,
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
            "Recent activity",
            auditRows,
            accessory: refreshBtn,
            footer: "The last 200 requests from agents."));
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
            _agentsError = FormatCoreError(ex);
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
            _agentsError = FormatCoreError(ex);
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
            _agentsError = FormatCoreError(ex);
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
            _agentsError = FormatCoreError(ex);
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
}
