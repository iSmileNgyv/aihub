//! `agent.cli` and `agent.revert`: run a coding-agent CLI non-interactively inside a project worktree.
//!
//! Credentials reach the CLI only through `secret_env` (job secrets -> environment); without them the CLI uses the
//! account that is logged in for the station's OS user. Permission questions of the CLI are relayed to the hub as
//! `agent` events (`step: permission_request`) and answered by `job.input {type: permission_decision}`.
//! Changes are measured with temporary git trees (no commit, no ref, the real index is untouched).

use std::{
    collections::{BTreeMap, HashMap},
    path::{Path, PathBuf},
    process::Stdio,
    sync::Arc,
    time::Duration,
};

use async_trait::async_trait;
use cap_std::fs::Dir;
use nix::{
    sys::signal::{Signal, killpg},
    unistd::Pid,
};
use runner_sdk::{
    JobContext, Tool,
    protocol::{AgentEvent, AgentStep, Event, JobError, Object},
};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{
    io::{AsyncBufReadExt, AsyncReadExt, AsyncWriteExt, BufReader},
    process::{Child, ChildStdin, Command},
    time::timeout,
};

use super::{
    agent_engines::{
        Engine, Finish, Launch, McpServer, Mode, Out, Settings, add_mcp, codex_stream_launch,
        is_edit, is_read_only, launch, mcp_valid, parse,
    },
    codex_command, codex_session, codex_stream, decode, encode,
    files::{relative, worktree},
    remote_ssh,
};

const PASS_ENV: [&str; 14] = [
    "PATH",
    "HOME",
    "USER",
    "LOGNAME",
    "LANG",
    "LC_ALL",
    "TMPDIR",
    "SHELL",
    "XDG_CONFIG_HOME",
    "XDG_DATA_HOME",
    "XDG_CACHE_HOME",
    "CODEX_HOME",
    "CLAUDE_CONFIG_DIR",
    "SSL_CERT_FILE",
];
const FILE_DIFF_BYTES: usize = 100_000;
const TOTAL_DIFF_BYTES: usize = 1_000_000;
const DEFAULT_TIMEOUT_S: u64 = 3600;

const CODEX_AUTH_JSON_ENV: &str = "AIHUB_CODEX_AUTH_JSON";

pub(super) struct AgentCli {
    root: Arc<Dir>,
    base: PathBuf,
}

pub(super) struct AgentRevert {
    root: Arc<Dir>,
    base: PathBuf,
}

struct AgentChanges {
    root: Arc<Dir>,
    base: PathBuf,
}

pub(super) fn register(
    registry: &mut runner_sdk::Registry,
    root: &Arc<Dir>,
    base: &Path,
) -> anyhow::Result<()> {
    let base = std::fs::canonicalize(base)?;
    registry.register(AgentCli {
        root: root.clone(),
        base: base.clone(),
    })?;
    registry.register(AgentRevert {
        root: root.clone(),
        base: base.clone(),
    })?;
    registry.register(AgentChanges {
        root: root.clone(),
        base,
    })
}

#[derive(Deserialize)]
struct Input {
    worktree_id: String,
    app: Option<String>,
    engine: Engine,
    model: Option<String>,
    effort: Option<String>,
    prompt: String,
    #[serde(default)]
    mode: Mode,
    #[serde(default)]
    context_files: Vec<String>,
    session: Option<String>,
    session_scope: Option<String>,
    max_turns: Option<u32>,
    /// Environment variable name -> job secret name.
    #[serde(default)]
    secret_env: BTreeMap<String, String>,
    #[serde(default)]
    sandbox_read_only: bool,
    #[serde(default)]
    ask_commands: bool,
    timeout_s: Option<u64>,
    /// MCP servers added by the hub or by plugins.
    #[serde(default)]
    mcp_servers: Vec<McpInput>,
    /// Tree of an earlier run of the same task: changes are measured against it (cumulative diff).
    baseline_tree: Option<String>,
    #[serde(default)]
    require_change_tracking: bool,
    #[serde(default)]
    restrict_workspace: bool,
    remote_server: Option<remote_ssh::Target>,
    #[serde(default)]
    managed_vps: bool,
}

#[derive(Deserialize)]
struct McpInput {
    key: String,
    url: String,
    /// Header name -> job secret name that holds its value.
    #[serde(default)]
    headers: BTreeMap<String, String>,
    #[serde(default)]
    run_scoped: bool,
}

fn invalid(message: &str) -> JobError {
    JobError::new("invalid_input", message)
}

fn cwd_of(root: &Dir, base: &Path, id: &str, app: Option<&str>) -> Result<PathBuf, JobError> {
    worktree(root, id)?;
    let mut path = base.join(id);
    if let Some(app) = app {
        path = path.join(relative(app, true)?);
    }
    Ok(path)
}

fn find_binary(engine: Engine) -> Result<PathBuf, JobError> {
    let (name, variable) = engine.binary();
    if let Some(path) = std::env::var_os(variable) {
        return Ok(PathBuf::from(path));
    }
    std::env::var_os("PATH")
        .and_then(|paths| {
            std::env::split_paths(&paths)
                .map(|dir| dir.join(name))
                .find(|path| path.is_file())
        })
        .ok_or_else(|| {
            JobError::new(
                "engine_unavailable",
                format!("The {name} CLI is not installed on this station"),
            )
        })
}

#[async_trait]
impl Tool for AgentCli {
    fn name(&self) -> &'static str {
        "agent.cli"
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        let input: Input = decode(input)?;
        if input.prompt.trim().is_empty() {
            return Err(invalid("prompt is required"));
        }
        let cwd = cwd_of(
            &self.root,
            &self.base,
            &input.worktree_id,
            input.app.as_deref(),
        )?;
        let program = find_binary(input.engine)?;
        let mut prompt = input.prompt.clone();
        if !input.context_files.is_empty() {
            let files: Vec<&str> = input.context_files.iter().map(String::as_str).collect();
            for file in &files {
                relative(file, false)?;
            }
            prompt = format!("Relevant files: {}\n\n{prompt}", files.join(", "));
        }
        let settings = Settings {
            model: input.model.as_deref(),
            effort: input.effort.as_deref(),
            mode: input.mode,
            session: input.session.as_deref(),
            max_turns: input.max_turns,
            sandbox_read_only: input.sandbox_read_only,
            ask_commands: input.ask_commands,
            restrict_workspace: input.restrict_workspace,
        };
        let cwd_text = cwd.to_string_lossy().into_owned();
        let mut env: BTreeMap<String, String> = BTreeMap::new();
        for (variable, secret) in &input.secret_env {
            let value = context
                .secret(secret)
                .ok_or_else(|| invalid(&format!("Secret {secret} was not provided")))?;
            env.insert(variable.clone(), value.to_owned());
        }
        let mut servers = Vec::new();
        let mut agy_scoped = Vec::new();
        for (index, server) in input.mcp_servers.iter().enumerate() {
            if !mcp_valid(&server.key, &server.url) {
                return Err(invalid("A plugin MCP server has an invalid key or URL"));
            }
            let mut headers = Vec::new();
            for (position, (name, secret)) in server.headers.iter().enumerate() {
                if name.is_empty() || name.chars().any(|c| c.is_control() || c == ':') {
                    return Err(invalid("A plugin MCP header name is invalid"));
                }
                let value = context
                    .secret(secret)
                    .ok_or_else(|| invalid(&format!("Secret {secret} was not provided")))?
                    .to_owned();
                if input.engine == Engine::Gemini {
                    headers.push((name.clone(), value));
                } else {
                    let variable = format!("AIHUB_MCP_{index}_{position}");
                    env.insert(variable.clone(), value);
                    headers.push((name.clone(), variable));
                }
            }
            let target = if input.engine == Engine::Gemini && server.run_scoped {
                &mut agy_scoped
            } else {
                &mut servers
            };
            target.push(McpServer {
                key: server.key.clone(),
                url: server.url.clone(),
                headers,
            });
        }
        let ssh = if let Some(target) = input.remote_server.as_ref() {
            let identity = context
                .secret("remote_ssh_identity")
                .ok_or_else(|| invalid("Remote SSH identity is missing"))?;
            let broker =
                remote_ssh::Broker::start(target.clone(), identity, input.mode == Mode::Agent)
                    .await
                    .map_err(|_| {
                        JobError::new("remote_ssh_unavailable", "Remote SSH tool could not start")
                    })?;
            Some(broker)
        } else {
            None
        };
        let managed = if input.managed_vps {
            Some(
                remote_ssh::Broker::managed(input.mode == Mode::Agent)
                    .await
                    .map_err(|_| {
                        JobError::new("vps_unavailable", "Managed VPS tools could not start")
                    })?,
            )
        } else {
            None
        };
        for (broker, key, variable) in [
            (ssh.as_ref(), "remote_server", "AIHUB_REMOTE_MCP_AUTH"),
            (managed.as_ref(), "server", "AIHUB_VPS_MCP_AUTH"),
        ] {
            let Some(broker) = broker else { continue };
            let value = format!("Bearer {}", broker.token);
            let header = if input.engine == Engine::Gemini {
                value
            } else {
                env.insert(variable.to_owned(), value);
                variable.to_owned()
            };
            let server = McpServer {
                key: key.to_owned(),
                url: broker.url.clone(),
                headers: vec![("Authorization".to_owned(), header)],
            };
            if input.engine == Engine::Gemini {
                agy_scoped.push(server);
            } else {
                servers.push(server);
            }
        }
        let auth = env.remove(CODEX_AUTH_JSON_ENV);
        let home = if input.engine == Engine::Codex
            && (auth.is_some() || env.contains_key("OPENAI_API_KEY"))
        {
            let store = self.base.with_extension("codex-sessions");
            let home = codex_session::Home::new(
                auth.as_deref(),
                &store,
                input.session_scope.as_deref(),
                input.session.as_deref(),
            )
            .map_err(|error| JobError::new("codex_session_unavailable", error.to_string()))?;
            env.insert(
                "CODEX_HOME".to_owned(),
                home.path().to_string_lossy().into_owned(),
            );
            Some(home)
        } else {
            None
        };
        // The streaming server reads user configuration, so use it with the isolated job home only.
        let mut launch = if home.is_some() {
            codex_stream_launch(&settings)
        } else {
            launch(input.engine, &prompt, &cwd_text, &settings)
        };
        add_mcp(input.engine, &mut launch.args, &servers);
        let chrono = cwd.join(".vcs").is_dir() && !cwd.join(".git").exists();
        let baseline = if chrono {
            super::vcs::chrono_head(&cwd).await
        } else {
            let mut previous = None;
            if let Some(tree) = input.baseline_tree.as_deref()
                && is_tree_id(tree)
                && git(&cwd, None, &["cat-file", "-e", tree]).await.is_some()
            {
                previous = Some(tree);
            }
            match super::vcs::tracked_agent_baseline(&cwd, previous).await? {
                Some(tree) => Some(tree),
                None if previous.is_some() => previous.map(str::to_owned),
                None => git_snapshot(&cwd).await,
            }
        };
        if input.require_change_tracking && baseline.is_none() {
            return Err(JobError::new(
                "tracking_unavailable",
                "The task baseline could not be recorded",
            ));
        }
        let timeout_s = input
            .timeout_s
            .unwrap_or(DEFAULT_TIMEOUT_S)
            .clamp(1, 86_400);
        let agy_scope = agy_workspace_mcp(&agy_scoped, &mut launch.args)?;
        let agy_servers = if input.engine == Engine::Gemini {
            agy_register(&program, &env, &servers).await?
        } else {
            Vec::new()
        };
        let outcome = supervise(
            &input,
            (&program, &prompt),
            launch,
            &cwd,
            env.clone(),
            timeout_s,
            (context, [ssh, managed]),
        )
        .await;
        agy_unregister(&program, &env, &agy_servers).await;
        drop(agy_scope);
        let outcome = outcome?;
        if let (Some(home), Some(session)) = (&home, &outcome.session) {
            home.save(session)
                .map_err(|error| JobError::new("codex_session_unavailable", error.to_string()))?;
        }
        let (files, final_tree) = match &baseline {
            Some(before) if chrono => (
                super::vcs::chrono_changes(&cwd, before).await?,
                super::vcs::chrono_head(&cwd).await,
            ),
            Some(before) => {
                let after = workspace_snapshot(&cwd).await?;
                (git_changes(&cwd, before, after.as_deref()).await, after)
            }
            None => (Vec::new(), None),
        };
        if input.require_change_tracking && final_tree.is_none() {
            return Err(JobError::new(
                "tracking_unavailable",
                "The final task changes could not be recorded",
            ));
        }
        let files = with_hashes(&cwd, files);
        encode(json!({
            "session": outcome.session,
            "summary": outcome.finish.summary,
            "usage": outcome.finish.usage,
            "stopped": outcome.finish.stopped,
            "baseline_tree": baseline,
            "final_tree": final_tree,
            "files": files,
        }))
    }
}

struct Outcome {
    session: Option<String>,
    finish: Finish,
}

pub(super) struct Group(Pid);

impl Group {
    pub(super) fn for_child(child: &Child) -> Option<Self> {
        child
            .id()
            .and_then(|id| i32::try_from(id).ok())
            .map(|id| Self(Pid::from_raw(id)))
    }

    fn signal(&self, signal: Signal) {
        let _ = killpg(self.0, signal);
    }
}

impl Drop for Group {
    fn drop(&mut self) {
        self.signal(Signal::SIGKILL);
    }
}

fn agent_event(context: &JobContext, step: AgentStep, data: Value) -> Result<(), JobError> {
    context.event(Event::Agent {
        agent: Some(AgentEvent {
            step: Some(step),
            data: data.as_object().cloned(),
        }),
    })
}

fn step_of(name: &str) -> AgentStep {
    match name {
        "message" => AgentStep::Message,
        "thinking" => AgentStep::Thinking,
        "tool_call" => AgentStep::ToolCall,
        "tool_result" => AgentStep::ToolResult,
        "file_change" => AgentStep::FileChange,
        "usage" => AgentStep::Usage,
        _ => AgentStep::PermissionRequest,
    }
}

async fn supervise(
    input: &Input,
    (program, prompt): (&Path, &str),
    mut launch: Launch,
    cwd: &Path,
    mut env: BTreeMap<String, String>,
    timeout_s: u64,
    (context, [mut remote, mut managed]): (&mut JobContext, [Option<remote_ssh::Broker>; 2]),
) -> Result<Outcome, JobError> {
    let mut broker = if input.engine == Engine::Codex && input.mode == Mode::Agent {
        let broker = codex_command::Broker::new(program, cwd, input.sandbox_read_only)
            .map_err(|error| JobError::new("command_broker_unavailable", error.to_string()))?;
        broker
            .configure(&mut launch.args, &mut env, timeout_s)
            .map_err(|error| JobError::new("command_broker_unavailable", error.to_string()))?;
        Some(broker)
    } else {
        None
    };
    let codex_home = (input.engine == Engine::Codex)
        .then(|| env.get("CODEX_HOME").map(PathBuf::from))
        .flatten();
    let mut usage = match (&codex_home, &input.session) {
        (Some(home), Some(session)) => codex_session::Usage::resumed(home, session)
            .map_err(|error| JobError::new("codex_session_unavailable", error.to_string()))?,
        _ => codex_session::Usage::default(),
    };
    let mut usage_tick = tokio::time::interval(Duration::from_millis(200));
    usage_tick.set_missed_tick_behavior(tokio::time::MissedTickBehavior::Skip);
    let mut command = Command::new(program);
    command.args(&launch.args).current_dir(cwd).env_clear();
    for name in PASS_ENV {
        if let Some(value) = std::env::var_os(name) {
            command.env(name, value);
        }
    }
    command
        .envs(&env)
        .stdin(Stdio::piped())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .process_group(0)
        .kill_on_drop(true);
    let mut child: Child = command.spawn().map_err(|error| {
        JobError::new(
            "engine_unavailable",
            format!("Could not start the CLI: {error}"),
        )
    })?;
    let group = Group::for_child(&child)
        .ok_or_else(|| JobError::new("internal", "Missing child process ID"))?;
    let mut stdin = child.stdin.take();
    for line in &launch.stdin {
        write_line(stdin.as_mut(), line).await?;
    }
    if let (false, Some(mut closed)) = (launch.interactive, stdin.take_if(|_| !launch.interactive))
    {
        let _ = closed.shutdown().await;
    }
    let mut lines = BufReader::new(
        child
            .stdout
            .take()
            .ok_or_else(|| JobError::new("internal", "Missing stdout"))?,
    )
    .lines();
    let mut stderr = child
        .stderr
        .take()
        .ok_or_else(|| JobError::new("internal", "Missing stderr"))?;
    let stderr_tail = tokio::spawn(async move {
        let mut text = String::new();
        let _ = (&mut stderr).take(8192).read_to_string(&mut text).await;
        text
    });

    let prefixes = host_prefixes(cwd);
    let sensitive: Vec<&str> = env
        .iter()
        .filter(|(name, value)| name.as_str() != "CODEX_HOME" && !value.is_empty())
        .map(|(_, value)| value.strip_prefix("Bearer ").unwrap_or(value))
        .filter(|value| !value.is_empty())
        .collect();
    let mut withheld = HashMap::new();
    let stop = context.cancellation();
    let deadline = tokio::time::sleep(Duration::from_secs(timeout_s));
    tokio::pin!(deadline);
    let mut pending: HashMap<String, Value> = HashMap::new();
    let mut remote_pending: HashMap<String, tokio::sync::oneshot::Sender<remote_ssh::Reply>> =
        HashMap::new();
    let mut stream = codex_home
        .as_ref()
        .map(|_| codex_stream::Turn::new(prompt, cwd, input.mode, input.session.as_deref()));
    let mut session = input.session.clone();
    let mut finish: Option<Finish> = None;
    let mut inputs_open = true;
    loop {
        tokio::select! {
            biased;
            () = stop.cancelled() => {
                group.signal(Signal::SIGTERM);
                let _ = timeout(Duration::from_secs(10), child.wait()).await;
                return Err(JobError::new("cancelled", "Agent cancelled"));
            }
            () = &mut deadline => {
                group.signal(Signal::SIGTERM);
                let _ = timeout(Duration::from_secs(10), child.wait()).await;
                return Err(JobError::new("timeout", "Agent timed out"));
            }
            _ = usage_tick.tick(), if codex_home.is_some() && session.is_some() && finish.is_none() => {
                if let Some((home, id)) = codex_home.as_deref().zip(session.as_deref())
                {
                    if let Ok(Some(delta)) = usage.poll(home, id) {
                        agent_event(context, AgentStep::Usage, delta)?;
                    }
                    if let Some(limits) = usage.changed_limits() {
                        agent_event(context, AgentStep::Usage, json!({ "rate_limits": limits }))?;
                    }
                }
            }
            message = context.next_input(), if inputs_open => {
                match message {
                    Some(data) => {
                        let reply = match data.get("type").and_then(Value::as_str) {
                            Some("permission_decision") => Some(remote_ssh::Reply::Permission(
                                data.get("decision").and_then(Value::as_str) == Some("allow"))),
                            Some("server_result") => Some(remote_ssh::Reply::Output(
                                data.get("error").and_then(Value::as_str).map_or_else(
                                    || Ok(data["output"].clone()), |error| Err(error.to_owned())))),
                            _ => None,
                        };
                        if let Some(answer) = reply
                            && let Some(id) = data.get("request_id").and_then(Value::as_str)
                            && let Some(reply) = remote_pending.remove(id)
                        {
                            let _ = reply.send(answer);
                            continue;
                        }
                        if let Some(broker) = &mut broker {
                            if let Some((id, command)) = broker.decision(&data).await {
                                agent_event(context, AgentStep::ToolCall, json!({
                                    "call_id":id,"tool":"exec.run","input":{"command":command},"risk":"write"
                                }))?;
                            }
                        } else {
                            handle_input(&data, input.engine, &mut stdin, &mut pending).await?;
                        }
                    }
                    None => inputs_open = false,
                }
            }
            request = async { remote.as_mut().unwrap().requests.recv().await }, if remote.is_some() => {
                if let Some(request) = request {
                    if remote_pending.len() < 16 {
                        agent_event(context, AgentStep::PermissionRequest, json!({
                            "request_id": request.id, "tool": request.tool, "input": request.input
                        }))?;
                        remote_pending.insert(request.id, request.decision);
                    }
                } else {
                    remote = None;
                }
            }
            request = async { managed.as_mut().unwrap().requests.recv().await }, if managed.is_some() => {
                if let Some(request) = request {
                    if remote_pending.len() < 16 {
                        agent_event(context, AgentStep::PermissionRequest, json!({
                            "request_id": request.id, "tool": request.tool, "input": request.input
                        }))?;
                        remote_pending.insert(request.id, request.decision);
                    }
                } else {
                    managed = None;
                }
            }
            socket = async { broker.as_ref().unwrap().accept().await }, if broker.is_some() => {
                let socket = socket.map_err(|error| JobError::new("command_broker_unavailable", error.to_string()))?;
                if let Some((id, command)) = broker.as_mut().unwrap().request(socket).await {
                    agent_event(context, AgentStep::PermissionRequest, json!({
                        "request_id":id,"tool":"CodexCommand","input":{"command":command}
                    }))?;
                }
            }
            line = lines.next_line() => {
                let Some(line) = line.map_err(|error| JobError::new("io_error", error.to_string()))? else { break };
                let output = match stream.as_mut() {
                    Some(stream) => stream.receive(&line),
                    None => parse(input.engine, &line, input.mode),
                };
                for out in output {
                    match out {
                        Out::Input(message) => write_line(stdin.as_mut(), &message.to_string()).await?,
                        Out::Session(id) if !id.is_empty() => {
                            session = Some(if input.engine == Engine::Gemini {
                                format!("{id}@{}", cwd.display())
                            } else {
                                id
                            });
                        }
                        Out::Session(_) => {}
                        Out::Step(step, mut data) => {
                            if step == "message" && !screen_delta(&mut data, &mut withheld, &sensitive, &prefixes)? {
                                continue;
                            }
                            agent_event(context, step_of(step), scrub(data, &prefixes))?;
                        }
                        Out::Permission { request_id, tool, input: tool_input } => {
                            relay_permission(context, &mut stdin, &mut pending, input, cwd, request_id, tool, tool_input, &prefixes).await?;
                        }
                        Out::Done(done) => {
                            if let Some((home, id)) = codex_home.as_deref().zip(session.as_deref())
                            {
                                if let Ok(Some(delta)) = usage.poll(home, id) {
                                    agent_event(context, AgentStep::Usage, delta)?;
                                }
                                if let Some(limits) = usage.changed_limits() {
                                    agent_event(context, AgentStep::Usage, json!({ "rate_limits": limits }))?;
                                }
                            }
                            let final_usage = if input.engine == Engine::Codex {
                                usage.remaining(&done.usage)
                            } else {
                                Some(done.usage.clone()).filter(Value::is_object)
                            };
                            if let Some(delta) = final_usage {
                                agent_event(context, AgentStep::Usage, delta)?;
                            }
                            finish = Some(done);
                            // The turn is over: closing stdin lets the CLI exit.
                            drop(stdin.take());
                        }
                    }
                }
            }
        }
        if let Some(broker) = &mut broker
            && let Some((id, output)) = broker.try_result()
        {
            agent_event(
                context,
                AgentStep::ToolResult,
                scrub(
                    json!({
                        "call_id":id,"ok":output.exit_code==0,"output":{"exit_code":output.exit_code,"content":output.output}
                    }),
                    &prefixes,
                ),
            )?;
        }
    }
    let status = timeout(Duration::from_secs(10), child.wait()).await;
    let tail = stderr_tail.await.unwrap_or_default();
    match (finish, status) {
        (Some(done), _) if done.is_error => Err(JobError::new(
            "agent_failed",
            non_empty(&done.summary, "The agent reported an error"),
        )),
        (Some(done), _) => Ok(Outcome {
            session,
            finish: done,
        }),
        (None, Ok(Ok(status))) if status.success() => Ok(Outcome {
            session,
            finish: Finish::default(),
        }),
        (None, _) => Err(JobError::new(
            "agent_failed",
            non_empty(tail.trim(), "The agent CLI exited without a result"),
        )),
    }
}

fn non_empty<'a>(value: &'a str, fallback: &'a str) -> String {
    if value.is_empty() { fallback } else { value }
        .chars()
        .take(2000)
        .collect()
}

async fn write_line(stdin: Option<&mut ChildStdin>, line: &str) -> Result<(), JobError> {
    if let Some(stdin) = stdin {
        stdin
            .write_all(format!("{line}\n").as_bytes())
            .await
            .map_err(|error| JobError::new("io_error", error.to_string()))?;
        stdin
            .flush()
            .await
            .map_err(|error| JobError::new("io_error", error.to_string()))?;
    }
    Ok(())
}

#[allow(clippy::too_many_arguments)]
async fn relay_permission(
    context: &JobContext,
    stdin: &mut Option<ChildStdin>,
    pending: &mut HashMap<String, Value>,
    input: &Input,
    cwd: &Path,
    request_id: String,
    tool: String,
    tool_input: Value,
    prefixes: &[String],
) -> Result<(), JobError> {
    let verdict = if input.restrict_workspace && !scoped_read(cwd, &tool, &tool_input) {
        Some(Err("Read only project files inside the workspace.".into()))
    } else {
        local_verdict(input.mode, cwd, &tool, &tool_input)
    };
    match verdict {
        Some(Ok(())) => reply(stdin, &request_id, &tool_input, true, "").await,
        Some(Err(reason)) => {
            if tool == "ExitPlanMode" {
                // The plan itself was already emitted as a message when the tool call was parsed.
            }
            reply(stdin, &request_id, &tool_input, false, &reason).await
        }
        None => {
            pending.insert(request_id.clone(), tool_input.clone());
            let mut data = json!({"request_id": request_id, "tool": tool, "input": scrub(tool_input.clone(), prefixes)});
            if is_edit(&tool)
                && let Some(path) = tool_input
                    .get("file_path")
                    .or_else(|| tool_input.get("notebook_path"))
                    .and_then(Value::as_str)
            {
                // Plugins gate writes differently for a file that does not exist yet.
                data["new_file"] = json!(!cwd.join(path).exists());
            }
            agent_event(context, AgentStep::PermissionRequest, data)
        }
    }
}

/// Host paths of the worktree (as given and canonical), each with a trailing slash.
fn host_prefixes(cwd: &Path) -> Vec<String> {
    let mut prefixes = vec![format!("{}/", cwd.display())];
    if let Ok(real) = std::fs::canonicalize(cwd) {
        prefixes.push(format!("{}/", real.display()));
    }
    prefixes
}

/// Hold back a suffix that might become a credential or host path in the next delta.
fn screen_delta(
    data: &mut Value,
    withheld: &mut HashMap<String, String>,
    secrets: &[&str],
    prefixes: &[String],
) -> Result<bool, JobError> {
    let Some(id) = data["stream_id"].as_str() else {
        return Ok(true);
    };
    if data["stream_mode"] != "delta" {
        withheld.remove(id);
        return Ok(true);
    }

    let mut content = withheld.remove(id).unwrap_or_default();
    content.push_str(data["content"].as_str().unwrap_or_default());
    if secrets.iter().any(|secret| content.contains(secret)) {
        return Err(JobError::new(
            "secret_in_output",
            "Job message contains a secret",
        ));
    }

    for prefix in prefixes {
        content = content.replace(prefix, "");
    }
    let keep = content.char_indices().find_map(|(offset, _)| {
        let suffix = &content[offset..];
        (secrets.iter().any(|secret| secret.starts_with(suffix))
            || prefixes.iter().any(|prefix| prefix.starts_with(suffix)))
        .then_some(offset)
    });
    if let Some(offset) = keep {
        withheld.insert(id.to_owned(), content.split_off(offset));
    }
    let emit = !content.is_empty();
    data["content"] = json!(content);
    Ok(emit)
}

/// Timeline events show project-relative paths, not where the station keeps the worktree.
fn scrub(value: Value, prefixes: &[String]) -> Value {
    match value {
        Value::String(text) => Value::String(
            prefixes
                .iter()
                .fold(text, |text, prefix| text.replace(prefix, "")),
        ),
        Value::Array(items) => Value::Array(
            items
                .into_iter()
                .map(|item| scrub(item, prefixes))
                .collect(),
        ),
        Value::Object(map) => Value::Object(
            map.into_iter()
                .map(|(key, item)| (key, scrub(item, prefixes)))
                .collect(),
        ),
        other => other,
    }
}

/// `Some(Ok)` allow without asking the hub, `Some(Err)` deny, `None` ask the hub.
fn local_verdict(mode: Mode, cwd: &Path, tool: &str, input: &Value) -> Option<Result<(), String>> {
    if tool.starts_with("mcp__remote_server__remote_") || tool.starts_with("mcp__server__server_") {
        return Some(Ok(()));
    }
    if tool == "ExitPlanMode" {
        return Some(Err("The plan was delivered to the user. Stop now.".into()));
    }
    if is_read_only(tool) {
        return Some(Ok(()));
    }
    if mode == Mode::Plan && tool == "Write" && crate::agent_engines::is_plan_file(input) {
        // The plan itself (Claude Code's plan file, outside the worktree); everything else stays read-only.
        return Some(Ok(()));
    }
    if mode != Mode::Agent && (is_edit(tool) || tool == "Bash") {
        return Some(Err("This mode is read-only.".into()));
    }
    if is_edit(tool) {
        let path = input
            .get("file_path")
            .or_else(|| input.get("notebook_path"))
            .and_then(Value::as_str);
        if !path.is_some_and(|path| inside(cwd, path)) {
            return Some(Err(
                "Edits outside the project worktree are not allowed.".into()
            ));
        }
    }
    None
}

fn scoped_read(cwd: &Path, tool: &str, input: &Value) -> bool {
    let key = match tool {
        "Read" => "file_path",
        "Glob" | "Grep" | "LS" => "path",
        _ => return true,
    };
    let Some(path) = input.get(key).and_then(Value::as_str) else {
        return tool != "Read";
    };
    if tool != "Read" && (path == "." || Path::new(path) == cwd) {
        return true;
    }
    let protected = Path::new(path).components().any(|part| {
        let value = part.as_os_str().to_string_lossy();
        matches!(value.as_ref(), ".git" | ".vcs" | ".aihub") || value.starts_with(".env")
    });
    !protected && inside(cwd, path)
}

fn inside(cwd: &Path, path: &str) -> bool {
    use std::path::Component;

    let path = Path::new(path);
    let root = std::fs::canonicalize(cwd).unwrap_or_else(|_| cwd.to_path_buf());
    let relative = if path.is_absolute() {
        let Ok(relative) = path.strip_prefix(cwd).or_else(|_| path.strip_prefix(&root)) else {
            return false;
        };
        relative
    } else {
        path
    };

    let mut full = root;
    for part in relative.components() {
        let Component::Normal(name) = part else {
            return false;
        };
        full.push(name);
        match std::fs::symlink_metadata(&full) {
            Ok(metadata) if metadata.file_type().is_symlink() => return false,
            Ok(_) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(_) => return false,
        }
    }
    !relative.as_os_str().is_empty()
}

async fn reply(
    stdin: &mut Option<ChildStdin>,
    request_id: &str,
    input: &Value,
    allow: bool,
    reason: &str,
) -> Result<(), JobError> {
    let response = if allow {
        json!({"behavior": "allow", "updatedInput": input})
    } else {
        json!({"behavior": "deny", "message": reason})
    };
    let line = json!({"type": "control_response", "response": {"subtype": "success", "request_id": request_id, "response": response}});
    write_line(stdin.as_mut(), &line.to_string()).await
}

async fn handle_input(
    data: &Object,
    engine: Engine,
    stdin: &mut Option<ChildStdin>,
    pending: &mut HashMap<String, Value>,
) -> Result<(), JobError> {
    if data.get("type").and_then(Value::as_str) == Some("permission_decision") {
        let id = data
            .get("request_id")
            .and_then(Value::as_str)
            .unwrap_or_default();
        if let Some(tool_input) = pending.remove(id) {
            let allow = data.get("decision").and_then(Value::as_str) == Some("allow");
            let reason = data
                .get("reason")
                .and_then(Value::as_str)
                .unwrap_or("Denied by the project permission rules.");
            reply(stdin, id, &tool_input, allow, reason).await?;
        }
        return Ok(());
    }
    if let (Engine::ClaudeCode, Some(message)) =
        (engine, data.get("message").and_then(Value::as_str))
    {
        let line = json!({"type": "user", "message": {"role": "user", "content": message}});
        write_line(stdin.as_mut(), &line.to_string()).await?;
    }
    Ok(())
}

// ---- git change tracking --------------------------------------------------------------------------------

async fn git(cwd: &Path, index: Option<&Path>, args: &[&str]) -> Option<String> {
    let mut command = Command::new("git");
    command.arg("-C").arg(cwd).args(args).env_clear();
    for name in ["PATH", "HOME"] {
        if let Some(value) = std::env::var_os(name) {
            command.env(name, value);
        }
    }
    if let Some(index) = index {
        command.env("GIT_INDEX_FILE", index);
    }
    let output = command
        .stdin(Stdio::null())
        .stderr(Stdio::null())
        .output()
        .await
        .ok()?;
    output
        .status
        .success()
        .then(|| String::from_utf8_lossy(&output.stdout).into_owned())
}

async fn workspace_snapshot(cwd: &Path) -> Result<Option<String>, JobError> {
    if let Some(tree) = super::vcs::tracked_agent_snapshot(cwd).await? {
        return Ok(Some(tree));
    }
    Ok(git_snapshot(cwd).await)
}

/// Tree id of the whole working state (tracked and untracked, `.gitignore` respected), written without touching
/// the real index or any ref. `None` when the directory is not a git repository.
async fn git_snapshot(cwd: &Path) -> Option<String> {
    let git_dir = git(cwd, None, &["rev-parse", "--absolute-git-dir"]).await?;
    let index = Path::new(git_dir.trim()).join(format!("aihub-index-{}", std::process::id()));
    let _ = std::fs::remove_file(&index);
    if git(cwd, None, &["rev-parse", "--verify", "-q", "HEAD"])
        .await
        .is_some()
    {
        git(cwd, Some(&index), &["read-tree", "HEAD"]).await?;
    }
    let tree = async {
        git(
            cwd,
            Some(&index),
            &["add", "-A", "--", ".", super::vcs::TASK_INTERNAL_EXCLUDE],
        )
        .await?;
        git(cwd, Some(&index), &["write-tree"]).await
    }
    .await;
    let _ = std::fs::remove_file(&index);
    tree.map(|tree| tree.trim().to_owned())
}

pub(super) async fn git_changes(cwd: &Path, before: &str, after: Option<&str>) -> Vec<Value> {
    let Some(after) = after else {
        return Vec::new();
    };
    if before == after {
        return Vec::new();
    }
    let range = [before, after];
    let status = git(
        cwd,
        None,
        &[
            "diff-tree",
            "-r",
            "--no-renames",
            "--name-status",
            "-z",
            range[0],
            range[1],
        ],
    )
    .await
    .unwrap_or_default();
    let numstat = git(
        cwd,
        None,
        &[
            "diff-tree",
            "-r",
            "--no-renames",
            "--numstat",
            "-z",
            range[0],
            range[1],
        ],
    )
    .await
    .unwrap_or_default();
    let counts: HashMap<&str, (u64, u64)> = numstat
        .split('\0')
        .filter_map(|entry| {
            let mut parts = entry.splitn(3, '\t');
            let added = parts.next()?.parse().unwrap_or(0);
            let removed = parts.next()?.parse().unwrap_or(0);
            Some((parts.next()?, (added, removed)))
        })
        .collect();
    let mut fields = status.split('\0').filter(|field| !field.is_empty());
    let mut files = Vec::new();
    let mut budget = TOTAL_DIFF_BYTES;
    while let (Some(code), Some(path)) = (fields.next(), fields.next()) {
        if super::vcs::task_internal_path(path) {
            continue;
        }
        let change = match code {
            "A" => "added",
            "D" => "deleted",
            _ => "modified",
        };
        let mut diff = git(
            cwd,
            None,
            &[
                "diff",
                "--no-renames",
                "--no-color",
                range[0],
                range[1],
                "--",
                path,
            ],
        )
        .await
        .unwrap_or_default();
        diff.truncate(floor_boundary(&diff, FILE_DIFF_BYTES.min(budget)));
        budget = budget.saturating_sub(diff.len());
        let (additions, deletions) = counts.get(path).copied().unwrap_or((0, 0));
        files.push(json!({"path": path, "change": change, "additions": additions, "deletions": deletions, "unified_diff": diff}));
    }
    files
}

/// Adds the SHA-256 of each changed file's content (plugins verify what was written).
fn with_hashes(cwd: &Path, files: Vec<Value>) -> Vec<Value> {
    use sha2::{Digest, Sha256};
    files
        .into_iter()
        .map(|mut file| {
            let hash = file["path"]
                .as_str()
                .filter(|path| relative(path, false).is_ok())
                .and_then(|path| std::fs::read(cwd.join(path)).ok())
                .map(|bytes| hex::encode(Sha256::digest(bytes)));
            if let (Some(hash), Some(object)) = (hash, file.as_object_mut()) {
                object.insert("sha256".into(), json!(hash));
            }
            file
        })
        .collect()
}

/// Agy discovers MCP configs in its added workspace directories. Keep task credentials out of
/// the repository and the shared user config so another run cannot inherit this server.
fn agy_workspace_mcp(
    servers: &[McpServer],
    args: &mut Vec<String>,
) -> Result<Option<tempfile::TempDir>, JobError> {
    if servers.is_empty() {
        return Ok(None);
    }
    let unavailable = |_| {
        JobError::new(
            "mcp_unavailable",
            "Could not prepare task MCP configuration",
        )
    };
    let folder = tempfile::tempdir().map_err(unavailable)?;
    let config = folder.path().join(".agents");
    std::fs::create_dir(&config).map_err(unavailable)?;
    let servers = servers
        .iter()
        .map(|server| {
            let headers = server.headers.iter().cloned().collect::<BTreeMap<_, _>>();
            (
                server.key.clone(),
                json!({ "serverUrl": server.url, "headers": headers }),
            )
        })
        .collect::<serde_json::Map<_, _>>();
    std::fs::write(
        config.join("mcp_config.json"),
        json!({ "mcpServers": servers }).to_string(),
    )
    .map_err(unavailable)?;
    args.extend([
        "--add-dir".into(),
        folder.path().to_string_lossy().into_owned(),
    ]);
    Ok(Some(folder))
}

/// `agy` has no per-run MCP flag, so the plugin servers are registered in its configuration for the run and removed after.
async fn agy_register(
    program: &Path,
    env: &BTreeMap<String, String>,
    servers: &[McpServer],
) -> Result<Vec<String>, JobError> {
    let mut added = Vec::new();
    for server in servers {
        let mut command = Command::new(program);
        command.args(["mcp", "add"]);
        for (name, value) in &server.headers {
            command.args(["--header", &format!("{name}: {value}")]);
        }
        command.args([&server.key, &server.url]);
        command.envs(env);
        command.stdout(Stdio::null()).stderr(Stdio::null());
        let ok = matches!(command.status().await, Ok(status) if status.success());
        if !ok {
            agy_unregister(program, env, &added).await;
            return Err(JobError::new(
                "mcp_unavailable",
                "The agent CLI could not register a plugin MCP server",
            ));
        }
        added.push(server.key.clone());
    }
    Ok(added)
}

async fn agy_unregister(program: &Path, env: &BTreeMap<String, String>, keys: &[String]) {
    for key in keys {
        let _ = Command::new(program)
            .args(["mcp", "remove", key])
            .envs(env)
            .stdout(Stdio::null())
            .stderr(Stdio::null())
            .status()
            .await;
    }
}

fn is_tree_id(tree: &str) -> bool {
    tree.len() >= 40 && tree.bytes().all(|byte| byte.is_ascii_hexdigit())
}

fn floor_boundary(text: &str, mut index: usize) -> usize {
    index = index.min(text.len());
    while !text.is_char_boundary(index) {
        index -= 1;
    }
    index
}

#[derive(Deserialize)]
struct ChangesInput {
    worktree_id: String,
    baseline: String,
    commit: String,
}

#[async_trait]
impl Tool for AgentChanges {
    fn name(&self) -> &'static str {
        "agent.changes"
    }

    async fn run(&self, input: Object, _context: &mut JobContext) -> Result<Object, JobError> {
        let input: ChangesInput = decode(input)?;
        let cwd = cwd_of(&self.root, &self.base, &input.worktree_id, None)?;
        if !is_tree_id(&input.baseline) || !is_tree_id(&input.commit) {
            return Err(invalid("Task revisions must be immutable object ids"));
        }
        super::vcs::submitted_changes(&cwd, &input.baseline, &input.commit).await
    }
}

// ---- agent.revert ---------------------------------------------------------------------------------------

#[derive(Deserialize)]
struct RevertInput {
    worktree_id: String,
    app: Option<String>,
    baseline_tree: String,
    paths: Vec<String>,
}

#[async_trait]
impl Tool for AgentRevert {
    fn name(&self) -> &'static str {
        "agent.revert"
    }

    /// Puts the given paths back to the state recorded in `baseline_tree` (deleting files the agent added).
    async fn run(&self, input: Object, _context: &mut JobContext) -> Result<Object, JobError> {
        let input: RevertInput = decode(input)?;
        let cwd = cwd_of(
            &self.root,
            &self.base,
            &input.worktree_id,
            input.app.as_deref(),
        )?;
        let tree = input.baseline_tree.as_str();
        if !is_tree_id(tree) {
            return Err(invalid("baseline_tree must be a git tree id"));
        }
        if cwd.join(".vcs").is_dir() && !cwd.join(".git").exists() {
            super::vcs::chrono_restore(&cwd, tree, &input.paths).await?;
            return encode(json!({"restored": input.paths.len()}));
        }
        let mut restored = 0_u64;
        for path in &input.paths {
            relative(path, false)?;
            if super::vcs::restore_tracked_path(&cwd, path, tree).await? {
                restored += 1;
                continue;
            }
            if git(&cwd, None, &["cat-file", "-e", &format!("{tree}:{path}")])
                .await
                .is_some()
            {
                git(
                    &cwd,
                    None,
                    &[
                        "restore",
                        &format!("--source={tree}"),
                        "--worktree",
                        "--staged",
                        "--",
                        path,
                    ],
                )
                .await
                .ok_or_else(|| {
                    JobError::new("revert_failed", format!("Could not restore {path}"))
                })?;
            } else {
                let _ = git(
                    &cwd,
                    None,
                    &["rm", "--cached", "-f", "--ignore-unmatch", "--", path],
                )
                .await;
                match std::fs::remove_file(cwd.join(path)) {
                    Ok(()) => {}
                    Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                    Err(error) => return Err(JobError::new("revert_failed", error.to_string())),
                }
            }
            restored += 1;
        }
        encode(json!({"restored": restored}))
    }
}

#[cfg(test)]
mod tests {
    #[test]
    fn agy_task_mcp_uses_a_temporary_workspace_without_headers_in_argv() {
        let server = super::McpServer {
            key: "resources".into(),
            url: "https://hub.example/api/v1/resources/mcp".into(),
            headers: vec![("Authorization".into(), "Bearer fixture".into())],
        };
        let mut args = Vec::new();
        let folder = super::agy_workspace_mcp(&[server], &mut args)
            .unwrap()
            .unwrap();
        let path = folder.path().join(".agents/mcp_config.json");
        let config: serde_json::Value =
            serde_json::from_slice(&std::fs::read(&path).unwrap()).unwrap();
        assert_eq!(
            config["mcpServers"]["resources"]["headers"]["Authorization"],
            "Bearer fixture"
        );
        assert_eq!(args, ["--add-dir", folder.path().to_str().unwrap()]);
        drop(folder);
        assert!(!path.exists());
    }

    use super::*;

    #[test]
    fn host_paths_are_removed_from_timeline_data() {
        let prefixes = vec!["/srv/w/main/".to_owned()];
        let scrubbed = scrub(
            json!({"file_path": "/srv/w/main/src/a.ts", "n": 1}),
            &prefixes,
        );
        assert_eq!(scrubbed["file_path"], "src/a.ts");
    }

    #[test]
    fn stream_withholds_split_secrets_and_scrubs_split_host_paths() {
        let prefixes = vec!["/srv/w/main/".to_owned()];
        let secrets = ["fixture-secret"];
        let mut waiting = HashMap::new();
        let mut delta = json!({"stream_mode":"delta","stream_id":"0","content":"File /srv/w"});
        assert!(screen_delta(&mut delta, &mut waiting, &secrets, &prefixes).unwrap());
        assert_eq!(delta["content"], "File ");
        delta["content"] = json!("/main/src/app.ts");
        assert!(screen_delta(&mut delta, &mut waiting, &secrets, &prefixes).unwrap());
        assert_eq!(delta["content"], "src/app.ts");
        delta["content"] = json!("fixture-");
        assert!(!screen_delta(&mut delta, &mut waiting, &secrets, &prefixes).unwrap());
        delta["content"] = json!("secret");
        assert!(screen_delta(&mut delta, &mut waiting, &secrets, &prefixes).is_err());
    }

    #[test]
    fn edits_outside_the_worktree_are_denied() {
        let cwd = Path::new("/tmp/w");
        assert!(inside(cwd, "/tmp/w/src/a.ts") && inside(cwd, "src/a.ts"));
        assert!(!inside(cwd, "/etc/passwd") && !inside(cwd, "../x") && !inside(cwd, "/tmp/w/../x"));
    }

    #[test]
    fn local_rules_cover_read_only_modes_and_plan_exit() {
        let plan_file = json!({"file_path": "/Users/x/.claude/plans/p.md", "content": "- [ ] a"});
        assert_eq!(
            local_verdict(Mode::Plan, Path::new("/w"), "Write", &plan_file),
            Some(Ok(()))
        );
        assert!(matches!(
            local_verdict(Mode::Ask, Path::new("/w"), "Write", &plan_file),
            Some(Err(_))
        ));
        assert!(matches!(
            local_verdict(
                Mode::Plan,
                Path::new("/w"),
                "Write",
                &json!({"file_path": "/w/a.md"})
            ),
            Some(Err(_))
        ));
        let cwd = Path::new("/tmp/w");
        assert!(matches!(
            local_verdict(Mode::Agent, cwd, "Read", &json!({})),
            Some(Ok(()))
        ));
        assert!(matches!(
            local_verdict(Mode::Plan, cwd, "Bash", &json!({})),
            Some(Err(_))
        ));
        assert!(matches!(
            local_verdict(Mode::Agent, cwd, "ExitPlanMode", &json!({})),
            Some(Err(_))
        ));
        assert!(local_verdict(Mode::Agent, cwd, "Bash", &json!({"command": "ls"})).is_none());
        assert!(matches!(
            local_verdict(Mode::Agent, cwd, "Write", &json!({"file_path": "/etc/x"})),
            Some(Err(_))
        ));
    }
}
