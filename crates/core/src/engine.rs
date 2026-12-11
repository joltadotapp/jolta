//! Keeps accounts in sync while the app runs.
//!
//! Each account gets a worker task with its own connection. In a loop it
//! sends queued ops, then syncs what needs syncing: everything on start and
//! every few minutes, the inbox when IDLE reports a change, and any mailbox
//! an op touched. A second task holds IDLE on the inbox over another
//! connection. Connection failures back off and retry; queued ops survive
//! restarts because they live in the store.

use std::collections::{HashMap, HashSet};
use std::sync::atomic::{AtomicBool, Ordering};
use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant, SystemTime, UNIX_EPOCH};

use tokio::sync::Notify;

use crate::actions::{self, Action, Context};
use crate::ai::background::Background;
use crate::calendar::scheduler::Scheduler;
use crate::compose::{self, Compose};
use crate::graph::Graph;
use crate::imap::{self, Caps, Scope, Session, SyncOptions};
use crate::model::*;
use crate::notify::{Notices, Reminder};
use crate::store::{self, OpId};
use crate::{Jolta, Result, mime};
use futures::TryStreamExt;

const FULL_SYNC_EVERY: Duration = Duration::from_secs(10 * 60);
/// Graph has no IDLE; the inbox's delta is polled this often.
const GRAPH_POLL: Duration = Duration::from_secs(30);

/// A worker's open line to its server.
enum Link {
    Imap(Session, Caps),
    Graph(Graph),
}
/// Failed attempts before a queued op fails for good.
pub const MAX_ATTEMPTS: u32 = 5;
/// How long a sent message waits in the outbox so it can be taken back.
pub const UNDO_SEND_SECONDS: i64 = 10;

#[derive(Clone, Debug)]
pub enum Event {
    ListsChanged,
    SyncStarted(AccountId),
    SyncFinished(AccountId),
    SyncFailed(AccountId, String),
    /// Show or withdraw a notification, or set the badge (`notify`).
    Notice(crate::notify::Notice),
    ActionFailed(String),
    Sent { account: AccountId, subject: String },
    Woke { account: AccountId, thread: ThreadId, subject: String },
    /// A "remind me" reminder found no reply; the thread is back in the inbox.
    NoReply { account: AccountId, thread: ThreadId, subject: String },
    /// An agent wrote a draft for review.
    AgentDraft { draft: i64, subject: String },
    /// An agent called a tool (the audit log changed).
    AgentActivity,
    /// `gave_up`: the outbox won't try again; the message is back in Drafts.
    SendFailed { message: String, gave_up: bool },
    /// The occurrences of these calendars changed.
    CalendarsChanged(Vec<crate::calendar::CalendarId>),
    /// A calendar sync ended; `error` says why it failed.
    CalendarSynced { calendar: crate::calendar::CalendarId, error: Option<String> },
    /// A calendar edit failed for good and was taken back; `event` is the
    /// event as it is again, if it is still there.
    CalendarOpFailed { calendar: crate::calendar::CalendarId, event: Option<crate::calendar::EventId>, message: String },
    /// A calendar edit was saved, and the user should hear how it was.
    CalendarNotice { message: String },
    /// Which accounts' automatic replies are on now changed, or what a
    /// provider says about them.
    AwayChanged,
    /// File responses automatically archived replies with this op, which
    /// `undo` takes back; `text` is the toast's.
    ResponsesFiled { op: OpId, text: String },
    /// Holds changed: the line of these conversations, and what the user
    /// hears, if anything (C4 U10).
    Holds { threads: Vec<ThreadId>, notice: Option<crate::calendar::holds::act::Notice> },
    /// A removed account's grant is still valid at its provider, because
    /// Jolta couldn't read its token or reach the provider.
    RevokeFailed { address: String, reason: String },
}

pub type Sink = Arc<dyn Fn(Event) + Send + Sync>;

/// Message files younger than this are never cleaned up; see `Blobs::collect`.
const BLOB_MIN_AGE: Duration = Duration::from_secs(3600);

#[derive(Default)]
struct Wake {
    notify: Notify,
    inbox_changed: AtomicBool,
    full_sync: AtomicBool,
    /// Mailboxes the user opened that have never synced.
    wanted: Mutex<HashSet<MailboxId>>,
}

impl Wake {
    fn poke(&self) {
        self.notify.notify_one();
    }
}

pub struct Engine {
    jolta: Jolta,
    sink: Sink,
    runtime: tokio::runtime::Handle,
    wakes: Mutex<HashMap<AccountId, Arc<Wake>>>,
    calendars: Arc<Scheduler>,
    notices: Arc<Notices>,
    background: Mutex<Option<Arc<Background>>>,
    lock: Arc<crate::FolderLock>,
}

impl Engine {
    /// The data folder's lock this engine holds: proof for a write to a
    /// provider that the program which syncs the folder makes it.
    pub fn folder(&self) -> Arc<crate::FolderLock> {
        self.lock.clone()
    }

    /// Starts a worker and an IDLE task for every account that has a server.
    /// Fails with `EngineBusy` while another process holds the data folder.
    pub fn start(jolta: Jolta, sink: Sink, runtime: tokio::runtime::Handle) -> Result<Arc<Engine>> {
        let lock = Arc::new(crate::FolderLock::take(&jolta.data_dir)?);
        let notices = Notices::start(jolta.clone(), sink.clone(), &runtime)?;
        // Every change to stored mail may take a notification back or change the badge.
        let sink: Sink = {
            let notices = notices.clone();
            Arc::new(move |event| {
                let lists = matches!(event, Event::ListsChanged);
                sink(event);
                if lists {
                    notices.changed();
                }
            })
        };
        // Read before the scheduler starts, so a failed start leaves no task holding the lock.
        let accounts = jolta.store.read(store::accounts)?;
        let calendars = Scheduler::start(jolta.clone(), lock.clone(), sink.clone(), &runtime);
        let engine = Arc::new(Engine {
            jolta,
            sink,
            runtime,
            wakes: Mutex::new(HashMap::new()),
            calendars,
            notices,
            background: Mutex::new(None),
            lock,
        });
        let weak = Arc::downgrade(&engine);
        engine.calendars.on_mail(Box::new(move |account| {
            if let Some(engine) = weak.upgrade() {
                engine.wake(account);
            }
        }));
        for account in accounts {
            engine.spawn(account);
        }
        let (jolta, sink) = (engine.jolta.clone(), engine.sink.clone());
        engine.runtime.spawn_blocking(move || match scan_list_headers(&jolta) {
            Ok(0) => {}
            Ok(_) => sink(Event::ListsChanged),
            Err(e) => tracing::warn!("list header scan stopped: {e}"),
        });
        let (jolta, sink) = (engine.jolta.clone(), engine.sink.clone());
        engine.runtime.spawn_blocking(move || match scan_smime(&jolta) {
            Ok(0) => {}
            Ok(_) => sink(Event::ListsChanged),
            Err(e) => tracing::warn!("S/MIME scan stopped: {e}"),
        });
        let jolta = engine.jolta.clone();
        engine.runtime.spawn_blocking(move || {
            if let Err(e) = jolta.store.write(|tx| crate::notify::fill_correspondents(tx)) {
                tracing::warn!("reading who the user wrote to stopped: {e}");
            }
        });
        let (jolta, sink) = (engine.jolta.clone(), engine.sink.clone());
        engine.runtime.spawn_blocking(move || match scan_invitations(&jolta) {
            Ok(0) => {}
            Ok(_) => sink(Event::ListsChanged),
            Err(e) => tracing::warn!("invitation scan stopped: {e}"),
        });
        let jolta = engine.jolta.clone();
        engine.runtime.spawn(async move {
            tokio::time::sleep(Duration::from_secs(120)).await;
            match tokio::task::spawn_blocking(move || jolta.collect_blobs(BLOB_MIN_AGE)).await {
                Ok(Ok(c)) if c.files > 0 => tracing::info!("deleted {} unused message files ({} bytes)", c.files, c.bytes),
                Ok(Err(e)) => tracing::warn!("message file clean-up stopped: {e}"),
                _ => {}
            }
        });
        Ok(engine)
    }

    /// Starts syncing an account added while the engine runs.
    /// Starts syncing a new account. For one already syncing, such as after
    /// Sign in again, it retries now instead of when its wait runs out.
    pub fn add_account(self: &Arc<Self>, account: Account) {
        if self.wakes.lock().unwrap_or_else(|e| e.into_inner()).contains_key(&account.id) {
            self.wake(account.id);
        } else {
            self.spawn(account);
        }
    }

    fn spawn(self: &Arc<Self>, account: Account) {
        let graph = account.kind == AccountKind::Graph;
        if account.imap_host.is_empty() && !graph {
            return;
        }
        let (jolta, id) = (self.jolta.clone(), account.id);
        self.runtime.spawn(async move {
            if let Err(e) = crate::send_as::refresh(&jolta, id).await {
                tracing::debug!("account {id}'s aliases weren't read: {e}");
            }
        });
        let wake = Arc::new(Wake::default());
        wake.full_sync.store(true, Ordering::SeqCst);
        self.wakes.lock().unwrap_or_else(|e| e.into_inner()).insert(account.id, wake.clone());
        if graph {
            let engine = self.clone();
            self.runtime.spawn(async move { engine.work(account, wake).await });
            return;
        }

        let idle_wake = wake.clone();
        let mut idle_account = account.clone();
        let jolta = self.jolta.clone();
        self.runtime.spawn(async move {
            let mut backoff = Backoff::default();
            loop {
                // Settings or a sign-in that took the provider's new address
                // change the login, so each connection reads the account again.
                if let Ok(current) = jolta.store.read(|c| store::account(c, idle_account.id)) {
                    idle_account = current;
                }
                let started = Instant::now();
                let result = imap::idle_inbox(&idle_account, || {
                    idle_wake.inbox_changed.store(true, Ordering::SeqCst);
                    idle_wake.poke();
                })
                .await;
                if let Err(e) = result {
                    tracing::debug!("IDLE for {} ended: {e}", idle_account.address);
                }
                if started.elapsed() > Duration::from_secs(60) {
                    backoff = Backoff::default();
                }
                tokio::time::sleep(backoff.next()).await;
            }
        });

        let engine = self.clone();
        self.runtime.spawn(async move { engine.work(account, wake).await });
    }

    /// The account's settings changed: its worker reconnects with them now.
    pub fn settings_changed(&self, account: AccountId) {
        self.wake(account);
        (self.sink)(Event::ListsChanged);
    }

    /// Asks an account's worker to run now, for an outbox message queued
    /// outside `send`.
    pub fn wake(&self, account: AccountId) {
        if let Some(w) = self.wakes.lock().unwrap_or_else(|e| e.into_inner()).get(&account) {
            w.poke();
        }
    }

    /// Applies an action locally, tells the views, and queues it for the
    /// server. Returns a token for `undo`.
    /// Applies `action` to each thread in one transaction, so the list
    /// changes once. Returns the queued ops; threads with nothing to change
    /// queue none.
    pub fn perform(&self, threads: &[ThreadId], action: Action, context: Context) -> Result<Vec<OpId>> {
        let triage = matches!(action, Action::Archive | Action::Trash | Action::MoveTo(_) | Action::Snooze(_));
        let (queued, cleared) = self.jolta.store.write(|tx| {
            let queued = threads.iter().filter_map(|&t| actions::perform(tx, t, action, context).transpose()).collect::<Result<Vec<_>>>()?;
            // Triage also takes a thread out of the inbox that a reminder put there.
            let mut cleared = 0;
            if triage {
                for &t in threads {
                    cleared += store::clear_fired_reminders(tx, t)?;
                }
            }
            Ok((queued, cleared))
        })?;
        if !queued.is_empty() || cleared > 0 {
            (self.sink)(Event::ListsChanged);
        }
        self.wake_all(&queued);
        Ok(queued.into_iter().map(|(_, op)| op).collect())
    }

    pub fn undo(&self, ops: &[OpId]) -> Result<()> {
        let queued = self.jolta.store.write(|tx| ops.iter().filter_map(|&op| actions::undo(tx, op).transpose()).collect::<Result<Vec<_>>>())?;
        (self.sink)(Event::ListsChanged);
        self.wake_all(&queued);
        Ok(())
    }

    /// Marks read what the reader showed of a conversation. Returns the undo token.
    pub fn mark_shown_read(&self, thread: ThreadId, shown: &[MessageId]) -> Result<Option<OpId>> {
        let queued = self.jolta.store.write(|tx| actions::mark_shown_read(tx, thread, shown))?;
        if let Some(op) = queued {
            (self.sink)(Event::ListsChanged);
            self.wake_all(&[op]);
        }
        Ok(queued.map(|(_, op)| op))
    }

    /// Marks every unread message the query matches read. Returns undo tokens.
    pub fn mark_all_read(&self, query: &crate::search::Query) -> Result<Vec<OpId>> {
        let queued = self.jolta.store.write(|tx| {
            let unread = crate::search::query_messages(tx, query)?;
            actions::mark_read(tx, &unread)
        })?;
        if !queued.is_empty() {
            (self.sink)(Event::ListsChanged);
        }
        self.wake_all(&queued);
        Ok(queued.into_iter().map(|(_, op)| op).collect())
    }

    /// Empties these folders for good, on this Mac now and on the server next.
    pub fn empty(&self, mailboxes: &[MailboxId]) -> Result<()> {
        let queued = self.jolta.store.write(|tx| mailboxes.iter().map(|&m| actions::empty(tx, m)).collect::<Result<Vec<_>>>())?;
        (self.sink)(Event::ListsChanged);
        self.wake_all(&queued);
        Ok(())
    }

    fn wake_all(&self, ops: &[(AccountId, OpId)]) {
        let mut accounts: Vec<AccountId> = ops.iter().map(|&(a, _)| a).collect();
        accounts.sort_unstable();
        accounts.dedup();
        for account in accounts {
            self.wake(account);
        }
    }

    /// Queues a message for sending after the undo window, or at `send_at`
    /// when that is later. With `remind_at`, the thread comes back to the
    /// inbox then unless someone replies. Returns a token for `cancel_send`.
    pub fn send(&self, compose: &Compose, send_at: Option<i64>, remind_at: Option<i64>) -> Result<i64> {
        let account_id = compose.account.ok_or_else(|| crate::Error::Other("Choose an account to send from.".into()))?;
        let (account, from) = self.jolta.store.read(|c| {
            let account = store::account(c, account_id)?;
            let from = compose::sender_from_store(c, &account, compose.from.as_deref())?;
            Ok((account, from))
        })?;
        let built = compose::build(&account, &from, compose, true)?;
        let blob = self.jolta.blobs.put(&built.raw)?;
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
        let delay = send_at.map_or(UNDO_SEND_SECONDS, |at| (at - now).max(UNDO_SEND_SECONDS));
        let id = self.jolta.store.write(|tx| {
            let draft = store::save_draft(tx, compose)?;
            tx.execute("UPDATE draft SET dirty = 0 WHERE id = ?1", [draft])?;
            if let Some(remind_at) = remind_at {
                store::add_reminder(tx, account_id, &built.message_id, now + delay, remind_at)?;
            }
            store::queue_outbox(
                tx, account_id, Some(draft), &blob, &built.message_id, &built.from, &built.recipients,
                compose.replying_to, delay,
            )
        })?;
        self.wake(account_id);
        Ok(id)
    }

    /// Takes a waiting message back. Returns it as a draft to reopen.
    pub fn cancel_send(&self, outbox: i64) -> Result<Option<Compose>> {
        let draft = self.jolta.store.write(|tx| store::cancel_send(tx, outbox))?;
        match draft {
            Some(d) => Ok(self.jolta.store.read(|c| store::draft(c, d))?),
            None => Ok(None),
        }
    }

    /// Saves a draft locally and, soon after, to the server's Drafts.
    pub fn save_draft(&self, compose: &Compose) -> Result<i64> {
        let id = self.jolta.store.write(|tx| store::save_draft(tx, compose))?;
        if let Some(a) = compose.account {
            self.wake(a);
        }
        Ok(id)
    }

    pub fn discard_draft(&self, id: i64) -> Result<()> {
        let account = self.jolta.store.write(|tx| {
            store::discard_draft(tx, id)?;
            crate::calendar::holds::act::discarded(tx, id)?;
            Ok(tx.query_row("SELECT account_id FROM draft WHERE id = ?1", [id], |r| r.get::<_, Option<AccountId>>(0))?)
        })?;
        if let Some(a) = account {
            self.wake(a);
        }
        Ok(())
    }

    /// Removes an account, its mail and its Keychain entry. Its worker stops
    /// on its next round.
    /// The user is looking at `mailbox`: sync it before other mailboxes, and
    /// now if it has never synced.
    pub fn focus_mailbox(&self, mailbox: Option<MailboxId>) {
        *self.jolta.focus.lock().unwrap_or_else(|e| e.into_inner()) = mailbox;
        let Some(id) = mailbox else { return };
        let Ok(m) = self.jolta.store.read(|c| store::mailbox(c, id)) else { return };
        if m.synced {
            return;
        }
        if let Some(w) = self.wakes.lock().unwrap_or_else(|e| e.into_inner()).get(&m.account_id) {
            w.wanted.lock().unwrap_or_else(|e| e.into_inner()).insert(id);
            w.poke();
        }
    }

    pub fn remove_account(&self, account: AccountId) -> Result<()> {
        let a = self.jolta.store.read(|c| store::account(c, account))?;
        let revoke = crate::oauth::Provider::for_kind(a.kind)
            .filter(|p| p.revoke_url().is_some())
            .map(|p| (p, crate::secrets::password(&a.secret_ref)));
        self.jolta.store.write(|tx| store::delete_account(tx, account))?;
        crate::oauth::forget(&a);
        match revoke {
            Some((provider, Ok(refresh_token))) => {
                let (sink, address) = (self.sink.clone(), a.address.clone());
                self.runtime.spawn(async move {
                    if let Err(e) = crate::oauth::revoke_with_retries(provider, refresh_token).await {
                        sink(Event::RevokeFailed { address, reason: e.to_string() });
                    }
                });
            }
            Some((_, Err(e))) => {
                (self.sink)(Event::RevokeFailed { address: a.address.clone(), reason: format!("its sign-in couldn't be read: {e}") });
            }
            None => {}
        }
        self.wake(account);
        (self.sink)(Event::ListsChanged);
        let jolta = self.jolta.clone();
        self.runtime.spawn_blocking(move || jolta.collect_blobs(BLOB_MIN_AGE));
        // Both secrets get a delete attempt even when the first one fails.
        let password = crate::secrets::delete(&a.secret_ref);
        let smtp = crate::secrets::delete(&crate::secrets::smtp_ref(&a.secret_ref));
        password.and(smtp)
    }

    /// Deletes stored files nothing names any more, such as a calendar's
    /// event sources after calendar is turned off. Files younger than
    /// `BLOB_MIN_AGE` stay, so a sync writing one right now keeps it.
    pub fn collect_blobs_later(&self) {
        let jolta = self.jolta.clone();
        self.runtime.spawn_blocking(move || jolta.collect_blobs(BLOB_MIN_AGE));
    }

    pub fn calendars(&self) -> &Arc<Scheduler> {
        &self.calendars
    }

    pub fn notices(&self) -> &Arc<Notices> {
        &self.notices
    }

    /// AI's background queue, which sorts every new inbox message.
    pub fn set_background(&self, background: Arc<Background>) {
        self.notices.set_background(background.clone());
        *self.background.lock().unwrap_or_else(|e| e.into_inner()) = Some(background);
    }

    /// Syncs every account now, all mailboxes, and every shown calendar.
    pub fn sync_now(&self) {
        self.calendars.sync_now();
        for w in self.wakes.lock().unwrap_or_else(|e| e.into_inner()).values() {
            w.full_sync.store(true, Ordering::SeqCst);
            w.poke();
        }
    }

    async fn work(self: Arc<Self>, mut account: Account, wake: Arc<Wake>) {
        let mut conn: Option<Link> = None;
        let poll = (account.kind == AccountKind::Graph).then_some(GRAPH_POLL);
        let mut backoff = Backoff::default();
        let mut last_full = Instant::now();
        if let Err(e) = self.jolta.store.write(|tx| store::release_claims(tx, account.id)) {
            tracing::warn!("releasing claimed ops: {e}");
        }
        loop {
            let id = account.id;
            match self.jolta.store.read(|c| store::account(c, id)) {
                Err(crate::Error::NotFound(_)) => {
                    // The account was removed; stop syncing it.
                    self.wakes.lock().unwrap_or_else(|e| e.into_inner()).remove(&id);
                    return;
                }
                // New settings: reconnect with them.
                Ok(current) if current != account => {
                    account = current;
                    conn = None;
                }
                _ => {}
            }
            let round_start = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
            let failed = match self.round(&account, &wake, &mut conn).await {
                Ok(()) => {
                    backoff = Backoff::default();
                    false
                }
                Err(e) => {
                    conn = None;
                    // The round may have taken sync requests it didn't finish, such
                    // as new mail from IDLE. A full sync makes up for them, and its
                    // end tells the app the account is in sync again.
                    wake.full_sync.store(true, Ordering::SeqCst);
                    (self.sink)(Event::SyncFailed(account.id, e.to_string()));
                    true
                }
            };
            if !failed && last_full.elapsed() >= FULL_SYNC_EVERY {
                wake.full_sync.store(true, Ordering::SeqCst);
                last_full = Instant::now();
                continue;
            }
            let account_id = account.id;
            let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
            // After a failure, what was due when the round began waits for the
            // retry; what fell due since, or falls due before it, goes at its time.
            let after = if failed { round_start } else { i64::MIN };
            let until_wake = self.jolta.store.read(|c| store::next_wake(c, account_id, after)).ok().flatten().map(|t| (t - now).max(0));
            let until_due =
                self.jolta.store.read(|c| store::next_send_in(c, account_id, after)).ok().flatten().into_iter().chain(until_wake).min();
            let wait = if failed {
                let retry = backoff.next();
                until_due.map_or(retry, |s| Duration::from_secs(s as u64).min(retry))
            } else {
                let until_full = FULL_SYNC_EVERY.saturating_sub(last_full.elapsed());
                let until = until_due.map_or(until_full, |s| Duration::from_secs(s as u64).min(until_full));
                poll.map_or(until, |p| p.min(until))
            };
            tokio::select! {
                _ = wake.notify.notified() => {}
                _ = tokio::time::sleep(wait) => {
                    if poll.is_some() {
                        wake.inbox_changed.store(true, Ordering::SeqCst);
                    }
                }
            }
        }
    }

    /// One pass: connect if needed, send ops, sync.
    async fn round(&self, account: &Account, wake: &Wake, conn: &mut Option<Link>) -> Result<()> {
        if conn.is_none() {
            *conn = Some(if account.kind == AccountKind::Graph {
                let graph = Graph::new(account)?;
                graph.whoami().await?;
                Link::Graph(graph)
            } else {
                let mut session = imap::connect_account(account).await?;
                let caps = imap::caps(&mut session).await?;
                Link::Imap(session, caps)
            });
        }
        let link = conn.as_mut().expect("connected above");

        let mut touched: HashSet<MailboxId> = HashSet::new();
        let account_id = account.id;
        self.wake_snoozed(account_id).await?;
        self.fire_reminders(account_id).await?;
        while let Some(op) = self.jolta.store.write_async(move |tx| store::claim_op(tx, account_id)).await? {
            let applied = match link {
                Link::Imap(session, caps) => imap::apply_op(&self.jolta, session, *caps, &op).await,
                Link::Graph(g) => g.apply_op(&self.jolta, &op).await,
            };
            match applied {
                Ok(mailboxes) => {
                    touched.extend(mailboxes);
                    let id = op.id;
                    self.jolta.store.write_async(move |tx| store::finish_op(tx, id)).await?;
                }
                Err(e) => {
                    let message = e.to_string();
                    if !self.jolta.store.write_async(move |tx| actions::failed(tx, &op, &e)).await? {
                        return Err(crate::Error::Other(message));
                    }
                    (self.sink)(Event::ActionFailed(message));
                    (self.sink)(Event::ListsChanged);
                }
            }
        }

        let sent = self.send_due(account, link).await?;
        if !sent.is_empty() {
            let sent_box = self.role_mailbox(account_id, MailboxRole::Sent).await?;
            touched.extend(sent_box.map(|m| m.id));
        }
        touched.extend(self.sync_drafts(account, link).await?);

        let scope = if wake.full_sync.swap(false, Ordering::SeqCst) {
            wake.inbox_changed.store(false, Ordering::SeqCst);
            Some(Scope::All)
        } else {
            if wake.inbox_changed.swap(false, Ordering::SeqCst) {
                let inbox = self
                    .jolta
                    .store
                    .read_async(move |c| Ok(store::mailboxes(c, account_id)?.into_iter().find(|m| m.role == Some(MailboxRole::Inbox))))
                    .await?;
                touched.extend(inbox.map(|m| m.id));
            }
            touched.extend(wake.wanted.lock().unwrap_or_else(|e| e.into_inner()).drain());
            (!touched.is_empty()).then(|| Scope::Mailboxes(touched.into_iter().collect()))
        };
        let Some(scope) = scope else { return Ok(()) };

        let full = matches!(scope, Scope::All);
        if full {
            (self.sink)(Event::SyncStarted(account.id));
        }
        let mut last_event = Instant::now();
        let sink = self.sink.clone();
        let mut dirty = false;
        let mut on_progress = |e: imap::SyncEvent| {
            // Tell the views only when this step stored something.
            dirty |= match e {
                imap::SyncEvent::Headers { .. } | imap::SyncEvent::Bodies { .. } => true,
                imap::SyncEvent::Mailbox { new, removed, flag_changes, .. } => new + removed + flag_changes > 0,
                imap::SyncEvent::Mailboxes(_) => false,
            };
            if dirty && last_event.elapsed() > Duration::from_millis(700) {
                last_event = Instant::now();
                dirty = false;
                sink(Event::ListsChanged);
            }
        };
        let report = match link {
            Link::Imap(session, caps) => {
                imap::sync_session(&self.jolta, session, *caps, account, &scope, SyncOptions { bodies: true }, &mut on_progress).await?
            }
            Link::Graph(g) => g.sync(&self.jolta, &scope, &mut on_progress).await?,
        };
        if report.changed() {
            (self.sink)(Event::ListsChanged);
        }
        if full {
            (self.sink)(Event::SyncFinished(account.id));
        }
        if let Link::Imap(session, caps) = link {
            self.file_sent_copies(account, session, *caps, &sent).await?;
        }
        self.read_replies(account.id).await;
        self.file_responses(account.id).await;
        if report.new_messages.is_empty() {
            return Ok(());
        }
        // A reply or an invitation may book a held time.
        self.calendars.check_holds();
        let (jolta, notices, ids) = (self.jolta.clone(), self.notices.clone(), report.new_messages);
        let background = self.background.lock().unwrap_or_else(|e| e.into_inner()).clone();
        let _ = tokio::task::spawn_blocking(move || {
            if let Some(background) = background {
                background.arrived(&jolta, &ids);
            }
            notices.arrived(&ids);
        })
        .await;
        Ok(())
    }

    /// Takes the guests' answers to meetings this account organizes in a
    /// calendar on this Mac from their reply mail. A failure here doesn't
    /// stop the sync.
    async fn read_replies(&self, account: AccountId) {
        let jolta = self.jolta.clone();
        let horizon = crate::calendar::series::Horizon::around(chrono::Utc::now(), crate::calendar::tz::here());
        match tokio::task::spawn_blocking(move || crate::calendar::organizer::read_replies(&jolta, account, &horizon)).await {
            Ok(Ok(changed)) if !changed.is_empty() => (self.sink)(Event::CalendarsChanged(changed)),
            Ok(Ok(_)) => {}
            Ok(Err(e)) => tracing::warn!("reading replies to meetings stopped: {e}"),
            Err(e) => tracing::warn!("reading replies to meetings stopped: {e}"),
        }
    }

    /// Files the replies to the account's own meetings that say nothing
    /// beyond their answer, when File responses automatically is on, before
    /// any of them is announced as new mail. A failure here doesn't stop
    /// the sync.
    async fn file_responses(&self, account: AccountId) {
        let jolta = self.jolta.clone();
        match tokio::task::spawn_blocking(move || crate::calendar::filing::file_new(&jolta, account, chrono::Utc::now())).await {
            Ok(Ok(Some(filed))) => {
                (self.sink)(Event::ListsChanged);
                (self.sink)(Event::ResponsesFiled { op: filed.op, text: filed.text });
                self.wake(account);
            }
            Ok(Ok(None)) => {}
            Ok(Err(e)) => tracing::warn!("filing responses stopped: {e}"),
            Err(e) => tracing::warn!("filing responses stopped: {e}"),
        }
    }

    /// Settles due "remind me" reminders: answered threads drop theirs,
    /// the rest come back to the inbox.
    async fn fire_reminders(&self, account: AccountId) -> Result<()> {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
        let fired = self.jolta.store.write_async(move |tx| store::fire_due_reminders(tx, account, now)).await?;
        for (thread, subject) in &fired {
            (self.sink)(Event::NoReply { account, thread: *thread, subject: subject.clone() });
        }
        if !fired.is_empty() {
            (self.sink)(Event::ListsChanged);
            self.notices.remind(Reminder::NoReply, fired.into_iter().map(|(thread, subject)| (account, thread, subject)).collect());
        }
        Ok(())
    }

    /// Moves snoozed threads whose time has come back to the inbox.
    async fn wake_snoozed(&self, account: AccountId) -> Result<()> {
        let now = SystemTime::now().duration_since(UNIX_EPOCH).map_or(0, |d| d.as_secs() as i64);
        let due = self.jolta.store.read_async(move |c| store::due_snoozes(c, account, now)).await?;
        let mut woke = Vec::new();
        for (id, thread) in due {
            let subject: Option<String> = self
                .jolta
                .store
                .write_async(move |tx| {
                    if actions::wake(tx, id, thread)?.is_none() {
                        return Ok(None);
                    }
                    Ok(Some(
                        tx.query_row("SELECT subject FROM message WHERE thread_id = ?1 ORDER BY id DESC LIMIT 1", [thread], |r| r.get(0))
                            .unwrap_or_default(),
                    ))
                })
                .await?;
            if let Some(subject) = subject {
                (self.sink)(Event::Woke { account, thread, subject: subject.clone() });
                woke.push((account, thread, subject));
            }
            (self.sink)(Event::ListsChanged);
        }
        if !woke.is_empty() {
            self.notices.remind(Reminder::Snooze, woke);
        }
        Ok(())
    }

    async fn role_mailbox(&self, account: AccountId, role: MailboxRole) -> Result<Option<Mailbox>> {
        self.jolta
            .store
            .read_async(move |c| Ok(store::mailboxes(c, account)?.into_iter().find(|m| m.role == Some(role))))
            .await
    }

    /// Sends every outbox message whose undo window has passed.
    async fn send_due(&self, account: &Account, link: &mut Link) -> Result<Vec<store::OutboxItem>> {
        let account_id = account.id;
        let due = self.jolta.store.read_async(move |c| store::due_outbox(c, account_id)).await?;
        let mut sent = Vec::new();
        for item in due {
            let raw = self.jolta.blobs.get(&item.blob)?;
            let result = match self.went_before(account, link, &item).await {
                Ok(true) => Ok(()),
                Ok(false) => match link {
                    Link::Graph(g) => g.send_mime(&raw).await,
                    Link::Imap(..) => crate::smtp::send(account, &item.sender, &item.recipients, &raw).await,
                },
                Err(e) => Err(e),
            };
            match result {
                Ok(()) => {
                    let done = item.clone();
                    let mail = raw.clone();
                    let made = self
                        .jolta
                        .store
                        .write_async(move |tx| {
                            store::outbox_sent(tx, &done)?;
                            let now = chrono::Utc::now();
                            let horizon = crate::calendar::series::Horizon::around(now, crate::calendar::tz::here());
                            // A failure to hold must not make a sent message look unsent.
                            let made = crate::calendar::holds::act::sent(tx, &done, &mail, now, &horizon).unwrap_or_else(|e| {
                                tracing::warn!("the message's times weren't held: {e}");
                                None
                            });
                            if let Some(original) = done.replying_to {
                                let kind = store::OpKind::Flags { add: Flags::ANSWERED, remove: 0 };
                                let changed = store::apply_local(tx, &kind, &[original])?;
                                if !changed.is_empty() {
                                    store::insert_op(tx, done.account, &kind, &changed)?;
                                }
                            }
                            let read = actions::read_answered(tx, done.account, done.replying_to, &mime::parse_envelope(&mail).references)?;
                            Ok((made, read.is_some()))
                        })
                        .await?;
                    let (made, read) = made;
                    if read {
                        (self.sink)(Event::ListsChanged);
                        self.wake(account_id);
                    }
                    let subject = mime::parse_envelope(&raw).subject;
                    (self.sink)(Event::Sent { account: account_id, subject });
                    if let Some(made) = made {
                        self.calendars.ops_queued();
                        (self.sink)(Event::Holds { threads: Vec::new(), notice: Some(crate::calendar::holds::act::Notice::made(&made)) });
                    }
                    sent.push(item);
                }
                Err(e) => {
                    let failure = match &e {
                        crate::Error::Refused(_) => store::SendFailure::Refused,
                        e if e.is_transient() => store::SendFailure::Unavailable,
                        _ => store::SendFailure::Other,
                    };
                    let message = match &e {
                        crate::Error::Refused(reason) => refusal(account, &item.sender, reason, item.draft.is_some()),
                        e => e.to_string(),
                    };
                    let (id, stored) = (item.id, message.clone());
                    let gave_up = self.jolta.store.write_async(move |tx| store::outbox_failed(tx, id, &stored, failure)).await?;
                    // An outage is told once, not at every try.
                    if gave_up || item.attempts == 0 || failure != store::SendFailure::Unavailable {
                        (self.sink)(Event::SendFailed { message, gave_up });
                    }
                }
            }
        }
        Ok(sent)
    }

    /// Whether a message tried before went out before its answer was lost.
    /// Microsoft 365 and Gmail file a sent message in Sent themselves, so
    /// the server's Sent holding its Message-ID says it went, and it isn't
    /// sent twice.
    async fn went_before(&self, account: &Account, link: &mut Link, item: &store::OutboxItem) -> Result<bool> {
        if item.attempts == 0 {
            return Ok(false);
        }
        match link {
            Link::Graph(g) => g.sent_holds(&item.message_id).await,
            Link::Imap(session, _) if account.kind == AccountKind::Gmail => {
                let Some(sent_box) = self.role_mailbox(account.id, MailboxRole::Sent).await? else { return Ok(false) };
                imap::holds_message_id(session, &sent_box.remote_id, &item.message_id).await
            }
            Link::Imap(..) => Ok(false),
        }
    }

    /// Puts a copy of each sent message in Sent, unless the server already
    /// did (Gmail and some others file it themselves).
    async fn file_sent_copies(&self, account: &Account, session: &mut Session, caps: Caps, sent: &[store::OutboxItem]) -> Result<()> {
        if sent.is_empty() {
            return Ok(());
        }
        let Some(sent_box) = self.role_mailbox(account.id, MailboxRole::Sent).await? else { return Ok(()) };
        let mut appended = false;
        for item in sent {
            let (account_id, mid) = (account.id, item.message_id.clone());
            if self.jolta.store.read_async(move |c| store::in_sent(c, account_id, &mid)).await? {
                continue;
            }
            let raw = self.jolta.blobs.get(&item.blob)?;
            session.append(&sent_box.remote_id, Some("(\\Seen)"), None, &raw).await?;
            appended = true;
        }
        if appended {
            imap::sync_session(&self.jolta, session, caps, account, &Scope::Mailboxes(vec![sent_box.id]), SyncOptions { bodies: true }, &mut |_| {}).await?;
            (self.sink)(Event::ListsChanged);
        }
        Ok(())
    }

    /// Replaces or removes server copies of drafts that changed. Returns the
    /// Drafts mailbox when it changed there, since its list shows the
    /// server's copies.
    async fn sync_drafts(&self, account: &Account, link: &mut Link) -> Result<Option<MailboxId>> {
        let account_id = account.id;
        let dirty = self.jolta.store.read_async(move |c| store::dirty_drafts(c, account_id)).await?;
        if dirty.is_empty() {
            return Ok(None);
        }
        let aliases = self.jolta.store.read_async(move |c| store::aliases(c, account_id)).await?;
        let from = |c: &Compose| compose::sender(account, &aliases, c.from.as_deref());
        let drafts_box = self.role_mailbox(account.id, MailboxRole::Drafts).await?;
        let session = match link {
            Link::Imap(session, _) => session,
            Link::Graph(g) => {
                for d in dirty {
                    let built = (!d.deleted).then(|| compose::build(account, &from(&d.compose), &d.compose, false)).transpose()?;
                    g.save_draft(built.as_ref().map(|b| b.raw.as_slice()), d.server_message_id.as_deref()).await?;
                    let (id, deleted, server_id) = (d.id, d.deleted, built.map(|b| b.message_id));
                    self.jolta.store.write_async(move |tx| store::draft_synced(tx, id, server_id.as_deref(), deleted)).await?;
                }
                (self.sink)(Event::ListsChanged);
                return Ok(drafts_box.map(|m| m.id));
            }
        };
        let Some(drafts_box) = drafts_box else {
            for d in dirty {
                let (id, deleted) = (d.id, d.deleted);
                self.jolta.store.write_async(move |tx| store::draft_synced(tx, id, None, deleted)).await?;
            }
            (self.sink)(Event::ListsChanged);
            return Ok(None);
        };
        session.select(&drafts_box.remote_id).await?;
        for d in dirty {
            if let Some(old) = &d.server_message_id {
                let uids = session.uid_search(format!("HEADER Message-ID \"<{}>\"", old.replace('"', ""))).await?;
                if !uids.is_empty() {
                    let set = imap::uid_set(&uids.into_iter().collect::<Vec<_>>());
                    session.uid_store(&set, "+FLAGS.SILENT (\\Deleted)").await?.try_collect::<Vec<_>>().await?;
                    session.expunge().await?.try_collect::<Vec<_>>().await?;
                }
            }
            let mut server_id = None;
            if !d.deleted {
                let built = compose::build(account, &from(&d.compose), &d.compose, false)?;
                session.append(&drafts_box.remote_id, Some("(\\Draft \\Seen)"), None, &built.raw).await?;
                server_id = Some(built.message_id);
            }
            let (id, deleted) = (d.id, d.deleted);
            self.jolta.store.write_async(move |tx| store::draft_synced(tx, id, server_id.as_deref(), deleted)).await?;
        }
        (self.sink)(Event::ListsChanged);
        Ok(Some(drafts_box.id))
    }
}

/// 2, 4, 8 ... seconds, capped at five minutes.
#[derive(Default)]
struct Backoff(u32);

impl Backoff {
    fn next(&mut self) -> Duration {
        self.0 = (self.0 + 1).min(8);
        Duration::from_secs((1u64 << self.0).min(300))
    }
}

/// Parses S/MIME bodies stored before Jolta read S/MIME again, so the list
/// stops showing a paperclip for the signature file and search finds an
/// opaque-signed message's text. Only the header block of each candidate is
/// read to tell. Returns how many messages it parsed again.
fn scan_smime(jolta: &Jolta) -> Result<usize> {
    let mut done = 0;
    loop {
        let batch = jolta.store.read(|c| store::smime_scan_batch(c, 200))?;
        if batch.is_empty() {
            return Ok(done);
        }
        let bodies: Vec<_> = batch
            .iter()
            .filter(|(_, blob)| !blob.is_empty() && jolta.blobs.head(blob, 64 * 1024).is_ok_and(|h| crate::smime::is_smime(&h)))
            .filter_map(|(id, blob)| jolta.blobs.get(blob).ok().map(|raw| (*id, crate::mime::parse_full(&raw, blob.clone()).1)))
            .collect();
        done += bodies.len();
        jolta.store.write(|tx| {
            for (id, body) in &bodies {
                store::attach_body(tx, *id, body)?;
            }
            for (id, _) in &batch {
                store::finish_smime_scan(tx, *id)?;
            }
            Ok(())
        })?;
    }
}

/// Records the invitations in bodies stored before Jolta read them. A
/// message is parsed only when its bytes name a calendar part. Returns how
/// many messages held one.
pub fn scan_invitations(jolta: &Jolta) -> Result<usize> {
    use crate::calendar::invitation;
    let mut found = 0;
    loop {
        let batch = jolta.store.read(|c| store::invitation_scan_batch(c, 200))?;
        if batch.is_empty() {
            return Ok(found);
        }
        let read: Vec<_> = batch
            .iter()
            .map(|(id, blob)| {
                let raw = if blob.is_empty() { None } else { jolta.blobs.get(blob).ok() };
                let events = raw.filter(|r| invitation::may_hold(r)).map(|r| invitation::find(&r, &[])).unwrap_or_default();
                (*id, events)
            })
            .collect();
        found += read.iter().filter(|(_, events)| !events.is_empty()).count();
        jolta.store.write(|tx| {
            for (id, events) in &read {
                store::finish_invitation_scan(tx, *id, events)?;
            }
            Ok(())
        })?;
    }
}

/// Reads List-Id and List-Unsubscribe from bodies stored before Jolta kept
/// them, a batch per write so the app's own writes get turns. Returns how
/// many messages it read.
fn scan_list_headers(jolta: &Jolta) -> Result<usize> {
    let mut done = 0;
    loop {
        let batch = jolta.store.read(|c| store::header_scan_batch(c, 200))?;
        if batch.is_empty() {
            return Ok(done);
        }
        let found: Vec<_> = batch
            .into_iter()
            .map(|(id, blob)| {
                let envelope = jolta.blobs.get(&blob).ok().map(|raw| crate::mime::parse_envelope(&raw)).unwrap_or_default();
                (id, envelope.list_id, envelope.list_unsubscribe)
            })
            .collect();
        done += found.len();
        jolta.store.write(|tx| {
            for (id, list_id, unsubscribe) in &found {
                store::finish_header_scan(tx, *id, list_id.as_deref(), unsubscribe.as_deref())?;
            }
            Ok(())
        })?;
    }
}

/// What the user reads when the server refused a message for good. A
/// message from an alias names it: the provider may not let the account
/// send as that address.
fn refusal(account: &Account, sender: &str, reason: &str, has_draft: bool) -> String {
    let back = if has_draft { " The message is back in Drafts." } else { "" };
    if sender.eq_ignore_ascii_case(&account.address) {
        return format!("{reason}.{back}");
    }
    format!(
        "{} refused to send from {sender}: {reason}. Choose {} in From, or let the account send as {sender} at {} first.{back}",
        account.provider_label(),
        account.address,
        account.provider_label()
    )
}

#[cfg(test)]
mod refusal_tests {
    use super::*;

    #[test]
    fn a_refused_alias_is_named_with_the_way_out() {
        let account = Account {
            id: AccountId(1),
            kind: AccountKind::Graph,
            address: "me@work.test".into(),
            display_name: String::new(),
            username: String::new(),
            imap_host: String::new(),
            imap_port: 0,
            smtp_host: String::new(),
            smtp_port: 0,
            secret_ref: String::new(),
            imap_security: Security::Tls,
            smtp_security: Security::Tls,
            smtp_auth: SmtpAuth::SameAsIncoming,
            smtp_username: String::new(),
            verify_certs: true,
            signature: String::new(),
            calendar: false,
            oauth_user_id: None,
        };
        let text = refusal(&account, "sales@work.test", "no right to send as it", true);
        for part in ["sales@work.test", "Choose me@work.test in From", "back in Drafts"] {
            assert!(text.contains(part), "{part:?} in {text:?}");
        }
        assert!(!refusal(&account, "ME@work.test", "mailbox full", false).contains("From"), "the account's own address names no alias");
    }
}
