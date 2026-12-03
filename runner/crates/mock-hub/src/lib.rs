//! Loopback protocol fixture for runner integration tests.

mod blobs;

use std::{
    collections::{BTreeMap, HashSet},
    sync::Arc,
    time::Duration,
};

use anyhow::{Context, ensure};
use axum::{
    Json, Router,
    extract::{
        State, WebSocketUpgrade,
        ws::{CloseFrame, Message as Frame, WebSocket},
    },
    http::StatusCode,
    response::Response,
    routing::{get, post},
};
use base64::{Engine, engine::general_purpose::STANDARD};
use ed25519_dalek::{SigningKey, VerifyingKey};
use rand_core::{OsRng, RngCore};
use runner_sdk::{
    EnrollRequest, Enrollment, Url,
    protocol::{
        Assignment, JobRef, Message, SeqRef, assignment_payload, auth_payload, decode_key, sign,
        verify,
    },
};
use tokio::{
    net::TcpListener,
    sync::{Mutex, mpsc},
    task::JoinHandle,
    time::{Instant, sleep, timeout},
};

pub const TOKEN: &str = "mock-enrollment-token";
const RUNNER_ID: &str = "runner_00000000000000000000000001";
const LEASE_DURATION: Duration = Duration::from_secs(60);
const TENANT_ID: &str = "tenant_00000000000000000000000001";

pub enum Notice {
    Authenticated,
    Unauthorized,
    Received {
        message: Box<Message>,
        duplicate: bool,
    },
}

struct Settings {
    key: Option<VerifyingKey>,
    commands: Option<mpsc::Sender<Command>>,
    leases: BTreeMap<JobRef, Instant>,
    ready_acks: Vec<SeqRef>,
    auto_ack: bool,
    seen: HashSet<(JobRef, u64)>,
}

impl Settings {
    fn renew(&mut self, job: &JobRef, now: Instant) {
        if let Some(deadline) = self.leases.get_mut(job)
            && *deadline > now
        {
            *deadline = now + LEASE_DURATION;
        }
    }
}

struct Shared {
    signing: SigningKey,
    release: SigningKey,
    settings: Mutex<Settings>,
    notices: mpsc::UnboundedSender<Notice>,
    blobs: Mutex<blobs::Blobs>,
    kill: std::sync::Mutex<tokio_util::sync::CancellationToken>,
}

pub struct Hub {
    pub url: Url,
    shared: Arc<Shared>,
    notices: mpsc::UnboundedReceiver<Notice>,
    server: JoinHandle<()>,
}

enum Command {
    Message(Box<Message>),
    Raw(String),
    Close(u16),
}

impl Hub {
    pub async fn start() -> anyhow::Result<Self> {
        let (send, notices) = mpsc::unbounded_channel();
        let shared = Arc::new(Shared {
            signing: SigningKey::generate(&mut OsRng),
            release: SigningKey::generate(&mut OsRng),
            settings: Mutex::new(Settings {
                key: None,
                commands: None,
                leases: BTreeMap::new(),
                ready_acks: Vec::new(),
                auto_ack: true,
                seen: HashSet::new(),
            }),
            notices: send,
            blobs: Mutex::default(),
            kill: std::sync::Mutex::default(),
        });
        let listener = TcpListener::bind("127.0.0.1:0").await?;
        let url = Url::parse(&format!("http://{}", listener.local_addr()?))?;
        let server = serve(listener, shared.clone());
        Ok(Self {
            url,
            shared,
            notices,
            server,
        })
    }

    /// Simulates an API restart: drops every connection without a close frame,
    /// stays down for `down`, then listens again on the same address.
    pub async fn restart(&mut self, down: Duration) -> anyhow::Result<()> {
        self.server.abort();
        let _ = (&mut self.server).await;
        self.shared.kill.lock().unwrap().cancel();
        sleep(down).await;
        let address = self.url.socket_addrs(|| None)?[0];
        *self.shared.kill.lock().unwrap() = tokio_util::sync::CancellationToken::new();
        self.server = serve(TcpListener::bind(address).await?, self.shared.clone());
        Ok(())
    }

    pub async fn next(&mut self) -> anyhow::Result<Notice> {
        timeout(Duration::from_secs(15), self.notices.recv())
            .await?
            .context("Mock hub notice channel closed")
    }

    pub fn sign(&self, assignment: &mut Assignment) -> anyhow::Result<()> {
        assignment.sig = sign(&self.shared.signing, &assignment_payload(assignment)?);
        Ok(())
    }

    pub async fn set_auto_ack(&self, enabled: bool) {
        self.shared.settings.lock().await.auto_ack = enabled;
    }

    pub async fn set_ready(&self, leases: impl IntoIterator<Item = JobRef>, acked: Vec<SeqRef>) {
        let mut settings = self.shared.settings.lock().await;
        let deadline = Instant::now() + LEASE_DURATION;
        settings.leases = leases.into_iter().map(|job| (job, deadline)).collect();
        settings.ready_acks = acked;
    }

    pub async fn lease_deadline(&self, job: &JobRef) -> Option<Instant> {
        self.shared.settings.lock().await.leases.get(job).copied()
    }

    pub async fn send(&self, message: Message) -> anyhow::Result<()> {
        self.command(Command::Message(Box::new(message))).await
    }

    pub async fn raw(&self, message: &str) -> anyhow::Result<()> {
        self.command(Command::Raw(message.into())).await
    }

    pub async fn close(&self, code: u16) -> anyhow::Result<()> {
        self.command(Command::Close(code)).await
    }

    async fn command(&self, command: Command) -> anyhow::Result<()> {
        let sender = self
            .shared
            .settings
            .lock()
            .await
            .commands
            .clone()
            .context("No authenticated runner connected")?;
        sender
            .send(command)
            .await
            .map_err(|_| anyhow::anyhow!("Mock hub connection closed"))
    }
}

impl Drop for Hub {
    fn drop(&mut self) {
        self.server.abort();
    }
}

fn serve(listener: TcpListener, shared: Arc<Shared>) -> JoinHandle<()> {
    let app = Router::new()
        .route("/runner/v1/enroll", post(enroll))
        .route("/runner/v1", get(upgrade))
        .merge(blobs::routes())
        .with_state(shared);
    tokio::spawn(async move {
        let _ = axum::serve(listener, app).await;
    })
}

async fn enroll(
    State(shared): State<Arc<Shared>>,
    Json(request): Json<EnrollRequest>,
) -> Result<Json<Enrollment>, StatusCode> {
    if request.enroll_token.as_str() != TOKEN {
        return Err(StatusCode::UNAUTHORIZED);
    }
    let key = decode_key(&request.public_key).map_err(|_| StatusCode::BAD_REQUEST)?;
    let mut settings = shared.settings.lock().await;
    if settings.key.is_some() {
        return Err(StatusCode::CONFLICT);
    }
    settings.key = Some(key);
    Ok(Json(Enrollment {
        runner_id: RUNNER_ID.into(),
        tenant_id: TENANT_ID.into(),
        hub_signing_key: STANDARD.encode(shared.signing.verifying_key().as_bytes()),
        release_signing_key: STANDARD.encode(shared.release.verifying_key().as_bytes()),
    }))
}

async fn upgrade(State(shared): State<Arc<Shared>>, socket: WebSocketUpgrade) -> Response {
    let kill = shared.kill.lock().unwrap().clone();
    socket.on_upgrade(move |socket| async move {
        tokio::select! {
            () = kill.cancelled() => {}
            _ = session(socket, shared) => {}
        }
    })
}

async fn session(mut socket: WebSocket, shared: Arc<Shared>) -> anyhow::Result<()> {
    let mut nonce = [0; 32];
    OsRng.fill_bytes(&mut nonce);
    let nonce = STANDARD.encode(nonce);
    send(
        &mut socket,
        &Message::Challenge {
            nonce: nonce.clone(),
            protocol: 1,
        },
    )
    .await?;
    let auth = socket.recv().await.context("No auth frame")??;
    let key = shared.settings.lock().await.key;
    let authenticated = match (key, parse(auth)?) {
        (
            Some(key),
            Message::Auth {
                runner_id,
                signature,
                ..
            },
        ) => {
            runner_id == RUNNER_ID
                && verify(&key, &auth_payload(&nonce, &runner_id), &signature).is_ok()
        }
        _ => false,
    };
    if !authenticated {
        close(&mut socket, 4401).await?;
        shared.notices.send(Notice::Unauthorized)?;
        return Ok(());
    }
    let (commands, mut recv) = mpsc::channel(32);
    let ready = {
        let mut settings = shared.settings.lock().await;
        settings.commands = Some(commands);
        settings
            .leases
            .retain(|_, deadline| *deadline > Instant::now());
        Message::Ready {
            leases: settings.leases.keys().cloned().collect(),
            acked: settings.ready_acks.clone(),
        }
    };
    send(&mut socket, &ready).await?;
    shared.notices.send(Notice::Authenticated)?;
    loop {
        tokio::select! {
            command = recv.recv() => match command {
                Some(Command::Message(message)) => send(&mut socket, &message).await?,
                Some(Command::Raw(body)) => socket.send(Frame::Text(body.into())).await?,
                Some(Command::Close(code)) => {
                    close(&mut socket, code).await?;
                    break;
                }
                None => break,
            },
            frame = socket.recv() => match frame {
                Some(Ok(frame @ (Frame::Text(_) | Frame::Binary(_)))) => {
                    let message = parse(frame)?;
                    let ping = matches!(message, Message::Ping { .. });
                    let sequence = message.sequence();
                    let (duplicate, auto_ack) = {
                        let mut settings = shared.settings.lock().await;
                        let now = Instant::now();
                        match &message {
                            Message::JobAccept { job } => {
                                settings.leases.entry(job.clone()).or_insert(now + LEASE_DURATION);
                            }
                            Message::JobResult { reference, .. } => {
                                settings.leases.remove(&reference.job);
                            }
                            Message::Ping { jobs: Some(jobs), .. } => {
                                for job in jobs {
                                    settings.renew(job, now);
                                }
                            }
                            _ => {
                                if let Some(sequence) = &sequence {
                                    settings.renew(&sequence.job, now);
                                }
                            }
                        }
                        let duplicate = sequence.as_ref().is_some_and(|seq| !settings.seen.insert((seq.job.clone(), seq.seq)));
                        (duplicate, settings.auto_ack)
                    };
                    shared.notices.send(Notice::Received { message: Box::new(message), duplicate })?;
                    if ping {
                        send(&mut socket, &Message::Pong).await?;
                    }
                    if let Some(sequence) = sequence.filter(|_| auto_ack) {
                        send(&mut socket, &Message::Ack(sequence)).await?;
                    }
                }
                Some(Ok(Frame::Close(_))) | None => break,
                Some(Ok(_)) => {}
                Some(Err(error)) => return Err(error.into()),
            },
        }
    }
    Ok(())
}

async fn close(socket: &mut WebSocket, code: u16) -> anyhow::Result<()> {
    socket
        .send(Frame::Close(Some(CloseFrame {
            code,
            reason: "Mock hub close".into(),
        })))
        .await?;
    Ok(())
}

async fn send(socket: &mut WebSocket, message: &Message) -> anyhow::Result<()> {
    socket
        .send(Frame::Text(serde_json::to_string(message)?.into()))
        .await?;
    Ok(())
}

fn parse(frame: Frame) -> anyhow::Result<Message> {
    ensure!(
        matches!(frame, Frame::Text(_) | Frame::Binary(_)),
        "Unexpected frame"
    );
    Ok(serde_json::from_slice(&frame.into_data())?)
}
