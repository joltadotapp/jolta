using System.Diagnostics;
using System.Reflection;
using Jolta.Platform;
using JoltaFFI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    // General page state
    private NotifySettings _notifySettings = new(NotifyScope.Important, true, BadgeScope.AllUnread);
    private string? _notifyError;
    private List<MailSender> _senders = [];
    private SenderChoice? _defaultSender;
    private string? _defaultSenderError;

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
            _notifyError = FormatCoreError(ex);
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
            _defaultSenderError = FormatCoreError(ex);
        }
    }

    private void BuildGeneralPage()
    {
        // 1. Notifications
        var notifyRows = new List<UIElement>();

        var scopeCombo = MakeComboBox(
        [
            ("Important mail", NotifyScope.Important),
            ("All new mail", NotifyScope.AllNewMail),
            ("Only VIPs", NotifyScope.Vips),
            ("None", NotifyScope.Nothing),
        ], _notifySettings.Scope, scope => SaveNotifySettings(_notifySettings with { Scope = scope }));
        notifyRows.Add(MakeSettingRow(
            "Notify me about",
            "Which new inbox mail gets a notification while Jolta runs.",
            scopeCombo));

        var soundToggle = MakeToggleSwitch(_notifySettings.Sound, on => SaveNotifySettings(_notifySettings with { Sound = on }));
        notifyRows.Add(MakeSettingRow(
            "Play a sound",
            "At most once a minute. A notification that bundles several messages is silent.",
            soundToggle));

        var badgeCombo = MakeComboBox(
        [
            ("All unread", BadgeScope.AllUnread),
            ("Important unread", BadgeScope.ImportantUnread),
            ("None", BadgeScope.Nothing),
        ], _notifySettings.Badge, badge => SaveNotifySettings(_notifySettings with { Badge = badge }));
        notifyRows.Add(MakeSettingRow(
            "Taskbar badge",
            "Counts unread conversations in your inboxes.",
            badgeCombo));

        if (!string.IsNullOrEmpty(_notifyError))
        {
            notifyRows.Add(MakeMessageBlock(_notifyError, isError: true));
        }

        PageContainer.Children.Add(MakeSection(
            "Notifications",
            notifyRows,
            footer: "Important mail is mail from your VIPs, replies in conversations you wrote in, mail sent to you by people you've written to, and invitations. With AI sorting on, it also includes mail that asks you for a reply. Several messages at once arrive as one notification."));

        // 2. Reading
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
            [MakeSettingRow(
                "Mark as read",
                "How long a conversation stays open before it counts as read. With Never, it stays unread until you mark it read.",
                markReadCombo)],
            footer: "Replying to or forwarding a conversation always marks it read, up to the message you answered."));

        // 3. Writing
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
            "What R, the toolbar Reply button and notification replies do. Press Shift+R for the other mode.",
            defaultReplyCombo));

        PageContainer.Children.Add(MakeSection(
            "Writing",
            writingRows,
            footer: "Jolta suggests people you've written to or replied to as you type in To, Cc and Bcc, the most frequent and recent first."));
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
            _defaultSenderError = FormatCoreError(ex);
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
            _notifyError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    // =========================================================================
    // MARK: - About Page
    // =========================================================================

    private void BuildAboutPage()
    {
        string version = ReadAppVersion();
        string dataDir = _model.DataDir;

        var openFolderBtn = MakeSmallButton("Open in Explorer", () => OpenDataFolderInExplorer(dataDir));

        var rows = new List<UIElement>
        {
            MakeValueRow("Version", version),
        };

        if (WindowsNotifier.IsPackaged)
        {
            rows.Add(MakeInfoRow(
                "Updates",
                "Jolta checks for new versions automatically through Windows App Installer."));
        }
        else if (_updater is not null)
        {
            var st = _updater.State;
            string detail = st.Phase switch
            {
                UpdatePhase.Checking => st.StatusText ?? "Checking for updates…",
                UpdatePhase.UpToDate => st.StatusText ?? "You're up to date.",
                UpdatePhase.Available => st.StatusText ?? $"Jolta {st.AvailableVersion} is available.",
                UpdatePhase.Downloading => st.StatusText ?? "Downloading update…",
                UpdatePhase.Verifying => st.StatusText ?? "Verifying signature…",
                UpdatePhase.Installing => st.StatusText ?? "Installing update…",
                UpdatePhase.Error => st.ErrorText ?? "Could not check for updates.",
                _ => "Jolta checks jolta.app automatically for signed updates.",
            };

            var controls = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                VerticalAlignment = VerticalAlignment.Center,
            };

            if (!string.IsNullOrWhiteSpace(st.ReleaseNotesUrl) &&
                st.Phase is UpdatePhase.Available or UpdatePhase.Error)
            {
                string notesUrl = st.ReleaseNotesUrl;
                controls.Children.Add(MakeSmallButton("Release Notes", () => OpenExternalUrl(notesUrl)));
            }

            if (st.Phase == UpdatePhase.Available)
            {
                if (WindowsUpdater.IsInstalledCopy)
                {
                    controls.Children.Add(MakeSmallButton(
                        $"Install {st.AvailableVersion} & Restart",
                        () => _ = _updater.DownloadAndInstallAsync()));
                }
                else
                {
                    controls.Children.Add(MakeSmallButton(
                        $"Download {st.AvailableVersion} Portable ZIP",
                        () => OpenExternalUrl(WindowsUpdater.PortableDownloadUrl)));
                }
            }
            else
            {
                bool busy = st.Phase is UpdatePhase.Checking or UpdatePhase.Downloading or UpdatePhase.Verifying or UpdatePhase.Installing;
                string btnLabel = st.Phase switch
                {
                    UpdatePhase.Checking => "Checking…",
                    UpdatePhase.Downloading => "Downloading…",
                    UpdatePhase.Verifying => "Verifying…",
                    UpdatePhase.Installing => "Installing…",
                    _ => "Check for Updates",
                };
                controls.Children.Add(MakeSmallButton(
                    btnLabel,
                    () => _ = _updater.CheckForUpdatesAsync(userInitiated: true),
                    enabled: !busy));
            }

            rows.Add(MakeSettingRow("Updates", detail, controls, detailIsError: st.Phase == UpdatePhase.Error));
        }
        else
        {
            rows.Add(MakeInfoRow("Updates", "Download new releases from jolta.app."));
        }

        rows.Add(MakeSettingRow("Data folder", dataDir, openFolderBtn));

        PageContainer.Children.Add(MakeSection("Jolta", rows));
    }

    private static string ReadAppVersion()
    {
        var asm = Assembly.GetExecutingAssembly();
        var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(infoVer))
        {
            int plusIdx = infoVer.IndexOf('+');
            return plusIdx > 0 ? infoVer[..plusIdx] : infoVer;
        }

        var ver = asm.GetName().Version;
        return ver is not null ? $"{ver.Major}.{ver.Minor}.{ver.Build}" : "0.1.0";
    }

    private void OpenDataFolderInExplorer(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SetSidebarStatus($"Could not open Explorer: {ex.Message}");
        }
    }
}
