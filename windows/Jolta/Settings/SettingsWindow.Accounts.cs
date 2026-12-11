using System.Globalization;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace Jolta.Settings;

public sealed partial class SettingsWindow
{
    // Account page state
    private long? _loadedAccountId;
    private AccountSettingsInfo? _accountSettingsSaved;
    private AccountSettingsInfo? _accountSettingsDraft;
    private string _imapPasswordDraft = "";
    private string _smtpPasswordDraft = "";
    private string _signatureDraft = "";
    private string _signatureSaved = "";
    private string? _signatureStatus;
    private List<AliasInfo> _aliases = [];
    private string _newAliasAddress = "";
    private string _newAliasName = "";
    private string? _aliasError;
    private string? _aliasFetchError;
    private List<MailboxInfo> _accountMailboxes = [];
    private string? _foldersError;
    private bool _accountBusy;
    private string? _accountError;
    private string? _accountStatus;
    private string? _removeAccountError;

    // =========================================================================
    // MARK: - Per-Account Page (account:<id>)
    // =========================================================================

    private void LoadAccountPageData(long accountId)
    {
        bool switched = _loadedAccountId != accountId;
        _loadedAccountId = accountId;

        if (switched)
        {
            _accountStatus = null;
            _accountError = null;
            _signatureStatus = null;
            _aliasError = null;
            _aliasFetchError = null;
            _foldersError = null;
            _removeAccountError = null;
            _newAliasAddress = "";
            _newAliasName = "";
        }

        var section = _model.Accounts.FirstOrDefault(a => a.Id == accountId);
        if (section is null)
        {
            _accountSettingsSaved = null;
            _accountSettingsDraft = null;
            _aliases = [];
            _accountMailboxes = [];
            return;
        }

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
            _accountError = FormatCoreError(ex);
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
            _aliasError = FormatCoreError(ex);
        }

        RefreshAccountMailboxes(accountId);

        if (switched && !string.Equals(section.Account.Kind, "imap", StringComparison.OrdinalIgnoreCase))
        {
            _ = RefreshProviderAliasesAsync(accountId);
        }
    }

    private void RefreshAccountMailboxes(long accountId)
    {
        try
        {
            _accountMailboxes = [.. _model.Core.Mailboxes(accountId)];
            _foldersError = null;
        }
        catch (Exception ex)
        {
            var section = _model.Accounts.FirstOrDefault(a => a.Id == accountId);
            _accountMailboxes = section is not null ? [.. section.Mailboxes] : [];
            _foldersError = FormatCoreError(ex);
        }
    }

    private async Task RefreshProviderAliasesAsync(long accountId)
    {
        try
        {
            var refreshed = await _model.Core.RefreshAliases(accountId);
            if (_loadedAccountId == accountId && TryParseAccountPage(_currentPage, out long curId) && curId == accountId)
            {
                _aliases = [.. refreshed];
                _aliasFetchError = null;
                RebuildCurrentPage();
            }
        }
        catch (Exception ex)
        {
            if (_loadedAccountId == accountId && TryParseAccountPage(_currentPage, out long curId) && curId == accountId)
            {
                _aliasFetchError = FormatCoreError(ex);
                RebuildCurrentPage();
            }
        }
    }

    private void BuildEmptyAccountsPage()
    {
        var addBar = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        addBar.Children.Add(MakePrimaryButton("Google Account…", () => _ = AddAccountFromSidebarAsync(() => _onOAuthSignIn(OAuthProvider.Google)), enabled: !_accountBusy));
        addBar.Children.Add(MakeSmallButton("Microsoft 365…", () => _ = AddAccountFromSidebarAsync(() => _onOAuthSignIn(OAuthProvider.Microsoft)), enabled: !_accountBusy));
        addBar.Children.Add(MakeSmallButton("IMAP Account…", () => _ = AddAccountFromSidebarAsync(_onAddImap), enabled: !_accountBusy));

        PageContainer.Children.Add(MakeSection(
            "Accounts",
            [
                MakeInfoRow("No accounts connected", "Add a Google, Microsoft 365, iCloud, or IMAP account to start syncing mail."),
                MakeBlock(addBar),
            ]));
    }

    private void BuildAccountPage(long accountId)
    {
        var t = _themeStore.Active;
        var section = _model.Accounts.FirstOrDefault(a => a.Id == accountId);
        if (section is null)
        {
            PageContainer.Children.Add(MakeSection(
                "Account",
                [MakeInfoRow("This account was removed.", "Select another account or add a new one from the sidebar.")]));
            return;
        }

        if (_accountSettingsDraft is null)
        {
            var retryBtn = MakeSmallButton("Retry", () =>
            {
                LoadAccountPageData(accountId);
                RebuildCurrentPage();
            });
            PageContainer.Children.Add(MakeSection(
                "Account",
                [
                    MakeInfoRow("Jolta couldn't read this account's settings", _accountError ?? "Unknown error"),
                    MakeBlock(retryBtn),
                ]));
            return;
        }

        bool isImap = string.Equals(section.Account.Kind, "imap", StringComparison.OrdinalIgnoreCase);

        // 1. Account card
        var accountRows = new List<UIElement>
        {
            MakeValueRow("Provider", section.Account.Provider),
        };

        var displayNameBox = MakeTextBox(_accountSettingsDraft.DisplayName, "Sender display name", width: 260);
        displayNameBox.TextChanged += (_, _) =>
        {
            _accountSettingsDraft = _accountSettingsDraft! with { DisplayName = displayNameBox.Text };
            _accountStatus = null;
        };
        accountRows.Add(MakeSettingRow("Name", "Shown as the sender of your mail.", displayNameBox));

        if (isImap)
        {
            var addrBox = MakeTextBox(_accountSettingsDraft.Address, "you@example.com", width: 260);
            addrBox.TextChanged += (_, _) =>
            {
                _accountSettingsDraft = _accountSettingsDraft! with { Address = addrBox.Text };
                _accountStatus = null;
            };
            accountRows.Add(MakeSettingRow("Email address", null, addrBox));
        }
        else
        {
            accountRows.Add(MakeValueRow("Email address", section.Account.Address));
            accountRows.Add(BuildAccountSaveRow(accountId, isImap: false));
            if (!string.IsNullOrEmpty(_accountError))
            {
                accountRows.Add(MakeMessageBlock(_accountError, isError: true));
            }
        }

        PageContainer.Children.Add(MakeSection("Account", accountRows));

        // 2. Send mail as card
        PageContainer.Children.Add(BuildSendAsSection(section.Account));

        // 3. Signature card
        var sigStack = new StackPanel { Spacing = 10 };
        var sigBox = MakeMultilineTextBox(_signatureDraft, "Signature added below new messages, replies and forwards.", height: 96);
        sigBox.TextChanged += (_, _) =>
        {
            _signatureDraft = sigBox.Text;
            _signatureStatus = null;
        };
        sigStack.Children.Add(sigBox);

        var sigActions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        sigActions.Children.Add(MakePrimaryButton("Save Signature", () => SaveSignature(accountId)));
        if (!string.IsNullOrEmpty(_signatureStatus))
        {
            sigActions.Children.Add(new TextBlock
            {
                Text = _signatureStatus,
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        else if (_signatureDraft != _signatureSaved)
        {
            sigActions.Children.Add(new TextBlock
            {
                Text = "Unsaved edits",
                FontSize = 12,
                Foreground = t.Text3Brush,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        sigStack.Children.Add(sigActions);

        PageContainer.Children.Add(MakeSection(
            "Signature",
            [MakeBlock(sigStack)],
            footer: "Added below new messages, replies and forwards from this account."));

        // 4. IMAP/SMTP/Security or OAuth Sign-in
        if (isImap)
        {
            // Incoming mail (IMAP)
            var imapRows = new List<UIElement>();

            var imapHostBox = MakeTextBox(_accountSettingsDraft.ImapHost, "imap.example.com", width: 260, mono: true);
            imapHostBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { ImapHost = imapHostBox.Text };
            imapRows.Add(MakeSettingRow("Server", null, imapHostBox));

            var imapPortBox = MakeTextBox(_accountSettingsDraft.ImapPort.ToString(CultureInfo.InvariantCulture), "993", width: 88, mono: true);
            imapPortBox.TextChanged += (_, _) =>
            {
                if (ushort.TryParse(imapPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort p))
                {
                    _accountSettingsDraft = _accountSettingsDraft! with { ImapPort = p };
                }
            };
            imapRows.Add(MakeSettingRow("Port", null, imapPortBox));

            var imapSecCombo = MakeSecurityComboBox(_accountSettingsDraft.ImapSecurity, next =>
            {
                ushort port = _accountSettingsDraft!.ImapPort;
                if (next == ConnectionSecurity.Tls && port == 143) port = 993;
                else if (next == ConnectionSecurity.StartTls && port == 993) port = 143;
                _accountSettingsDraft = _accountSettingsDraft with { ImapSecurity = next, ImapPort = port };
                RebuildCurrentPage();
            });
            imapRows.Add(MakeSettingRow("Security", null, imapSecCombo));

            var userBox = MakeTextBox(_accountSettingsDraft.Username, "Username", width: 260);
            userBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { Username = userBox.Text };
            imapRows.Add(MakeSettingRow("Username", null, userBox));

            var passBox = MakePasswordBox("Unchanged", width: 260);
            passBox.Password = _imapPasswordDraft;
            passBox.PasswordChanged += (_, _) => _imapPasswordDraft = passBox.Password;
            imapRows.Add(MakeSettingRow("Password", "Stored in Windows Credential Manager.", passBox));

            PageContainer.Children.Add(MakeSection("Incoming mail (IMAP)", imapRows));

            // Outgoing mail (SMTP)
            var smtpRows = new List<UIElement>();

            var smtpHostBox = MakeTextBox(_accountSettingsDraft.SmtpHost, "smtp.example.com", width: 260, mono: true);
            smtpHostBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { SmtpHost = smtpHostBox.Text };
            smtpRows.Add(MakeSettingRow("Server", null, smtpHostBox));

            var smtpPortBox = MakeTextBox(_accountSettingsDraft.SmtpPort.ToString(CultureInfo.InvariantCulture), "465", width: 88, mono: true);
            smtpPortBox.TextChanged += (_, _) =>
            {
                if (ushort.TryParse(smtpPortBox.Text.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out ushort p))
                {
                    _accountSettingsDraft = _accountSettingsDraft! with { SmtpPort = p };
                }
            };
            smtpRows.Add(MakeSettingRow("Port", null, smtpPortBox));

            var smtpSecCombo = MakeSecurityComboBox(_accountSettingsDraft.SmtpSecurity, next =>
            {
                ushort port = _accountSettingsDraft!.SmtpPort;
                if (next == ConnectionSecurity.Tls && port == 587) port = 465;
                else if (next == ConnectionSecurity.StartTls && port == 465) port = 587;
                _accountSettingsDraft = _accountSettingsDraft with { SmtpSecurity = next, SmtpPort = port };
                RebuildCurrentPage();
            });
            smtpRows.Add(MakeSettingRow("Security", null, smtpSecCombo));

            var smtpLoginCombo = MakeComboBox(
            [
                ("Same as incoming", SmtpLogin.SameAsIncoming),
                ("Separate login", SmtpLogin.Separate),
                ("No login", SmtpLogin.NoAuth),
            ], _accountSettingsDraft.SmtpLogin, next =>
            {
                _accountSettingsDraft = _accountSettingsDraft! with { SmtpLogin = next };
                RebuildCurrentPage();
            });
            smtpRows.Add(MakeSettingRow("Sign in with", null, smtpLoginCombo));

            if (_accountSettingsDraft.SmtpLogin == SmtpLogin.Separate)
            {
                var smtpUserBox = MakeTextBox(_accountSettingsDraft.SmtpUsername, "SMTP username", width: 260);
                smtpUserBox.TextChanged += (_, _) => _accountSettingsDraft = _accountSettingsDraft! with { SmtpUsername = smtpUserBox.Text };
                smtpRows.Add(MakeSettingRow("Username", null, smtpUserBox));

                string smtpPassPlaceholder = _accountSettingsSaved?.SmtpLogin == SmtpLogin.Separate ? "Unchanged" : "Required";
                var smtpPassBox = MakePasswordBox(smtpPassPlaceholder, width: 260);
                smtpPassBox.Password = _smtpPasswordDraft;
                smtpPassBox.PasswordChanged += (_, _) => _smtpPasswordDraft = smtpPassBox.Password;
                smtpRows.Add(MakeSettingRow("Password", null, smtpPassBox));
            }

            PageContainer.Children.Add(MakeSection("Outgoing mail (SMTP)", smtpRows));

            // Security + Save changes
            bool verifyCerts = _accountSettingsDraft.VerifyCerts;
            var verifyToggle = MakeToggleSwitch(verifyCerts, on =>
            {
                _accountSettingsDraft = _accountSettingsDraft! with { VerifyCerts = on };
                RebuildCurrentPage();
            });

            var securityRows = new List<UIElement>
            {
                MakeSettingRow(
                    "Verify server certificates",
                    verifyCerts
                        ? "Jolta only connects to servers with a valid certificate."
                        : "Jolta accepts any certificate from these servers, so someone between you and them could read your mail and password. Only turn this off for a server you run yourself with a self-signed certificate.",
                    verifyToggle,
                    detailIsWarning: !verifyCerts),
                BuildAccountSaveRow(accountId, isImap: true),
            };

            if (!string.IsNullOrEmpty(_accountError))
            {
                securityRows.Add(MakeMessageBlock(_accountError, isError: true));
            }

            PageContainer.Children.Add(MakeSection("Security", securityRows));
        }
        else
        {
            // OAuth Sign-in card
            bool hasErr = _model.SyncErrors.TryGetValue(accountId, out var syncErr);
            string detail = hasErr
                ? $"This account can't sync: {syncErr}. Sign in again to fix it."
                : $"Sign in again when Jolta reports that the account's access ran out or was revoked. {section.Account.Provider} manages the servers and their security.";

            var signInAgainBtn = MakeSmallButton(
                _accountBusy ? "Signing in…" : "Sign In Again…",
                () => _ = RunOAuthSignInAgainAsync(accountId),
                enabled: !_accountBusy);

            PageContainer.Children.Add(MakeSection(
                "Sign-in",
                [MakeSettingRow(
                    $"Signed in with {section.Account.Provider}",
                    detail,
                    signInAgainBtn,
                    detailIsWarning: hasErr)]));
        }

        // 5. Folders in the sidebar card
        PageContainer.Children.Add(BuildFoldersSection(accountId));

        // 6. Remove card
        var removeBtn = MakeDangerButton(
            "Remove This Account…",
            () => _ = RemoveAccountAsync(section.Account),
            enabled: !_accountBusy);

        PageContainer.Children.Add(MakeSection(
            "Remove",
            [MakeSettingRow(
                "Remove this account",
                _removeAccountError ?? "Mail stays on the server. Jolta deletes its local copy and stored credentials for this account.",
                removeBtn,
                detailIsError: !string.IsNullOrEmpty(_removeAccountError))]));
    }

    private UIElement BuildAccountSaveRow(long accountId, bool isImap)
    {
        var t = _themeStore.Active;
        var saveRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        saveRow.Children.Add(MakePrimaryButton(
            _accountBusy ? (isImap ? "Checking servers…" : "Saving…") : "Save Changes",
            () => _ = SaveAccountSettingsAsync(accountId),
            enabled: !_accountBusy));
        saveRow.Children.Add(MakeSmallButton(
            "Revert",
            () =>
            {
                if (_accountSettingsSaved is not null) _accountSettingsDraft = _accountSettingsSaved with { };
                _imapPasswordDraft = "";
                _smtpPasswordDraft = "";
                _accountError = null;
                _accountStatus = null;
                RebuildCurrentPage();
            },
            enabled: !_accountBusy));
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
        return MakeBlock(saveRow);
    }

    private ComboBox MakeSecurityComboBox(ConnectionSecurity selected, Action<ConnectionSecurity> onChanged) =>
        MakeComboBox(
        [
            ("SSL/TLS", ConnectionSecurity.Tls),
            ("STARTTLS", ConnectionSecurity.StartTls),
            ("None", ConnectionSecurity.Plain),
        ], selected, onChanged);

    private UIElement BuildSendAsSection(AccountInfo account)
    {
        var t = _themeStore.Active;
        var aliasRows = new List<UIElement>();

        foreach (var alias in _aliases)
        {
            var aliasGrid = new Grid { ColumnSpacing = 10 };
            aliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            aliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
            aliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var left = new StackPanel { Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
            left.Children.Add(new TextBlock
            {
                Text = alias.Address,
                FontSize = 13,
                Foreground = t.TextBrush,
                TextTrimming = TextTrimming.CharacterEllipsis,
            });
            left.Children.Add(new TextBlock
            {
                Text = alias.FromProvider ? $"From {account.Provider}" : "Added by you",
                FontSize = 11.5,
                Foreground = t.Text3Brush,
            });
            Grid.SetColumn(left, 0);
            aliasGrid.Children.Add(left);

            long aliasId = alias.Id;
            string originalName = alias.Name;
            var nameBox = MakeTextBox(
                alias.Name,
                string.IsNullOrWhiteSpace(account.DisplayName) ? "Name" : account.DisplayName,
                width: 150);
            nameBox.LostFocus += (_, _) =>
            {
                if (nameBox.Text != originalName)
                {
                    originalName = nameBox.Text;
                    RenameAlias(aliasId, nameBox.Text);
                }
            };
            nameBox.KeyDown += (_, e) =>
            {
                if (e.Key == VirtualKey.Enter)
                {
                    e.Handled = true;
                    originalName = nameBox.Text;
                    RenameAlias(aliasId, nameBox.Text);
                }
            };
            Grid.SetColumn(nameBox, 1);
            aliasGrid.Children.Add(nameBox);

            var removeBtn = MakeSmallButton("Remove", () => RemoveAlias(account.Id, aliasId));
            Grid.SetColumn(removeBtn, 2);
            aliasGrid.Children.Add(removeBtn);

            aliasRows.Add(MakeBlock(aliasGrid));
        }

        // Add alias row
        var addAliasGrid = new Grid { ColumnSpacing = 8 };
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
        addAliasGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        var aliasAddrBox = MakeTextBox(_newAliasAddress, "name@example.com");
        var aliasNameBox = MakeTextBox(_newAliasName, "Name (optional)");
        var addAliasBtn = MakeSmallButton("Add Address", () => AddAlias(account.Id), enabled: _newAliasAddress.Contains('@'));

        aliasAddrBox.TextChanged += (_, _) =>
        {
            _newAliasAddress = aliasAddrBox.Text;
            addAliasBtn.IsEnabled = _newAliasAddress.Contains('@');
        };
        aliasAddrBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _newAliasAddress.Contains('@'))
            {
                e.Handled = true;
                AddAlias(account.Id);
            }
        };
        aliasNameBox.TextChanged += (_, _) => _newAliasName = aliasNameBox.Text;
        aliasNameBox.KeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter && _newAliasAddress.Contains('@'))
            {
                e.Handled = true;
                AddAlias(account.Id);
            }
        };

        Grid.SetColumn(aliasAddrBox, 0);
        addAliasGrid.Children.Add(aliasAddrBox);
        Grid.SetColumn(aliasNameBox, 1);
        addAliasGrid.Children.Add(aliasNameBox);
        Grid.SetColumn(addAliasBtn, 2);
        addAliasGrid.Children.Add(addAliasBtn);
        aliasRows.Add(MakeBlock(addAliasGrid));

        if (!string.IsNullOrEmpty(_aliasError))
        {
            aliasRows.Add(MakeMessageBlock(_aliasError, isError: true));
        }
        if (!string.IsNullOrEmpty(_aliasFetchError))
        {
            aliasRows.Add(MakeMessageBlock($"Jolta couldn't read {account.Provider}'s list: {_aliasFetchError}", isError: false));
        }

        string footer = account.Kind.ToLowerInvariant() switch
        {
            "gmail" => $"Jolta reads these from Gmail's Send mail as setting. A reply is from the address the message was sent to. Gmail sends mail from an address it doesn't list from {account.Address} instead.",
            "graph" => "Jolta reads these from the addresses your organization gave this mailbox. A reply is from the address the message was sent to. Sending from one needs your administrator to allow it.",
            _ => "Add the addresses your provider lets this account send from, such as iCloud Mail aliases. A reply is from the address the message was sent to.",
        };

        return MakeSection("Send mail as", aliasRows, footer: footer);
    }

    private UIElement BuildFoldersSection(long accountId)
    {
        var userFolders = _accountMailboxes
            .Where(m => string.IsNullOrEmpty(m.Role))
            .OrderBy(m => m.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        var accessory = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        accessory.Children.Add(MakeSmallButton(
            "Show All",
            () => SetAllFoldersHidden(accountId, userFolders, hidden: false),
            enabled: userFolders.Count > 0));
        accessory.Children.Add(MakeSmallButton(
            "Hide All",
            () => SetAllFoldersHidden(accountId, userFolders, hidden: true),
            enabled: userFolders.Count > 0));

        var folderRows = new List<UIElement>();
        if (userFolders.Count == 0)
        {
            folderRows.Add(MakeInfoRow("No folders of its own", "The inbox and the standard folders always show."));
        }
        else
        {
            foreach (var box in userFolders)
            {
                long boxId = box.Id;
                var toggle = MakeToggleSwitch(!box.Hidden, show => SetFolderHidden(accountId, boxId, hidden: !show));
                folderRows.Add(MakeSettingRow(box.Name, null, toggle));
            }
        }

        if (!string.IsNullOrEmpty(_foldersError))
        {
            folderRows.Add(MakeMessageBlock(_foldersError, isError: true));
        }

        return MakeSection(
            "Folders in the sidebar",
            folderRows,
            accessory: accessory,
            footer: "Hidden folders still sync and show up in search.");
    }

    private void SetFolderHidden(long accountId, long mailboxId, bool hidden)
    {
        try
        {
            _model.Core.SetMailboxHidden(mailboxId, hidden);
            _foldersError = null;
            RefreshAccountMailboxes(accountId);
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _foldersError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void SetAllFoldersHidden(long accountId, List<MailboxInfo> folders, bool hidden)
    {
        if (folders.Count == 0) return;
        try
        {
            long[] ids = folders.Select(f => f.Id).ToArray();
            _model.Core.SetMailboxesHidden(ids, hidden);
            _foldersError = null;
            RefreshAccountMailboxes(accountId);
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _foldersError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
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
            _accountStatus = "Saved. Jolta reconnects with these settings.";
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _accountError = FormatCoreError(ex);
        }
        finally
        {
            _accountBusy = false;
            RebuildCurrentPage();
        }
    }

    private async Task RunOAuthSignInAgainAsync(long accountId)
    {
        _accountBusy = true;
        _accountError = null;
        _accountStatus = null;
        RebuildCurrentPage();
        try
        {
            await _onOAuthSignInAgain(accountId);
            _model.ReloadAccountsAsync();
        }
        catch (Exception ex)
        {
            _accountError = FormatCoreError(ex);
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
            _signatureStatus = "Saved";
            _accountError = null;
        }
        catch (Exception ex)
        {
            _accountError = FormatCoreError(ex);
            _signatureStatus = null;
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
            _aliasError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    private void RenameAlias(long aliasId, string name)
    {
        try
        {
            _model.Core.RenameAlias(aliasId, name.Trim());
            _aliasError = null;
        }
        catch (Exception ex)
        {
            _aliasError = FormatCoreError(ex);
            RebuildCurrentPage();
        }
    }

    private void RemoveAlias(long accountId, long aliasId)
    {
        try
        {
            _model.Core.RemoveAlias(aliasId);
            _aliasError = null;
            _aliases = [.. _model.Core.Aliases(accountId)];
        }
        catch (Exception ex)
        {
            _aliasError = FormatCoreError(ex);
        }
        RebuildCurrentPage();
    }

    // The core revokes a Google grant on removal, which ends every token of
    // Jolta's one Google client, on Macs and PCs alike. Microsoft gives a
    // public client nothing to revoke, and a password account has no grant.
    private static string RemoveAccountMessage(string kind)
    {
        const string local = "Mail stays on the server. Jolta deletes its local copy and stored credentials for this account.";
        return kind.ToLowerInvariant() switch
        {
            "gmail" => local + " This also revokes Jolta's access at Google, which signs the account out of Jolta on your other computers.",
            "graph" => local + " Jolta stays signed in to this account on your other computers until you remove it there.",
            _ => local,
        };
    }

    private async Task RemoveAccountAsync(AccountInfo account)
    {
        if (!await ConfirmAsync(
                $"Remove {account.Address}?",
                RemoveAccountMessage(account.Kind),
                "Remove Account"))
        {
            return;
        }

        try
        {
            _model.Core.RemoveAccount(account.Id);
            _removeAccountError = null;
            _model.ReloadAccountsAsync();
            SelectPage("general");
        }
        catch (Exception ex)
        {
            _removeAccountError = $"Jolta couldn't remove this account: {FormatCoreError(ex)}";
            RebuildCurrentPage();
        }
    }
}
