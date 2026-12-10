//! `jolta-mcp`: connects an agent's stdio to the MCP server inside Jolta.app.
//! It sends the agent's token from `JOLTA_MCP_TOKEN` as a first line, then
//! copies bytes between the two and does nothing else, so it never reads or
//! changes the agent's messages. It never sees account secrets.

use std::path::PathBuf;
use std::process::ExitCode;

use tokio::io::{AsyncRead, AsyncWrite, AsyncWriteExt, stdin, stdout};

#[cfg(unix)]
const GROUP: &str = "RWQLHW7V7V.app.jolta";

/// The local IPC endpoint: a Unix socket in the app group container on macOS,
/// or a per-user named pipe on Windows.
fn socket_path() -> PathBuf {
    if let Some(p) = std::env::var_os("JOLTA_MCP_SOCKET") {
        return p.into();
    }
    #[cfg(windows)]
    {
        let user = std::env::var("USERNAME").unwrap_or_default();
        let clean: String = user.chars().filter(|c| c.is_ascii_alphanumeric() || *c == '-' || *c == '_').collect();
        if clean.is_empty() {
            PathBuf::from(r"\\.\pipe\jolta-mcp")
        } else {
            PathBuf::from(format!(r"\\.\pipe\jolta-mcp-{clean}"))
        }
    }
    #[cfg(not(windows))]
    {
        let home = std::env::var("HOME").unwrap_or_default();
        let home = home.split("/Library/Containers/").next().unwrap_or(&home).to_string();
        PathBuf::from(home).join("Library/Group Containers").join(GROUP).join("jolta.sock")
    }
}

#[cfg(unix)]
async fn connect(path: &std::path::Path) -> std::io::Result<impl AsyncRead + AsyncWrite + Unpin> {
    tokio::net::UnixStream::connect(path).await
}

#[cfg(windows)]
async fn connect(path: &std::path::Path) -> std::io::Result<impl AsyncRead + AsyncWrite + Unpin> {
    use tokio::net::windows::named_pipe::ClientOptions;
    const ERROR_PIPE_BUSY: i32 = 231;
    let s = path.to_string_lossy();
    let name = if s.starts_with(r"\\.\pipe\") {
        s.into_owned()
    } else {
        let leaf = path.file_name().and_then(|n| n.to_str()).unwrap_or("mcp");
        let clean: String = leaf.chars().map(|c| if c.is_ascii_alphanumeric() || c == '-' || c == '_' { c } else { '_' }).collect();
        format!(r"\\.\pipe\jolta-{clean}")
    };
    for _ in 0..20 {
        match ClientOptions::new().open(&name) {
            Ok(client) => return Ok(client),
            Err(e) if e.raw_os_error() == Some(ERROR_PIPE_BUSY) => {
                tokio::time::sleep(std::time::Duration::from_millis(50)).await;
            }
            Err(e) => return Err(e),
        }
    }
    ClientOptions::new().open(&name)
}

/// The line that tells Jolta which agent this is. Settings › Agents issues
/// tokens of URL-safe base64, which need no JSON escaping.
fn token_line() -> Result<Option<String>, String> {
    let Ok(token) = std::env::var("JOLTA_MCP_TOKEN") else { return Ok(None) };
    let token = token.trim();
    if token.is_empty() || !token.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'-' || b == b'_') {
        return Err("JOLTA_MCP_TOKEN isn't a token from Jolta. Copy it again from Settings › Agents.".into());
    }
    Ok(Some(format!("{{\"jsonrpc\":\"2.0\",\"method\":\"jolta/token\",\"params\":{{\"token\":\"{token}\"}}}}\n")))
}

#[tokio::main(flavor = "current_thread")]
async fn main() -> ExitCode {
    let token = match token_line() {
        Ok(t) => t,
        Err(e) => {
            eprintln!("jolta-mcp: {e}");
            return ExitCode::FAILURE;
        }
    };
    let path = socket_path();
    let stream = match connect(&path).await {
        Ok(s) => s,
        Err(e) => {
            eprintln!("jolta-mcp: Jolta is not running or its MCP server is off ({}: {e}). Open Jolta and try again.", path.display());
            return ExitCode::FAILURE;
        }
    };
    let (mut from_jolta, mut to_jolta) = tokio::io::split(stream);
    let upstream = async {
        if let Some(line) = &token {
            to_jolta.write_all(line.as_bytes()).await?;
        }
        tokio::io::copy(&mut stdin(), &mut to_jolta).await?;
        #[cfg(windows)]
        {
            // Windows named pipes do not support half-close; tell the server
            // stdin reached EOF so it flushes any pending replies and closes.
            to_jolta.write_all(b"\n{\"jsonrpc\":\"2.0\",\"method\":\"jolta/eof\"}\n").await?;
            to_jolta.flush().await?;
        }
        to_jolta.shutdown().await
    };
    let downstream = async {
        match tokio::io::copy(&mut from_jolta, &mut stdout()).await {
            Ok(_) => {}
            #[cfg(windows)]
            Err(e)
                if e.kind() == std::io::ErrorKind::BrokenPipe
                    || matches!(e.raw_os_error(), Some(109 | 233)) => {}
            Err(e) => return Err(e),
        }
        stdout().flush().await
    };
    match tokio::try_join!(upstream, downstream) {
        Ok(_) => ExitCode::SUCCESS,
        Err(e) => {
            eprintln!("jolta-mcp: {e}");
            ExitCode::FAILURE
        }
    }
}
