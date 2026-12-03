use std::{
    collections::{BTreeMap, VecDeque},
    os::fd::AsRawFd,
    process::{ExitStatus, Stdio},
    sync::Arc,
    time::Duration,
};

use async_trait::async_trait;
use cap_std::fs::Dir;
use nix::{
    libc,
    sys::signal::{Signal, killpg},
    unistd::Pid,
};
use runner_sdk::{
    JobContext, Tool,
    protocol::{Event, JobError, LogStream, Object},
};
use serde::Deserialize;
use tokio::{
    io::{AsyncBufRead, AsyncBufReadExt, BufReader},
    process::{Child, Command},
    time::{sleep, timeout},
};

use super::{
    decode, encode,
    files::{relative, resolve, worktree},
    io_error,
};

const LINE_BYTES: usize = 8192;
const TAIL_BYTES: usize = 8192;

pub(super) struct Exec(pub Arc<Dir>);

#[derive(Deserialize)]
struct ExecInput {
    worktree_id: String,
    app: Option<String>,
    command: String,
    #[serde(default)]
    env: BTreeMap<String, String>,
    /// Environment variable name -> job secret name; the value never appears in argv or logs.
    #[serde(default)]
    secret_env: BTreeMap<String, String>,
    /// Creates the (empty) worktree directory first, so a clone has somewhere to go.
    #[serde(default)]
    create_worktree: bool,
    timeout_s: u64,
}

#[async_trait]
impl Tool for Exec {
    fn name(&self) -> &'static str {
        "exec.run"
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        let mut input: ExecInput = decode(input)?;
        let timeout_s = context
            .limits()
            .and_then(|limits| limits.timeout_s)
            .map_or(input.timeout_s, |limit| limit.min(input.timeout_s));
        if timeout_s == 0 || timeout_s > 86_400 || input.command.is_empty() {
            return Err(JobError::new(
                "invalid_input",
                "Command is required and timeout must be 1–86400 seconds",
            ));
        }
        if input.create_worktree {
            create_worktree(&self.0, &input.worktree_id)?;
        }
        for (variable, secret) in std::mem::take(&mut input.secret_env) {
            let value = context.secret(&secret).ok_or_else(|| {
                JobError::new("invalid_input", format!("Secret {secret} was not provided"))
            })?;
            input.env.insert(variable, value.to_owned());
        }
        let root = worktree(&self.0, &input.worktree_id)?;
        let cwd = match input.app {
            Some(ref app) => root
                .open_dir(resolve(&root, relative(app, true)?)?)
                .map_err(io_error)?,
            None => root,
        };
        let stop = context.cancellation();
        if stop.is_cancelled() {
            return Err(JobError::new("cancelled", "Command cancelled"));
        }
        let (mut child, group) = start(input, cwd)?;
        let capture = capture(&mut child, context);
        tokio::pin!(capture);
        let result = tokio::select! {
            biased;
            () = stop.cancelled() => JobError::new("cancelled", "Command cancelled"),
            () = sleep(Duration::from_secs(timeout_s)) => JobError::new("timeout", "Command timed out"),
            result = &mut capture => return result,
        };
        group.terminate();
        let _ = timeout(Duration::from_secs(10), &mut capture).await;
        Err(result)
    }
}

fn create_worktree(base: &Dir, id: &str) -> Result<(), JobError> {
    let path = relative(id, false)?;
    if path.file_name() != Some(std::ffi::OsStr::new(id)) {
        return Err(JobError::new(
            "invalid_input",
            "Worktree ID must be a single path component",
        ));
    }
    match base.create_dir(path) {
        Ok(()) => Ok(()),
        Err(error) if error.kind() == std::io::ErrorKind::AlreadyExists => Ok(()),
        Err(error) => Err(io_error(error)),
    }
}

fn start(input: ExecInput, cwd: Dir) -> Result<(Child, ProcessGroup), JobError> {
    let directory = cwd.into_std_file();
    let mut command = Command::new("/bin/sh");
    command
        .arg("-c")
        .arg(input.command)
        .env_clear()
        .env(
            "PATH",
            std::env::var_os("PATH").unwrap_or_else(|| "/usr/bin:/bin".into()),
        )
        .envs(input.env)
        .stdin(Stdio::null())
        .stdout(Stdio::piped())
        .stderr(Stdio::piped())
        .process_group(0)
        .kill_on_drop(true);
    // fchdir uses the already-confined directory even if a path changes before fork.
    unsafe {
        command.pre_exec(move || {
            if libc::fchdir(directory.as_raw_fd()) == -1 {
                return Err(std::io::Error::last_os_error());
            }
            Ok(())
        });
    }
    let child = command.spawn().map_err(io_error)?;
    let pid = child
        .id()
        .and_then(|id| i32::try_from(id).ok())
        .ok_or_else(|| JobError::new("internal", "Missing child process ID"))?;
    Ok((child, ProcessGroup(Pid::from_raw(pid))))
}

struct ProcessGroup(Pid);

impl ProcessGroup {
    fn terminate(&self) {
        let _ = killpg(self.0, Signal::SIGTERM);
    }
}

impl Drop for ProcessGroup {
    fn drop(&mut self) {
        let _ = killpg(self.0, Signal::SIGKILL);
    }
}

async fn capture(child: &mut Child, context: &JobContext) -> Result<Object, JobError> {
    let stdout = child
        .stdout
        .take()
        .ok_or_else(|| JobError::new("internal", "Missing stdout"))?;
    let stderr = child
        .stderr
        .take()
        .ok_or_else(|| JobError::new("internal", "Missing stderr"))?;
    let (status, stdout, stderr) = tokio::try_join!(
        async { child.wait().await.map_err(io_error) },
        stream(
            BufReader::with_capacity(LINE_BYTES, stdout),
            context,
            LogStream::Stdout
        ),
        stream(
            BufReader::with_capacity(LINE_BYTES, stderr),
            context,
            LogStream::Stderr
        ),
    )?;
    encode(serde_json::json!({
        "exit_code": exit_code(status),
        "stdout_tail": stdout,
        "stderr_tail": stderr,
    }))
}

fn exit_code(status: ExitStatus) -> i32 {
    use std::os::unix::process::ExitStatusExt;
    status
        .code()
        .unwrap_or_else(|| 128 + status.signal().unwrap_or_default())
}

async fn stream(
    mut reader: impl AsyncBufRead + Unpin,
    context: &JobContext,
    stream: LogStream,
) -> Result<String, JobError> {
    let mut line = Vec::with_capacity(LINE_BYTES);
    let mut tail = VecDeque::with_capacity(TAIL_BYTES);
    loop {
        let bytes = reader.fill_buf().await.map_err(io_error)?;
        if bytes.is_empty() {
            if !line.is_empty() {
                emit(context, stream, &line)?;
            }
            return Ok(String::from_utf8_lossy(tail.make_contiguous()).into_owned());
        }
        let bytes = &bytes[..bytes.len().min(LINE_BYTES - line.len())];
        let size = bytes
            .iter()
            .position(|&byte| byte == b'\n')
            .map_or(bytes.len(), |index| index + 1);
        let bytes = &bytes[..size];
        tail.drain(..(tail.len() + size).saturating_sub(TAIL_BYTES));
        tail.extend(bytes);
        line.extend_from_slice(bytes);
        reader.consume(size);
        if line.ends_with(b"\n") || line.len() == LINE_BYTES {
            emit(context, stream, &line)?;
            line.clear();
            tokio::task::yield_now().await;
        }
    }
}

fn emit(context: &JobContext, stream: LogStream, line: &[u8]) -> Result<(), JobError> {
    let text = String::from_utf8_lossy(line);
    context.event(Event::Log {
        stream: Some(stream),
        text: Some(text.trim_end_matches(['\r', '\n']).into()),
    })
}
