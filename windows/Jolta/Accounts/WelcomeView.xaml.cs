using JoltaFFI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Jolta.Accounts;

/// <summary>
/// Full-pane Graphite onboarding overlay displayed when zero accounts are configured.
/// </summary>
public sealed partial class WelcomeView : UserControl
{
    private AppModel? _model;
    private ThemeStore? _themeStore;
    private OAuthCoordinator? _oauth;
    private bool _subscribed;
    private bool _dialogOpen;

    public WelcomeView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    public void Initialize(AppModel model, ThemeStore themeStore, OAuthCoordinator oauth)
    {
        Unsubscribe();

        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));
        _oauth = oauth ?? throw new ArgumentNullException(nameof(oauth));

        Subscribe();
        ApplyTheme();
        SyncOAuthState();
    }

    public void ApplyTheme()
    {
        var t = _themeStore?.Active ?? GraphiteTheme.Dark;

        RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        BackdropGrid.Background = t.BgBrush;

        CardBorder.Background = t.RaiseBrush;
        CardBorder.BorderBrush = t.LineBrush;

        LogoBadge.Background = t.BgBrush;
        LogoBadge.BorderBrush = t.LineBrush;

        HeadingText.Foreground = t.TextBrush;
        SubtitleText.Foreground = t.Text2Brush;

        StyleProviderButton(GoogleButton, GoogleGlyph, GoogleLabel, GoogleHint, t);
        StyleProviderButton(MicrosoftButton, MicrosoftGlyph, MicrosoftLabel, MicrosoftHint, t);
        StyleProviderButton(ImapButton, ImapGlyph, ImapLabel, ImapHint, t);

        WaitingRing.Foreground = t.AccentBrush;
        WaitingText.Foreground = t.Text2Brush;

        CancelButton.Background = t.BgBrush;
        CancelButton.BorderBrush = t.LineBrush;
        CancelButton.Foreground = t.Text2Brush;
        CancelButton.FocusVisualPrimaryBrush = t.AccentBrush;
        CancelButton.Resources["ButtonBackgroundPointerOver"] = t.HoverFillBrush;
        CancelButton.Resources["ButtonBorderBrushPointerOver"] = t.Text3Brush;
        CancelButton.Resources["ButtonForegroundPointerOver"] = t.TextBrush;

        ErrorText.Foreground = t.DangerTextBrush;

        FooterSeparator.BorderBrush = t.Line2Brush;
        FooterText.Foreground = t.Text3Brush;
    }

    private static void StyleProviderButton(
        Button button,
        TextBlock glyph,
        TextBlock label,
        TextBlock hint,
        GraphiteTheme t)
    {
        button.Background = t.BgBrush;
        button.BorderBrush = t.LineBrush;
        button.Foreground = t.TextBrush;
        button.FocusVisualPrimaryBrush = t.AccentBrush;
        button.FocusVisualPrimaryThickness = new Thickness(2);
        button.Resources["ButtonBackgroundPointerOver"] = t.FocusFillBrush;
        button.Resources["ButtonBackgroundPressed"] = t.HoverFillBrush;
        button.Resources["ButtonBorderBrushPointerOver"] = t.Text3Brush;
        button.Resources["ButtonBorderBrushPressed"] = t.AccentBrush;
        button.Resources["ButtonForegroundPointerOver"] = t.TextBrush;
        button.Resources["ButtonForegroundPressed"] = t.TextBrush;

        glyph.Foreground = t.Text2Brush;
        label.Foreground = t.TextBrush;
        hint.Foreground = t.Text3Brush;
    }

    private void Subscribe()
    {
        if (_subscribed || _themeStore is null || _oauth is null) return;
        _themeStore.Changed += OnThemeChanged;
        _oauth.StateChanged += OnOAuthStateChanged;
        _subscribed = true;
    }

    private void Unsubscribe()
    {
        if (!_subscribed) return;
        if (_themeStore is not null) _themeStore.Changed -= OnThemeChanged;
        if (_oauth is not null) _oauth.StateChanged -= OnOAuthStateChanged;
        _subscribed = false;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        Subscribe();
        ApplyTheme();
        SyncOAuthState();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        Unsubscribe();
    }

    private void OnThemeChanged()
    {
        if (DispatcherQueue is { HasThreadAccess: false } dq)
        {
            dq.TryEnqueue(ApplyTheme);
            return;
        }
        ApplyTheme();
    }

    private void OnOAuthStateChanged()
    {
        if (DispatcherQueue is { HasThreadAccess: false } dq)
        {
            dq.TryEnqueue(SyncOAuthState);
            return;
        }
        SyncOAuthState();
    }

    private void SyncOAuthState()
    {
        bool waiting = _oauth?.IsWaiting == true;
        string? error = _oauth?.LastError;

        GoogleButton.IsEnabled = !waiting;
        MicrosoftButton.IsEnabled = !waiting;
        ImapButton.IsEnabled = !waiting;

        WaitingPanel.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
        WaitingRing.IsActive = waiting;

        if (!waiting && !string.IsNullOrWhiteSpace(error))
        {
            ErrorText.Text = error;
            ErrorText.Visibility = Visibility.Visible;
        }
        else
        {
            ErrorText.Text = "";
            ErrorText.Visibility = Visibility.Collapsed;
        }
    }

    private async void OnGoogleClick(object sender, RoutedEventArgs e)
    {
        if (_oauth is null) return;
        await _oauth.SignInAsync(OAuthProvider.Google);
    }

    private async void OnMicrosoftClick(object sender, RoutedEventArgs e)
    {
        if (_oauth is null) return;
        await _oauth.SignInAsync(OAuthProvider.Microsoft);
    }

    private async void OnImapClick(object sender, RoutedEventArgs e)
    {
        if (_dialogOpen || _model is null || _themeStore is null || XamlRoot is null) return;

        _dialogOpen = true;
        try
        {
            var dialog = new AddImapDialog(_model, _themeStore)
            {
                XamlRoot = XamlRoot,
            };

            await dialog.ShowAsync();
            if (dialog.AddedAccount is { } added)
            {
                _model.ShowToast($"Added {added.Address}. Jolta is syncing it now.");
            }
        }
        finally
        {
            _dialogOpen = false;
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        _oauth?.Cancel();
    }
}
