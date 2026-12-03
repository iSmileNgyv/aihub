//! `docker.*` tools: the compose project of a worktree plus container listing, stats and logs.
//!
//! Every call runs the `docker` CLI directly (no shell), so ids, project names and service names are validated
//! here and never reach a shell. Compose projects are addressed by name (`-p`); `worktree_id` and `file` say where
//! the compose file lives, relative to the workspaces directory.

use std::{
    collections::BTreeMap,
    path::{Component, Path, PathBuf},
    process::Stdio,
    sync::Arc,
    time::Duration,
};

use async_trait::async_trait;
use nix::{
    sys::signal::{Signal, killpg},
    unistd::Pid,
};
use runner_sdk::{
    JobContext, Registry, Tool,
    protocol::{Event, JobError, LogStream, Object},
};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{
    io::{AsyncBufReadExt, BufReader},
    process::Command,
    time::timeout,
};

use super::{decode, encode};

const DEFAULT_TIMEOUT_S: u64 = 600;
const MAX_TIMEOUT_S: u64 = 86_400;
const TAIL_BYTES: usize = 4000;
const COMPOSE_PROJECT_LABEL: &str = "com.docker.compose.project";
const COMPOSE_SERVICE_LABEL: &str = "com.docker.compose.service";

#[derive(Clone, Copy)]
enum Op {
    Ps,
    Stats,
    Logs,
    ComposeUp,
    ComposeAction,
    ComposeDown,
    ComposeLogs,
    ComposeApply,
    CopyPreviewVolumes,
    ContainerAction,
    ContainerExec,
}

struct Docker {
    name: &'static str,
    op: Op,
    base: Arc<PathBuf>,
    guest: bool,
}

pub(super) fn register(
    registry: &mut Registry,
    workspaces_dir: &Path,
    guest: bool,
) -> anyhow::Result<()> {
    let base = Arc::new(std::fs::canonicalize(workspaces_dir)?);
    for (name, op) in [
        ("docker.ps", Op::Ps),
        ("docker.stats", Op::Stats),
        ("docker.logs", Op::Logs),
        ("docker.compose.up", Op::ComposeUp),
        ("docker.compose.action", Op::ComposeAction),
        ("docker.compose.down", Op::ComposeDown),
        ("docker.compose.logs", Op::ComposeLogs),
        ("docker.compose.apply", Op::ComposeApply),
        ("docker.preview.copy-volumes", Op::CopyPreviewVolumes),
        ("docker.container.action", Op::ContainerAction),
        ("docker.container.exec", Op::ContainerExec),
    ] {
        if (guest && matches!(op, Op::Logs | Op::CopyPreviewVolumes))
            || (!guest && matches!(op, Op::ComposeApply))
        {
            continue;
        }
        registry.register(Docker {
            name,
            op,
            base: base.clone(),
            guest,
        })?;
    }
    Ok(())
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Input {
    project: Option<String>,
    worktree_id: Option<String>,
    file: Option<String>,
    services: Vec<String>,
    service: Option<String>,
    executable: Option<String>,
    path: Option<String>,
    sha256: Option<String>,
    profiles: Vec<String>,
    env_file: Option<String>,
    recreate: bool,
    build: bool,
    action: Option<String>,
    volumes: bool,
    target_project: Option<String>,
    volumes_to_copy: Vec<String>,
    optional_file: bool,
    wait: bool,
    timeout_s: Option<u64>,
    all: bool,
    compose_project: Option<String>,
    container_id: Option<String>,
    tail: Option<u32>,
    since: Option<String>,
    follow: bool,
    stream: Option<String>,
    command: Option<String>,
}

#[async_trait]
impl Tool for Docker {
    fn name(&self) -> &'static str {
        self.name
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        let input: Input = decode(input)?;
        if self.guest {
            self.check_guest(&input)?;
        }
        let stop = context.cancellation();
        let limit = input
            .timeout_s
            .unwrap_or(DEFAULT_TIMEOUT_S)
            .clamp(1, MAX_TIMEOUT_S);
        match self.op {
            Op::Ps => {
                let mut args = vec!["ps".to_owned()];
                if input.all {
                    args.push("-a".into());
                }
                if let Some(project) = &input.compose_project {
                    name(project, "compose_project")?;
                    args.extend([
                        "--filter".into(),
                        format!("label={COMPOSE_PROJECT_LABEL}={project}"),
                    ]);
                }
                args.extend(["--no-trunc".into(), "--format".into(), "{{json .}}".into()]);
                let output = run(&args, None, limit, &stop).await?.ok()?;
                encode(
                    json!({ "containers": output.stdout.lines().filter_map(container).collect::<Vec<_>>() }),
                )
            }
            Op::CopyPreviewVolumes => copy_preview_volumes(&input, limit, &stop).await,
            Op::ContainerAction => container_action(&input, limit, &stop).await,
            Op::ContainerExec => container_exec(&input, &stop).await,
            Op::Stats => stats(&input, limit, &stop).await,
            Op::Logs => {
                let id = input
                    .container_id
                    .as_deref()
                    .ok_or_else(|| invalid("container_id is required"))?;
                reference(id, "container_id")?;
                let args = logs_args(&["logs"], &input, id)?;
                emit_logs(&args, None, &input, limit, &stop, context).await
            }
            Op::ComposeApply => {
                let id = input.worktree_id.as_deref().unwrap_or_default();
                if !self.guest || !super::runtime_archive::task_worktree_id(id) {
                    return Err(invalid("Apply requires a managed task preview"));
                }
                let project = project(&input)?;
                let cwd = self.cwd(&input)?;
                let service = input
                    .service
                    .as_deref()
                    .ok_or_else(|| invalid("Expected a service"))?;
                reference(service, "service")?;
                if service.starts_with('-') {
                    return Err(invalid("Invalid service"));
                }
                let executable = input
                    .executable
                    .as_deref()
                    .ok_or_else(|| invalid("Expected an executable"))?;
                if !Path::new(executable).is_absolute() || executable.chars().any(char::is_control)
                {
                    return Err(invalid("Expected an absolute executable"));
                }
                let path = input
                    .path
                    .as_deref()
                    .ok_or_else(|| invalid("Expected a changed path"))?;
                super::runtime_archive::archive_path(path)?;
                let sha = input
                    .sha256
                    .as_deref()
                    .filter(|value| {
                        value.len() == 64 && value.bytes().all(|b| b.is_ascii_hexdigit())
                    })
                    .ok_or_else(|| invalid("Expected a SHA-256 digest"))?;
                let mut args = vec!["compose".into(), "-p".into(), project.into()];
                args.extend(self.compose_args(&input)?);
                args.extend([
                    "exec".into(),
                    "-T".into(),
                    service.into(),
                    executable.into(),
                    path.into(),
                    sha.into(),
                ]);
                let output = run(&args, cwd, limit, &stop).await?;
                if output.code != 0 {
                    return Err(JobError::new(
                        "preview_apply_failed",
                        "The preview apply executable returned an error",
                    ));
                }
                encode(json!({ "exit_code": 0 }))
            }
            Op::ComposeLogs => {
                let project = project(&input)?;
                let cwd = self.cwd(&input)?;
                let mut args = vec!["compose".to_owned(), "-p".into(), project.to_owned()];
                args.extend(self.compose_args(&input)?);
                args.extend([
                    "logs".into(),
                    "--no-color".into(),
                    "--tail".into(),
                    input.tail.unwrap_or(200).to_string(),
                ]);
                if input.follow {
                    args.push("--follow".into());
                }
                if let Some(since) = &input.since {
                    args.extend(["--since".into(), since_value(since)?]);
                }
                args.extend(services(&input)?);
                emit_logs(&args, cwd, &input, limit, &stop, context).await
            }
            Op::ComposeUp | Op::ComposeAction | Op::ComposeDown => {
                let project = project(&input)?;
                let cwd = self.cwd(&input)?;
                let mut args = vec!["compose".to_owned(), "-p".into(), project.to_owned()];
                args.extend(self.compose_args(&input)?);
                match self.op {
                    Op::ComposeUp => {
                        args.extend(["up".into(), "-d".into(), "--remove-orphans".into()]);
                        if input.build {
                            args.push("--build".into());
                        }
                        if input.recreate {
                            args.push("--force-recreate".into());
                        }
                    }
                    Op::ComposeDown => {
                        args.extend(["down".into(), "--remove-orphans".into()]);
                        if input.volumes {
                            args.push("--volumes".into());
                        }
                    }
                    _ => match input.action.as_deref() {
                        Some(action @ ("start" | "stop" | "restart")) => args.push(action.into()),
                        _ => return Err(invalid("action must be start, stop or restart")),
                    },
                }
                if matches!(self.op, Op::ComposeUp) && input.wait {
                    args.push("--wait".into());
                }
                if input.optional_file
                    && let (Some(cwd), Some(file)) = (&cwd, &input.file)
                    && !cwd.join(file).is_file()
                {
                    return encode(json!({"project": project, "exit_code": 0}));
                }
                if !matches!(self.op, Op::ComposeDown) {
                    args.extend(services(&input)?);
                }
                let output = run(&args, cwd, limit, &stop).await?;
                if output.code != 0 {
                    return Err(JobError::new(
                        "docker_failed",
                        format!(
                            "docker compose failed (exit {}): {}",
                            output.code,
                            tail(&output.stderr)
                        ),
                    ));
                }
                encode(
                    json!({ "project": project, "exit_code": 0, "output": tail(&output.stderr) }),
                )
            }
        }
    }
}

impl Docker {
    fn check_guest(&self, input: &Input) -> Result<(), JobError> {
        let id = input
            .worktree_id
            .as_deref()
            .ok_or_else(|| invalid("Project worktree is required"))?;
        let expected = format!("aihub-{}", id.to_ascii_lowercase());
        let target = match self.op {
            Op::Ps | Op::Stats | Op::ContainerAction | Op::ContainerExec => {
                input.compose_project.as_deref()
            }
            _ => input.project.as_deref(),
        };
        if !(super::runtime_archive::project_id(id) || super::runtime_archive::task_worktree_id(id))
            || target != Some(expected.as_str())
            || input.volumes && !super::runtime_archive::task_worktree_id(id)
        {
            return Err(invalid("Only the assigned project runtime is allowed"));
        }
        Ok(())
    }

    fn compose_args(&self, input: &Input) -> Result<Vec<String>, JobError> {
        let mut args = self.file_args(input)?;
        for profile in &input.profiles {
            reference(profile, "profile")?;
            if profile.starts_with('-') {
                return Err(invalid("Invalid compose profile"));
            }
            args.extend(["--profile".into(), profile.clone()]);
        }
        if let Some(file) = &input.env_file {
            if file != ".aihub/app.env" {
                return Err(invalid("Invalid runtime env file"));
            }
            // Stopping, reading logs or removing a project must not fail because the (git-ignored) env file is not written yet,
            // for example right after a synchronized snapshot replaced the workspace: compose resolves service `env_file`
            // entries for every command. `up` always gets the real file (the hub writes it first and overwrites any stub).
            if !matches!(self.op, Op::ComposeUp | Op::ComposeApply)
                && let Some(directory) = self.cwd(input)?
            {
                let path = directory.join(file);
                if !path.exists()
                    && let Some(parent) = path.parent()
                    && parent.is_dir()
                {
                    let _ = std::fs::write(&path, "");
                }
            }
            args.extend(["--env-file".into(), file.clone()]);
        }
        Ok(args)
    }

    /// The worktree directory, when `worktree_id` is given (a single, existing, non-link directory).
    fn cwd(&self, input: &Input) -> Result<Option<PathBuf>, JobError> {
        let Some(id) = &input.worktree_id else {
            return Ok(None);
        };
        let mut parts = Path::new(id).components();
        match (parts.next(), parts.next()) {
            (Some(Component::Normal(_)), None) => {}
            _ => return Err(invalid("worktree_id must be a single path component")),
        }
        let path = self.base.join(id);
        match std::fs::symlink_metadata(&path) {
            Ok(metadata) if metadata.is_dir() => Ok(Some(path)),
            _ => Err(JobError::new("not_found", "Worktree not found")),
        }
    }

    fn file_args(&self, input: &Input) -> Result<Vec<String>, JobError> {
        let Some(file) = &input.file else {
            return Ok(vec![]);
        };
        if input.worktree_id.is_none() {
            return Err(invalid("file needs worktree_id"));
        }
        if Path::new(file)
            .components()
            .any(|part| !matches!(part, Component::Normal(_)))
        {
            return Err(invalid("file must stay inside the worktree"));
        }
        Ok(vec![
            "-f".into(),
            file.clone(),
            "--project-directory".into(),
            ".".into(),
        ])
    }
}

/// Copies only managed development volumes and refuses to read a live database's files.
async fn copy_preview_volumes(
    input: &Input,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<Object, JobError> {
    let source = project(input)?;
    let target = input
        .target_project
        .as_deref()
        .ok_or_else(|| invalid("target_project is required"))?;
    name(target, "target_project")?;
    if !source
        .strip_prefix("aihub-")
        .zip(target.strip_prefix("aihub-"))
        .is_some_and(|(project, task)| {
            super::runtime_archive::task_worktree_project(task) == Some(project)
        })
    {
        return Err(invalid("Expected a task preview of the source project"));
    }
    let mut pairs = Vec::new();
    for volume in &input.volumes_to_copy {
        name(volume, "volume")?;
        if !volume.ends_with("-data") {
            return Err(invalid("Expected a preview database volume"));
        }
        let source_volume = format!("{source}_{volume}");
        let list = [
            "volume",
            "ls",
            "--filter",
            &format!("label={COMPOSE_PROJECT_LABEL}={source}"),
            "--filter",
            &format!("label=com.docker.compose.volume={volume}"),
            "--format",
            "{{.Name}}",
        ]
        .map(String::from);
        let existing = run(&list, None, limit, stop).await?.ok()?;
        if !existing.stdout.lines().any(|line| line == source_volume) {
            continue;
        }
        let ps = [
            "ps",
            "--filter",
            &format!("volume={source_volume}"),
            "--format",
            "{{.ID}}",
        ]
        .map(String::from);
        if !run(&ps, None, limit, stop)
            .await?
            .ok()?
            .stdout
            .trim()
            .is_empty()
        {
            return Err(JobError::new(
                "preview_db_in_use",
                "A base preview database is running",
            ));
        }
        pairs.push((volume, source_volume));
    }
    for (volume, source_volume) in pairs {
        let target_volume = format!("{target}_{volume}");
        let create = [
            "volume",
            "create",
            "--label",
            &format!("{COMPOSE_PROJECT_LABEL}={target}"),
            "--label",
            &format!("com.docker.compose.volume={volume}"),
            &target_volume,
        ]
        .map(String::from);
        run(&create, None, limit, stop).await?.ok()?;
        let copy = [
            "run",
            "--rm",
            "--network",
            "none",
            "--entrypoint",
            "/bin/sh",
            "--mount",
            &format!("type=volume,src={source_volume},dst=/source,readonly"),
            "--mount",
            &format!("type=volume,src={target_volume},dst=/target"),
            "nginx:1.27-alpine",
            "-ec",
            "cd /source && tar cf - . | tar xpf - -C /target",
        ]
        .map(String::from);
        run(&copy, None, limit, stop).await?.ok()?;
    }
    encode(json!({"project": target, "exit_code": 0}))
}

const EXEC_OUTPUT_BYTES: usize = 64 * 1024;
const EXEC_TIMEOUT_S: u64 = 60;

/// The container must belong to the compose project the caller is allowed to touch.
async fn owned_container(
    input: &Input,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<(String, String), JobError> {
    let id = input
        .container_id
        .as_deref()
        .ok_or_else(|| invalid("container_id is required"))?;
    reference(id, "container_id")?;
    let project = input
        .compose_project
        .as_deref()
        .ok_or_else(|| invalid("compose_project is required"))?;
    name(project, "compose_project")?;
    let args = [
        "inspect",
        "--format",
        "{{index .Config.Labels \"com.docker.compose.project\"}}",
        id,
    ]
    .map(String::from);
    let output = run(&args, None, limit, stop).await?;
    if output.code != 0 {
        return Err(JobError::new("not_found", "Container not found"));
    }
    if output.stdout.trim() != project {
        return Err(invalid("The container does not belong to this project"));
    }
    Ok((id.to_owned(), project.to_owned()))
}

async fn container_action(
    input: &Input,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<Object, JobError> {
    let (id, project) = owned_container(input, limit, stop).await?;
    let action = match input.action.as_deref() {
        Some(action @ ("start" | "stop" | "restart")) => action,
        _ => return Err(invalid("action must be start, stop or restart")),
    };
    run(&[action.to_owned(), id.clone()], None, limit, stop)
        .await?
        .ok()?;
    let args = [
        "ps",
        "-a",
        "--filter",
        &format!("id={id}"),
        "--no-trunc",
        "--format",
        "{{json .}}",
    ]
    .map(String::from);
    let listed = run(&args, None, limit, stop).await?.ok()?;
    let row = listed.stdout.lines().find_map(container);
    encode(json!({ "project": project, "container": row }))
}

/// One non-interactive command inside a container (`sh -c`, inside the container only); output is capped.
async fn container_exec(
    input: &Input,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<Object, JobError> {
    let (id, _) = owned_container(input, EXEC_TIMEOUT_S, stop).await?;
    let command = input
        .command
        .as_deref()
        .filter(|value| !value.trim().is_empty() && value.len() <= 4096 && !value.contains('\0'))
        .ok_or_else(|| invalid("command is required"))?;
    let limit = input
        .timeout_s
        .unwrap_or(EXEC_TIMEOUT_S)
        .clamp(1, EXEC_TIMEOUT_S);
    let args = vec![
        "exec".to_owned(),
        "-i".into(),
        id,
        "sh".into(),
        "-c".into(),
        command.to_owned(),
    ];
    let output = run(&args, None, limit, stop).await?;
    let cut = |text: &str| {
        let mut end = text.len().min(EXEC_OUTPUT_BYTES);
        while !text.is_char_boundary(end) {
            end -= 1;
        }
        json!({ "text": &text[..end], "truncated": end < text.len() })
    };
    encode(json!({
        "exit_code": output.code,
        "stdout": cut(&output.stdout),
        "stderr": cut(&output.stderr),
    }))
}

async fn stats(
    input: &Input,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<Object, JobError> {
    let ids = if let Some(project) = &input.compose_project {
        name(project, "compose_project")?;
        let args = [
            "ps",
            "--filter",
            &format!("label={COMPOSE_PROJECT_LABEL}={project}"),
            "--format",
            "{{.ID}}",
        ]
        .map(String::from);
        let output = run(&args, None, limit, stop).await?.ok()?;
        output.stdout.lines().map(str::to_owned).collect::<Vec<_>>()
    } else {
        let id = input
            .container_id
            .as_deref()
            .ok_or_else(|| invalid("container_id or compose_project is required"))?;
        reference(id, "container_id")?;
        vec![id.to_owned()]
    };
    if ids.is_empty() {
        return encode(json!({ "mem_bytes": 0, "containers": [] }));
    }
    let mut args = vec![
        "stats".to_owned(),
        "--no-stream".into(),
        "--no-trunc".into(),
        "--format".into(),
        "{{json .}}".into(),
    ];
    args.extend(ids);
    let output = run(&args, None, limit, stop).await?.ok()?;
    let rows = output
        .stdout
        .lines()
        .filter_map(|line| serde_json::from_str::<Value>(line).ok())
        .collect::<Vec<_>>();
    let containers = rows.iter().map(stat_row).collect::<Vec<_>>();
    if input.compose_project.is_some() {
        let total: u64 = containers
            .iter()
            .filter_map(|row| row["mem_bytes"].as_u64())
            .sum();
        return encode(json!({ "mem_bytes": total, "containers": containers }));
    }
    match containers.into_iter().next() {
        Some(Value::Object(object)) => Ok(object),
        _ => Err(JobError::new("not_found", "Container not found")),
    }
}

fn stat_row(row: &Value) -> Value {
    let text = |key: &str| row[key].as_str().unwrap_or_default();
    let pair = |key: &str| {
        let mut parts = text(key).split('/').map(parse_size);
        (parts.next().unwrap_or(0), parts.next().unwrap_or(0))
    };
    let (mem, limit) = pair("MemUsage");
    let (rx, tx) = pair("NetIO");
    let (read, write) = pair("BlockIO");
    json!({
        "id": text("ID"),
        "name": text("Name"),
        "cpu_percent": text("CPUPerc").trim_end_matches('%').parse::<f64>().unwrap_or(0.0),
        "mem_bytes": mem,
        "mem_limit_bytes": limit,
        "net_rx_bytes": rx,
        "net_tx_bytes": tx,
        "blk_read_bytes": read,
        "blk_write_bytes": write,
        "pids": text("PIDs").parse::<u64>().unwrap_or(0),
    })
}

/// Parses docker's human sizes (`12.5MiB`, `1.2kB`, `0B`) into bytes.
fn parse_size(text: &str) -> u64 {
    let text = text.trim();
    let split = text
        .find(|c: char| c.is_ascii_alphabetic())
        .unwrap_or(text.len());
    let (number, unit) = text.split_at(split);
    let factor: f64 = match unit.trim().to_ascii_lowercase().as_str() {
        "kib" => 1024.0,
        "mib" => 1024.0 * 1024.0,
        "gib" => 1024.0 * 1024.0 * 1024.0,
        "tib" => 1024.0_f64.powi(4),
        "kb" => 1e3,
        "mb" => 1e6,
        "gb" => 1e9,
        "tb" => 1e12,
        _ => 1.0,
    };
    (number.trim().parse::<f64>().unwrap_or(0.0) * factor) as u64
}

/// One `docker ps --format '{{json .}}'` line as the contract's `containers[]` entry.
fn container(line: &str) -> Option<Value> {
    let row: Value = serde_json::from_str(line).ok()?;
    let text = |key: &str| row[key].as_str().unwrap_or_default().to_owned();
    let labels: BTreeMap<String, String> = text("Labels")
        .split(',')
        .filter_map(|pair| pair.split_once('='))
        .map(|(key, value)| (key.to_owned(), value.to_owned()))
        .collect();
    let status = text("Status");
    let health = if status.contains("(healthy)") {
        Some("healthy")
    } else if status.contains("(unhealthy)") {
        Some("unhealthy")
    } else if status.contains("(health: starting)") {
        Some("starting")
    } else {
        None
    };
    let exit_code = status
        .strip_prefix("Exited (")
        .and_then(|rest| rest.split_once(')'))
        .and_then(|(code, _)| code.parse::<i32>().ok());
    Some(json!({
        "id": text("ID"),
        "name": text("Names"),
        "image": text("Image"),
        "state": text("State"),
        "status": status,
        "running_for": text("RunningFor"),
        "created_at": text("CreatedAt"),
        "health": health,
        "exit_code": exit_code,
        "ports": text("Ports").split(", ").filter(|port| !port.is_empty()).collect::<Vec<_>>(),
        "compose_project": labels.get(COMPOSE_PROJECT_LABEL),
        "service": labels.get(COMPOSE_SERVICE_LABEL),
    }))
}

fn logs_args(prefix: &[&str], input: &Input, id: &str) -> Result<Vec<String>, JobError> {
    let mut args = prefix
        .iter()
        .map(|part| (*part).to_owned())
        .collect::<Vec<_>>();
    args.extend(["--tail".into(), input.tail.unwrap_or(200).to_string()]);
    if input.follow {
        args.push("--follow".into());
    }
    if let Some(since) = &input.since {
        args.extend(["--since".into(), since_value(since)?]);
    }
    args.push(id.to_owned());
    Ok(args)
}

fn since_value(since: &str) -> Result<String, JobError> {
    if since.is_empty()
        || !since
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || ":.-+TZ".contains(c))
    {
        return Err(invalid("since must be a duration or an RFC 3339 time"));
    }
    Ok(since.to_owned())
}

/// Runs a logs command and emits each line as a `log` event; with `follow` it ends only on cancellation or timeout.
async fn emit_logs(
    args: &[String],
    cwd: Option<PathBuf>,
    input: &Input,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
    context: &JobContext,
) -> Result<Object, JobError> {
    let want = input.stream.as_deref().unwrap_or("all");
    if !matches!(want, "all" | "stdout" | "stderr") {
        return Err(invalid("stream must be all, stdout or stderr"));
    }
    let mut child = command(args, cwd.as_deref()).spawn().map_err(spawn_error)?;
    let group = child
        .id()
        .and_then(|id| i32::try_from(id).ok())
        .map(Pid::from_raw);
    let stdout = child
        .stdout
        .take()
        .ok_or_else(|| JobError::new("internal", "Missing stdout"))?;
    let stderr = child
        .stderr
        .take()
        .ok_or_else(|| JobError::new("internal", "Missing stderr"))?;
    let read = async {
        let mut out = BufReader::new(stdout).lines();
        let mut err = BufReader::new(stderr).lines();
        let (mut out_open, mut err_open) = (true, true);
        let mut count = 0_u64;
        while out_open || err_open {
            let (line, is_out) = tokio::select! {
                line = out.next_line(), if out_open => (line, true),
                line = err.next_line(), if err_open => (line, false),
            };
            match line {
                Ok(Some(text)) => {
                    if want == "all" || (want == "stdout") == is_out {
                        let stream = if is_out {
                            LogStream::Stdout
                        } else {
                            LogStream::Stderr
                        };
                        context.event(Event::Log {
                            stream: Some(stream),
                            text: Some(text),
                        })?;
                        count += 1;
                    }
                }
                _ if is_out => out_open = false,
                _ => err_open = false,
            }
        }
        Ok::<u64, JobError>(count)
    };
    let result = tokio::select! {
        biased;
        () = stop.cancelled() => Err(JobError::new("cancelled", "Logs cancelled")),
        done = timeout(Duration::from_secs(limit), read) => match done {
            Ok(count) => count,
            Err(_) => Err(JobError::new("timeout", "Logs timed out")),
        },
    };
    if let Some(group) = group {
        let _ = killpg(group, Signal::SIGTERM);
    }
    let _ = child.wait().await;
    encode(json!({ "lines": result? }))
}

struct Output {
    code: i32,
    stdout: String,
    stderr: String,
}

impl Output {
    fn ok(self) -> Result<Self, JobError> {
        if self.code == 0 {
            Ok(self)
        } else {
            Err(JobError::new(
                "docker_failed",
                format!("docker exited with {}: {}", self.code, tail(&self.stderr)),
            ))
        }
    }
}

fn command(args: &[String], cwd: Option<&Path>) -> Command {
    let mut command = Command::new("docker");
    command.args(args).env_clear();
    let path = std::env::var("PATH").unwrap_or_else(|_| "/usr/bin:/bin".into());
    command.env("PATH", format!("{path}:/usr/local/bin:/opt/homebrew/bin:/Applications/Docker.app/Contents/Resources/bin"));
    for key in [
        "HOME",
        "DOCKER_HOST",
        "DOCKER_CONFIG",
        "DOCKER_CONTEXT",
        "XDG_CONFIG_HOME",
    ] {
        if let Some(value) = std::env::var_os(key) {
            command.env(key, value);
        }
    }
    command
        .env("COMPOSE_ANSI", "never")
        .env("COMPOSE_PROGRESS", "plain");
    if let Some(cwd) = cwd {
        command.current_dir(cwd);
    }
    command
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .process_group(0)
        .kill_on_drop(true);
    command
}

fn spawn_error(error: std::io::Error) -> JobError {
    if error.kind() == std::io::ErrorKind::NotFound {
        JobError::new("unsupported", "docker is not available on this station")
    } else {
        JobError::new("io_error", error.to_string())
    }
}

async fn run(
    args: &[String],
    cwd: Option<PathBuf>,
    limit: u64,
    stop: &tokio_util::sync::CancellationToken,
) -> Result<Output, JobError> {
    let child = command(args, cwd.as_deref()).spawn().map_err(spawn_error)?;
    let group = child
        .id()
        .and_then(|id| i32::try_from(id).ok())
        .map(Pid::from_raw);
    let waited = child.wait_with_output();
    tokio::pin!(waited);
    let result = tokio::select! {
        biased;
        () = stop.cancelled() => Err(JobError::new("cancelled", "Docker command cancelled")),
        () = tokio::time::sleep(Duration::from_secs(limit)) => Err(JobError::new("timeout", "Docker command timed out")),
        done = &mut waited => Ok(done),
    };
    match result {
        Ok(done) => {
            let output = done.map_err(|error| JobError::new("io_error", error.to_string()))?;
            Ok(Output {
                code: output.status.code().unwrap_or(-1),
                stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
                stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
            })
        }
        Err(error) => {
            if let Some(group) = group {
                let _ = killpg(group, Signal::SIGTERM);
            }
            Err(error)
        }
    }
}

fn tail(text: &str) -> String {
    let text = text.trim();
    let start = text.len().saturating_sub(TAIL_BYTES);
    let start = (start..=text.len())
        .find(|&i| text.is_char_boundary(i))
        .unwrap_or(text.len());
    text[start..].to_owned()
}

fn invalid(message: &str) -> JobError {
    JobError::new("invalid_input", message)
}

fn project(input: &Input) -> Result<&str, JobError> {
    let project = input
        .project
        .as_deref()
        .ok_or_else(|| invalid("project is required"))?;
    name(project, "project")?;
    Ok(project)
}

/// Compose project names: lower-case letters, digits, `-` and `_`, starting with a letter or digit.
fn name<'a>(value: &'a str, field: &str) -> Result<&'a str, JobError> {
    let valid = value.len() <= 100
        && value
            .chars()
            .next()
            .is_some_and(|c| c.is_ascii_lowercase() || c.is_ascii_digit())
        && value
            .chars()
            .all(|c| c.is_ascii_lowercase() || c.is_ascii_digit() || c == '-' || c == '_');
    if valid {
        Ok(value)
    } else {
        Err(invalid(&format!(
            "{field} is not a valid compose project name"
        )))
    }
}

fn reference<'a>(value: &'a str, field: &str) -> Result<&'a str, JobError> {
    let valid = !value.is_empty()
        && value.len() <= 128
        && value
            .chars()
            .all(|c| c.is_ascii_alphanumeric() || c == '-' || c == '_' || c == '.');
    if valid {
        Ok(value)
    } else {
        Err(invalid(&format!(
            "{field} is not a valid container reference"
        )))
    }
}

fn services(input: &Input) -> Result<Vec<String>, JobError> {
    input
        .services
        .iter()
        .map(|service| reference(service, "services").map(str::to_owned))
        .collect()
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn parses_docker_sizes() {
        assert_eq!(parse_size("12.5MiB"), 13_107_200);
        assert_eq!(parse_size("1.5kB"), 1500);
        assert_eq!(parse_size("0B"), 0);
        assert_eq!(parse_size("2GiB"), 2_147_483_648);
    }

    #[test]
    fn reads_compose_container_rows() {
        let row = container(r#"{"ID":"abc","Names":"p-web-1","Image":"node:22","State":"running","Status":"Up 3 seconds (health: starting)","Ports":"0.0.0.0:4200->4200/tcp, :::4200->4200/tcp","Labels":"a=b,com.docker.compose.project=p,com.docker.compose.service=web"}"#).unwrap();
        assert_eq!(row["service"], "web");
        assert_eq!(row["compose_project"], "p");
        assert_eq!(row["health"], "starting");
        assert_eq!(row["ports"].as_array().unwrap().len(), 2);
        let timed = container(r#"{"ID":"abc","Names":"n","Image":"i","State":"running","Status":"Up 3 hours","RunningFor":"3 hours ago","CreatedAt":"2026-11-30 10:00:00 +0000 UTC","Ports":"","Labels":""}"#).unwrap();
        assert_eq!(timed["running_for"], "3 hours ago");
        let exited = container(r#"{"ID":"x","Names":"n","Image":"i","State":"exited","Status":"Exited (137) 2 seconds ago","Ports":"","Labels":""}"#).unwrap();
        assert_eq!(exited["exit_code"], 137);
    }

    #[test]
    fn rejects_unsafe_names() {
        assert!(name("prj_01abc", "p").is_ok());
        assert!(name("Prj", "p").is_err());
        assert!(name("a b", "p").is_err());
        assert!(name("../x", "p").is_err());
        assert!(reference("web; rm", "s").is_err());
        assert!(since_value("2026-01-01T00:00:00Z").is_ok());
        assert!(since_value("$(id)").is_err());
    }
}
