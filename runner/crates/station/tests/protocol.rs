use std::{
    fs,
    os::unix::fs::{PermissionsExt, symlink},
    path::PathBuf,
    time::Duration,
};

use aihub_station::registry;
use async_trait::async_trait;
use mock_hub::{Hub, Notice, TOKEN};
use runner_sdk::{
    JobContext, Registry, RunExit, Runner, Tool, Zeroizing, enroll,
    protocol::{
        Assignment, ErrorCode, Event, JobError, JobRef, Message, Object, RejectReason, SeqRef,
        Status,
    },
};
use serde_json::{Value, json};
use tempfile::TempDir;
use tokio::{
    task::JoinHandle,
    time::{sleep, timeout},
};
use tokio_util::sync::CancellationToken;

const VERSION: &str = "test";

struct Fixture {
    hub: Hub,
    state: PathBuf,
    worktrees: PathBuf,
    _root: TempDir,
}

impl Fixture {
    async fn new() -> Self {
        let root = tempfile::tempdir_in(env!("CARGO_MANIFEST_DIR")).unwrap();
        let state = root.path().join("state");
        let worktrees = root.path().join("worktrees");
        fs::create_dir_all(worktrees.join("main")).unwrap();
        Self {
            hub: Hub::start().await.unwrap(),
            state,
            worktrees,
            _root: root,
        }
    }

    fn registry(&self) -> Registry {
        registry(&self.worktrees).unwrap()
    }

    async fn enroll(&self, registry: &Registry) {
        enroll(
            &self.state,
            self.hub.url.clone(),
            Zeroizing::new(TOKEN.into()),
            "station",
            VERSION,
            registry.capabilities(),
        )
        .await
        .unwrap();
    }

    fn run(&self, registry: Registry) -> Running {
        let runner = Runner::open(&self.state, VERSION, registry).unwrap();
        let stop = CancellationToken::new();
        Running {
            task: tokio::spawn(runner.run(stop.clone())),
            stop,
        }
    }

    async fn start(&mut self) -> Running {
        let registry = self.registry();
        self.enroll(&registry).await;
        let running = self.run(registry);
        self.authenticated().await;
        running
    }

    async fn authenticated(&mut self) {
        assert!(matches!(
            self.hub.next().await.unwrap(),
            Notice::Authenticated
        ));
    }

    async fn received(&mut self) -> (Message, bool) {
        let Notice::Received { message, duplicate } = self.hub.next().await.unwrap() else {
            panic!("Expected a runner message")
        };
        (*message, duplicate)
    }

    async fn assign(&self, assignment: Assignment) {
        self.hub
            .send(Message::JobAssign(Box::new(assignment)))
            .await
            .unwrap();
    }

    async fn ack(&self, reference: SeqRef) {
        self.hub.send(Message::Ack(reference)).await.unwrap();
    }

    async fn accepted(&mut self, expected: &JobRef) {
        assert!(
            matches!(self.received().await, (Message::JobAccept { job, .. }, false) if job == *expected)
        );
    }

    async fn result(&mut self, job: &JobRef) -> (Status, Option<Object>, Option<JobError>) {
        loop {
            match self.received().await {
                (
                    Message::JobResult {
                        reference,
                        status,
                        output,
                        error,
                        ..
                    },
                    false,
                ) if reference.job == *job => {
                    return (status, output, error);
                }
                (Message::JobEvent { reference, .. }, false) if reference.job == *job => {}
                _ => panic!("Expected a job event or result"),
            }
        }
    }

    async fn call(
        &mut self,
        id: u32,
        tool: &str,
        input: Value,
    ) -> (Status, Option<Object>, Option<JobError>) {
        let assignment = assignment(&self.hub, id, tool, input);
        let job = assignment.job.clone();
        self.assign(assignment).await;
        self.accepted(&job).await;
        self.result(&job).await
    }

    fn workspace(&self, path: &str) -> PathBuf {
        self.worktrees.join("main").join(path)
    }
}

struct Running {
    task: JoinHandle<anyhow::Result<RunExit>>,
    stop: CancellationToken,
}

impl Running {
    async fn finish(self) -> RunExit {
        timeout(Duration::from_secs(12), self.task)
            .await
            .unwrap()
            .unwrap()
            .unwrap()
    }

    async fn shutdown(self) {
        self.stop.cancel();
        assert_eq!(self.finish().await, RunExit::Shutdown);
    }
}

fn assignment(hub: &Hub, id: u32, tool: &str, input: Value) -> Assignment {
    let mut assignment = Assignment {
        job: JobRef {
            job_id: format!("job_{id:026}"),
            attempt: 1,
        },
        task_id: "task_00000000000000000000000001".into(),
        tool: tool.into(),
        input: input.as_object().unwrap().clone(),
        checkpoint: None,
        deadline: (chrono::Utc::now() + chrono::Duration::minutes(2)).to_rfc3339(),
        interactive: false,
        secrets: Default::default(),
        limits: None,
        sig: String::new(),
    };
    hub.sign(&mut assignment).unwrap();
    assignment
}

#[tokio::test]
async fn enrollment_auth_and_unknown_message() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    assert_eq!(
        fs::metadata(fixture.state.join("identity.key"))
            .unwrap()
            .permissions()
            .mode()
            & 0o777,
        0o600
    );
    fixture
        .hub
        .raw(r#"{"type":"future.command","extra":true}"#)
        .await
        .unwrap();
    assert!(matches!(
        fixture.received().await.0,
        Message::Error {
            code: ErrorCode::Unsupported,
            ..
        }
    ));
    fixture
        .hub
        .raw(r#"{"type":"ping","future_field":123}"#)
        .await
        .unwrap();
    assert!(matches!(fixture.received().await.0, Message::Pong));
    running.shutdown().await;
}

#[tokio::test]
async fn invalid_auth_stops_on_4401() {
    let mut fixture = Fixture::new().await;
    let registry = fixture.registry();
    fixture.enroll(&registry).await;
    fs::write(fixture.state.join("identity.key"), [9; 32]).unwrap();
    let running = fixture.run(registry);
    assert!(matches!(
        fixture.hub.next().await.unwrap(),
        Notice::Unauthorized
    ));
    assert_eq!(running.finish().await, RunExit::Unauthorized);
}

#[tokio::test]
async fn runs_tools_and_keeps_assign_idempotent() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let input = json!({"worktree_id":"main","command":"printf 'hello\n'; printf 'warning\n' >&2; printf x >> count; exit 7","timeout_s":5});
    let job = assignment(&fixture.hub, 1, "exec.run", input.clone()).job;
    fixture
        .assign(assignment(&fixture.hub, 1, "exec.run", input.clone()))
        .await;
    fixture.accepted(&job).await;

    for expected in 1..=3 {
        let (message, duplicate) = fixture.received().await;
        assert!(!duplicate);
        assert_eq!(message.sequence().unwrap().seq, expected);
        match message {
            Message::JobEvent {
                event: Event::Log { .. },
                ..
            } if expected < 3 => {}
            Message::JobResult {
                status: Status::Succeeded,
                output: Some(output),
                ..
            } if expected == 3 => {
                assert_eq!(output["exit_code"], 7);
                assert_eq!(output["stdout_tail"], "hello\n");
                assert_eq!(output["stderr_tail"], "warning\n");
            }
            _ => panic!("Unexpected tool response"),
        }
    }
    fixture
        .assign(assignment(&fixture.hub, 1, "exec.run", input))
        .await;
    fixture.accepted(&job).await;
    let (status, output, _) = fixture
        .call(2, "fs.read", json!({"worktree_id":"main","path":"count"}))
        .await;
    assert_eq!(status, Status::Succeeded);
    assert_eq!(output.unwrap()["content"], "x");
    running.shutdown().await;
}

#[tokio::test]
async fn rejects_bad_signature_unsupported_tool_and_expired_job() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let mut bad = assignment(
        &fixture.hub,
        1,
        "fs.write",
        json!({"worktree_id":"main","path":"bad","content":"a"}),
    );
    bad.input.insert("content".into(), json!("tampered"));
    fixture.assign(bad).await;
    assert!(matches!(
        fixture.received().await.0,
        Message::JobReject {
            reason: RejectReason::BadSignature,
            ..
        }
    ));
    assert!(!fixture.workspace("bad").exists());

    fixture
        .assign(assignment(&fixture.hub, 2, "not.registered", json!({})))
        .await;
    assert!(matches!(
        fixture.received().await.0,
        Message::JobReject {
            reason: RejectReason::UnsupportedTool,
            ..
        }
    ));

    let mut expired = assignment(&fixture.hub, 3, "fs.read", json!({}));
    expired.deadline = "2000-01-01T00:00:00Z".into();
    fixture.hub.sign(&mut expired).unwrap();
    fixture.assign(expired).await;
    assert!(matches!(
        fixture.received().await.0,
        Message::JobReject {
            reason: RejectReason::Expired,
            ..
        }
    ));
    running.shutdown().await;
}

#[tokio::test]
async fn reconnect_replays_only_unacked_events_and_hub_deduplicates() {
    let mut fixture = Fixture::new().await;
    fixture.hub.set_auto_ack(false).await;
    let running = fixture.start().await;
    let assignment = assignment(
        &fixture.hub,
        1,
        "exec.run",
        json!({
            "worktree_id":"main",
            "command":"echo first; echo second; while [ ! -f gate ]; do sleep 0.05; done; echo third",
            "timeout_s":12
        }),
    );
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    let (first, duplicate) = fixture.received().await;
    assert!(!duplicate);
    let first = first.sequence().unwrap();
    assert_eq!(first.seq, 1);
    let (second, duplicate) = fixture.received().await;
    assert!(!duplicate);
    let second = second.sequence().unwrap();
    assert_eq!(second.seq, 2);
    fixture.hub.set_ready([job.clone()], vec![first]).await;
    fixture.hub.close(1001).await.unwrap();
    fixture.authenticated().await;

    let (replayed, duplicate) = fixture.received().await;
    assert!(duplicate);
    assert_eq!(replayed.sequence().unwrap().seq, second.seq);
    assert!(
        matches!(replayed, Message::JobEvent { event: Event::Log { text: Some(text), .. }, .. } if text == "second")
    );
    fixture.ack(second).await;
    fixture.hub.set_auto_ack(true).await;
    fs::write(fixture.workspace("gate"), "").unwrap();
    let (third, duplicate) = fixture.received().await;
    assert!(!duplicate);
    assert_eq!(third.sequence().unwrap().seq, 3);
    assert!(
        matches!(third, Message::JobEvent { event: Event::Log { text: Some(text), .. }, .. } if text == "third")
    );
    assert_eq!(fixture.result(&job).await.0, Status::Succeeded);
    running.shutdown().await;
}

#[tokio::test]
async fn cancels_the_process_group_gracefully() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let assignment = assignment(
        &fixture.hub,
        1,
        "exec.run",
        json!({
            "worktree_id":"main",
            "command":"trap 'touch stopped; exit 0' TERM; echo started; while :; do sleep 1; done",
            "timeout_s":30
        }),
    );
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    assert!(matches!(
        fixture.received().await.0,
        Message::JobEvent {
            event: Event::Log { .. },
            ..
        }
    ));
    fixture
        .hub
        .send(Message::JobCancel {
            job: job.clone(),
            reason: Some("test".into()),
        })
        .await
        .unwrap();
    assert_eq!(fixture.result(&job).await.0, Status::Cancelled);
    assert!(fixture.workspace("stopped").exists());
    running.shutdown().await;
}

#[tokio::test]
async fn rejects_path_escapes_and_write_conflicts() {
    let mut fixture = Fixture::new().await;
    let outside = fixture.worktrees.join("outside");
    fs::create_dir(&outside).unwrap();
    fs::write(outside.join("secret"), "outside").unwrap();
    symlink(&outside, fixture.workspace("link")).unwrap();
    symlink(&outside, fixture.worktrees.join("alias")).unwrap();
    fs::write(fixture.workspace("saved"), "original").unwrap();
    let running = fixture.start().await;

    for (id, path) in ["../outside/secret", "/etc/passwd", "link/secret"]
        .into_iter()
        .enumerate()
    {
        let (status, _, error) = fixture
            .call(
                id as u32 + 1,
                "fs.read",
                json!({"worktree_id":"main","path":path}),
            )
            .await;
        assert_eq!(status, Status::Failed);
        assert_eq!(error.unwrap().code, "invalid_input", "{path}");
    }
    for (id, tool, input) in [
        (
            4,
            "fs.delete",
            json!({"worktree_id":"main","paths":["saved","link/secret"]}),
        ),
        (
            5,
            "exec.run",
            json!({"worktree_id":"main","app":"link","command":"pwd","timeout_s":1}),
        ),
        (6, "fs.read", json!({"worktree_id":"alias","path":"secret"})),
    ] {
        let (status, _, error) = fixture.call(id, tool, input).await;
        assert_eq!(status, Status::Failed);
        assert_eq!(error.unwrap().code, "invalid_input", "{tool}");
    }
    let (status, _, error) = fixture
        .call(
            7,
            "fs.write",
            json!({
                "worktree_id":"main","path":"saved","content":"new","expected_sha256":"wrong"
            }),
        )
        .await;
    assert_eq!(status, Status::Failed);
    assert_eq!(error.unwrap().code, "conflict");
    assert_eq!(
        fs::read_to_string(fixture.workspace("saved")).unwrap(),
        "original"
    );
    assert_eq!(
        fs::read_to_string(outside.join("secret")).unwrap(),
        "outside"
    );
    running.shutdown().await;
}

#[tokio::test]
async fn writes_reads_lists_and_deletes_files() {
    let mut fixture = Fixture::new().await;
    fs::create_dir(fixture.workspace("sub")).unwrap();
    fs::write(fixture.workspace(".gitignore"), "ignored.txt\n").unwrap();
    fs::write(fixture.workspace("sub/.gitignore"), "/hidden\n").unwrap();
    fs::write(fixture.workspace("sub/ignored.txt"), "").unwrap();
    fs::write(fixture.workspace("sub/hidden"), "").unwrap();
    let running = fixture.start().await;
    let (_, written, _) = fixture
        .call(
            1,
            "fs.write",
            json!({"worktree_id":"main","path":"sub/file","content":"hello"}),
        )
        .await;
    let hash = &written.unwrap()["sha256"];
    let (status, _, _) = fixture
        .call(
            2,
            "fs.write",
            json!({
                "worktree_id":"main","path":"sub/file","content":"world","expected_sha256":hash
            }),
        )
        .await;
    assert_eq!(status, Status::Succeeded);
    let (_, read, _) = fixture
        .call(
            3,
            "fs.read",
            json!({"worktree_id":"main","path":"sub/file","offset":1,"length":3}),
        )
        .await;
    assert_eq!(read.unwrap()["content"], "orl");
    let (_, tree, _) = fixture
        .call(
            4,
            "fs.tree",
            json!({"worktree_id":"main","path":"sub","depth":2,"ignore_gitignored":true}),
        )
        .await;
    let tree = tree.unwrap();
    let paths: Vec<_> = tree["entries"]
        .as_array()
        .unwrap()
        .iter()
        .map(|entry| entry["path"].as_str().unwrap())
        .collect();
    assert_eq!(paths, ["sub/.gitignore", "sub/file"]);
    assert_eq!(
        fixture
            .call(
                5,
                "fs.delete",
                json!({"worktree_id":"main","paths":["sub"]})
            )
            .await
            .0,
        Status::Succeeded
    );
    assert!(!fixture.workspace("sub").exists());
    running.shutdown().await;
}

struct Interactive;

#[async_trait]
impl Tool for Interactive {
    fn name(&self) -> &'static str {
        "test.interactive"
    }

    async fn run(&self, _input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        assert_eq!(context.secret("TOKEN"), Some("sensitive-test-string"));
        let input = context
            .next_input()
            .await
            .ok_or_else(|| JobError::new("closed", "Input closed"))?;
        context.checkpoint(Object::new(), None)?;
        Ok(input)
    }
}

#[tokio::test]
async fn routes_interactive_input_and_replays_disk_outbox_after_restart() {
    let mut fixture = Fixture::new().await;
    fixture.hub.set_auto_ack(false).await;
    let mut registry = fixture.registry();
    registry.register(Interactive).unwrap();
    fixture.enroll(&registry).await;
    let running = fixture.run(registry);
    fixture.authenticated().await;

    let mut assignment = assignment(&fixture.hub, 1, "test.interactive", json!({}));
    assignment.interactive = true;
    assignment.secrets.insert(
        "TOKEN".into(),
        Zeroizing::new("sensitive-test-string".into()),
    );
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    fixture
        .hub
        .send(Message::JobInput {
            job: job.clone(),
            data: json!({"message": "continue"}).as_object().unwrap().clone(),
        })
        .await
        .unwrap();
    assert!(
        matches!(fixture.received().await.0, Message::JobCheckpoint { reference, .. } if reference.seq == 1)
    );
    assert_eq!(fixture.result(&job).await.1.unwrap()["message"], "continue");
    running.shutdown().await;

    let bytes = fs::read(fixture.state.join("outbox.sqlite")).unwrap();
    assert!(
        !bytes
            .windows(b"sensitive-test-string".len())
            .any(|chunk| chunk == b"sensitive-test-string")
    );
    fixture
        .hub
        .set_ready(
            [],
            vec![SeqRef {
                job: job.clone(),
                seq: 1,
            }],
        )
        .await;
    let running = fixture.run(fixture.registry());
    fixture.authenticated().await;
    assert!(
        matches!(fixture.received().await, (Message::JobResult { reference, .. }, true) if reference.job == job && reference.seq == 2)
    );
    running.shutdown().await;
}

#[tokio::test]
async fn reconnect_stops_jobs_missing_from_ready_leases() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let assignment = assignment(
        &fixture.hub,
        1,
        "exec.run",
        json!({
            "worktree_id":"main",
            "command":"trap 'touch revoked; exit 0' TERM; echo started; while :; do sleep 1; done",
            "timeout_s":20
        }),
    );
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    assert!(matches!(
        fixture.received().await.0,
        Message::JobEvent { .. }
    ));
    fixture.hub.set_ready([], vec![]).await;
    fixture.hub.close(1001).await.unwrap();
    fixture.authenticated().await;

    timeout(Duration::from_secs(3), async {
        while !fixture.workspace("revoked").exists() {
            sleep(Duration::from_millis(25)).await;
        }
    })
    .await
    .unwrap();
    fixture
        .hub
        .send(Message::Ping {
            load: None,
            jobs: None,
        })
        .await
        .unwrap();
    assert!(matches!(fixture.received().await.0, Message::Pong));
    running.shutdown().await;
}

#[tokio::test]
async fn force_kills_commands_that_ignore_cancellation() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let assignment = assignment(
        &fixture.hub,
        1,
        "exec.run",
        json!({
            "worktree_id":"main",
            "command":"trap '' TERM; echo $$; while :; do sleep 1; done",
            "timeout_s":30
        }),
    );
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    let (message, _) = fixture.received().await;
    let Message::JobEvent {
        event: Event::Log {
            text: Some(pid), ..
        },
        ..
    } = message
    else {
        panic!("Expected the command PID")
    };
    let pid = nix::unistd::Pid::from_raw(pid.parse().unwrap());
    let started = tokio::time::Instant::now();
    fixture
        .hub
        .send(Message::JobCancel {
            job: job.clone(),
            reason: None,
        })
        .await
        .unwrap();
    assert_eq!(fixture.result(&job).await.0, Status::Cancelled);
    assert!(started.elapsed() >= Duration::from_secs(10));
    timeout(Duration::from_secs(2), async {
        while nix::sys::signal::kill(pid, None) != Err(nix::errno::Errno::ESRCH) {
            sleep(Duration::from_millis(25)).await;
        }
    })
    .await
    .unwrap();
    running.shutdown().await;
}

#[tokio::test]
async fn duplicate_connection_stops_and_old_protocol_waits_for_update() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    fixture.hub.close(4409).await.unwrap();
    assert_eq!(running.finish().await, RunExit::DuplicateRunner);

    let running = fixture.run(fixture.registry());
    fixture.authenticated().await;
    fixture.hub.close(4426).await.unwrap();
    assert!(
        timeout(Duration::from_millis(1200), fixture.hub.next())
            .await
            .is_err()
    );
    assert!(!running.task.is_finished());
    running.shutdown().await;
}

#[tokio::test]
async fn command_timeout_reports_failure() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let (status, _, error) = fixture
        .call(
            1,
            "exec.run",
            json!({
                "worktree_id": "main",
                "command": "sleep 30",
                "timeout_s": 1
            }),
        )
        .await;
    assert_eq!(status, Status::Failed);
    assert_eq!(error.unwrap().code, "timeout");
    running.shutdown().await;
}

#[tokio::test]
async fn transfers_large_ranges_and_rejects_a_bad_digest_before_commit() {
    use runner_sdk::protocol::sha256_hex;

    let mut fixture = Fixture::new().await;
    let contents: Vec<_> = (0..400_000).map(|index| (index % 251) as u8).collect();
    fs::write(fixture.workspace("large"), &contents).unwrap();
    fs::write(fixture.workspace("copy"), "keep").unwrap();
    let running = fixture.start().await;
    let (status, output, error) = fixture
        .call(
            1,
            "fs.read",
            json!({
                "worktree_id": "main", "path": "large", "offset": 13, "length": 300_000,
            }),
        )
        .await;
    assert_eq!(status, Status::Succeeded, "{error:?}");
    let blob = output.unwrap().remove("blob").unwrap();
    let expected = &contents[13..300_013];
    assert_eq!(blob["size"], expected.len());
    assert_eq!(blob["sha256"], sha256_hex(expected));

    let (status, output, error) = fixture
        .call(
            4,
            "fs.read",
            json!({
                "worktree_id": "main", "path": "large", "offset": 13, "length": 300_000,
                "blob_id": blob["blob_id"],
            }),
        )
        .await;
    assert_eq!(status, Status::Succeeded, "{error:?}");
    assert_eq!(output.unwrap()["blob"], blob);

    let mut invalid = blob.clone();
    invalid["sha256"] = json!(sha256_hex(b"tampered"));
    let (status, _, error) = fixture
        .call(
            2,
            "fs.write",
            json!({
                "worktree_id": "main", "path": "copy", "blob": invalid,
            }),
        )
        .await;
    assert_eq!(status, Status::Failed);
    assert_eq!(error.unwrap().message, "Blob SHA-256 mismatch");
    assert_eq!(fs::read(fixture.workspace("copy")).unwrap(), b"keep");

    let (status, output, error) = fixture
        .call(
            3,
            "fs.write",
            json!({
                "worktree_id": "main", "path": "copy", "blob": blob,
                "expected_sha256": sha256_hex(b"keep"),
            }),
        )
        .await;
    assert_eq!(status, Status::Succeeded, "{error:?}");
    assert_eq!(output.unwrap()["sha256"], sha256_hex(expected));
    assert_eq!(fs::read(fixture.workspace("copy")).unwrap(), expected);
    running.shutdown().await;
}

#[tokio::test]
async fn mock_hub_rejects_invalid_blob_authorization() {
    use ed25519_dalek::SigningKey;
    use runner_sdk::{
        Config,
        protocol::{blob_payload, sha256_hex, sign},
    };

    let fixture = Fixture::new().await;
    fixture.enroll(&fixture.registry()).await;
    let config: Config =
        serde_json::from_slice(&fs::read(fixture.state.join("config.json")).unwrap()).unwrap();
    let key = SigningKey::from_bytes(
        &fs::read(fixture.state.join("identity.key"))
            .unwrap()
            .try_into()
            .unwrap(),
    );
    let path = "/runner/v1/blobs/blob_00000000000000000000000001";
    let url = fixture.hub.url.join(path).unwrap();
    let now = chrono::Utc::now().timestamp();
    for (method, timestamp, body) in [
        ("PUT", now, b"".as_slice()),
        ("GET", now - 61, b""),
        ("GET", now, b"different"),
    ] {
        let timestamp = timestamp.to_string();
        let payload = blob_payload(method, path, &timestamp, &sha256_hex(body));
        let response = reqwest::Client::new()
            .get(url.clone())
            .header(
                "Authorization",
                format!(
                    "Runner {}.{}.{}",
                    config.runner_id,
                    timestamp,
                    sign(&key, &payload)
                ),
            )
            .send()
            .await
            .unwrap();
        assert_eq!(response.status(), reqwest::StatusCode::UNAUTHORIZED);
    }
    let timestamp = now.to_string();
    let payload = blob_payload("GET", path, &timestamp, &sha256_hex(b""));
    let response = reqwest::Client::new()
        .get(url)
        .header(
            "Authorization",
            format!(
                "Runner {}.{}.{}",
                config.runner_id,
                timestamp,
                sign(&key, &payload)
            ),
        )
        .send()
        .await
        .unwrap();
    assert_eq!(response.status(), reqwest::StatusCode::NOT_FOUND);
}

struct Quiet;

#[async_trait]
impl Tool for Quiet {
    fn name(&self) -> &'static str {
        "test.quiet"
    }

    async fn run(&self, _: Object, context: &mut JobContext) -> Result<Object, JobError> {
        context.cancellation().cancelled().await;
        Ok(Object::new())
    }
}

#[tokio::test]
async fn renews_a_quiet_jobs_lease_in_ping_without_events() {
    let mut fixture = Fixture::new().await;
    let mut registry = fixture.registry();
    registry.register(Quiet).unwrap();
    fixture.enroll(&registry).await;
    let running = fixture.run(registry);
    fixture.authenticated().await;
    let assignment = assignment(&fixture.hub, 1, "test.quiet", json!({}));
    let job = assignment.job.clone();
    fixture.assign(assignment).await;
    fixture.accepted(&job).await;
    let initial = fixture.hub.lease_deadline(&job).await.unwrap();

    tokio::time::pause();
    tokio::time::advance(Duration::from_secs(15)).await;
    tokio::time::resume();

    let (
        Message::Ping {
            load: Some(load),
            jobs: Some(jobs),
        },
        false,
    ) = fixture.received().await
    else {
        panic!("Expected a heartbeat with load and active jobs");
    };
    assert_eq!(jobs.as_slice(), std::slice::from_ref(&job));
    assert!(load.cpu_count.is_some_and(|count| count.get() > 0));
    assert!(fixture.hub.lease_deadline(&job).await.unwrap() > initial);

    fixture
        .hub
        .send(Message::JobCancel {
            job: job.clone(),
            reason: None,
        })
        .await
        .unwrap();
    assert!(
        matches!(fixture.received().await, (Message::JobResult { reference, status: Status::Cancelled, .. }, false)
            if reference.job == job && reference.seq == 1
        )
    );
    running.shutdown().await;
}

#[tokio::test]
async fn exec_creates_missing_worktree_when_asked() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    let missing = json!({"worktree_id":"fresh","command":"pwd","timeout_s":5});
    let (status, _, _) = fixture.call(1, "exec.run", missing).await;
    assert_eq!(status, Status::Failed);
    let create = json!({"worktree_id":"fresh","create_worktree":true,"command":"printf ok > f","timeout_s":5});
    let (status, _, _) = fixture.call(2, "exec.run", create).await;
    assert_eq!(status, Status::Succeeded);
    let (_, output, _) = fixture
        .call(3, "fs.read", json!({"worktree_id":"fresh","path":"f"}))
        .await;
    assert_eq!(output.unwrap()["content"], "ok");
    running.shutdown().await;
}

const STUB_CLAUDE: &str = r#"#!/bin/bash
read -r first
echo '{"type":"system","subtype":"init","session_id":"s1"}'
echo '{"type":"assistant","message":{"content":[{"type":"tool_use","id":"t1","name":"Write","input":{"file_path":"site/extensions/stub.obj","content":"hi"}}]}}'
echo '{"type":"control_request","request_id":"r1","request":{"subtype":"can_use_tool","tool_name":"Write","input":{"file_path":"site/extensions/stub.obj","content":"hi"}}}'
read -r reply
case "$reply" in *'"allow"'*) echo hi > site/extensions/stub.obj;; esac
echo '{"type":"result","subtype":"success","is_error":false,"result":"done","total_cost_usd":0.01,"usage":{"input_tokens":1,"output_tokens":2}}'
"#;

fn git(dir: &std::path::Path, args: &[&str]) {
    let status = std::process::Command::new("git")
        .args(["-c", "user.name=t", "-c", "user.email=t@t"])
        .args(args)
        .current_dir(dir)
        .status()
        .unwrap();
    assert!(status.success());
}

#[tokio::test]
async fn agent_cli_relays_permissions_reports_changes_and_reverts() {
    let mut fixture = Fixture::new().await;
    let stub = fixture.worktrees.join("stub-claude");
    fs::write(&stub, STUB_CLAUDE).unwrap();
    fs::set_permissions(&stub, fs::Permissions::from_mode(0o755)).unwrap();
    // SAFETY: only this test reads the variable and nothing mutates the environment concurrently.
    unsafe { std::env::set_var("AIHUB_AGENT_BIN_CLAUDE_CODE", &stub) };
    let main = fixture.worktrees.join("main");
    fs::write(main.join("keep.txt"), "one\n").unwrap();
    fs::write(main.join(".gitignore"), "/site/*\n").unwrap();
    git(&main, &["init", "-q", "-b", "main"]);
    git(&main, &["add", "-A"]);
    git(&main, &["commit", "-qm", "init"]);
    fs::create_dir_all(main.join("site/extensions")).unwrap();
    fs::write(main.join("site/extensions/seed.obj"), "base").unwrap();
    let _running = fixture.start().await;
    let (status, output, error) = fixture.call(1, "vcs.worktree.add",
        json!({"worktree_id":"main","task_id":"task1","start":"main","tracked_paths":["site/extensions/"]})).await;
    assert!(matches!(status, Status::Succeeded), "{error:?}");
    assert_eq!(output.unwrap()["worktree_id"], "main-task1");
    let task = fixture.worktrees.join("main-task1");
    assert_eq!(
        fs::read(task.join("site/extensions/seed.obj")).unwrap(),
        b"base"
    );

    let mut call = assignment(
        &fixture.hub,
        2,
        "agent.cli",
        json!({"worktree_id": "main-task1", "engine": "claude-code", "prompt": "make a file", "model": "m"}),
    );
    call.interactive = true;
    let job = call.job.clone();
    fixture.assign(call).await;
    fixture.accepted(&job).await;
    loop {
        let (message, _) = fixture.received().await;
        if let Message::JobEvent {
            event: Event::Agent { agent: Some(agent) },
            ..
        } = message
            && let Some(data) = agent.data
            && data.get("request_id").is_some()
        {
            assert_eq!(data["tool"], "Write");
            assert_eq!(data["new_file"], true);
            assert_eq!(data["input"]["file_path"], "site/extensions/stub.obj");
            break;
        }
    }
    fixture
        .hub
        .send(Message::JobInput {
            job: job.clone(),
            data: json!({"type": "permission_decision", "request_id": "r1", "decision": "allow"})
                .as_object()
                .unwrap()
                .clone(),
        })
        .await
        .unwrap();
    let (status, output, error) = fixture.result(&job).await;
    assert!(matches!(status, Status::Succeeded), "{error:?}");
    let output = output.unwrap();
    assert_eq!(output["session"], "s1");
    assert_eq!(output["summary"], "done");
    assert_eq!(output["files"][0]["path"], "site/extensions/stub.obj");
    assert_eq!(output["files"][0]["change"], "added");
    assert!(
        fs::read_to_string(task.join("site/extensions/stub.obj"))
            .unwrap()
            .contains("hi")
    );

    let (status, _, _) = fixture
        .call(
            3,
            "agent.revert",
            json!({"worktree_id": "main-task1", "baseline_tree": output["baseline_tree"], "paths": ["site/extensions/stub.obj"]}),
        )
        .await;
    assert!(matches!(status, Status::Succeeded));
    assert!(!task.join("site/extensions/stub.obj").exists());
    assert!(!main.join("site/extensions/stub.obj").exists());
}

#[tokio::test]
async fn reconnects_quickly_after_hub_restart() {
    let mut fixture = Fixture::new().await;
    let running = fixture.start().await;
    // Hub is down for 5 s: attempts fail with connection refused, then it returns.
    fixture.hub.restart(Duration::from_secs(5)).await.unwrap();
    let back = std::time::Instant::now();
    fixture.authenticated().await;
    assert!(
        back.elapsed() < Duration::from_secs(5),
        "reconnect took {:?}",
        back.elapsed()
    );
    running.shutdown().await;
}
