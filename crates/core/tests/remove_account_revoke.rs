//! Removing a Google account revokes Jolta's grant at Google. When that
//! can't happen, the user hears so, because the confirmation said it would.

use std::sync::{Arc, Mutex};
use std::time::{Duration, Instant};

use jolta_core::engine::{Engine, Event, Sink};
use jolta_core::store::{NewAccount, insert_account};
use jolta_core::{AccountKind, Jolta};

#[test]
fn removing_a_google_account_without_a_readable_token_says_access_was_not_revoked() {
    jolta_core::secrets::use_memory_store();
    let dir = std::env::temp_dir().join(format!("jolta-remove-revoke-{}", std::process::id()));
    let _ = std::fs::remove_dir_all(&dir);
    let events: Arc<Mutex<Vec<Event>>> = Arc::default();
    let seen = events.clone();
    let sink: Sink = Arc::new(move |e| seen.lock().unwrap().push(e));
    let runtime = tokio::runtime::Runtime::new().unwrap();
    let jolta = Jolta::open(&dir).unwrap();
    let account = jolta
        .store
        .write(|tx| {
            insert_account(tx, &NewAccount {
                kind: AccountKind::Gmail,
                address: "google-test@test.invalid".into(),
                display_name: String::new(),
                username: "google-test@test.invalid".into(),
                imap_host: "imap.gmail.com".into(),
                imap_port: 993,
                smtp_host: "smtp.gmail.com".into(),
                smtp_port: 465,
            })
        })
        .unwrap();
    let engine = Engine::start(jolta, sink, runtime.handle().clone()).unwrap();

    let _ = engine.remove_account(account.id);

    let deadline = Instant::now() + Duration::from_secs(5);
    let told = loop {
        let found = events.lock().unwrap().iter().find_map(|e| match e {
            Event::RevokeFailed { address, .. } => Some(address.clone()),
            _ => None,
        });
        if found.is_some() || Instant::now() > deadline {
            break found;
        }
        std::thread::sleep(Duration::from_millis(50));
    };
    assert_eq!(told.as_deref(), Some("google-test@test.invalid"), "the user must hear that Google still lists Jolta's access");
    drop(engine);
    drop(runtime);
    let _ = std::fs::remove_dir_all(&dir);
}
