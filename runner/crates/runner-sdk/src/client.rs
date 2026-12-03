use std::{
    collections::{HashMap, HashSet},
    panic::AssertUnwindSafe,
    path::{Path, PathBuf},
    sync::Arc,
    time::Duration,
};

use chrono::{DateTime, Utc};
use ed25519_dalek::{SigningKey, VerifyingKey};
use futures_util::{FutureExt, SinkExt, StreamExt};
use rand_core::{OsRng, RngCore};
use sysinfo::{Disks, System};
use tokio::{
    net::TcpStream,
    sync::mpsc,
    task::JoinSet,
    time::{Instant, MissedTickBehavior, interval_at, sleep, sleep_until, timeout},
};
use tokio_tungstenite::{
    MaybeTlsStream, WebSocketStream, connect_async, tungstenite::Message as Frame,
};
use tokio_util::sync::CancellationToken;
use zeroize::{Zeroize, Zeroizing};

use crate::{
    BlobClient, Config, JobContext, Registry, Tool, Url,
    identity::{endpoint, lock_directory, read_key},
    outbox::{Attempt, Outbox},
    protocol::{
        Assignment, ErrorCode, JobError, JobRef, Load, Message, Object, RejectReason, Status,
        StreamKind, assignment_payload, auth_payload, decode_key, sign, stream_open_payload,
        update_available_payload, verify,
    },
    tools::ensure_no_secrets,
};

const HEARTBEAT: Duration = Duration::from_secs(15);
const DEAD: Duration = Duration::from_secs(45);
const IO_TIMEOUT: Duration = Duration::from_secs(10);
const FAST_WINDOW: Duration = Duration::from_secs(120);
const GRACE: Duration = Duration::from_secs(10);
type Socket = WebSocketStream<MaybeTlsStream<TcpStream>>;

/// Reconnect delay: during the first minutes of an outage (a hub restart) retry
/// quickly (1, 2, 3, 3 ... s) so the station is back within seconds; after that
/// fall back to the protocol's 1, 2, 4 ... 60 s growth. Always jittered by +-20%.
fn backoff(failures: u32, outage: Duration) -> Duration {
    let base = if outage < FAST_WINDOW {
        (1u64 << failures.min(6)).min(3)
    } else {
        let slow = (outage - FAST_WINDOW).as_secs() / 30;
        (3u64 << slow.min(5)).min(60)
    };
    let jitter = 800 + u64::from(OsRng.next_u32() % 401);
    Duration::from_millis(base * jitter)
}

#[derive(Debug, PartialEq, Eq)]
pub enum RunExit {
    Shutdown,
    Unauthorized,
    DuplicateRunner,
}

#[derive(Debug)]
enum ConnectionEnd {
    Closed(u16),
    Transport(anyhow::Error),
    State(anyhow::Error),
}

struct Running {
    stop: CancellationToken,
    input: Option<mpsc::Sender<Object>>,
}

/// Owns the identity, durable job state, and connection for one runner.
pub struct Runner {
    config: Config,
    url: Url,
    version: String,
    signing_key: Arc<SigningKey>,
    blobs: BlobClient,
    release_key: VerifyingKey,
    hub_key: VerifyingKey,
    registry: Registry,
    directory: PathBuf,
    system: System,
    outbox: Arc<Outbox>,
    running: HashMap<JobRef, Running>,
    jobs: JoinSet<(JobRef, anyhow::Result<()>)>,
    ready: bool,
    _lock: std::fs::File,
}

impl Runner {
    pub fn open(directory: &Path, version: &str, registry: Registry) -> anyhow::Result<Self> {
        let lock = lock_directory(directory)?;
        let config: Config =
            serde_json::from_slice(&std::fs::read(directory.join("config.json"))?)?;
        let url = endpoint(&config.hub_url, true)?;
        let hub_key = decode_key(&config.hub_signing_key)?;
        let release_key = decode_key(&config.release_signing_key)?;
        let signing_key = Arc::new(read_key(&directory.join("identity.key"))?);
        let state_directory = directory.canonicalize()?;
        let blobs = BlobClient::new(&config, signing_key.clone(), state_directory.clone())?;
        let outbox = Arc::new(Outbox::open(&directory.join("outbox.sqlite"))?);
        Ok(Self {
            config,
            url,
            version: version.into(),
            signing_key,
            blobs,
            release_key,
            hub_key,
            registry,
            directory: state_directory,
            system: System::new(),
            outbox,
            running: HashMap::new(),
            jobs: JoinSet::new(),
            ready: false,
            _lock: lock,
        })
    }

    pub async fn run(mut self, shutdown: CancellationToken) -> anyhow::Result<RunExit> {
        let outcome = tokio::select! {
            biased;
            () = shutdown.cancelled() => Ok(RunExit::Shutdown),
            outcome = self.reconnect(&shutdown) => outcome,
        };
        for job in self.running.values() {
            job.stop.cancel();
        }
        while let Some(result) = self.jobs.join_next().await {
            result?.1?;
        }
        outcome
    }

    async fn reconnect(&mut self, shutdown: &CancellationToken) -> anyhow::Result<RunExit> {
        let mut failures = 0u32;
        let mut outage = Instant::now();
        loop {
            self.ready = false;
            let end = match timeout(IO_TIMEOUT, connect_async(self.url.as_str())).await {
                Ok(Ok((mut socket, _))) => self.session(&mut socket).await,
                Ok(Err(error)) => ConnectionEnd::Transport(error.into()),
                Err(error) => ConnectionEnd::Transport(error.into()),
            };
            if self.ready {
                failures = 0;
                outage = Instant::now();
            }
            let delay = backoff(failures, outage.elapsed());
            let wait = match end {
                ConnectionEnd::Closed(4401) => return Ok(RunExit::Unauthorized),
                ConnectionEnd::Closed(4409) => return Ok(RunExit::DuplicateRunner),
                ConnectionEnd::Closed(4426) => {
                    for job in self.running.values() {
                        job.stop.cancel();
                    }
                    eprintln!("Runner update required. Waiting for an updated binary.");
                    shutdown.cancelled().await;
                    return Ok(RunExit::Shutdown);
                }
                ConnectionEnd::State(error) => return Err(error),
                ConnectionEnd::Closed(4400) => Duration::from_secs(5),
                ConnectionEnd::Closed(code) => {
                    eprintln!("Runner connection closed ({code})");
                    delay
                }
                ConnectionEnd::Transport(error) => {
                    eprintln!("Runner connection interrupted: {error}");
                    delay
                }
            };
            sleep(wait).await;
            failures = failures.saturating_add(1);
        }
    }

    async fn session(&mut self, socket: &mut Socket) -> ConnectionEnd {
        match self.connected(socket).await {
            Ok(code) => ConnectionEnd::Closed(code),
            Err(end) => end,
        }
    }

    async fn connected(&mut self, socket: &mut Socket) -> Result<u16, ConnectionEnd> {
        let mut auth_sent = false;
        let mut cursor = 0;
        let mut heartbeat = interval_at(Instant::now() + HEARTBEAT, HEARTBEAT);
        heartbeat.set_missed_tick_behavior(MissedTickBehavior::Skip);
        let mut last_reply = Instant::now();
        let mut next = None;
        loop {
            if self.ready && next.is_none() {
                next = state(self.outbox.next(cursor))?;
            }
            tokio::select! {
                biased;
                () = sleep_until(last_reply + DEAD) => {
                    return Err(ConnectionEnd::Transport(anyhow::anyhow!("Runner heartbeat timed out")));
                }
                _ = heartbeat.tick() => {
                    if self.ready {
                        let jobs = self.active_jobs();
                        send(socket, Message::Ping { load: Some(self.load()), jobs: Some(jobs) }).await?;
                    }
                }
                joined = self.jobs.join_next(), if !self.jobs.is_empty() => {
                    if let Some(joined) = joined {
                        let (job, result) = state(joined.map_err(anyhow::Error::from))?;
                        self.running.remove(&job);
                        state(result)?;
                    }
                }
                incoming = socket.next() => {
                    match incoming {
                        Some(Ok(Frame::Close(close))) => return Ok(close.map_or(1000, |frame| frame.code.into())),
                        Some(Ok(Frame::Ping(_) | Frame::Pong(_))) => {
                            transport(timeout(IO_TIMEOUT, socket.flush()).await)?;
                        }
                        Some(Ok(frame @ (Frame::Text(_) | Frame::Binary(_)))) => {
                            let message = match parse(frame) {
                                Ok(message) => message,
                                Err(_) => {
                                    send(socket, Message::error(ErrorCode::InvalidMessage, "Invalid runner message")).await?;
                                    continue;
                                }
                            };
                            match message {
                                Message::Challenge { nonce, protocol: 1 } if !auth_sent && nonce.chars().count() >= 32 => {
                                    last_reply = Instant::now();
                                    send(socket, Message::Auth {
                                        runner_id: self.config.runner_id.clone(),
                                        signature: sign(&self.signing_key, &auth_payload(&nonce, &self.config.runner_id)),
                                        version: self.version.clone(),
                                        capabilities: self.registry.capabilities(),
                                        load: Some(self.load()),
                                    }).await?;
                                    auth_sent = true;
                                }
                                Message::Ready { leases, acked } if auth_sent && !self.ready => {
                                    for ack in acked {
                                        state(self.outbox.ack(&ack, true))?;
                                    }
                                    state(self.reconcile(leases))?;
                                    last_reply = Instant::now();
                                    self.ready = true;
                                }
                                Message::Ping { .. } => send(socket, Message::Pong).await?,
                                Message::Pong if self.ready => last_reply = Instant::now(),
                                Message::Error { .. } => {}
                                Message::Unknown => send(socket, Message::error(ErrorCode::Unsupported, "Unknown message type")).await?,
                                message if self.ready => {
                                    self.dispatch(socket, message).await?;
                                    // Dispatch may acknowledge or revoke the next queued frame.
                                    next = None;
                                }
                                _ => send(socket, Message::error(ErrorCode::InvalidMessage, "Runner handshake is incomplete")).await?,
                            }
                        }
                        Some(Ok(_)) => {}
                        Some(Err(error)) => return Err(ConnectionEnd::Transport(error.into())),
                        None => return Ok(1006),
                    }
                }
                _ = self.outbox.changed.notified(), if next.is_none() => {}
                _ = tokio::task::yield_now(), if next.is_some() => {
                    if let Some((id, body)) = next.take() {
                        transport(timeout(IO_TIMEOUT, socket.send(Frame::Text(body.into()))).await)?;
                        cursor = id;
                    }
                }
            }
        }
    }

    fn load(&mut self) -> Load {
        self.system.refresh_cpu_usage();
        self.system.refresh_memory();
        let disks = Disks::new_with_refreshed_list();
        let disk = disks
            .iter()
            .filter(|disk| self.directory.starts_with(disk.mount_point()))
            .max_by_key(|disk| disk.mount_point().components().count());
        let disk_free = disk.map_or(0, |disk| disk.available_space());
        let disk_total = disk.map_or(0, |disk| disk.total_space());
        Load {
            running: self.running.len(),
            cpu: (self.system.global_cpu_usage() / 100.0).clamp(0.0, 1.0),
            cpu_count: i32::try_from(self.system.cpus().len())
                .ok()
                .and_then(std::num::NonZeroI32::new),
            mem: (self.system.used_memory() as f64 / self.system.total_memory().max(1) as f64)
                .clamp(0.0, 1.0),
            disk_free,
            mem_total: self.system.total_memory(),
            mem_used: self.system.used_memory(),
            disk_total,
            disk_used: disk_total.saturating_sub(disk_free),
        }
    }

    fn active_jobs(&self) -> Vec<JobRef> {
        let mut jobs: Vec<_> = self
            .running
            .iter()
            .filter(|(_, running)| !running.stop.is_cancelled())
            .map(|(job, _)| job.clone())
            .collect();
        jobs.sort_unstable();
        jobs
    }

    fn reconcile(&self, leases: Vec<JobRef>) -> anyhow::Result<()> {
        let leases: HashSet<_> = leases.into_iter().collect();
        for (job, running) in &self.running {
            if !leases.contains(job) && self.outbox.revoke(job, true)? {
                running.stop.cancel();
            }
        }
        for job in self.outbox.active()? {
            if self.running.contains_key(&job) {
                continue;
            }
            if leases.contains(&job) {
                let error = JobError {
                    code: "runner_restarted".into(),
                    message: "Runner restarted during the job".into(),
                    retryable: true,
                };
                self.outbox.append(&job, true, |reference| {
                    Ok(Message::JobResult {
                        reference,
                        status: Status::Failed,
                        output: None,
                        error: Some(error),
                        usage: None,
                    })
                })?;
            } else {
                self.outbox.revoke(&job, true)?;
            }
        }
        Ok(())
    }

    async fn dispatch(
        &mut self,
        socket: &mut Socket,
        message: Message,
    ) -> Result<(), ConnectionEnd> {
        let response = match message {
            Message::Ack(reference) => {
                state(self.outbox.ack(&reference, false))?;
                None
            }
            Message::JobAssign(assignment) => return self.assign(socket, *assignment).await,
            Message::JobCancel { job, .. } => {
                if let Some(running) = self.running.get(&job) {
                    running.stop.cancel();
                }
                None
            }
            Message::JobRevoked(job) => {
                if let Some(running) = self.running.get(&job) {
                    running.stop.cancel();
                }
                state(self.outbox.revoke(&job, false))?;
                None
            }
            Message::JobInput { job, data } => match self.running.get(&job) {
                Some(Running {
                    input: Some(input), ..
                }) => input.try_send(data).err().map(|_| {
                    Message::error(ErrorCode::InvalidMessage, "Job input queue unavailable")
                }),
                Some(_) => Some(Message::error(
                    ErrorCode::InvalidMessage,
                    "Job is not interactive",
                )),
                None => Some(Message::error(ErrorCode::UnknownJob, "Job is not running")),
            },
            Message::StreamOpen {
                ref stream_id,
                kind,
                ref cwd,
                ref sig,
                ..
            } if matches!(kind, StreamKind::Terminal)
                && sig.as_deref().is_none_or(|sig| {
                    verify(
                        &self.hub_key,
                        &stream_open_payload(stream_id, kind, cwd.as_deref()),
                        sig,
                    )
                    .is_err()
                }) =>
            {
                Some(Message::error(
                    ErrorCode::InvalidMessage,
                    "Invalid terminal stream signature",
                ))
            }
            Message::UpdateAvailable {
                ref version,
                ref sha256,
                ref sig,
                ..
            } if verify(
                &self.release_key,
                &update_available_payload(version, sha256),
                sig,
            )
            .is_err() =>
            {
                Some(Message::error(
                    ErrorCode::InvalidMessage,
                    "Invalid update signature",
                ))
            }
            _ => Some(Message::error(
                ErrorCode::Unsupported,
                "Message is unsupported by this runner",
            )),
        };
        if let Some(response) = response {
            send(socket, response).await?;
        }
        Ok(())
    }

    async fn assign(
        &mut self,
        socket: &mut Socket,
        assignment: Assignment,
    ) -> Result<(), ConnectionEnd> {
        let job = assignment.job.clone();
        let reject = |reason| Message::JobReject {
            job: job.clone(),
            reason,
            message: None,
        };
        if assignment_payload(&assignment)
            .and_then(|bytes| verify(&self.hub_key, &bytes, &assignment.sig))
            .is_err()
        {
            return send(socket, reject(RejectReason::BadSignature)).await;
        }
        if job.attempt == 0 || job.attempt > i64::MAX as u64 {
            return send(socket, reject(RejectReason::InvalidInput)).await;
        }
        let accept = || Message::JobAccept { job: job.clone() };
        match state(self.outbox.state(&job))? {
            Some(Attempt::Active | Attempt::Finished) => return send(socket, accept()).await,
            Some(Attempt::Revoked) => {
                return send(
                    socket,
                    Message::error(ErrorCode::UnknownJob, "Job lease was revoked"),
                )
                .await;
            }
            None => {}
        }
        let Ok(deadline) = DateTime::parse_from_rfc3339(&assignment.deadline) else {
            return send(socket, reject(RejectReason::InvalidInput)).await;
        };
        if deadline <= Utc::now() {
            return send(socket, reject(RejectReason::Expired)).await;
        }
        let Some(tool) = self.registry.get(&assignment.tool) else {
            return send(socket, reject(RejectReason::UnsupportedTool)).await;
        };
        state(self.outbox.start(&job))?;
        let stop = CancellationToken::new();
        let (input, receiver) = mpsc::channel(64);
        self.running.insert(
            job.clone(),
            Running {
                stop: stop.clone(),
                input: assignment.interactive.then_some(input),
            },
        );
        let context = JobContext {
            job: job.clone(),
            checkpoint: assignment.checkpoint,
            limits: assignment.limits,
            secrets: assignment.secrets,
            cancellation: stop,
            input: receiver,
            outbox: self.outbox.clone(),
            blobs: self.blobs.clone(),
        };
        self.jobs.spawn(async move {
            let result = execute(tool, assignment.input, context).await;
            (assignment.job, result)
        });
        send(socket, accept()).await
    }
}

async fn execute(
    tool: Arc<dyn Tool>,
    input: Object,
    mut context: JobContext,
) -> anyhow::Result<()> {
    let stop = context.cancellation();
    let result = {
        let run = AssertUnwindSafe(tool.run(input, &mut context)).catch_unwind();
        tokio::pin!(run);
        tokio::select! {
            biased;
            () = stop.cancelled() => {
                let _ = timeout(GRACE, &mut run).await;
                None
            }
            result = &mut run => Some(result.unwrap_or_else(|_| Err(JobError::new("internal", "Tool panicked")))),
        }
    };
    let (status, output, error) = match result {
        _ if stop.is_cancelled() => (Status::Cancelled, None, None),
        Some(Ok(output)) => (Status::Succeeded, Some(output), None),
        Some(Err(error)) => (Status::Failed, None, Some(error)),
        None => (Status::Cancelled, None, None),
    };
    let JobContext {
        job,
        outbox,
        secrets,
        ..
    } = context;
    outbox.append(&job, true, |reference| {
        let message = Message::JobResult {
            reference: reference.clone(),
            status,
            output,
            error,
            usage: None,
        };
        Ok(match ensure_no_secrets(&message, &secrets) {
            Ok(()) => message,
            Err(error) => Message::JobResult {
                reference,
                status: Status::Failed,
                output: None,
                error: Some(error),
                usage: None,
            },
        })
    })
}

fn parse(frame: Frame) -> anyhow::Result<Message> {
    let bytes = frame.into_data();
    match bytes.try_into_mut() {
        Ok(mut bytes) => {
            let result = Message::from_wire(&bytes);
            bytes.as_mut().zeroize();
            Ok(result?)
        }
        Err(bytes) => Ok(Message::from_wire(&Zeroizing::new(bytes.to_vec()))?),
    }
}

fn state<T>(result: anyhow::Result<T>) -> Result<T, ConnectionEnd> {
    result.map_err(ConnectionEnd::State)
}

fn transport<T, E: std::error::Error + Send + Sync + 'static>(
    result: Result<Result<T, E>, tokio::time::error::Elapsed>,
) -> Result<T, ConnectionEnd> {
    result
        .map_err(|error| ConnectionEnd::Transport(error.into()))?
        .map_err(|error| ConnectionEnd::Transport(error.into()))
}

async fn send(socket: &mut Socket, message: Message) -> Result<(), ConnectionEnd> {
    let body = state(serde_json::to_string(&message).map_err(Into::into))?;
    transport(timeout(IO_TIMEOUT, socket.send(Frame::Text(body.into()))).await)
}
