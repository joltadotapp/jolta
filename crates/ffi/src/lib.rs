//! The Swift-facing API: thin wrappers over `jolta_core`. Lists cross the
//! bridge as pages; sync runs on the core's own tokio runtime and reports
//! through `CoreListener`.

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use jolta_core::actions::{Action, Context};
use jolta_core::compose::{self, AttachmentFile, Compose, ImageSize, ReplyKind};
use jolta_core::engine::{Engine, Event};
use jolta_core::store::OpId;
use jolta_core::people::{self, People};
use jolta_core::rich;
use jolta_core::{AccountId, Jolta, MailboxId, MessageId, ThreadId, reader, search, store};

uniffi::setup_scaffolding!();

pub mod ai;
mod away;
pub mod calendar;
pub mod editor;
mod find_time;
mod focus;
mod holds;
pub mod notify;
mod rooms;
pub mod quick;
pub mod repeat;

#[derive(Debug, thiserror::Error, uniffi::Error)]
pub enum CoreError {
    #[error("{message}")]
    Query { message: String },
    #[error("{message}")]
    NotFound { message: String },
    #[error("{message}")]
    SignIn { message: String },
    #[error("{message}")]
    Failed { message: String },
}

impl From<jolta_core::Error> for CoreError {
    fn from(e: jolta_core::Error) -> Self {
        let message = e.to_string();
        match e {
            jolta_core::Error::Query(_) => CoreError::Query { message },
            jolta_core::Error::NotFound(_) => CoreError::NotFound { message },
            jolta_core::Error::Auth(_) => CoreError::SignIn { message },
            _ => CoreError::Failed { message },
        }
    }
}

type Result<T> = std::result::Result<T, CoreError>;

#[derive(uniffi::Record)]
pub struct AccountInfo {
    pub id: i64,
    pub kind: String,
    pub provider: String,
    pub address: String,
    pub display_name: String,
    /// Gmail: conversations take labels (`thread_labels`). Elsewhere Label…
    /// isn't offered and Move is the way to file.
    pub has_labels: bool,
}

impl From<jolta_core::Account> for AccountInfo {
    fn from(a: jolta_core::Account) -> Self {
        AccountInfo {
            id: a.id.0,
            kind: a.kind.to_string(),
            has_labels: a.kind.has_labels(),
            provider: a.provider_label().to_string(),
            address: a.address,
            display_name: a.display_name,
        }
    }
}

#[derive(uniffi::Record)]
pub struct MailboxInfo {
    pub id: i64,
    pub account_id: i64,
    pub name: String,
    pub role: Option<String>,
    pub unread: u32,
    pub hidden: bool,
    /// False until a sync has gone through it once.
    pub synced: bool,
}

#[derive(uniffi::Record)]
pub struct ThreadRow {
    pub thread_id: i64,
    pub message_id: i64,
    pub account_id: i64,
    pub date: i64,
    pub from_name: String,
    pub from_addr: String,
    pub subject: String,
    pub snippet: String,
    pub message_count: u32,
    pub unread_count: u32,
    pub flagged: bool,
    pub has_attachments: bool,
    pub vip: bool,
    pub needs_reply: bool,
    /// Set when the conversation carries an invitation: the calendar mark.
    pub invitation: Option<calendar::InvitationState>,
}

#[derive(uniffi::Record)]
pub struct ThreadView {
    pub thread_id: i64,
    pub subject: String,
    pub message_count: u32,
    pub html: String,
    /// Each message's remote image count, for the messages that have any.
    pub remote_images: std::collections::HashMap<i64, u32>,
    /// The one sender of this conversation's remote images, or empty.
    pub image_sender: String,
    /// The messages with remote images whose own sender is trusted.
    pub trusted_image_messages: Vec<i64>,
    /// The conversation comes from a mailing list that can be left.
    pub mailing_list: bool,
    /// The last message whose attachments the reader lists, for Save all.
    pub files_message_id: Option<i64>,
    /// Every invitation in the conversation the user can answer, oldest
    /// first. Y, M and N answer the last one whose message is expanded.
    pub invitations: Vec<calendar::InvitationInfo>,
    /// Every guest's proposal the user can decline as the organizer, oldest
    /// first.
    pub proposals: Vec<calendar::ProposalInfo>,
    /// The messages on the page, top to bottom.
    pub messages: Vec<ReaderMessage>,
    /// The message whose header the reader scrolls to on opening: the first
    /// unread one, else the newest. None keeps the reader at the top.
    pub start_message_id: Option<i64>,
}

/// One message on the reader's page.
#[derive(uniffi::Record)]
pub struct ReaderMessage {
    pub id: i64,
    /// The sender's name, else the address.
    pub from: String,
}

#[derive(uniffi::Enum)]
pub enum UnsubscribeResult {
    Unsubscribed { list: String },
    /// An unsubscribe email to `to` is in the outbox; `token` is for
    /// `cancel_send` while it waits out the undo window.
    Emailed { list: String, to: String, token: i64 },
    /// The list only offers a page where the reader confirms by hand.
    OpenPage { list: String, url: String },
    NotAList,
}

#[derive(uniffi::Enum, Clone, Copy)]
pub enum ConnectionSecurity {
    Tls,
    StartTls,
    Plain,
}

#[derive(uniffi::Enum, Clone, Copy)]
pub enum SmtpLogin {
    SameAsIncoming,
    Separate,
    NoAuth,
}

/// An account's connection settings, for the settings screen.
#[derive(uniffi::Record)]
pub struct AccountSettingsInfo {
    pub display_name: String,
    pub address: String,
    pub username: String,
    pub imap_host: String,
    pub imap_port: u16,
    pub imap_security: ConnectionSecurity,
    pub smtp_host: String,
    pub smtp_port: u16,
    pub smtp_security: ConnectionSecurity,
    pub smtp_login: SmtpLogin,
    pub smtp_username: String,
    pub verify_certs: bool,
}

impl From<jolta_core::AccountSettings> for AccountSettingsInfo {
    fn from(s: jolta_core::AccountSettings) -> Self {
        let security = |s: jolta_core::Security| match s {
            jolta_core::Security::Tls => ConnectionSecurity::Tls,
            jolta_core::Security::StartTls => ConnectionSecurity::StartTls,
            jolta_core::Security::Plain => ConnectionSecurity::Plain,
        };
        AccountSettingsInfo {
            display_name: s.display_name,
            address: s.address,
            username: s.username,
            imap_host: s.imap_host,
            imap_port: s.imap_port,
            imap_security: security(s.imap_security),
            smtp_host: s.smtp_host,
            smtp_port: s.smtp_port,
            smtp_security: security(s.smtp_security),
            smtp_login: match s.smtp_auth {
                jolta_core::SmtpAuth::SameAsIncoming => SmtpLogin::SameAsIncoming,
                jolta_core::SmtpAuth::Separate => SmtpLogin::Separate,
                jolta_core::SmtpAuth::NoAuth => SmtpLogin::NoAuth,
            },
            smtp_username: s.smtp_username,
            verify_certs: s.verify_certs,
        }
    }
}

impl From<AccountSettingsInfo> for jolta_core::AccountSettings {
    fn from(s: AccountSettingsInfo) -> Self {
        let security = |s: ConnectionSecurity| match s {
            ConnectionSecurity::Tls => jolta_core::Security::Tls,
            ConnectionSecurity::StartTls => jolta_core::Security::StartTls,
            ConnectionSecurity::Plain => jolta_core::Security::Plain,
        };
        jolta_core::AccountSettings {
            display_name: s.display_name,
            address: s.address,
            username: s.username,
            imap_host: s.imap_host,
            imap_port: s.imap_port,
            imap_security: security(s.imap_security),
            smtp_host: s.smtp_host,
            smtp_port: s.smtp_port,
            smtp_security: security(s.smtp_security),
            smtp_auth: match s.smtp_login {
                SmtpLogin::SameAsIncoming => jolta_core::SmtpAuth::SameAsIncoming,
                SmtpLogin::Separate => jolta_core::SmtpAuth::Separate,
                SmtpLogin::NoAuth => jolta_core::SmtpAuth::NoAuth,
            },
            smtp_username: s.smtp_username,
            verify_certs: s.verify_certs,
        }
    }
}

#[derive(uniffi::Enum)]
pub enum CoreEvent {
    /// Stored mail changed; visible lists should reload their counts and pages.
    ListsChanged,
    SyncStarted { account_id: i64 },
    SyncFinished { account_id: i64 },
    SyncFailed { account_id: i64, message: String },
    Sent { account_id: i64, subject: String },
    /// A snoozed thread came back to the inbox.
    Woke { account_id: i64, thread_id: i64, subject: String },
    /// Nobody answered in time; the thread is back in the inbox.
    NoReply { account_id: i64, thread_id: i64, subject: String },
    /// An agent wrote a draft for the user to review.
    AgentDraft { draft_id: i64, subject: String },
    /// An agent used a tool; the audit log changed.
    AgentActivity,
    /// `gave_up`: Jolta won't try again; the message is back in Drafts.
    SendFailed { message: String, gave_up: bool },
    /// The server refused an action for good; the change was rolled back.
    ActionFailed { message: String },
    /// A local model's download moved on, finished, stopped or was removed.
    ModelChanged { id: String, state: ai::ModelState },
    /// The occurrences of these calendars changed; redraw views that show them.
    CalendarChanged { calendar_ids: Vec<i64> },
    /// A calendar sync ended. `error` is None when it reached the server.
    CalendarSynced { calendar_id: i64, error: Option<String> },
    /// File responses automatically archived replies; `tokens` undo it.
    ResponsesFiled { text: String, tokens: Vec<i64> },
    /// A calendar edit failed for good and was taken back. `event_id` is the
    /// event as it is again, if it is still there.
    CalendarOpFailed { message: String, event_id: Option<i64> },
    /// A calendar edit was saved, and the user should hear how it was.
    CalendarNotice { message: String },
    /// Which accounts' automatic replies are on now changed; reload `away_states`.
    AwayChanged,
    /// Holds changed: reload the line of these conversations (or the open
    /// one, when empty), and show `notice` as a toast.
    HoldsChanged { thread_ids: Vec<i64>, notice: Option<holds::HoldNotice> },
    /// Show or withdraw a notification, or set the Dock badge.
    Notice { notice: notify::Notice },
    /// A removed account's access at its provider is still valid: tell the
    /// user how to end it there.
    RevokeFailed { address: String, reason: String },
}

#[derive(uniffi::Record, Clone)]
pub struct ComposeFile {
    pub name: String,
    pub mime_type: String,
    pub path: String,
}

/// A message being written. Recipient fields are comma-separated, as typed.
#[derive(uniffi::Record, Clone)]
pub struct ComposeData {
    pub account_id: Option<i64>,
    /// The alias of the account it is from; None for the account's own address.
    pub from: Option<String>,
    pub to: String,
    pub cc: String,
    pub bcc: String,
    pub subject: String,
    pub body: String,
    pub in_reply_to: Option<String>,
    pub references: Vec<String>,
    pub replying_to: Option<i64>,
    pub attachments: Vec<ComposeFile>,
    pub draft_id: Option<i64>,
    pub image_size: ImageSizeChoice,
}

/// One address a message can be from.
#[derive(uniffi::Record, Clone)]
pub struct MailSender {
    pub account_id: i64,
    /// None for the account's own address.
    pub alias: Option<String>,
    pub address: String,
    /// The name it sends with.
    pub name: String,
}

#[derive(uniffi::Record, Clone)]
pub struct SenderChoice {
    pub account_id: i64,
    pub alias: Option<String>,
}

#[derive(uniffi::Record, Clone)]
pub struct AliasInfo {
    pub id: i64,
    pub address: String,
    /// Empty sends with the account's name.
    pub name: String,
    /// True when it came from Gmail or Microsoft 365.
    pub from_provider: bool,
}

impl From<store::Alias> for AliasInfo {
    fn from(a: store::Alias) -> Self {
        AliasInfo { id: a.id, address: a.address, name: a.display_name, from_provider: a.source == store::AliasSource::Provider }
    }
}

/// The size pasted images go out at: the longest side at most 320, 640 or
/// 1280 pixels, or as pasted.
#[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
pub enum ImageSizeChoice {
    Small,
    Medium,
    Large,
    Actual,
}

impl From<ImageSize> for ImageSizeChoice {
    fn from(s: ImageSize) -> Self {
        match s {
            ImageSize::Small => ImageSizeChoice::Small,
            ImageSize::Medium => ImageSizeChoice::Medium,
            ImageSize::Large => ImageSizeChoice::Large,
            ImageSize::Actual => ImageSizeChoice::Actual,
        }
    }
}

impl From<ImageSizeChoice> for ImageSize {
    fn from(s: ImageSizeChoice) -> Self {
        match s {
            ImageSizeChoice::Small => ImageSize::Small,
            ImageSizeChoice::Medium => ImageSize::Medium,
            ImageSizeChoice::Large => ImageSize::Large,
            ImageSizeChoice::Actual => ImageSize::Actual,
        }
    }
}

/// What the message comes to at one image size.
#[derive(uniffi::Record, Clone)]
pub struct MessageSize {
    pub size: ImageSizeChoice,
    /// The longest side in pixels, or None for the size as pasted.
    pub longest_side: Option<u32>,
    pub bytes: u64,
    /// False when the account's provider refuses a message this large.
    pub fits: bool,
}

impl From<Compose> for ComposeData {
    fn from(c: Compose) -> Self {
        ComposeData {
            account_id: c.account.map(|a| a.0),
            from: c.from,
            to: c.to,
            cc: c.cc,
            bcc: c.bcc,
            subject: c.subject,
            body: c.body,
            in_reply_to: c.in_reply_to,
            references: c.references,
            replying_to: c.replying_to.map(|m| m.0),
            attachments: c
                .attachments
                .into_iter()
                .map(|a| ComposeFile { name: a.name, mime_type: a.mime_type, path: a.path })
                .collect(),
            draft_id: c.draft,
            image_size: c.image_size.into(),
        }
    }
}

impl From<ComposeData> for Compose {
    fn from(c: ComposeData) -> Self {
        Compose {
            account: c.account_id.map(AccountId),
            from: c.from,
            to: c.to,
            cc: c.cc,
            bcc: c.bcc,
            subject: c.subject,
            body: c.body,
            in_reply_to: c.in_reply_to,
            references: c.references,
            replying_to: c.replying_to.map(MessageId),
            attachments: c
                .attachments
                .into_iter()
                .map(|a| AttachmentFile { name: a.name, mime_type: a.mime_type, path: a.path })
                .collect(),
            draft: c.draft_id,
            image_size: c.image_size.into(),
        }
    }
}

#[derive(uniffi::Enum)]
pub enum ReplyMode {
    Reply,
    ReplyAll,
    Forward,
}

#[derive(uniffi::Record)]
pub struct AttachmentData {
    pub name: String,
    pub mime_type: String,
    pub bytes: Vec<u8>,
}

/// How the message list is sorted. Each key has a natural direction: dates
/// newest first, senders and subjects A to Z. `reversed` flips it.
#[derive(uniffi::Record, Clone, Copy, PartialEq, Eq)]
pub struct ListSort {
    pub key: SortKey,
    pub reversed: bool,
}

#[derive(uniffi::Enum, Clone, Copy, PartialEq, Eq)]
pub enum SortKey {
    Date,
    Sender,
    Subject,
}

impl From<ListSort> for search::Sort {
    fn from(s: ListSort) -> search::Sort {
        let key = match s.key {
            SortKey::Date => search::SortKey::Date,
            SortKey::Sender => search::SortKey::Sender,
            SortKey::Subject => search::SortKey::Subject,
        };
        search::Sort { key, reversed: s.reversed }
    }
}

#[derive(uniffi::Enum)]
pub enum ThreadAction {
    Archive,
    Trash,
    MarkRead,
    MarkUnread,
    Flag,
    Unflag,
    MoveTo { mailbox_id: i64 },
    /// Puts a Gmail label on the thread, which stays where it is.
    AddLabel { mailbox_id: i64 },
    RemoveLabel { mailbox_id: i64 },
    /// Hide the thread until this unix time.
    Snooze { until: i64 },
}

#[derive(uniffi::Record, Clone)]
pub struct SnippetInfo {
    pub id: i64,
    pub name: String,
    pub body: String,
}

/// The same enum on both sides of the bridge, under a name of its own here.
macro_rules! mirror {
    ($name:ident, $core:ident, [$($v:ident),*]) => {
        #[derive(uniffi::Enum, Clone, Copy, Debug, PartialEq, Eq)]
        pub enum $name { $($v),* }
        impl From<rich::$core> for $name {
            fn from(x: rich::$core) -> Self { match x { $(rich::$core::$v => $name::$v),* } }
        }
        impl From<$name> for rich::$core {
            fn from(x: $name) -> Self { match x { $($name::$v => rich::$core::$v),* } }
        }
    };
}

mirror!(TextFont, Font, [Arial, Verdana, Tahoma, Trebuchet, Georgia, Times, Courier]);
mirror!(TextSize, Size, [Small, Large, Huge]);
mirror!(TextColor, Color, [Red, Orange, Green, Teal, Blue, Purple, Pink, Gray]);
mirror!(TextHighlight, Highlight, [Yellow, Green, Blue, Pink, Orange, Purple]);
mirror!(TextAlign, Align, [Left, Center, Right]);
mirror!(LineKind, Kind, [Paragraph, Bullet, Number, Quote]);

/// A run of message text with one set of styles.
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct TextSpan {
    pub text: String,
    pub bold: bool,
    pub italic: bool,
    pub strike: bool,
    pub underline: bool,
    /// None is the message's own font, size or color.
    pub font: Option<TextFont>,
    pub size: Option<TextSize>,
    pub color: Option<TextColor>,
    pub highlight: Option<TextHighlight>,
    pub link: Option<String>,
    /// An image file shown here, by path; `text` is its name.
    pub image: Option<String>,
}

impl From<rich::Span> for TextSpan {
    fn from(s: rich::Span) -> Self {
        TextSpan {
            text: s.text,
            bold: s.bold,
            italic: s.italic,
            strike: s.strike,
            underline: s.underline,
            font: s.font.map(Into::into),
            size: s.size.map(Into::into),
            color: s.color.map(Into::into),
            highlight: s.highlight.map(Into::into),
            link: s.link,
            image: s.image,
        }
    }
}

impl From<TextSpan> for rich::Span {
    fn from(s: TextSpan) -> Self {
        rich::Span {
            text: s.text,
            bold: s.bold,
            italic: s.italic,
            strike: s.strike,
            underline: s.underline,
            font: s.font.map(Into::into),
            size: s.size.map(Into::into),
            color: s.color.map(Into::into),
            highlight: s.highlight.map(Into::into),
            link: s.link,
            image: s.image,
        }
    }
}

/// One paragraph of message text. List and quote markers are text in it.
#[derive(uniffi::Record, Clone, Debug, PartialEq)]
pub struct TextLine {
    /// 0 to `FormatChoices.max_indent`.
    pub indent: u8,
    pub align: TextAlign,
    pub spans: Vec<TextSpan>,
}

impl From<rich::Line> for TextLine {
    fn from(l: rich::Line) -> Self {
        TextLine { indent: l.indent, align: l.align.into(), spans: l.spans.into_iter().map(Into::into).collect() }
    }
}

impl From<TextLine> for rich::Line {
    fn from(l: TextLine) -> Self {
        rich::Line { indent: l.indent, align: l.align.into(), spans: l.spans.into_iter().map(Into::into).collect() }
    }
}

/// What a paragraph is, by the marker it starts with.
#[derive(uniffi::Record)]
pub struct LineMarker {
    pub kind: LineKind,
    /// The marker's length in UTF-16 units, as the editor counts.
    pub length: u32,
}

/// The values the format allows, for the editor's menus and how it shows them.
#[derive(uniffi::Record)]
pub struct FormatChoices {
    pub fonts: Vec<FontChoice>,
    pub sizes: Vec<SizeChoice>,
    pub colors: Vec<ColorChoice>,
    pub highlights: Vec<HighlightChoice>,
    /// Text on a highlight with no color of its own, as `#rrggbb`.
    pub ink: String,
    /// Normal text, in pixels; the sizes are relative to it.
    pub normal_px: u32,
    pub max_indent: u8,
}

#[derive(uniffi::Record)]
pub struct FontChoice {
    pub font: TextFont,
    /// The family to show it in.
    pub family: String,
}

#[derive(uniffi::Record)]
pub struct SizeChoice {
    pub size: TextSize,
    pub px: u32,
}

#[derive(uniffi::Record)]
pub struct ColorChoice {
    pub color: TextColor,
    pub hex: String,
}

#[derive(uniffi::Record)]
pub struct HighlightChoice {
    pub highlight: TextHighlight,
    pub hex: String,
}

#[derive(uniffi::Record)]
pub struct PersonInfo {
    pub name: String,
    pub address: String,
}

#[derive(uniffi::Record, Clone)]
pub struct SectionInfo {
    pub id: i64,
    pub name: String,
    pub query: String,
}

#[derive(uniffi::Record)]
pub struct SnoozeInfo {
    pub thread_id: i64,
    pub account_id: i64,
    pub wake_at: i64,
    pub subject: String,
}

/// A message set to go out later.
#[derive(uniffi::Record)]
pub struct ScheduledInfo {
    /// For `cancel_send`, which takes it back for editing.
    pub token: i64,
    pub account_id: i64,
    pub subject: String,
    pub send_at: i64,
}

#[derive(uniffi::Record)]
pub struct AgentInfo {
    pub id: i64,
    pub name: String,
    /// pending, approved or denied
    pub state: String,
    /// read, organize, draft
    pub grants: Vec<String>,
    pub last_seen: i64,
    /// False for an agent added before tokens; it must be paired again.
    pub paired: bool,
}

#[derive(uniffi::Record)]
pub struct AuditInfo {
    pub agent: String,
    pub tool: String,
    pub summary: String,
    pub outcome: String,
    pub at: i64,
}

/// A label for the Label… picker; `applied` gets the checkmark.
#[derive(uniffi::Record)]
pub struct LabelChoice {
    pub mailbox_id: i64,
    pub name: String,
    pub applied: bool,
}

#[derive(uniffi::Record)]
pub struct SnoozeChoice {
    pub label: String,
    pub at: i64,
}

/// The list an action is taken from.
#[derive(uniffi::Enum)]
pub enum ListContext {
    Inbox,
    /// A role across accounts, such as "sent" or "archive".
    Role { role: String },
    Mailbox { mailbox_id: i64 },
}

impl ListContext {
    fn into_core(self) -> Result<Context> {
        Ok(match self {
            ListContext::Inbox => Context::Inbox,
            ListContext::Role { role } => Context::Role(role.parse().map_err(|message| CoreError::Failed { message })?),
            ListContext::Mailbox { mailbox_id } => Context::Mailbox(MailboxId(mailbox_id)),
        })
    }
}

impl From<ThreadAction> for Action {
    fn from(a: ThreadAction) -> Action {
        match a {
            ThreadAction::Archive => Action::Archive,
            ThreadAction::Trash => Action::Trash,
            ThreadAction::MarkRead => Action::MarkRead,
            ThreadAction::MarkUnread => Action::MarkUnread,
            ThreadAction::Flag => Action::Flag,
            ThreadAction::Unflag => Action::Unflag,
            ThreadAction::MoveTo { mailbox_id } => Action::MoveTo(MailboxId(mailbox_id)),
            ThreadAction::AddLabel { mailbox_id } => Action::AddLabel(MailboxId(mailbox_id)),
            ThreadAction::RemoveLabel { mailbox_id } => Action::RemoveLabel(MailboxId(mailbox_id)),
            ThreadAction::Snooze { until } => Action::Snooze(until),
        }
    }
}

#[uniffi::export(with_foreign)]
pub trait CoreListener: Send + Sync {
    fn on_event(&self, event: CoreEvent);
}

#[uniffi::export]
pub fn core_greeting() -> String {
    jolta_core::greeting()
}

/// The query a list runs for what the user typed in its search box.
#[uniffi::export]
pub fn search_within(list: String, search: String) -> String {
    search::within(&list, &search)
}

/// The search says where to look itself, as `in:spam` or `label:work` do.
#[uniffi::export]
pub fn search_names_mailbox(search: String) -> bool {
    search::parse(&search).is_ok_and(|q| q.names_mailbox())
}

#[derive(uniffi::Enum)]
pub enum OAuthProvider {
    Google,
    Microsoft,
}

/// What a browser sign-in adds.
#[derive(Clone)]
enum SignInFor {
    /// A new account, or Sign In Again for this one.
    Account(Option<AccountId>),
    /// Calendar access for this account.
    Calendar(jolta_core::Account),
    /// The room lists of this Microsoft 365 account's organization.
    Rooms(jolta_core::Account),
}

/// A browser sign-in in progress. Open `url()`, then await `finish()`.
#[derive(uniffi::Object)]
pub struct SignIn {
    url: String,
    provider: jolta_core::oauth::Provider,
    purpose: SignInFor,
    pending: Mutex<Option<jolta_core::oauth::Pending>>,
    /// The task `finish()` waits on, for `cancel()` to stop.
    waiting: Mutex<Option<tokio::task::AbortHandle>>,
    jolta: Jolta,
    runtime: tokio::runtime::Handle,
    /// The app's engine slot, read when the sign-in finishes: an engine
    /// started meanwhile, as when the app took over from `jolta watch`,
    /// may have read the accounts before this one was saved.
    engine: SharedEngine,
}

type SharedEngine = Arc<Mutex<Option<Arc<Engine>>>>;

/// Why a write to a provider waits: without its engine, the app doesn't
/// hold the data folder.
const ANOTHER_PROGRAM: &str = "Another program, such as jolta watch, is syncing this data folder. Jolta takes over when it stops.";

/// The engine running now. Read it after saving an account: `Core::start`
/// holds the slot while the engine reads the accounts, so an engine found
/// here may have missed the account and takes it now, and one that starts
/// later reads it from the store.
fn running(engine: &SharedEngine) -> Option<Arc<Engine>> {
    engine.lock().unwrap_or_else(|e| e.into_inner()).clone()
}

#[uniffi::export]
impl SignIn {
    pub fn url(&self) -> String {
        self.url.clone()
    }

    /// Waits for the browser to come back, then adds (or re-authorizes) the
    /// account. A calendar consent instead keeps the grant, turns calendar on
    /// and syncs the shown calendars. A room lists consent records the
    /// answer, and a refusal comes back as the error with Microsoft's reason.
    pub async fn finish(&self) -> Result<AccountInfo> {
        let pending = self
            .pending
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .take()
            .ok_or_else(|| CoreError::Failed { message: "this sign-in already finished".into() })?;
        let (jolta, provider, engine) = (self.jolta.clone(), self.provider, self.engine.clone());
        let purpose = self.purpose.clone();
        let task = self.runtime.spawn(async move {
            let explain = |e: jolta_core::Error| jolta_core::Error::Auth(jolta_core::graph::explain_sign_in_error(&e.to_string()));
            if let SignInFor::Rooms(account) = purpose {
                let consent = pending.finish_consent(std::future::pending()).await.map_err(explain)?;
                let rooms = jolta_core::calendar::rooms::finish_consent(&jolta, &account, consent).await?;
                if let jolta_core::calendar::rooms::Access::Refused(reason) = rooms.access {
                    return Err(jolta_core::Error::Auth(reason));
                }
                let account = jolta.store.read(|c| store::account(c, account.id))?;
                return Ok(AccountInfo::from(account));
            }
            let signed = pending.finish().await.map_err(explain)?;
            if let SignInFor::Calendar(account) = purpose {
                jolta_core::oauth::save_grant(&account, &signed)?;
                let engine = running(&engine).ok_or_else(|| jolta_core::Error::Other(ANOTHER_PROGRAM.into()))?;
                let list = jolta_core::calendar::sync::enable(&jolta, account.id).await?;
                list.iter().filter(|c| c.shown).for_each(|c| engine.calendars().sync(c.id));
                engine.calendars().check_away();
                let account = jolta.store.read(|c| store::account(c, account.id))?;
                return Ok(AccountInfo::from(account));
            }
            let again = match purpose {
                SignInFor::Account(again) => again,
                _ => None,
            };
            let account = jolta_core::oauth::save_account(&jolta, provider, &signed, again)?;
            if let Some(engine) = running(&engine) {
                engine.add_account(account.clone());
            }
            Ok::<_, jolta_core::Error>(AccountInfo::from(account))
        });
        *self.waiting.lock().unwrap_or_else(|e| e.into_inner()) = Some(task.abort_handle());
        task.await
            .map_err(|e| CoreError::Failed { message: if e.is_cancelled() { "Sign-in cancelled.".into() } else { e.to_string() } })?
            .map_err(Into::into)
    }

    /// Stops waiting for the browser. `finish()` fails with "Sign-in
    /// cancelled.", the local listener closes, and a sign-in completed in
    /// the browser afterwards adds nothing.
    pub fn cancel(&self) {
        self.pending.lock().unwrap_or_else(|e| e.into_inner()).take();
        if let Some(task) = self.waiting.lock().unwrap_or_else(|e| e.into_inner()).take() {
            task.abort();
        }
    }
}

#[derive(uniffi::Object)]
pub struct Core {
    jolta: Jolta,
    runtime: tokio::runtime::Runtime,
    listener: Arc<dyn CoreListener>,
    /// Shared with AI's background queue, whose results can change what is
    /// important and so the badge.
    engine: SharedEngine,
    engine_sink: Mutex<Option<jolta_core::engine::Sink>>,
    /// The last list's full thread order, so pages deep in a long list are
    /// slices instead of re-scans. Cleared whenever stored mail changes.
    order: Arc<Mutex<Option<Order>>>,
    /// When `refresh_at` next drops the order and tells the app.
    refresh: Arc<Mutex<Option<i64>>>,
    /// Address suggestions, rebuilt when older than `PEOPLE_FRESH` or when
    /// the address book or forgotten addresses change.
    people: Arc<Mutex<Option<(Instant, Arc<People>)>>>,
    address_book: Arc<Mutex<Vec<(String, String)>>>,
    ai: Arc<jolta_core::ai::Ai>,
    downloads: ai::Downloads,
    /// Sorting new mail and summaries made ahead, one job at a time.
    background: Arc<jolta_core::ai::background::Background>,
}

const PEOPLE_FRESH: Duration = Duration::from_secs(120);

fn build_people(jolta: &Jolta, book: &Mutex<Vec<(String, String)>>) -> jolta_core::Result<People> {
    let book = book.lock().unwrap_or_else(|e| e.into_inner()).clone();
    let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
    jolta.store.read(|c| People::build(c, now, &book))
}

struct Order {
    query: String,
    sort: ListSort,
    threads: Arc<Vec<(ThreadId, MessageId)>>,
    /// When an invitation's "Not answered" comes or goes with time, which
    /// changes the rows and what `is:invite` finds, in unix seconds.
    expires: Option<i64>,
}

impl Order {
    fn holds(&self, query: &str) -> bool {
        self.query == query && self.expires.is_none_or(|t| now() < t)
    }
}

impl Core {
    fn order(&self, query: &str, sort: ListSort) -> Result<Arc<Vec<(ThreadId, MessageId)>>> {
        let mut cache = self.order.lock().unwrap_or_else(|e| e.into_inner());
        if let Some(order) = cache.as_ref().filter(|o| o.holds(query) && o.sort == sort) {
            return Ok(order.threads.clone());
        }
        let q = search::parse(query)?;
        let (threads, expires) = self.jolta.store.read(|c| {
            let expires = store::next_invitation_change(c, chrono::Utc::now(), jolta_core::calendar::tz::here())?;
            Ok((Arc::new(search::query_order(c, &q, sort.into())?), expires.map(|t| t.timestamp())))
        })?;
        *cache = Some(Order { query: query.to_string(), sort, threads: threads.clone(), expires });
        if let Some(at) = expires {
            self.refresh_at(at);
        }
        Ok(threads)
    }

    /// Drops the list order and tells the app that lists changed at `at`,
    /// unix seconds. One time waits: an earlier one replaces a later one,
    /// and so does any once its own has passed, as when the Mac slept.
    fn refresh_at(&self, at: i64) {
        let mut due = self.refresh.lock().unwrap_or_else(|e| e.into_inner());
        if due.is_some_and(|d| d <= at && d > now()) {
            return;
        }
        *due = Some(at);
        let (refresh, order, listener) = (self.refresh.clone(), self.order.clone(), self.listener.clone());
        self.runtime.spawn(async move {
            // Tokio's clock stops while the Mac sleeps, so the wait is cut
            // into minutes, each checked against the wall clock: a list goes
            // stale for at most a minute after waking past `at`.
            let deadline = UNIX_EPOCH + Duration::from_secs(at.max(0) as u64);
            while let Ok(left) = deadline.duration_since(SystemTime::now()) {
                if left.is_zero() {
                    break;
                }
                tokio::time::sleep(left.min(Duration::from_secs(60))).await;
            }
            if refresh.lock().unwrap_or_else(|e| e.into_inner()).take_if(|d| *d == at).is_some() {
                *order.lock().unwrap_or_else(|e| e.into_inner()) = None;
                listener.on_event(CoreEvent::ListsChanged);
            }
        });
    }
}

#[uniffi::export]
impl Core {
    #[uniffi::constructor]
    pub fn open(data_dir: String, listener: Arc<dyn CoreListener>) -> Result<Arc<Core>> {
        let jolta = Jolta::open(std::path::Path::new(&data_dir))?;
        let runtime = tokio::runtime::Builder::new_multi_thread()
            .worker_threads(2)
            .thread_name("jolta-core")
            .enable_all()
            .build()
            .map_err(|e| CoreError::Failed { message: e.to_string() })?;
        let ai = Arc::new(jolta_core::ai::Ai::new(&jolta.data_dir, ai::helper_path()));
        let order: Arc<Mutex<Option<Order>>> = Arc::new(Mutex::new(None));
        let engine: Arc<Mutex<Option<Arc<Engine>>>> = Arc::default();
        let changed: jolta_core::ai::background::Changed = {
            let (order, listener, engine) = (order.clone(), listener.clone(), engine.clone());
            Arc::new(move || {
                *order.lock().unwrap_or_else(|e| e.into_inner()) = None;
                listener.on_event(CoreEvent::ListsChanged);
                if let Some(engine) = engine.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
                    engine.notices().changed();
                }
            })
        };
        let background = jolta_core::ai::background::Background::start(jolta.clone(), ai.clone(), changed, runtime.handle());
        Ok(Arc::new(Core {
            runtime,
            listener,
            engine,
            engine_sink: Mutex::new(None),
            order,
            refresh: Arc::default(),
            people: Arc::new(Mutex::new(None)),
            address_book: Arc::new(Mutex::new(Vec::new())),
            ai,
            downloads: Arc::default(),
            background,
            jolta,
        }))
    }

    pub fn accounts(&self) -> Result<Vec<AccountInfo>> {
        Ok(self
            .jolta
            .store
            .read(store::accounts)?
            .into_iter()
            .map(AccountInfo::from)
            .collect())
    }

    pub fn mailboxes(&self, account_id: i64) -> Result<Vec<MailboxInfo>> {
        self.jolta.store.read(|c| {
            let boxes = store::mailboxes(c, AccountId(account_id))?;
            let mut unread = c.prepare_cached(
                "SELECT count(*) FROM message_mailbox mm JOIN message m ON m.id = mm.message_id
                 WHERE mm.mailbox_id = ?1 AND (m.flags & 1) = 0",
            )?;
            boxes
                .into_iter()
                .filter(|b| b.selectable)
                .map(|b| {
                    Ok(MailboxInfo {
                        id: b.id.0,
                        account_id: b.account_id.0,
                        unread: unread.query_row([b.id], |r| r.get(0))?,
                        name: b.name,
                        role: b.role.map(|r| r.to_string()),
                        hidden: b.hidden,
                        synced: b.synced,
                    })
                })
                .collect()
        })
        .map_err(Into::into)
    }

    /// Threads matching a query, for badges. Leaves the list cache alone.
    pub fn query_count(&self, query: String) -> Result<u32> {
        if let Some(order) = self.order.lock().unwrap_or_else(|e| e.into_inner()).as_ref().filter(|o| o.holds(&query)) {
            return Ok(order.threads.len() as u32);
        }
        let q = search::parse(&query)?;
        Ok(self.jolta.store.read(|c| search::query_count(c, &q))?)
    }

    /// Length of the list being shown; caches its order for `query_page`.
    pub fn list_count(&self, query: String, sort: ListSort) -> Result<u32> {
        Ok(self.order(&query, sort)?.len() as u32)
    }

    pub fn query_page(&self, query: String, sort: ListSort, offset: u32, limit: u32) -> Result<Vec<ThreadRow>> {
        let order = self.order(&query, sort)?;
        let rows = self.jolta.store.read(|c| search::thread_rows(c, slice(&order, offset, limit)))?;
        Ok(rows
            .into_iter()
            .map(|r| ThreadRow {
                thread_id: r.thread_id.0,
                message_id: r.message_id.0,
                account_id: r.account_id.0,
                date: r.date,
                from_name: r.from_name,
                from_addr: r.from_addr,
                subject: r.subject,
                snippet: r.snippet,
                message_count: r.message_count,
                unread_count: r.unread_count,
                flagged: r.flagged,
                has_attachments: r.has_attachments,
                vip: r.vip,
                needs_reply: r.needs_reply,
                invitation: r.invitation.map(Into::into),
            })
            .collect())
    }

    /// Thread ids for a run of list rows, without loading the rows: a
    /// selection of thousands costs a slice of the cached order.
    pub fn list_thread_ids(&self, query: String, sort: ListSort, offset: u32, limit: u32) -> Result<Vec<i64>> {
        Ok(slice(&self.order(&query, sort)?, offset, limit).iter().map(|(t, _)| t.0).collect())
    }

    /// Where these threads sit in the list now, in list order. Threads that
    /// left the list are skipped.
    pub fn list_positions(&self, query: String, sort: ListSort, thread_ids: Vec<i64>) -> Result<Vec<u32>> {
        let wanted: std::collections::HashSet<i64> = thread_ids.into_iter().collect();
        let order = self.order(&query, sort)?;
        Ok(order.iter().enumerate().filter(|(_, (t, _))| wanted.contains(&t.0)).map(|(i, _)| i as u32).collect())
    }

    pub async fn open_thread(&self, thread_id: i64, app_css: String, utc_offset: i32) -> Result<ThreadView> {
        let jolta = self.jolta.clone();
        let detail = self
            .runtime
            .spawn(async move { reader::open_thread(&jolta, ThreadId(thread_id), &app_css, utc_offset).await })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })??;
        Ok(ThreadView {
            thread_id,
            subject: detail.subject,
            message_count: detail.messages.len() as u32,
            html: detail.rendered.html,
            remote_images: detail
                .messages
                .iter()
                .zip(&detail.rendered.remote_by_message)
                .filter(|(_, n)| **n > 0)
                .map(|(m, n)| (m.id.0, *n))
                .collect(),
            files_message_id: detail.rendered.files_message,
            image_sender: detail.images.sender.unwrap_or_default(),
            trusted_image_messages: detail.images.trusted.iter().map(|m| m.0).collect(),
            invitations: detail.invitations.into_iter().map(Into::into).collect(),
            proposals: detail.proposals.into_iter().map(Into::into).collect(),
            messages: detail
                .messages
                .iter()
                .map(|m| ReaderMessage { id: m.id.0, from: if m.from_name.is_empty() { m.from_addr.clone() } else { m.from_name.clone() } })
                .collect(),
            start_message_id: detail.start.map(|m| m.0),
            mailing_list: self.jolta.store.read(|c| {
                Ok(c.query_row(
                    "SELECT EXISTS (SELECT 1 FROM message WHERE thread_id = ?1 AND list_unsubscribe IS NOT NULL)",
                    [thread_id],
                    |r| r.get(0),
                )?)
            })?,
        })
    }

    /// Leaves the mailing list behind a conversation: a one-click request,
    /// an unsubscribe email from the account that received it, or, when the
    /// list only offers a web page, that page for the app to open.
    pub async fn unsubscribe(&self, thread_id: i64) -> Result<UnsubscribeResult> {
        let jolta = self.jolta.clone();
        let engine = self.running_engine()?;
        self.runtime
            .spawn(async move {
                let found: Option<(MessageId, AccountId, String)> = jolta
                    .store
                    .read_async(move |c| {
                        let row = c.query_row(
                            "SELECT id, account_id, CASE from_name WHEN '' THEN from_addr ELSE from_name END FROM message
                             WHERE thread_id = ?1 ORDER BY list_unsubscribe IS NULL, date DESC LIMIT 1",
                            [thread_id],
                            |r| Ok((r.get(0)?, r.get(1)?, r.get(2)?)),
                        );
                        Ok(row.ok())
                    })
                    .await?;
                let Some((message, account, list)) = found else { return Ok(UnsubscribeResult::NotAList) };
                let raw = jolta_core::imap::message_source(&jolta, message).await?;
                Ok::<_, jolta_core::Error>(match jolta_core::unsubscribe::method(&raw) {
                    None => UnsubscribeResult::NotAList,
                    Some(jolta_core::unsubscribe::Method::OneClick(url)) => {
                        jolta_core::unsubscribe::one_click(&url).await?;
                        UnsubscribeResult::Unsubscribed { list }
                    }
                    Some(jolta_core::unsubscribe::Method::Mail { to, subject, body }) => {
                        let token = engine.send(
                            &Compose { account: Some(account), to: to.clone(), subject, body, ..Default::default() },
                            None,
                            None,
                        )?;
                        UnsubscribeResult::Emailed { list, to, token }
                    }
                    Some(jolta_core::unsubscribe::Method::Page(url)) => UnsubscribeResult::OpenPage { list, url },
                })
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map_err(Into::into)
    }

    /// Starts syncing every account and keeps it up to date (IDLE, queued
    /// actions, periodic full syncs) until the app quits. Returns false while
    /// another process, such as `jolta watch`, syncs this data folder; the
    /// app then calls again later.
    pub fn start(&self) -> Result<bool> {
        let mut engine = self.engine.lock().unwrap_or_else(|e| e.into_inner());
        if engine.is_some() {
            return Ok(true);
        }
        let (order, listener) = (self.order.clone(), self.listener.clone());
        let sink: jolta_core::engine::Sink = Arc::new(move |event| {
            let event = match event {
                Event::ListsChanged => {
                    *order.lock().unwrap_or_else(|e| e.into_inner()) = None;
                    CoreEvent::ListsChanged
                }
                Event::SyncStarted(a) => CoreEvent::SyncStarted { account_id: a.0 },
                Event::SyncFinished(a) => CoreEvent::SyncFinished { account_id: a.0 },
                Event::SyncFailed(a, message) => CoreEvent::SyncFailed { account_id: a.0, message },
                Event::Notice(notice) => CoreEvent::Notice { notice: notice.into() },
                Event::ActionFailed(message) => CoreEvent::ActionFailed { message },
                Event::Sent { account, subject } => CoreEvent::Sent { account_id: account.0, subject },
                Event::NoReply { account, thread, subject } => {
                    CoreEvent::NoReply { account_id: account.0, thread_id: thread.0, subject }
                }
                Event::Woke { account, thread, subject } => {
                    CoreEvent::Woke { account_id: account.0, thread_id: thread.0, subject }
                }
                Event::AgentDraft { draft, subject } => CoreEvent::AgentDraft { draft_id: draft, subject },
                Event::AgentActivity => CoreEvent::AgentActivity,
                Event::SendFailed { message, gave_up } => CoreEvent::SendFailed { message, gave_up },
                Event::CalendarsChanged(ids) => {
                    *order.lock().unwrap_or_else(|e| e.into_inner()) = None;
                    CoreEvent::CalendarChanged { calendar_ids: ids.into_iter().map(|c| c.0).collect() }
                }
                Event::CalendarSynced { calendar, error } => CoreEvent::CalendarSynced { calendar_id: calendar.0, error },
                Event::ResponsesFiled { op, text } => CoreEvent::ResponsesFiled { text, tokens: vec![op.0] },
                Event::CalendarOpFailed { event, message, .. } => CoreEvent::CalendarOpFailed { message, event_id: event.map(|e| e.0) },
                Event::CalendarNotice { message } => CoreEvent::CalendarNotice { message },
                Event::AwayChanged => CoreEvent::AwayChanged,
                Event::Holds { threads, notice } => CoreEvent::HoldsChanged { thread_ids: threads.iter().map(|t| t.0).collect(), notice: notice.map(Into::into) },
                Event::RevokeFailed { address, reason } => CoreEvent::RevokeFailed { address, reason },
            };
            listener.on_event(event);
        });
        let started = match Engine::start(self.jolta.clone(), sink.clone(), self.runtime.handle().clone()) {
            Err(jolta_core::Error::EngineBusy) => return Ok(false),
            started => started?,
        };
        *self.engine_sink.lock().unwrap_or_else(|e| e.into_inner()) = Some(sink);
        started.set_background(self.background.clone());
        *engine = Some(started);
        drop(engine);
        self.background.catch_up(&self.jolta);
        // Another program may have synced while this engine waited.
        self.changed();
        Ok(true)
    }

    /// Applies an action to a thread right away and sends it to the server.
    /// Returns a token for `undo`, or nothing when nothing changed.
    /// Acts on every thread at once. Returns undo tokens, empty when nothing changed.
    pub fn perform(&self, action: ThreadAction, thread_ids: Vec<i64>, context: ListContext) -> Result<Vec<i64>> {
        let engine = self.running_engine()?;
        let threads: Vec<ThreadId> = thread_ids.into_iter().map(ThreadId).collect();
        Ok(engine.perform(&threads, action.into(), context.into_core()?)?.into_iter().map(|op| op.0).collect())
    }

    /// Marks read the messages the reader showed of a conversation, and
    /// their copies; a reply that came in after stays unread. Returns the
    /// undo tokens.
    pub fn mark_read_shown(&self, thread_id: i64, message_ids: Vec<i64>) -> Result<Vec<i64>> {
        let shown: Vec<MessageId> = message_ids.into_iter().map(MessageId).collect();
        Ok(self.running_engine()?.mark_shown_read(ThreadId(thread_id), &shown)?.into_iter().map(|op| op.0).collect())
    }

    /// Marks every unread message in the list read. Returns undo tokens.
    pub fn mark_all_read(&self, query: String) -> Result<Vec<i64>> {
        let q = search::parse(&format!("{query} is:unread"))?;
        Ok(self.running_engine()?.mark_all_read(&q)?.into_iter().map(|op| op.0).collect())
    }

    /// Deletes everything in these folders for good, here and on the server.
    pub fn empty_mailboxes(&self, mailbox_ids: Vec<i64>) -> Result<()> {
        let ids: Vec<MailboxId> = mailbox_ids.into_iter().map(MailboxId).collect();
        Ok(self.running_engine()?.empty(&ids)?)
    }

    /// The labels of the thread's Gmail account, marked when the thread has
    /// them. Fails with a message to show for an account without labels.
    pub fn thread_labels(&self, thread_id: i64) -> Result<Vec<LabelChoice>> {
        let labels = self.jolta.store.read(|c| jolta_core::actions::labels(c, ThreadId(thread_id)))?;
        Ok(labels.into_iter().map(|l| LabelChoice { mailbox_id: l.mailbox.0, name: l.name, applied: l.applied }).collect())
    }

    pub fn undo(&self, tokens: Vec<i64>) -> Result<()> {
        let ops: Vec<OpId> = tokens.into_iter().map(OpId).collect();
        Ok(self.running_engine()?.undo(&ops)?)
    }

    /// A blank message. From the account whose mailbox is in view, or else
    /// from the default sender.
    pub fn new_compose(&self, mailbox_id: Option<i64>) -> Result<ComposeData> {
        Ok(self.jolta.store.read(|c| compose::new_message(c, mailbox_id.map(MailboxId)))?.into())
    }

    /// Who a message can be from: each account that can send, followed by
    /// its aliases.
    pub fn senders(&self) -> Result<Vec<MailSender>> {
        Ok(self.jolta.store.read(|c| {
            let mut out = Vec::new();
            for a in store::accounts(c)?.into_iter().filter(jolta_core::Account::can_send) {
                let aliases = store::aliases(c, a.id)?;
                out.push(MailSender { account_id: a.id.0, alias: None, address: a.address.clone(), name: a.display_name.clone() });
                out.extend(aliases.into_iter().map(|x| {
                    let name = if x.display_name.is_empty() { a.display_name.clone() } else { x.display_name };
                    MailSender { account_id: a.id.0, alias: Some(x.address.clone()), address: x.address, name }
                }));
            }
            Ok(out)
        })?)
    }

    /// Who new messages are from in views that mix accounts.
    pub fn default_sender(&self) -> Result<Option<SenderChoice>> {
        let chosen = self.jolta.store.read(compose::default_sender)?;
        Ok(chosen.map(|s| SenderChoice { account_id: s.account.0, alias: s.alias }))
    }

    pub fn set_default_sender(&self, sender: SenderChoice) -> Result<()> {
        let choice = store::SenderChoice { account: AccountId(sender.account_id), alias: sender.alias };
        Ok(self.jolta.store.write(|tx| store::set_default_sender(tx, &choice))?)
    }

    /// The account's aliases, as last read from its provider or added by
    /// the user.
    pub fn aliases(&self, account_id: i64) -> Result<Vec<AliasInfo>> {
        Ok(self.jolta.store.read(|c| store::aliases(c, AccountId(account_id)))?.into_iter().map(Into::into).collect())
    }

    /// Reads the account's aliases from Gmail or Microsoft 365 again.
    pub async fn refresh_aliases(&self, account_id: i64) -> Result<Vec<AliasInfo>> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move { jolta_core::send_as::refresh(&jolta, AccountId(account_id)).await })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })??;
        self.aliases(account_id)
    }

    pub fn add_alias(&self, account_id: i64, address: String, name: String) -> Result<AliasInfo> {
        Ok(self.jolta.store.write(|tx| store::add_alias(tx, AccountId(account_id), &address, &name))?.into())
    }

    pub fn rename_alias(&self, alias_id: i64, name: String) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::rename_alias(tx, alias_id, &name))?)
    }

    /// Removes an alias; one from the provider stays away when its list is
    /// read again.
    pub fn remove_alias(&self, alias_id: i64) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::remove_alias(tx, alias_id))?)
    }

    /// The body with the old sender's signature swapped for the new one's.
    pub fn swap_signature(&self, body: String, from_account: Option<i64>, to_account: Option<i64>) -> Result<String> {
        let signature = |id: Option<i64>| -> Result<String> {
            Ok(match id {
                Some(id) => self.jolta.store.read(|c| store::account(c, AccountId(id)))?.signature,
                None => String::new(),
            })
        };
        Ok(compose::swap_signature(&body, &signature(from_account)?, &signature(to_account)?))
    }

    pub fn signature(&self, account_id: i64) -> Result<String> {
        Ok(self.jolta.store.read(|c| store::account(c, AccountId(account_id)))?.signature)
    }

    pub fn set_signature(&self, account_id: i64, signature: String) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::set_signature(tx, AccountId(account_id), &signature))?)
    }

    pub fn snippets(&self) -> Result<Vec<SnippetInfo>> {
        Ok(self.jolta.store.read(store::snippets)?.into_iter().map(|s| SnippetInfo { id: s.id, name: s.name, body: s.body }).collect())
    }

    /// Saves a snippet; id 0 adds one. Returns its id.
    pub fn save_snippet(&self, snippet: SnippetInfo) -> Result<i64> {
        let s = store::Snippet { id: snippet.id, name: snippet.name, body: snippet.body };
        Ok(self.jolta.store.write(|tx| store::save_snippet(tx, &s))?)
    }

    pub fn delete_snippet(&self, id: i64) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::delete_snippet(tx, id))?)
    }

    /// A snippet's body filled in for the message's first recipient.
    pub fn expand_snippet(&self, body: String, to: String) -> String {
        compose::expand_snippet(&body, &to)
    }

    /// A body as styled paragraphs, for the editor.
    pub fn body_lines(&self, body: String) -> Vec<TextLine> {
        rich::lines(&body).into_iter().map(Into::into).collect()
    }

    /// The editor's styled paragraphs as a body.
    pub fn body_from_lines(&self, lines: Vec<TextLine>) -> String {
        rich::body(&lines.into_iter().map(Into::into).collect::<Vec<_>>())
    }

    /// What the editor's paragraph `text` is: a list item, a quote or neither.
    pub fn body_line_marker(&self, text: String) -> LineMarker {
        let (kind, len) = rich::line_kind(&text);
        LineMarker { kind: kind.into(), length: text[..len].encode_utf16().count() as u32 }
    }

    /// The runs with every style gone but links and images.
    pub fn clear_formatting(&self, spans: Vec<TextSpan>) -> Vec<TextSpan> {
        spans.into_iter().map(|s| rich::clear(&s.into()).into()).collect()
    }

    pub fn format_choices(&self) -> FormatChoices {
        use rich::Choice;
        FormatChoices {
            fonts: rich::Font::ALL.iter().map(|&f| FontChoice { font: f.into(), family: f.family().into() }).collect(),
            sizes: rich::Size::ALL.iter().map(|&s| SizeChoice { size: s.into(), px: s.px() }).collect(),
            colors: rich::Color::ALL.iter().map(|&c| ColorChoice { color: c.into(), hex: c.css().into() }).collect(),
            highlights: rich::Highlight::ALL.iter().map(|&h| HighlightChoice { highlight: h.into(), hex: h.css().into() }).collect(),
            ink: rich::INK.into(),
            normal_px: rich::Size::NORMAL_PX,
            max_indent: rich::MAX_INDENT,
        }
    }

    /// The message at each image size, smallest first, for the Image size
    /// menu; empty when it shows no images.
    pub fn message_sizes(&self, compose: ComposeData) -> Result<Vec<MessageSize>> {
        let c: Compose = compose.into();
        // Before a sender is chosen, any account stands in: only the From line differs.
        let account = match c.account {
            Some(id) => Some(self.jolta.store.read(|conn| store::account(conn, id))?),
            None => self.jolta.store.read(store::accounts)?.into_iter().next(),
        };
        let Some(account) = account else { return Ok(Vec::new()) };
        let from = self.jolta.store.read(|conn| compose::sender_from_store(conn, &account, c.from.as_deref()))?;
        Ok(compose::size_options(&account, &from, &c)?
            .into_iter()
            .map(|o| MessageSize { size: o.size.into(), longest_side: o.size.longest_side(), bytes: o.bytes, fits: o.fits })
            .collect())
    }

    /// Keeps a pasted image (PNG, JPEG or GIF) for the message being
    /// written, and returns the path an image span shows it from.
    pub fn save_pasted_image(&self, data: Vec<u8>) -> Result<String> {
        Ok(compose::save_image(&self.jolta.data_dir.join("images"), &data)?)
    }

    /// A reply, reply-all or forward of the newest message in a thread that
    /// isn't a draft.
    pub async fn reply_compose(&self, thread_id: i64, mode: ReplyMode, utc_offset: i32) -> Result<ComposeData> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move {
                let message = jolta.store.read_async(move |c| compose::reply_target(c, ThreadId(thread_id))).await?;
                compose_for_message(&jolta, message, mode, utc_offset).await
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map(Into::into)
            .map_err(Into::into)
    }

    /// A reply, reply-all or forward of one specific message in a conversation.
    pub async fn reply_message_compose(&self, message_id: i64, mode: ReplyMode, utc_offset: i32) -> Result<ComposeData> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move { compose_for_message(&jolta, MessageId(message_id), mode, utc_offset).await })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map(Into::into)
            .map_err(Into::into)
    }

    /// Queues a message; it leaves after the undo window, or at `send_at`.
    /// With `remind_at`, the thread comes back to the inbox then unless
    /// someone replies. Returns a token for `cancel_send`.
    pub fn send(&self, compose: ComposeData, send_at: Option<i64>, remind_at: Option<i64>) -> Result<i64> {
        let token = self.running_engine()?.send(&compose.into(), send_at, remind_at)?;
        if send_at.is_some() {
            self.listener.on_event(CoreEvent::ListsChanged);
        }
        // The people just written to rank higher once Sent has synced.
        self.people_stale();
        Ok(token)
    }

    /// Takes a waiting message back and returns it for editing.
    pub fn cancel_send(&self, token: i64) -> Result<Option<ComposeData>> {
        Ok(self.running_engine()?.cancel_send(token)?.map(Into::into))
    }

    /// Works while another program syncs the data folder: the draft is
    /// stored, and whichever engine runs uploads it.
    pub fn save_draft(&self, compose: ComposeData) -> Result<i64> {
        let compose = compose.into();
        match self.running_engine() {
            Ok(engine) => Ok(engine.save_draft(&compose)?),
            Err(_) => Ok(self.jolta.store.write(|tx| store::save_draft(tx, &compose))?),
        }
    }

    pub fn discard_draft(&self, draft_id: i64) -> Result<()> {
        match self.running_engine() {
            Ok(engine) => Ok(engine.discard_draft(draft_id)?),
            Err(_) => Ok(self.jolta.store.write(|tx| {
                store::discard_draft(tx, draft_id)?;
                jolta_core::calendar::holds::act::discarded(tx, draft_id)
            })?),
        }
    }

    /// The draft a conversation holds in Drafts, to edit in compose. Saving
    /// it replaces its server copy. None when there is none to edit.
    pub async fn open_draft(&self, thread_id: i64) -> Result<Option<ComposeData>> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move {
                let found = jolta.store.read_async(move |c| store::thread_draft(c, ThreadId(thread_id))).await?;
                let message = match found {
                    None => return Ok(None),
                    Some(store::ThreadDraft::Saved(c)) => return Ok(Some(c)),
                    Some(store::ThreadDraft::Elsewhere(m)) => m,
                };
                let raw = jolta_core::imap::message_source(&jolta, message).await?;
                let dir = jolta.data_dir.join("drafts").join(message.0.to_string());
                let attachments = compose::forward_attachments(&raw, &dir)?;
                let c = jolta
                    .store
                    .write_async(move |tx| {
                        let c = compose::from_draft(tx, message, &raw)?;
                        store::adopt_draft(tx, message, &Compose { attachments, ..c })
                    })
                    .await?;
                Ok::<_, jolta_core::Error>(Some(c))
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map(|c| c.map(Into::into))
            .map_err(Into::into)
    }

    pub fn drafts(&self) -> Result<Vec<ComposeData>> {
        Ok(self.jolta.store.read(store::drafts)?.into_iter().map(Into::into).collect())
    }

    /// The part an inline `cid:` image names, for the reader.
    pub async fn inline_image(&self, message_id: i64, content_id: String) -> Result<AttachmentData> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move {
                let raw = jolta_core::imap::message_source(&jolta, MessageId(message_id)).await?;
                jolta_core::render::inline_part(&raw, &content_id)
                    .ok_or_else(|| jolta_core::Error::NotFound(format!("inline image {content_id}")))
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map(|(mime_type, bytes)| AttachmentData { name: String::new(), mime_type, bytes })
            .map_err(Into::into)
    }

    /// Loads remote images from this sender from now on, or stops.
    pub fn set_sender_trusted(&self, address: String, trusted: bool) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::set_sender_trusted(tx, &address, trusted))?)
    }

    pub fn account_settings(&self, account_id: i64) -> Result<AccountSettingsInfo> {
        Ok(self.jolta.store.read(|c| store::account(c, AccountId(account_id)))?.settings().into())
    }

    /// Checks new settings against the servers, then saves them. Empty
    /// passwords keep the stored ones.
    pub async fn save_account_settings(
        &self,
        account_id: i64,
        settings: AccountSettingsInfo,
        password: Option<String>,
        smtp_password: Option<String>,
    ) -> Result<AccountInfo> {
        let (jolta, engine) = (self.jolta.clone(), self.engine.lock().unwrap_or_else(|e| e.into_inner()).clone());
        let id = AccountId(account_id);
        let account = self
            .runtime
            .spawn(async move { jolta_core::imap::update_account(&jolta, id, settings.into(), password, smtp_password).await })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })??;
        if let Some(engine) = engine {
            engine.settings_changed(id);
        }
        Ok(AccountInfo::from(account))
    }

    /// Hides or shows several folders at once.
    pub fn set_mailboxes_hidden(&self, mailbox_ids: Vec<i64>, hidden: bool) -> Result<()> {
        self.jolta.store.write(|tx| {
            for id in &mailbox_ids {
                store::set_mailbox_hidden(tx, MailboxId(*id), hidden)?;
            }
            Ok(())
        })?;
        self.changed();
        Ok(())
    }

    /// Keeps a folder out of the sidebar, or brings it back.
    pub fn set_mailbox_hidden(&self, mailbox_id: i64, hidden: bool) -> Result<()> {
        self.jolta.store.write(|tx| store::set_mailbox_hidden(tx, MailboxId(mailbox_id), hidden))?;
        self.changed();
        Ok(())
    }

    /// The mailbox on screen, or none: it syncs before the others.
    pub fn focus_mailbox(&self, mailbox_id: Option<i64>) {
        if let Some(engine) = self.engine.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
            engine.focus_mailbox(mailbox_id.map(MailboxId));
        }
    }

    /// The bytes of one attachment of a message, for opening or saving.
    pub async fn attachment(&self, message_id: i64, index: u32) -> Result<AttachmentData> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move {
                let raw = jolta_core::imap::message_source(&jolta, MessageId(message_id)).await?;
                jolta_core::render::attachment_bytes(&raw, index as usize)
                    .ok_or_else(|| jolta_core::Error::NotFound(format!("attachment {index}")))
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map(|(name, mime_type, bytes)| AttachmentData { name, mime_type, bytes })
            .map_err(Into::into)
    }

    /// Saves the attachments the reader lists for a message (all but images
    /// its text shows) into `directory`, and returns the paths written.
    pub async fn save_attachments(&self, message_id: i64, directory: String) -> Result<Vec<String>> {
        let jolta = self.jolta.clone();
        self.runtime
            .spawn(async move {
                let raw = jolta_core::imap::message_source(&jolta, MessageId(message_id)).await?;
                let saved = jolta_core::render::save_listed(&raw, message_id, std::path::Path::new(&directory))?;
                Ok::<_, jolta_core::Error>(saved.into_iter().map(|p| p.to_string_lossy().into_owned()).collect())
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map_err(Into::into)
    }

    /// An icon for a file, as SVG: its format's short name on a page, with a
    /// muted color band per format family. `outline` is a CSS color.
    pub fn file_icon_svg(&self, name: String, mime_type: String, outline: String) -> String {
        jolta_core::file_icon::svg(&name, &mime_type, &outline)
    }

    pub fn sections(&self) -> Result<Vec<SectionInfo>> {
        Ok(self
            .jolta
            .store
            .read(store::sections)?
            .into_iter()
            .map(|s| SectionInfo { id: s.id, name: s.name, query: s.query })
            .collect())
    }

    /// Replaces the split-inbox sections, in order. Each query must parse.
    pub fn set_sections(&self, sections: Vec<SectionInfo>) -> Result<()> {
        for s in &sections {
            search::parse(&s.query)?;
        }
        let list: Vec<(String, String)> = sections.into_iter().map(|s| (s.name, s.query)).collect();
        self.jolta.store.write(|tx| store::set_sections(tx, &list))?;
        self.changed();
        Ok(())
    }

    /// Marks these senders as VIPs, or stops.
    pub fn set_vips(&self, addresses: Vec<String>, vip: bool) -> Result<()> {
        self.jolta.store.write(|tx| addresses.iter().try_for_each(|a| store::set_vip(tx, a, vip)))?;
        self.changed();
        Ok(())
    }

    pub fn is_vip(&self, address: String) -> Result<bool> {
        Ok(self.jolta.store.read(|c| store::is_vip(c, &address))?)
    }

    /// Every VIP address, A to Z.
    pub fn vips(&self) -> Result<Vec<String>> {
        Ok(self.jolta.store.read(store::vips)?)
    }

    /// People to suggest for what was typed in a recipient field, best
    /// first. Mail sent from `account_id` ranks higher; addresses already
    /// in `recipients` (the fields as typed) are left out.
    pub fn suggest_addresses(&self, typed: String, account_id: Option<i64>, recipients: String) -> Result<Vec<PersonInfo>> {
        let people = self.people()?;
        let skip: Vec<String> = compose::parse_addresses(&recipients).into_iter().map(|(_, a)| a).collect();
        Ok(people
            .suggest(&typed, account_id.map(AccountId), &skip, 6)
            .into_iter()
            .map(|p| PersonInfo { name: p.name, address: p.address })
            .collect())
    }

    /// Stops suggesting an address until mail is sent to it again.
    pub fn forget_address(&self, address: String) -> Result<()> {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
        self.jolta.store.write(|tx| people::forget(tx, &address, now))?;
        *self.people.lock().unwrap_or_else(|e| e.into_inner()) = None;
        Ok(())
    }

    /// People from an address book (the Mac's Contacts), suggested after
    /// the people you write to. An empty list turns the source off.
    pub fn set_address_book(&self, people: Vec<PersonInfo>) {
        *self.address_book.lock().unwrap_or_else(|e| e.into_inner()) = people.into_iter().map(|p| (p.name, p.address)).collect();
        self.people_stale();
    }

    /// Messages set to go out later, soonest first. Messages still in their
    /// undo window aren't listed.
    pub fn scheduled(&self) -> Result<Vec<ScheduledInfo>> {
        let after = now() + jolta_core::engine::UNDO_SEND_SECONDS;
        Ok(self
            .jolta
            .store
            .read(|c| store::scheduled(c, after))?
            .into_iter()
            .map(|s| ScheduledInfo { token: s.outbox, account_id: s.account.0, subject: s.subject, send_at: s.send_at })
            .collect())
    }

    /// Sleeping threads, soonest first.
    pub fn snoozed(&self) -> Result<Vec<SnoozeInfo>> {
        Ok(self
            .jolta
            .store
            .read(store::snoozed)?
            .into_iter()
            .map(|s| SnoozeInfo { thread_id: s.thread.0, account_id: s.account.0, wake_at: s.wake_at, subject: s.subject })
            .collect())
    }

    pub fn snooze_presets(&self, utc_offset: i32) -> Vec<SnoozeChoice> {
        jolta_core::when::presets(now(), utc_offset).into_iter().map(|(label, at)| SnoozeChoice { label, at }).collect()
    }

    /// A snooze time typed in plain words, or nothing if it makes no sense.
    pub fn parse_time(&self, text: String, utc_offset: i32) -> Option<i64> {
        jolta_core::when::parse(&text, now(), utc_offset)
    }

    /// Serves MCP on a Unix socket at `socket_path` for agents (through
    /// the jolta-mcp helper). Needs `start` first.
    pub fn start_mcp(&self, socket_path: String, utc_offset: i32) -> Result<()> {
        let engine = self.running_engine()?;
        jolta_core::mcp::set_local_offset(utc_offset);
        let (jolta, sink) = (self.jolta.clone(), self.engine_sink.lock().unwrap_or_else(|e| e.into_inner()).clone());
        let Some(sink) = sink else { return Err(CoreError::Failed { message: "the core has not been started".into() }) };
        self.runtime.spawn(async move {
            if let Err(e) = jolta_core::mcp::serve(std::path::Path::new(&socket_path), jolta, engine, sink).await {
                tracing::error!("MCP server stopped: {e}");
            }
        });
        Ok(())
    }

    pub fn agents(&self) -> Result<Vec<AgentInfo>> {
        Ok(self
            .jolta
            .store
            .read(store::agents)?
            .into_iter()
            .map(|a| AgentInfo {
                id: a.id,
                name: a.name,
                state: match a.state {
                    store::AgentState::Pending => "pending",
                    store::AgentState::Approved => "approved",
                    store::AgentState::Denied => "denied",
                }
                .into(),
                grants: a.grants.into_iter().map(|g| g.as_str().to_string()).collect(),
                last_seen: a.last_seen,
                paired: a.paired,
            })
            .collect())
    }

    /// Adds an agent with these grants (read, organize, draft) on every
    /// account and returns its token, for its MCP configuration. Jolta keeps
    /// only a hash, so this is the one time the token is shown.
    pub fn add_agent(&self, name: String, grants: Vec<String>) -> Result<String> {
        let grants: Vec<store::Grant> = grants.iter().filter_map(|g| store::Grant::parse(g)).collect();
        Ok(self.jolta.store.write(|tx| store::add_agent(tx, &name, &grants))?.1)
    }

    /// Gives an agent a new token, shown this once, and approves it with
    /// these grants. Its old token stops working.
    pub fn pair_agent(&self, agent_id: i64, grants: Vec<String>) -> Result<String> {
        let grants: Vec<store::Grant> = grants.iter().filter_map(|g| store::Grant::parse(g)).collect();
        Ok(self.jolta.store.write(|tx| store::pair_agent(tx, agent_id, &grants))?)
    }

    /// Approves an agent with these grants (read, organize, draft) on every
    /// account, or denies it.
    pub fn decide_agent(&self, agent_id: i64, approve: bool, grants: Vec<String>) -> Result<()> {
        let grants: Vec<store::Grant> = grants.iter().filter_map(|g| store::Grant::parse(g)).collect();
        Ok(self.jolta.store.write(|tx| store::decide_agent(tx, agent_id, approve, &grants))?)
    }

    pub fn audit_log(&self, limit: u32) -> Result<Vec<AuditInfo>> {
        Ok(self
            .jolta
            .store
            .read(|c| store::audit_log(c, limit as usize))?
            .into_iter()
            .map(|e| AuditInfo { agent: e.agent, tool: e.tool, summary: e.summary, outcome: e.outcome, at: e.at })
            .collect())
    }

    pub fn agents_paused(&self) -> Result<bool> {
        Ok(self.jolta.store.read(store::agents_paused)?)
    }

    pub fn set_agents_paused(&self, paused: bool) -> Result<()> {
        Ok(self.jolta.store.write(|tx| store::set_agents_paused(tx, paused))?)
    }

    pub fn draft(&self, draft_id: i64) -> Result<Option<ComposeData>> {
        Ok(self.jolta.store.read(|c| store::draft(c, draft_id))?.map(Into::into))
    }

    pub fn remove_account(&self, account_id: i64) -> Result<()> {
        let account = AccountId(account_id);
        let calendars = self.jolta.store.read(|c| store::account_calendars(c, account))?;
        self.running_engine()?.remove_account(account)?;
        if !calendars.is_empty() {
            self.calendar_changed(calendars.iter().map(|c| c.id));
        }
        Ok(())
    }

    /// Adds an iCloud, Fastmail or other IMAP account after checking the
    /// password with the server. Empty hosts come from the address.
    pub async fn add_imap_account(
        &self,
        address: String,
        password: String,
        imap_host: String,
        smtp_host: String,
    ) -> Result<AccountInfo> {
        let (jolta, engine) = (self.jolta.clone(), self.engine.clone());
        let setup = jolta_core::imap::ImapSetup {
            address,
            password,
            imap_host: Some(imap_host),
            smtp_host: Some(smtp_host),
            ..Default::default()
        };
        self.runtime
            .spawn(async move {
                let account = jolta_core::imap::add_account(&jolta, setup).await?;
                if let Some(engine) = running(&engine) {
                    engine.add_account(account.clone());
                }
                Ok::<_, jolta_core::Error>(AccountInfo::from(account))
            })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })?
            .map_err(Into::into)
    }

    /// Whether Jolta knows the servers for this address (iCloud, Fastmail),
    /// so the add form can hide the server fields.
    pub fn knows_servers(&self, address: String) -> bool {
        jolta_core::imap::known_servers(&address).is_some()
    }

    /// Starts a browser sign-in for a Google or Microsoft account.
    pub async fn begin_sign_in(&self, provider: OAuthProvider) -> Result<Arc<SignIn>> {
        let provider = match provider {
            OAuthProvider::Google => jolta_core::oauth::Provider::Google,
            OAuthProvider::Microsoft => jolta_core::oauth::Provider::Microsoft,
        };
        self.sign_in(provider, None).await
    }

    /// Starts Sign In Again for a Google or Microsoft account. `finish()`
    /// keeps this account, with the address the provider gives now, when
    /// the same user signs in; someone else is added as their own account.
    pub async fn begin_sign_in_again(&self, account_id: i64) -> Result<Arc<SignIn>> {
        let account = self.jolta.store.read(|c| store::account(c, AccountId(account_id)))?;
        let provider = jolta_core::oauth::Provider::for_kind(account.kind)
            .ok_or_else(|| CoreError::Failed { message: format!("{} signs in with a password", account.address) })?;
        self.sign_in(provider, Some(account.id)).await
    }
}

impl Core {
    async fn sign_in(&self, provider: jolta_core::oauth::Provider, again: Option<AccountId>) -> Result<Arc<SignIn>> {
        let client = provider.client(&self.jolta.data_dir)?;
        let pending = self
            .runtime
            .spawn(jolta_core::oauth::begin(provider, client, 0))
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })??;
        Ok(Arc::new(SignIn {
            url: pending.url.clone(),
            provider,
            purpose: SignInFor::Account(again),
            pending: Mutex::new(Some(pending)),
            waiting: Mutex::new(None),
            jolta: self.jolta.clone(),
            runtime: self.runtime.handle().clone(),
            engine: self.engine.clone(),
        }))
    }
}

#[uniffi::export]
impl Core {
    /// Starts the browser sign-in that grants calendar access to a Google
    /// or Microsoft account. `finish()` turns calendar on for it.
    pub async fn begin_calendar_consent(&self, account_id: i64) -> Result<Arc<SignIn>> {
        self.running_engine()?;
        let account = self.jolta.store.read(|c| store::account(c, AccountId(account_id)))?;
        let provider = jolta_core::oauth::Provider::for_kind(account.kind)
            .ok_or_else(|| CoreError::Failed { message: format!("{} needs no sign-in for its calendars", account.address) })?;
        let client = provider.client(&self.jolta.data_dir)?;
        let for_account = account.clone();
        let pending = self
            .runtime
            .spawn(async move { jolta_core::oauth::begin_calendar(&for_account, client, 0).await })
            .await
            .map_err(|e| CoreError::Failed { message: e.to_string() })??;
        Ok(Arc::new(SignIn {
            url: pending.url.clone(),
            provider,
            purpose: SignInFor::Calendar(account),
            pending: Mutex::new(Some(pending)),
            waiting: Mutex::new(None),
            jolta: self.jolta.clone(),
            runtime: self.runtime.handle().clone(),
            engine: self.engine.clone(),
        }))
    }

    pub fn sync_now(&self) {
        if let Some(engine) = self.engine.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
            engine.sync_now();
        }
    }
}

fn slice<T>(order: &[T], offset: u32, limit: u32) -> &[T] {
    let start = (offset as usize).min(order.len());
    &order[start..(start + limit as usize).min(order.len())]
}

fn now() -> i64 {
    std::time::SystemTime::now().duration_since(std::time::UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64)
}

impl Core {
    /// Drops the cached list order and tells the app that lists changed.
    /// The suggestion list. Building it reads all sent mail (about 80 ms
    /// for 23,000 sent messages), so only the first build blocks; a stale
    /// list keeps answering while a new one builds in the background.
    fn people(&self) -> Result<Arc<People>> {
        let mut cache = self.people.lock().unwrap_or_else(|e| e.into_inner());
        if let Some((built, people)) = cache.as_mut() {
            let people = people.clone();
            if built.elapsed() >= PEOPLE_FRESH {
                *built = Instant::now();
                let (jolta, book, slot) = (self.jolta.clone(), self.address_book.clone(), self.people.clone());
                std::thread::spawn(move || {
                    if let Ok(fresh) = build_people(&jolta, &book) {
                        *slot.lock().unwrap_or_else(|e| e.into_inner()) = Some((Instant::now(), Arc::new(fresh)));
                    }
                });
            }
            return Ok(people);
        }
        let people = Arc::new(build_people(&self.jolta, &self.address_book)?);
        *cache = Some((Instant::now(), people.clone()));
        Ok(people)
    }

    /// Rebuilds the suggestion list in the background at the next lookup.
    fn people_stale(&self) {
        if let Some((built, _)) = self.people.lock().unwrap_or_else(|e| e.into_inner()).as_mut() {
            *built = Instant::now().checked_sub(PEOPLE_FRESH).unwrap_or(*built);
        }
    }

    fn changed(&self) {
        *self.order.lock().unwrap_or_else(|e| e.into_inner()) = None;
        self.listener.on_event(CoreEvent::ListsChanged);
        if let Some(engine) = self.engine.lock().unwrap_or_else(|e| e.into_inner()).as_ref() {
            engine.notices().changed();
        }
    }

    fn running_engine(&self) -> Result<Arc<Engine>> {
        self.engine
            .lock()
            .unwrap_or_else(|e| e.into_inner())
            .clone()
            .ok_or_else(|| CoreError::Failed { message: ANOTHER_PROGRAM.into() })
    }
}

impl Drop for Core {
    fn drop(&mut self) {
        // The runtime may not block inside an async context; let it go quietly.
        let rt = std::mem::replace(
            &mut self.runtime,
            tokio::runtime::Builder::new_current_thread().build().expect("an empty runtime builds"),
        );
        rt.shutdown_background();
    }
}

async fn compose_for_message(jolta: &Jolta, message: MessageId, mode: ReplyMode, utc_offset: i32) -> jolta_core::Result<compose::Compose> {
    let raw = jolta_core::imap::message_source(jolta, message).await?;
    let kind = match mode {
        ReplyMode::Reply => ReplyKind::Reply,
        ReplyMode::ReplyAll => ReplyKind::ReplyAll,
        ReplyMode::Forward => ReplyKind::Forward,
    };
    let raw = Arc::new(raw);
    let source = raw.clone();
    let mut c = jolta.store.read_async(move |c| compose::reply(c, message, &source, kind, utc_offset)).await?;
    if kind == ReplyKind::Forward {
        let dir = jolta.data_dir.join("forwards").join(message.0.to_string());
        c.attachments = compose::forward_attachments(&raw, &dir)?;
    }
    Ok(c)
}
