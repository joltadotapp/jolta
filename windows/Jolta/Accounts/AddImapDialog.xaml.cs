using JoltaFFI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Jolta.Accounts;

/// <summary>
/// Graphite ContentDialog for adding an iCloud, Fastmail, or custom IMAP account.
/// Verifies credentials with the server via JoltaFFI.Core before closing.
/// </summary>
public sealed partial class AddImapDialog : ContentDialog
{
    private readonly AppModel _model;
    private readonly ThemeStore _themeStore;
    private bool _working;
    private bool _serversExpandedByUser;
    private bool _closed;

    public AccountInfo? AddedAccount { get; private set; }

    public AddImapDialog(AppModel model, ThemeStore themeStore)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _themeStore = themeStore ?? throw new ArgumentNullException(nameof(themeStore));

        InitializeComponent();
        ApplyTheme();
        UpdateFormState();
    }

    private void ApplyTheme()
    {
        var t = _themeStore.Active;

        RequestedTheme = t.IsDark ? ElementTheme.Dark : ElementTheme.Light;
        Background = t.RaiseBrush;
        BorderBrush = t.LineBrush;
        Foreground = t.TextBrush;

        Resources["ContentDialogBackground"] = t.RaiseBrush;
        Resources["ContentDialogTopOverlay"] = t.RaiseBrush;
        Resources["ContentDialogBorderBrush"] = t.LineBrush;
        Resources["ContentDialogSeparatorBorderBrush"] = t.Line2Brush;
        Resources["AccentButtonBackground"] = t.AccentBrush;
        Resources["AccentButtonBackgroundPointerOver"] = t.AccentBrush;
        Resources["AccentButtonBackgroundPressed"] = t.AccentBrush;
        Resources["AccentButtonForeground"] = t.OnAccentBrush;
        Resources["AccentButtonForegroundPointerOver"] = t.OnAccentBrush;
        Resources["AccentButtonForegroundPressed"] = t.OnAccentBrush;

        HintBanner.Background = t.BgBrush;
        HintBanner.BorderBrush = t.Line2Brush;
        HintText.Foreground = t.Text2Brush;

        AddressLabel.Foreground = t.Text2Brush;
        PasswordLabel.Foreground = t.Text2Brush;
        ImapHostLabel.Foreground = t.Text2Brush;
        SmtpHostLabel.Foreground = t.Text2Brush;

        StyleTextInput(AddressBox, t);
        StyleTextInput(ImapHostBox, t);
        StyleTextInput(SmtpHostBox, t);

        PasswordBox.Background = t.BgBrush;
        PasswordBox.BorderBrush = t.LineBrush;
        PasswordBox.Foreground = t.TextBrush;
        PasswordBox.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;

        ServersToggleButton.Background = t.TransparentBrush;
        ServersToggleButton.FocusVisualPrimaryBrush = t.AccentBrush;
        ServersToggleButton.Resources["ButtonBackgroundPointerOver"] = t.TransparentBrush;
        ServersToggleButton.Resources["ButtonBackgroundPressed"] = t.TransparentBrush;
        ServersToggleText.Foreground = t.Text2Brush;

        WorkingRing.Foreground = t.AccentBrush;
        WorkingText.Foreground = t.Text2Brush;
        ErrorText.Foreground = t.DangerTextBrush;
    }

    private static void StyleTextInput(TextBox box, GraphiteTheme t)
    {
        box.Background = t.BgBrush;
        box.BorderBrush = t.LineBrush;
        box.Foreground = t.TextBrush;
        box.Resources["TextControlBorderBrushFocused"] = t.AccentBrush;
    }

    private bool SafeKnowsServers(string address)
    {
        try
        {
            return _model.Core.KnowsServers(address);
        }
        catch
        {
            return false;
        }
    }

    private void UpdateFormState()
    {
        var address = AddressBox.Text.Trim();
        bool hasAt = address.Contains('@');
        bool knowsServers = hasAt && SafeKnowsServers(address);
        bool needsServers = hasAt && !knowsServers;

        bool showServers = needsServers || _serversExpandedByUser;
        ServersPanel.Visibility = showServers ? Visibility.Visible : Visibility.Collapsed;
        ServersToggleText.Text = needsServers
            ? "▾ Server settings"
            : showServers
                ? "▾ Server settings (optional)"
                : "▸ Server settings (optional)";

        if (knowsServers)
        {
            HintText.Text =
                "Server settings detected automatically. iCloud and Fastmail require an app-specific password, not your account password (create one at account.apple.com or in Fastmail's Settings › Privacy & Security).";
        }
        else if (needsServers)
        {
            HintText.Text =
                "Enter your IMAP server below (leave SMTP empty to derive it from IMAP). Jolta verifies your login before saving it in Windows Credential Manager.";
        }
        else
        {
            HintText.Text =
                "Works with iCloud, Fastmail, and custom IMAP. iCloud and Fastmail require an app-specific password; empty host fields auto-detect from your email address.";
        }

        bool hasPassword = !string.IsNullOrEmpty(PasswordBox.Password);
        bool hasRequiredHost = !needsServers || !string.IsNullOrWhiteSpace(ImapHostBox.Text);
        IsPrimaryButtonEnabled = !_working && hasAt && hasPassword && hasRequiredHost;
    }

    private void SetWorking(bool working)
    {
        _working = working;
        AddressBox.IsEnabled = !working;
        PasswordBox.IsEnabled = !working;
        ImapHostBox.IsEnabled = !working;
        SmtpHostBox.IsEnabled = !working;
        ServersToggleButton.IsEnabled = !working;

        WorkingPanel.Visibility = working ? Visibility.Visible : Visibility.Collapsed;
        WorkingRing.IsActive = working;

        UpdateFormState();
    }

    private void OnDialogOpened(ContentDialog sender, ContentDialogOpenedEventArgs args)
    {
        AddressBox.Focus(FocusState.Programmatic);
    }

    private void OnDialogClosing(ContentDialog sender, ContentDialogClosingEventArgs args)
    {
        if (_working && args.Result != ContentDialogResult.Primary)
        {
            args.Cancel = true;
            return;
        }

        _closed = true;
    }

    private void OnInputChanged(object sender, TextChangedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ErrorText.Text))
        {
            ErrorText.Text = "";
            ErrorText.Visibility = Visibility.Collapsed;
        }

        UpdateFormState();
    }

    private void OnPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(ErrorText.Text))
        {
            ErrorText.Text = "";
            ErrorText.Visibility = Visibility.Collapsed;
        }

        UpdateFormState();
    }

    private void OnServersToggleClick(object sender, RoutedEventArgs e)
    {
        _serversExpandedByUser = !_serversExpandedByUser;
        UpdateFormState();
    }

    private async void OnPrimaryButtonClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_working)
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        try
        {
            ErrorText.Text = "";
            ErrorText.Visibility = Visibility.Collapsed;
            SetWorking(true);

            var address = AddressBox.Text.Trim();
            var password = PasswordBox.Password;
            bool showServers = ServersPanel.Visibility == Visibility.Visible;
            var imapHost = showServers ? ImapHostBox.Text.Trim() : "";
            var smtpHost = showServers ? SmtpHostBox.Text.Trim() : "";

            var added = await _model.Core.AddImapAccount(address, password, imapHost, smtpHost);
            AddedAccount = added;
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            args.Cancel = true;
            if (!_closed)
            {
                ErrorText.Text = OAuthCoordinator.FormatError(ex);
                ErrorText.Visibility = Visibility.Visible;
            }
        }
        finally
        {
            if (!_closed)
            {
                SetWorking(false);
            }
            deferral.Complete();
        }
    }
}
