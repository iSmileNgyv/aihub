//! Broker the managed Codex MCP command tool through the hub's existing approval protocol.
use std::{
    io,
    os::unix::fs::PermissionsExt,
    path::{Path, PathBuf},
    process::Stdio,
    time::Duration,
};

use rand_core::{OsRng, RngCore};
use runner_sdk::protocol::Object;
use serde::Deserialize;
use serde_json::{Value, json};
use tempfile::TempDir;
use tokio::{
    io::{
        AsyncBufRead, AsyncBufReadExt, AsyncRead, AsyncReadExt, AsyncWrite, AsyncWriteExt,
        BufReader,
    },
    net::{UnixListener, UnixStream},
    process::Command,
    task::JoinSet,
    time::timeout,
};

use crate::agent::Group;

const SOCKET_ENV: &str = "AIHUB_CODEX_COMMAND_SOCKET";
const TOKEN_ENV: &str = "AIHUB_CODEX_COMMAND_TOKEN";
const MAX_LINE: usize = 128 * 1024;
const MAX_OUTPUT: usize = 8 * 1024;

#[derive(Deserialize)]
struct Invocation {
    token: String,
    argv: Vec<String>,
}

struct Pending {
    id: String,
    argv: Vec<String>,
    socket: UnixStream,
}

pub(super) struct Broker {
    dir: TempDir,
    listener: UnixListener,
    token: String,
    next_id: u64,
    pending: Option<Pending>,
    running: JoinSet<(String, CommandResult)>,
    sandbox: Sandbox,
}

impl Broker {
    pub fn new(codex: &Path, worktree: &Path, read_only: bool) -> io::Result<Self> {
        let dir = tempfile::Builder::new()
            .prefix("ah-codex-")
            .permissions(std::fs::Permissions::from_mode(0o700))
            .tempdir_in("/tmp")?;
        let listener = UnixListener::bind(dir.path().join("cmd.sock"))?;
        let mut random = [0u8; 32];
        OsRng
            .try_fill_bytes(&mut random)
            .map_err(|error| io::Error::other(error.to_string()))?;
        Ok(Self {
            sandbox: Sandbox {
                binary: codex.to_owned(),
                worktree: worktree.to_owned(),
                configuration: dir.path().to_owned(),
                read_only,
            },
            dir,
            listener,
            token: hex::encode(random),
            next_id: 0,
            pending: None,
            running: JoinSet::new(),
        })
    }

    pub fn configure(
        &self,
        arguments: &mut Vec<String>,
        environment: &mut std::collections::BTreeMap<String, String>,
        timeout_s: u64,
    ) -> io::Result<()> {
        let executable = std::env::current_exe()?;
        let server = format!(
            "mcp_servers.aihub_command={{command={}, args=[\"codex-command-proxy\"], env_vars=[\"{SOCKET_ENV}\",\"{TOKEN_ENV}\"], required=true, tool_timeout_sec={timeout_s}}}",
            json!(executable.to_string_lossy())
        );
        let position = arguments
            .iter()
            .position(|argument| argument == "resume")
            .unwrap_or(arguments.len() - 1);
        arguments.splice(position..position, ["-c".to_owned(), server]);
        environment.insert(
            SOCKET_ENV.into(),
            self.dir
                .path()
                .join("cmd.sock")
                .to_string_lossy()
                .into_owned(),
        );
        environment.insert(TOKEN_ENV.into(), self.token.clone());
        Ok(())
    }

    pub async fn accept(&self) -> io::Result<UnixStream> {
        self.listener.accept().await.map(|(socket, _)| socket)
    }

    pub async fn request(&mut self, socket: UnixStream) -> Option<(String, String)> {
        let mut reader = BufReader::new(socket);
        let incoming = timeout(Duration::from_secs(2), line(&mut reader))
            .await
            .ok()??;
        let request = serde_json::from_str::<Invocation>(&incoming).ok()?;
        let mut socket = reader.into_inner();
        if request.token != self.token || !valid_argv(&request.argv) {
            let _ = respond(&mut socket, &tool_error("Invalid command request.")).await;
            return None;
        }
        if self.pending.is_some() || !self.running.is_empty() {
            let _ = respond(&mut socket, &tool_error("Run only one command at a time.")).await;
            return None;
        }
        self.next_id += 1;
        let id = format!("codex-command-{}", self.next_id);
        let display = display_command(&request.argv);
        self.pending = Some(Pending {
            id: id.clone(),
            argv: request.argv,
            socket,
        });
        Some((id, display))
    }

    pub async fn decision(&mut self, input: &Object) -> Option<(String, String)> {
        let pending = self.pending.as_ref()?;
        if input.get("type")?.as_str()? != "permission_decision"
            || input.get("request_id")?.as_str()? != pending.id
        {
            return None;
        }
        let mut pending = self.pending.take()?;
        let mut probe = [0];
        // Only a live peer waiting for a decision may receive execution.
        if !matches!(pending.socket.try_read(&mut probe), Err(error) if error.kind() == io::ErrorKind::WouldBlock)
        {
            return None;
        }
        if input.get("decision").and_then(Value::as_str) != Some("allow") {
            let reason = input
                .get("reason")
                .and_then(Value::as_str)
                .unwrap_or("Denied by the project permission rules.");
            let _ = respond(&mut pending.socket, &tool_error(reason)).await;
            return None;
        }
        let id = pending.id.clone();
        let display = display_command(&pending.argv);
        let sandbox = self.sandbox.clone();
        self.running.spawn(async move {
            let result = sandbox
                .run(&pending.argv)
                .await
                .unwrap_or_else(|_| CommandResult {
                    exit_code: -1,
                    output: "Could not execute the command in the station sandbox.".into(),
                });
            let _ = respond(&mut pending.socket, &result.mcp()).await;
            (pending.id, result)
        });
        Some((id, display))
    }

    pub fn try_result(&mut self) -> Option<(String, CommandResult)> {
        self.running.try_join_next()?.ok()
    }
}

fn valid_argv(argv: &[String]) -> bool {
    let Some(program) = argv.first() else {
        return false;
    };
    !program.starts_with('-')
        && !program.is_empty()
        && program
            .bytes()
            .all(|b| b.is_ascii_alphanumeric() || b"._+-".contains(&b))
        && !matches!(program.as_str(), "." | "..")
        && argv.iter().all(|arg| !arg.chars().any(char::is_control))
        && display_command(argv).len() <= 8192
}

fn display_command(argv: &[String]) -> String {
    argv.iter()
        .map(|arg| {
            if !arg.is_empty()
                && arg
                    .bytes()
                    .all(|b| b.is_ascii_alphanumeric() || b"._/+=,@%:-".contains(&b))
            {
                arg.clone()
            } else {
                format!("'{}'", arg.replace('\'', "'\\''"))
            }
        })
        .collect::<Vec<_>>()
        .join(" ")
}

#[derive(Clone)]
struct Sandbox {
    binary: PathBuf,
    worktree: PathBuf,
    configuration: PathBuf,
    read_only: bool,
}

pub(super) struct CommandResult {
    pub exit_code: i32,
    pub output: String,
}

impl CommandResult {
    fn mcp(&self) -> Value {
        json!({"isError": self.exit_code != 0, "content": [
            {"type":"text","text":format!("Exit code {}\n{}", self.exit_code, self.output)}
        ]})
    }
}

impl Sandbox {
    async fn run(&self, argv: &[String]) -> io::Result<CommandResult> {
        let access = if self.read_only { "read" } else { "write" };
        let profile = format!(
            "permissions.aihub.filesystem={{\":minimal\"=\"read\",\"/opt/homebrew\"=\"read\",\":workspace_roots\"={{\".\"=\"{access}\"}},\":tmpdir\"=\"deny\",\":slash_tmp\"=\"deny\"}}"
        );
        let mut command = Command::new(&self.binary);
        let mut child = command
            .args(["sandbox", "-C"])
            .arg(&self.worktree)
            .args([
                "-c",
                &profile,
                "-c",
                "permissions.aihub.network.enabled=false",
                "-P",
                "aihub",
                "--",
            ])
            .args(argv)
            .current_dir(&self.worktree)
            .env_clear()
            .env(
                "PATH",
                std::env::var_os("PATH").unwrap_or_else(|| "/usr/bin:/bin".into()),
            )
            .env("HOME", &self.configuration)
            .env("CODEX_HOME", &self.configuration)
            .stdin(Stdio::null())
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .process_group(0)
            .kill_on_drop(true)
            .spawn()?;
        let _group =
            Group::for_child(&child).ok_or_else(|| io::Error::other("Missing command PID"))?;
        let stdout = child
            .stdout
            .take()
            .ok_or_else(|| io::Error::other("Missing stdout"))?;
        let stderr = child
            .stderr
            .take()
            .ok_or_else(|| io::Error::other("Missing stderr"))?;
        let (status, stdout, stderr) =
            tokio::try_join!(child.wait(), bounded_output(stdout), bounded_output(stderr))?;
        let output = if stderr.is_empty() {
            stdout
        } else {
            format!("{stdout}\n{stderr}")
        };
        Ok(CommandResult {
            exit_code: status.code().unwrap_or(-1),
            output,
        })
    }
}

async fn bounded_output(mut reader: impl AsyncRead + Unpin) -> io::Result<String> {
    let mut saved = Vec::new();
    let mut buffer = [0u8; 4096];
    loop {
        let n = reader.read(&mut buffer).await?;
        if n == 0 {
            break;
        }
        saved.extend_from_slice(&buffer[..n.min(MAX_OUTPUT + 1 - saved.len())]);
    }
    let clipped = saved.len() > MAX_OUTPUT;
    saved.truncate(MAX_OUTPUT);
    let mut output = String::from_utf8_lossy(&saved).into_owned();
    if clipped {
        output.push_str("\n[output truncated]");
    }
    Ok(output)
}

fn tool_error(reason: &str) -> Value {
    json!({"isError":true,"content":[{"type":"text","text":reason}]})
}

async fn line(reader: &mut (impl AsyncBufRead + Unpin)) -> Option<String> {
    let mut text = String::new();
    reader
        .take((MAX_LINE + 1) as u64)
        .read_line(&mut text)
        .await
        .ok()?;
    (text.len() <= MAX_LINE && text.ends_with('\n')).then_some(text)
}

async fn respond(writer: &mut (impl AsyncWrite + Unpin), value: &Value) -> io::Result<()> {
    writer.write_all(format!("{value}\n").as_bytes()).await?;
    writer.flush().await
}

async fn forward(arguments: &Value) -> Option<Value> {
    let socket = std::env::var_os(SOCKET_ENV)?;
    let token = std::env::var(TOKEN_ENV).ok()?;
    let argv = serde_json::from_value::<Vec<String>>(arguments.get("argv")?.clone()).ok()?;
    if !valid_argv(&argv) {
        return Some(tool_error(
            "Pass a program name followed by its arguments, without shell syntax.",
        ));
    }
    let mut stream = UnixStream::connect(socket).await.ok()?;
    respond(&mut stream, &json!({"token":token,"argv":argv}))
        .await
        .ok()?;
    let result = line(&mut BufReader::new(stream)).await?;
    serde_json::from_str(&result).ok()
}

/// Stdio MCP facade. It owns no command execution and cannot approve a request.
#[doc(hidden)]
pub async fn proxy() -> io::Result<()> {
    let mut input = BufReader::new(tokio::io::stdin());
    let mut output = tokio::io::stdout();
    while let Some(message) = line(&mut input).await {
        let Ok(message) = serde_json::from_str::<Value>(&message) else {
            continue;
        };
        let Some(id) = message.get("id") else {
            continue;
        };
        let result = match message["method"].as_str() {
            Some("initialize") => json!({
                "protocolVersion":message["params"]["protocolVersion"].as_str().unwrap_or("2024-11-05"),
                "capabilities":{"tools":{}},
                "serverInfo":{"name":"aihub-command","version":"1.0.0"}
            }),
            Some("ping") => json!({}),
            Some("tools/list") => json!({"tools":[{
                "name":"run",
                "description":"Run a command in the current project after AI Hub checks its permission. Give the executable name and each argument separately. No shell expansion, pipelines or redirection.",
                "inputSchema":{"type":"object","properties":{"argv":{"type":"array","items":{"type":"string"},"minItems":1}},"required":["argv"],"additionalProperties":false}
            }]}),
            Some("tools/call") if message["params"]["name"] == "run" => {
                forward(&message["params"]["arguments"])
                    .await
                    .unwrap_or_else(|| {
                        tool_error(
                            "The AI Hub command broker is unavailable. No command was authorized.",
                        )
                    })
            }
            _ => {
                respond(&mut output, &json!({"jsonrpc":"2.0","id":id,"error":{"code":-32601,"message":"Method not found"}})).await?;
                continue;
            }
        };
        respond(
            &mut output,
            &json!({"jsonrpc":"2.0","id":id,"result":result}),
        )
        .await?;
    }
    Ok(())
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn displays_arguments_without_shell_ambiguity_and_rejects_unconfined_program_names() {
        let argv = ["printf", "%s", "test; other", "a'b"].map(str::to_owned);
        assert!(valid_argv(&argv));
        assert_eq!(display_command(&argv), "printf %s 'test; other' 'a'\\''b'");
        assert!(!valid_argv(&["/bin/sh".into()]));
        assert!(!valid_argv(&["echo".into(), "first\nsecond".into()]));
    }
}
