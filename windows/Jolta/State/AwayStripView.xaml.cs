using System.Diagnostics;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;

namespace Jolta.State;

/// <summary>
/// Compact Graphite out-of-office banner strip sitting above the message list,
/// mirroring <c>apple/Jolta/Away.swift</c>. Shows one row per account whose
/// automatic replies are currently active.
/// </summary>
public sealed partial class AwayStripView : UserControl
{
    private AppModel? _model;
    private ThemeStore? _themeStore;
    private Action<AwayInfo>? _onEditAway;
    private AwayInfo[] _states = [];
    private readonly HashSet<long> _turningOff = new();
    private bool _unloaded;

    public AwayStripView()
    {
        InitializeComponent();
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore, Action<AwayInfo>? onEditAway)
    {
        DetachHandlers();

        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _onEditAway = onEditAway;
        _unloaded = false;

        _themeStore.Changed += ApplyTheme;
        _model.CoreEventReceived += OnCoreEventReceived;

        ApplyTheme();
        Reload();
    }

    /// <summary>
    /// Reloads active out-of-office states from Rust (<see cref="Core.AwayStates"/>)
    /// and hides the strip when no accounts have automatic replies active.
    /// </summary>
    public void Reload()
    {
        if (_model is null || _unloaded)
        {
            _states = [];
            Visibility = Visibility.Collapsed;
            return;
        }

        try
        {
            _states = _model.Core.AwayStates();
        }
        catch
        {
            _states = [];
        }

        RenderRows();
    }

    public void ApplyTheme()
    {
        if (_themeStore is null) return;
        var t = _themeStore.Active;

        RowsPanel.RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        RenderRows();
    }

    private void RenderRows()
    {
        RowsPanel.Children.Clear();

        if (_states.Length == 0 || _themeStore is null)
        {
            Visibility = Visibility.Collapsed;
            return;
        }

        Visibility = Visibility.Visible;
        var t = _themeStore.Active;

        foreach (var info in _states)
        {
            RowsPanel.Children.Add(BuildRow(info, t));
        }
    }

    private UIElement BuildRow(AwayInfo info, GraphiteTheme t)
    {
        var card = new Border
        {
            Background = t.RaiseBrush,
            BorderBrush = t.LineBrush,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(12, 7, 12, 7),
        };

        var grid = new Grid { ColumnSpacing = 8 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        // Monochrome status square matching apple/Jolta/Away.swift
        var dot = new Border
        {
            Width = 8,
            Height = 8,
            CornerRadius = new CornerRadius(2),
            Background = t.Text2Brush,
            VerticalAlignment = VerticalAlignment.Center,
        };
        Grid.SetColumn(dot, 0);
        grid.Children.Add(dot);

        // Summary text: "Automatic replies are on for <address> [until <UntilText>]"
        var summaryBlock = new TextBlock
        {
            FontSize = 12,
            Foreground = t.TextBrush,
            TextTrimming = TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center,
        };
        summaryBlock.Inlines.Add(new Run
        {
            Text = "Automatic replies are on",
            FontWeight = FontWeights.SemiBold,
        });
        summaryBlock.Inlines.Add(new Run
        {
            Text = $" for {info.Address}",
        });
        if (!string.IsNullOrWhiteSpace(info.UntilText))
        {
            summaryBlock.Inlines.Add(new Run
            {
                Text = $" until {info.UntilText}",
            });
        }

        string tooltip = $"Automatic replies are on for {info.Address}" +
            (string.IsNullOrWhiteSpace(info.UntilText) ? "" : $" until {info.UntilText}");
        ToolTipService.SetToolTip(summaryBlock, tooltip);

        Grid.SetColumn(summaryBlock, 1);
        grid.Children.Add(summaryBlock);

        // Action buttons
        var actions = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 6,
            VerticalAlignment = VerticalAlignment.Center,
        };

        if (info.Editable)
        {
            var captured = info;
            var editButton = CreateRowButton("Edit", t, primary: false);
            editButton.Click += (_, _) => _onEditAway?.Invoke(captured);
            actions.Children.Add(editButton);

            bool busy = _turningOff.Contains(info.AccountId);
            var turnOffButton = CreateRowButton(busy ? "Turning Off…" : "Turn Off", t, primary: true);
            turnOffButton.IsEnabled = !busy;
            turnOffButton.Click += (_, _) => _ = TurnOffAwayAsync(captured);
            actions.Children.Add(turnOffButton);
        }
        else
        {
            var captured = info;
            string label = string.IsNullOrWhiteSpace(info.SettingsTitle)
                ? "Settings…"
                : info.SettingsTitle;
            var settingsButton = CreateRowButton(label, t, primary: true);
            settingsButton.Click += (_, _) => OpenAwaySettings(captured);
            actions.Children.Add(settingsButton);
        }

        Grid.SetColumn(actions, 2);
        grid.Children.Add(actions);

        card.Child = grid;
        return card;
    }

    private static Button CreateRowButton(string label, GraphiteTheme t, bool primary) => new()
    {
        Content = label,
        FontSize = 11,
        FontWeight = primary ? FontWeights.Medium : FontWeights.Normal,
        Height = 22,
        Padding = new Thickness(8, 0, 8, 0),
        CornerRadius = new CornerRadius(4),
        BorderThickness = new Thickness(1),
        Background = t.BgBrush,
        BorderBrush = t.LineBrush,
        Foreground = primary ? t.TextBrush : t.Text2Brush,
        IsTabStop = false,
        VerticalAlignment = VerticalAlignment.Center,
    };

    private async Task TurnOffAwayAsync(AwayInfo info)
    {
        if (_model is null || !_turningOff.Add(info.AccountId)) return;
        RenderRows();

        try
        {
            string toast = await _model.Core.TurnOffAway(info.AccountId);
            _model.ShowToast(string.IsNullOrWhiteSpace(toast)
                ? $"Automatic replies turned off for {info.Address}"
                : toast);
        }
        catch (Exception ex)
        {
            _model.ShowToast($"Couldn't turn automatic replies off: {ex.Message}");
        }
        finally
        {
            _turningOff.Remove(info.AccountId);
            if (!_unloaded)
            {
                Reload();
            }
        }
    }

    private void OpenAwaySettings(AwayInfo info)
    {
        if (string.IsNullOrWhiteSpace(info.SettingsUrl)) return;

        if (!Uri.TryCreate(info.SettingsUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _model?.ShowToast($"Couldn't open settings: {ex.Message}");
        }
    }

    private void OnCoreEventReceived(CoreEvent ev)
    {
        if (_unloaded) return;
        if (ev is CoreEvent.AwayChanged)
        {
            Reload();
        }
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        _unloaded = true;
        DetachHandlers();
    }

    private void DetachHandlers()
    {
        if (_themeStore is not null)
        {
            _themeStore.Changed -= ApplyTheme;
        }
        if (_model is not null)
        {
            _model.CoreEventReceived -= OnCoreEventReceived;
        }
    }
}
