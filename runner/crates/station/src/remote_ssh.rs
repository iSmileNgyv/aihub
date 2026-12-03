//! A run-local MCP listener. The SSH identity and fixed target stay in the station process.
use std::{io::Write, path::PathBuf, process::Stdio, sync::Arc, time::Duration};

use axum::{
    Json, Router,
    extract::State,
    http::{HeaderMap, StatusCode},
    response::{IntoResponse, Response},
    routing::post,
};
use rand_core::{OsRng, RngCore};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{
    io::AsyncReadExt,
    net::TcpListener,
    process::Command,
    sync::{mpsc, oneshot},
    task::JoinHandle,
    time::timeout,
};
use zeroize::Zeroizing;

const LIMIT: usize = 65_536;

#[derive(Clone, Deserialize)]
pub(super) struct Target {
    host: String,
    port: u16,
    user: String,
    host_key: String,
}

pub(super) struct Request {
    pub id: String,
    pub tool: &'static str,
    pub input: Value,
    pub decision: oneshot::Sender<Reply>,
}

#[derive(Debug)]

pub(super) enum Reply {
    Permission(bool),
    Output(Result<Value, String>),
}

pub(super) struct Broker {
    pub url: String,
    pub token: String,
    pub requests: mpsc::Receiver<Request>,
    server: JoinHandle<()>,
    stop: tokio_util::sync::CancellationToken,
}

impl Drop for Broker {
    fn drop(&mut self) {
        self.stop.cancel();
        self.server.abort();
    }
}

struct Ssh {
    target: Target,
    identity: Zeroizing<String>,
    known_hosts: PathBuf,
    _files: tempfile::TempDir,
}

impl Ssh {
    fn new(target: Target, identity: &str) -> anyhow::Result<Self> {
        let directory = tempfile::tempdir()?;
        let known_hosts = directory.path().join("known_hosts");
        std::fs::write(&known_hosts, format!("aihub-target {}\n", target.host_key))?;
        Ok(Self {
            target,
            identity: Zeroizing::new(identity.trim().to_owned()),
            known_hosts,
            _files: directory,
        })
    }

    async fn run(&self, command: &str) -> anyhow::Result<Value> {
        // OpenSSH closes inherited descriptors above stderr. On Linux it can reopen
        // stdin as a seekable file. -n keeps the identity out of the SSH data channel.
        #[cfg(target_os = "linux")]
        let (identity, stdin) = {
            use std::io::{Seek, SeekFrom};
            let mut file = tempfile::tempfile_in(self._files.path())?;
            writeln!(file, "{}", self.identity.as_str())?;
            file.seek(SeekFrom::Start(0))?;
            ("/proc/self/fd/0", Stdio::from(file))
        };
        #[cfg(not(target_os = "linux"))]
        let mut identity_file = tempfile::NamedTempFile::new_in(self._files.path())?;
        #[cfg(not(target_os = "linux"))]
        let (identity, stdin) = {
            writeln!(identity_file, "{}", self.identity.as_str())?;
            (identity_file.path(), Stdio::null())
        };
        let mut child = Command::new("ssh")
            .args([
                "-F",
                "/dev/null",
                "-T",
                "-n",
                "-o",
                "BatchMode=yes",
                "-o",
                "IdentitiesOnly=yes",
                "-o",
                "IdentityAgent=none",
                "-o",
                "StrictHostKeyChecking=yes",
                "-o",
                "HostKeyAlias=aihub-target",
                "-o",
                "GlobalKnownHostsFile=/dev/null",
                "-o",
                "ConnectTimeout=10",
                "-o",
                "ClearAllForwardings=yes",
                "-o",
                "LogLevel=ERROR",
            ])
            .arg("-o")
            .arg(format!("UserKnownHostsFile={}", self.known_hosts.display()))
            .arg("-i")
            .arg(identity)
            .arg("-p")
            .arg(self.target.port.to_string())
            .arg("-l")
            .arg(&self.target.user)
            .arg("--")
            .arg(&self.target.host)
            .arg(command)
            .stdin(stdin)
            .stdout(Stdio::piped())
            .stderr(Stdio::piped())
            .kill_on_drop(true)
            .spawn()?;
        let mut stdout = child
            .stdout
            .take()
            .expect("piped stdout")
            .take((LIMIT + 1) as u64);
        let mut stderr = child
            .stderr
            .take()
            .expect("piped stderr")
            .take((LIMIT + 1) as u64);
        let mut output = Vec::new();
        let mut errors = Vec::new();
        let status = timeout(Duration::from_secs(60), async {
            tokio::try_join!(
                stdout.read_to_end(&mut output),
                stderr.read_to_end(&mut errors)
            )?;
            drop((stdout, stderr));
            child.wait().await
        })
        .await??;
        let truncated = output.len() > LIMIT || errors.len() > LIMIT;
        output.truncate(LIMIT);
        errors.truncate(LIMIT);
        Ok(json!({
            "exit_code": status.code(),
            "stdout": String::from_utf8_lossy(&output),
            "stderr": String::from_utf8_lossy(&errors),
            "truncated": truncated
        }))
    }
}

struct Run {
    ssh: Option<Ssh>,
    token: String,
    agent_mode: bool,
    requests: mpsc::Sender<Request>,
    stop: tokio_util::sync::CancellationToken,
}

impl Broker {
    pub async fn start(target: Target, identity: &str, agent_mode: bool) -> anyhow::Result<Self> {
        Self::listen(Some(Ssh::new(target, identity)?), agent_mode).await
    }

    pub async fn managed(agent_mode: bool) -> anyhow::Result<Self> {
        Self::listen(None, agent_mode).await
    }

    async fn listen(ssh: Option<Ssh>, agent_mode: bool) -> anyhow::Result<Self> {
        let token = random_id();
        let listener = TcpListener::bind("127.0.0.1:0").await?;
        let url = format!("http://{}/mcp", listener.local_addr()?);
        let (sender, requests) = mpsc::channel(16);
        let stop = tokio_util::sync::CancellationToken::new();
        let run = Run {
            ssh,
            token: format!("Bearer {token}"),
            agent_mode,
            requests: sender,
            stop: stop.clone(),
        };
        let router = Router::new()
            .route("/mcp", post(rpc))
            .with_state(Arc::new(run));
        let server = tokio::spawn(async move {
            let _ = axum::serve(listener, router).await;
        });
        Ok(Self {
            url,
            token,
            requests,
            server,
            stop,
        })
    }
}

fn random_id() -> String {
    let mut bytes = [0_u8; 32];
    OsRng.fill_bytes(&mut bytes);
    hex::encode(bytes)
}

async fn rpc(
    State(run): State<Arc<Run>>,
    headers: HeaderMap,
    Json(request): Json<Value>,
) -> Response {
    if headers
        .get("authorization")
        .and_then(|value| value.to_str().ok())
        != Some(run.token.as_str())
    {
        return StatusCode::UNAUTHORIZED.into_response();
    }
    let id = request.get("id").cloned().unwrap_or(Value::Null);
    if request.get("id").is_none() {
        return StatusCode::ACCEPTED.into_response();
    }
    let result = match request["method"].as_str() {
        Some("initialize") => {
            json!({"protocolVersion":"2025-03-26","capabilities":{"tools":{}},"serverInfo":{"name":"remote-server","version":"1"}})
        }
        Some("ping") => json!({}),
        Some("tools/list") if run.ssh.is_none() => json!({"tools":[
            {"name":"server_read_file","description":"Read a file on the managed VPS.","inputSchema":schema("path")},
            {"name":"server_write_file","description":"Write a file on the managed VPS.","inputSchema":{
                "type":"object","properties":{"path":{"type":"string"},"content":{"type":"string"}},"required":["path","content"],"additionalProperties":false
            }},
            {"name":"server_exec","description":"Run a shell command on the managed VPS, including Docker commands.","inputSchema":{
                "type":"object","properties":{"command":{"type":"string"},"timeout_s":{"type":"integer","minimum":1,"maximum":3600}},
                "required":["command"],"additionalProperties":false
            }}
        ]}),
        Some("tools/list") => json!({"tools":[
            {"name":"remote_read","description":"Read a file on the configured remote server.","inputSchema": schema("path")},
            {"name":"remote_exec","description":"Run a shell command on the configured remote server.","inputSchema": schema("command")}
        ]}),
        Some("tools/call") => {
            let result = tokio::select! {
                () = run.stop.cancelled() => Err("The agent run ended.".to_owned()),
                result = call(&run, &request["params"]) => result,
            };
            match result {
                Ok(value) => json!({"content":[{"type":"text","text":value.to_string()}]}),
                Err(error) => json!({"isError":true,"content":[{"type":"text","text":error}]}),
            }
        }
        _ => {
            return Json(
                json!({"jsonrpc":"2.0","id":id,"error":{"code":-32601,"message":"Unknown method"}}),
            )
            .into_response();
        }
    };
    Json(json!({"jsonrpc":"2.0","id":id,"result":result})).into_response()
}

fn schema(key: &str) -> Value {
    json!({"type":"object","properties":{(key):{"type":"string"}},"required":[key],"additionalProperties":false})
}

async fn call(run: &Run, params: &Value) -> Result<Value, String> {
    let args = &params["arguments"];
    let managed = run.ssh.is_none();
    let (tool, field, input_key) = match (managed, params["name"].as_str()) {
        (true, Some("server_read_file")) => ("server.read_file", "path", "file_path"),
        (true, Some("server_write_file")) if run.agent_mode => {
            ("server.write_file", "path", "file_path")
        }
        (true, Some("server_exec")) if run.agent_mode => ("server.exec", "command", "command"),
        (false, Some("remote_read")) => ("RemoteRead", "path", "file_path"),
        (false, Some("remote_exec")) if run.agent_mode => ("RemoteExec", "command", "command"),
        _ => return Err("This tool is unavailable in the current mode.".into()),
    };
    let value = args[field]
        .as_str()
        .filter(|value| {
            !value.trim().is_empty()
                && value.len() <= if managed { 32768 } else { 4096 }
                && !value.contains('\0')
        })
        .ok_or_else(|| format!("A valid {field} is required."))?;
    let mut input = json!({(input_key):value});
    if tool == "server.write_file" {
        input["content"] = args["content"]
            .as_str()
            .filter(|content| content.len() <= LIMIT)
            .ok_or("A valid content string is required.")?
            .into();
    }
    if tool == "server.exec"
        && let Some(seconds) = args.get("timeout_s")
    {
        if !seconds
            .as_u64()
            .is_some_and(|seconds| (1..=3600).contains(&seconds))
        {
            return Err("timeout_s must be between 1 and 3600.".into());
        }
        input["timeout_s"] = seconds.clone();
    }
    let (decision, answer) = oneshot::channel();
    run.requests
        .try_send(Request {
            id: random_id(),
            tool,
            input,
            decision,
        })
        .map_err(|_| "The remote permission queue is unavailable.".to_owned())?;
    let answer = answer
        .await
        .map_err(|_| "The remote permission queue is unavailable.")?;
    let Some(ssh) = &run.ssh else {
        return match answer {
            Reply::Output(result) => result,
            Reply::Permission(_) => Err("The managed VPS call was denied.".into()),
        };
    };
    if !matches!(answer, Reply::Permission(true)) {
        return Err("The remote SSH call was denied.".into());
    }
    let command = if tool == "RemoteRead" {
        format!(
            "test -f {} && head -c {} -- {}",
            quote(value),
            LIMIT,
            quote(value)
        )
    } else {
        value.to_owned()
    };
    ssh.run(&command)
        .await
        .map_err(|_| "The remote SSH call failed or timed out.".into())
}

fn quote(value: &str) -> String {
    format!("'{}'", value.replace('\'', "'\"'\"'"))
}

#[cfg(test)]
mod tests {
    use super::*;

    async fn call_fixture(broker: &Broker, name: &str, args: Value) -> Value {
        reqwest::Client::new()
            .post(&broker.url)
            .bearer_auth(&broker.token)
            .header("content-type", "application/json")
            .body(json!({"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":name,"arguments":args}}).to_string())
            .send()
            .await
            .expect("MCP response")
            .error_for_status()
            .expect("successful MCP transport")
            .text()
            .await
            .map(|text| serde_json::from_str(&text).expect("JSON response"))
            .expect("response body")
    }

    fn target(host_key: String, port: u16) -> Target {
        Target {
            host: "127.0.0.1".into(),
            port,
            user: "fixture".into(),
            host_key,
        }
    }

    #[tokio::test]
    async fn read_only_mode_and_policy_can_deny_without_opening_ssh() {
        let mut broker = Broker::start(target("fixture".into(), 1), "not a key", false)
            .await
            .unwrap();
        let exec = call_fixture(&broker, "remote_exec", json!({"command":"true"})).await;
        assert_eq!(exec["result"]["isError"], true);
        let Broker {
            url,
            token,
            requests,
            ..
        } = &mut broker;
        let url = url.clone();
        let token = token.clone();
        let request = reqwest::Client::new().post(url).bearer_auth(token)
            .header("content-type", "application/json")
            .body(json!({"id":2,"method":"tools/call","params":{"name":"remote_read","arguments":{"path":"/fixture/readme"}}}).to_string());
        let (response, ()) = tokio::join!(request.send(), async {
            let pending = requests.recv().await.expect("permission request");
            assert_eq!(pending.tool, "RemoteRead");
            assert_eq!(pending.input["file_path"], "/fixture/readme");
            pending.decision.send(Reply::Permission(false)).unwrap();
        });
        assert!(response.unwrap().text().await.unwrap().contains("denied"));
    }

    #[tokio::test]
    async fn managed_mcp_relays_a_signed_command_to_hand_station() {
        use crate::{StationMode, registry_for};
        use mock_hub::{Hub, Notice, TOKEN};
        use runner_sdk::{
            Runner, enroll,
            protocol::{Assignment, JobRef, Message, Status},
        };
        use tokio_util::sync::CancellationToken;

        let dir = tempfile::tempdir().unwrap();
        let state = dir.path().join("state");
        let workspaces = dir.path().join("workspaces");
        std::fs::create_dir_all(workspaces.join("main")).unwrap();
        let mode = StationMode::Hand;
        let registry = registry_for(&workspaces, mode).unwrap();
        assert!(
            registry
                .capabilities()
                .iter()
                .any(|tool| tool == "docker.ps")
        );
        assert!(
            !registry
                .capabilities()
                .iter()
                .any(|tool| tool.starts_with("agent."))
        );
        let mut hub = Hub::start().await.unwrap();
        enroll(
            &state,
            hub.url.clone(),
            Zeroizing::new(TOKEN.into()),
            mode.kind(),
            "test",
            registry.capabilities(),
        )
        .await
        .unwrap();
        let stop = CancellationToken::new();
        let runner = Runner::open(&state, "test", registry).unwrap();
        let station = tokio::spawn(runner.run(stop.clone()));
        assert!(matches!(hub.next().await.unwrap(), Notice::Authenticated));

        let mut broker = Broker::managed(true).await.unwrap();
        let url = broker.url.clone();
        let token = broker.token.clone();
        let request = reqwest::Client::new()
            .post(url)
            .bearer_auth(token)
            .header("content-type", "application/json")
            .body(
                json!({"jsonrpc":"2.0","id":1,"method":"tools/call","params":{
                    "name":"server_exec","arguments":{"command":"printf guest-result"}
                }})
                .to_string(),
            );
        let (response, ()) = tokio::join!(request.send(), async {
            let pending = broker.requests.recv().await.unwrap();
            assert_eq!(pending.tool, "server.exec");
            let mut assignment = Assignment {
                job: JobRef {
                    job_id: "job_00000000000000000000000001".into(),
                    attempt: 1,
                },
                task_id: "task_00000000000000000000000001".into(),
                tool: "exec.run".into(),
                input:
                    json!({"worktree_id":"main","command":pending.input["command"],"timeout_s":10})
                        .as_object()
                        .unwrap()
                        .clone(),
                checkpoint: None,
                deadline: (chrono::Utc::now() + chrono::Duration::seconds(30)).to_rfc3339(),
                interactive: false,
                secrets: Default::default(),
                limits: None,
                sig: String::new(),
            };
            hub.sign(&mut assignment).unwrap();
            hub.send(Message::JobAssign(Box::new(assignment)))
                .await
                .unwrap();
            loop {
                if let Notice::Received { message, .. } = hub.next().await.unwrap()
                    && let Message::JobResult {
                        status,
                        output,
                        error,
                        ..
                    } = *message
                {
                    assert!(matches!(status, Status::Succeeded), "{error:?}");
                    pending
                        .decision
                        .send(Reply::Output(Ok(Value::Object(output.unwrap()))))
                        .unwrap();
                    break;
                }
            }
        });
        let body: Value = serde_json::from_str(&response.unwrap().text().await.unwrap()).unwrap();
        let output: Value =
            serde_json::from_str(body["result"]["content"][0]["text"].as_str().unwrap()).unwrap();
        assert!(output["stdout_tail"].to_string().contains("guest-result"));
        let read_only = Broker::managed(false).await.unwrap();
        let denied = call_fixture(
            &read_only,
            "server_write_file",
            json!({"path":"x","content":""}),
        )
        .await;
        assert_eq!(denied["result"]["isError"], true);
        stop.cancel();
        station.await.unwrap().unwrap();
    }

    #[tokio::test]
    #[ignore = "requires a local SSH container and temporary fixture keys"]
    async fn container_read_exec_and_host_key_pinning() {
        let port = std::env::var("AIHUB_TEST_SSH_PORT")
            .unwrap()
            .parse()
            .unwrap();
        let host_key = std::env::var("AIHUB_TEST_SSH_HOST_KEY").unwrap();
        let identity =
            std::fs::read_to_string(std::env::var("AIHUB_TEST_SSH_IDENTITY_FILE").unwrap())
                .unwrap();
        let mut broker = Broker::start(target(host_key, port), &identity, true)
            .await
            .unwrap();
        for (tool, args, expected) in [
            (
                "remote_exec",
                json!({"command":"printf station-exec"}),
                "station-exec",
            ),
            (
                "remote_read",
                json!({"path":"/fixture/readme"}),
                "station fixture\n",
            ),
            (
                "remote_read",
                json!({"path":"/fixture/readme'; printf unsafe; #"}),
                "",
            ),
        ] {
            let request = reqwest::Client::new()
                .post(&broker.url)
                .bearer_auth(&broker.token)
                .header("content-type", "application/json")
                .body(
                    json!({"id":1,"method":"tools/call","params":{"name":tool,"arguments":args}})
                        .to_string(),
                );
            let (response, ()) = tokio::join!(request.send(), async {
                broker
                    .requests
                    .recv()
                    .await
                    .unwrap()
                    .decision
                    .send(Reply::Permission(true))
                    .unwrap();
            });
            let response: Value =
                serde_json::from_str(&response.unwrap().text().await.unwrap()).unwrap();
            let output: Value =
                serde_json::from_str(response["result"]["content"][0]["text"].as_str().unwrap())
                    .unwrap();
            assert_eq!(output["stdout"], expected);
            assert_eq!(output["exit_code"], if expected.is_empty() { 1 } else { 0 });
        }
        let wrong = Ssh::new(
            target(
                "ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA"
                    .into(),
                port,
            ),
            &identity,
        )
        .unwrap();
        assert_eq!(wrong.run("true").await.unwrap()["exit_code"], 255);
    }
}
