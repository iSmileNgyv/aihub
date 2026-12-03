//! Runner v1 wire types and signature encoding.

use base64::{Engine, engine::general_purpose::STANDARD};
use ed25519_dalek::{Signature, Signer, SigningKey, VerifyingKey};
use serde::{Deserialize, Serialize};
use serde_json::{Map, Value};
use sha2::{Digest, Sha256};
use zeroize::Zeroizing;

pub type Object = Map<String, Value>;

#[derive(Clone, Debug, Deserialize, Eq, Hash, Ord, PartialEq, PartialOrd, Serialize)]
pub struct JobRef {
    pub job_id: String,
    pub attempt: u64,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
pub struct SeqRef {
    #[serde(flatten)]
    pub job: JobRef,
    pub seq: u64,
}

#[derive(Clone, Debug, Default, Deserialize, Serialize)]
#[serde(default)]
pub struct Load {
    pub running: usize,
    pub cpu: f32,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cpu_count: Option<std::num::NonZeroI32>,
    pub mem: f64,
    pub disk_free: u64,
    /// Totals and used bytes (extra fields; the hub ignores unknown ones).
    pub mem_total: u64,
    pub mem_used: u64,
    pub disk_total: u64,
    pub disk_used: u64,
}

#[derive(Clone, Debug, Deserialize, Serialize)]
pub struct Blob {
    pub blob_id: String,
    pub size: u64,
    pub sha256: String,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub content_type: Option<String>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub name: Option<String>,
}

#[derive(Default, Deserialize, Serialize)]
pub struct Limits {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cpu: Option<f64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub memory_mb: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub timeout_s: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub network: Option<Vec<String>>,
}

pub type Secrets = std::collections::BTreeMap<String, Zeroizing<String>>;

#[derive(Deserialize, Serialize)]
pub struct Assignment {
    #[serde(flatten)]
    pub job: JobRef,
    pub task_id: String,
    pub tool: String,
    pub input: Object,
    pub checkpoint: Option<Object>,
    pub deadline: String,
    #[serde(default)]
    pub interactive: bool,
    #[serde(default, skip_serializing_if = "Secrets::is_empty")]
    pub secrets: Secrets,
    #[serde(default, skip_serializing_if = "Option::is_none")]
    pub limits: Option<Limits>,
    pub sig: String,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum RejectReason {
    UnsupportedTool,
    BadSignature,
    Overloaded,
    Expired,
    InvalidInput,
}

#[derive(Clone, Copy, Debug, Deserialize, PartialEq, Eq, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum Status {
    Succeeded,
    Failed,
    Cancelled,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum LogStream {
    Stdout,
    Stderr,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum AgentStep {
    Message,
    Thinking,
    ToolCall,
    ToolResult,
    FileChange,
    Usage,
    /// The CLI wants to run a tool that needs a decision (answered with `job.input {type: permission_decision}`).
    PermissionRequest,
}

#[derive(Deserialize, Serialize)]
pub struct AgentEvent {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub step: Option<AgentStep>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub data: Option<Object>,
}

#[derive(Deserialize, Serialize)]
#[serde(tag = "kind", rename_all = "snake_case")]
pub enum Event {
    Log {
        #[serde(skip_serializing_if = "Option::is_none")]
        stream: Option<LogStream>,
        #[serde(skip_serializing_if = "Option::is_none")]
        text: Option<String>,
    },
    Progress {
        #[serde(skip_serializing_if = "Option::is_none")]
        percent: Option<f64>,
        #[serde(skip_serializing_if = "Option::is_none")]
        text: Option<String>,
    },
    Agent {
        #[serde(skip_serializing_if = "Option::is_none")]
        agent: Option<AgentEvent>,
    },
    Artifact {
        #[serde(skip_serializing_if = "Option::is_none")]
        blob: Option<Blob>,
    },
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum StreamKind {
    Terminal,
    Logs,
}

#[derive(Clone, Copy, Deserialize, Serialize)]
#[serde(rename_all = "snake_case")]
pub enum ErrorCode {
    Unsupported,
    InvalidMessage,
    UnknownJob,
    Internal,
}

#[derive(Clone, Debug, Deserialize, thiserror::Error, Serialize)]
#[error("{code}: {message}")]
pub struct JobError {
    pub code: String,
    pub message: String,
    pub retryable: bool,
}

impl JobError {
    pub fn new(code: &str, message: impl Into<String>) -> Self {
        Self {
            code: code.into(),
            message: message.into(),
            retryable: false,
        }
    }
}

#[derive(Deserialize, Serialize)]
pub struct Usage {
    #[serde(skip_serializing_if = "Option::is_none")]
    pub wall_ms: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cpu_ms: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub input_tokens: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub output_tokens: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub cached_tokens: Option<u64>,
    #[serde(skip_serializing_if = "Option::is_none")]
    pub model: Option<String>,
}

#[derive(Deserialize, Serialize)]
#[serde(tag = "type", rename_all = "snake_case")]
pub enum Message {
    Challenge {
        nonce: String,
        protocol: u32,
    },
    Auth {
        runner_id: String,
        signature: String,
        version: String,
        capabilities: Vec<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        load: Option<Load>,
    },
    Ready {
        leases: Vec<JobRef>,
        #[serde(default)]
        acked: Vec<SeqRef>,
    },
    Ping {
        #[serde(skip_serializing_if = "Option::is_none")]
        load: Option<Load>,
        #[serde(skip_serializing_if = "Option::is_none")]
        jobs: Option<Vec<JobRef>>,
    },
    Pong,
    Ack(SeqRef),
    #[serde(rename = "job.assign")]
    JobAssign(Box<Assignment>),
    #[serde(rename = "job.accept")]
    JobAccept {
        #[serde(flatten)]
        job: JobRef,
    },
    #[serde(rename = "job.reject")]
    JobReject {
        #[serde(flatten)]
        job: JobRef,
        reason: RejectReason,
        #[serde(skip_serializing_if = "Option::is_none")]
        message: Option<String>,
    },
    #[serde(rename = "job.event")]
    JobEvent {
        #[serde(flatten)]
        reference: SeqRef,
        at: String,
        #[serde(flatten)]
        event: Event,
    },
    #[serde(rename = "job.checkpoint")]
    JobCheckpoint {
        #[serde(flatten)]
        reference: SeqRef,
        state: Object,
        #[serde(skip_serializing_if = "Option::is_none")]
        blob: Option<Blob>,
    },
    #[serde(rename = "job.result")]
    JobResult {
        #[serde(flatten)]
        reference: SeqRef,
        status: Status,
        #[serde(skip_serializing_if = "Option::is_none")]
        output: Option<Object>,
        #[serde(skip_serializing_if = "Option::is_none")]
        error: Option<JobError>,
        #[serde(skip_serializing_if = "Option::is_none")]
        usage: Option<Usage>,
    },
    #[serde(rename = "job.cancel")]
    JobCancel {
        #[serde(flatten)]
        job: JobRef,
        #[serde(skip_serializing_if = "Option::is_none")]
        reason: Option<String>,
    },
    #[serde(rename = "job.input")]
    JobInput {
        #[serde(flatten)]
        job: JobRef,
        data: Object,
    },
    #[serde(rename = "job.revoked")]
    JobRevoked(JobRef),
    #[serde(rename = "stream.open")]
    StreamOpen {
        stream_id: String,
        kind: StreamKind,
        #[serde(skip_serializing_if = "Option::is_none")]
        job_id: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        cwd: Option<String>,
        #[serde(skip_serializing_if = "Option::is_none")]
        cols: Option<i64>,
        #[serde(skip_serializing_if = "Option::is_none")]
        rows: Option<i64>,
        #[serde(skip_serializing_if = "Option::is_none")]
        sig: Option<String>,
    },
    #[serde(rename = "stream.data")]
    StreamData {
        stream_id: String,
        data: String,
    },
    #[serde(rename = "stream.resize")]
    StreamResize {
        stream_id: String,
        cols: i64,
        rows: i64,
    },
    #[serde(rename = "stream.close")]
    StreamClose {
        stream_id: String,
        #[serde(skip_serializing_if = "Option::is_none")]
        exit_code: Option<i64>,
    },
    #[serde(rename = "update.available")]
    UpdateAvailable {
        version: String,
        url: String,
        sha256: String,
        sig: String,
    },
    #[serde(rename = "update.failed")]
    UpdateFailed {
        version: String,
        reason: String,
    },
    Error {
        code: ErrorCode,
        message: String,
        #[serde(rename = "ref", skip_serializing_if = "Option::is_none")]
        reference: Option<Object>,
    },
    #[serde(other)]
    Unknown,
}

impl Message {
    /// Decode an assignment directly so serde does not buffer and copy its secrets.
    pub fn from_wire(bytes: &[u8]) -> serde_json::Result<Self> {
        #[derive(Deserialize)]
        struct Tag<'a> {
            #[serde(rename = "type")]
            kind: std::borrow::Cow<'a, str>,
        }
        let tag: Tag<'_> = serde_json::from_slice(bytes)?;
        if tag.kind == "job.assign" {
            return serde_json::from_slice(bytes).map(Self::JobAssign);
        }
        serde_json::from_slice(bytes)
    }

    pub fn sequence(&self) -> Option<SeqRef> {
        match self {
            Self::JobEvent { reference, .. }
            | Self::JobCheckpoint { reference, .. }
            | Self::JobResult { reference, .. } => Some(reference.clone()),
            _ => None,
        }
    }

    pub fn error(code: ErrorCode, message: &str) -> Self {
        Self::Error {
            code,
            message: message.into(),
            reference: None,
        }
    }
}

fn signed_fields(fields: &[&str]) -> Vec<u8> {
    fields.join("\n").into_bytes()
}

pub fn auth_payload(nonce: &str, runner_id: &str) -> Vec<u8> {
    signed_fields(&[nonce, runner_id])
}

pub fn assignment_payload(assignment: &Assignment) -> anyhow::Result<Vec<u8>> {
    let canonical = serde_json_canonicalizer::to_vec(&assignment.input)?;
    let hash = sha256_hex(&canonical);
    Ok(signed_fields(&[
        &assignment.job.job_id,
        &assignment.job.attempt.to_string(),
        &assignment.tool,
        &hash,
        &assignment.deadline,
    ]))
}

pub fn stream_open_payload(stream_id: &str, kind: StreamKind, cwd: Option<&str>) -> Vec<u8> {
    let kind = match kind {
        StreamKind::Terminal => "terminal",
        StreamKind::Logs => "logs",
    };
    match cwd.filter(|cwd| !cwd.is_empty()) {
        Some(cwd) => signed_fields(&[stream_id, kind, cwd]),
        None => signed_fields(&[stream_id, kind]),
    }
}

pub fn update_available_payload(version: &str, sha256: &str) -> Vec<u8> {
    signed_fields(&[version, sha256])
}

pub fn blob_payload(method: &str, path: &str, unix_ts: &str, sha256: &str) -> Vec<u8> {
    signed_fields(&[method, path, unix_ts, sha256])
}

pub fn sha256_hex(bytes: &[u8]) -> String {
    hex::encode(Sha256::digest(bytes))
}

pub fn sign(key: &SigningKey, payload: &[u8]) -> String {
    STANDARD.encode(key.sign(payload).to_bytes())
}

pub fn verify(key: &VerifyingKey, payload: &[u8], signature: &str) -> anyhow::Result<()> {
    let bytes = STANDARD.decode(signature)?;
    Ok(key.verify_strict(payload, &Signature::from_slice(&bytes)?)?)
}

pub fn decode_key(key: &str) -> anyhow::Result<VerifyingKey> {
    let bytes = STANDARD.decode(key)?;
    let bytes = bytes
        .try_into()
        .map_err(|_| anyhow::anyhow!("Invalid public key length"))?;
    Ok(VerifyingKey::from_bytes(&bytes)?)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn signs_wire_fields_separated_by_line_feeds() {
        assert_eq!(auth_payload("nonce", "runner"), b"nonce\nrunner");
        assert_eq!(
            stream_open_payload("stream", StreamKind::Terminal, Some("project")),
            b"stream\nterminal\nproject"
        );
        assert_eq!(update_available_payload("v2", "hash"), b"v2\nhash");
        assert_eq!(
            blob_payload("PUT", "/blob", "123", "hash"),
            b"PUT\n/blob\n123\nhash"
        );
    }

    #[test]
    fn signs_canonical_input_and_the_original_wire_deadline() {
        let message = Message::from_wire(
            br#"{
            "type":"job.assign",
            "job_id":"job_00000000000000000000000001",
            "attempt":12,
            "task_id":"task_00000000000000000000000001",
            "tool":"test",
            "input":{"z":1.0,"a":{"y":[3,2,1],"x":true}},
            "deadline":"2026-11-25T12:00:00+04:00",
            "secrets":{"API_TOKEN":"example"},
            "sig":"unused",
            "future_field":42
        }"#,
        )
        .unwrap();
        let Message::JobAssign(assignment) = message else {
            panic!("Expected an assignment");
        };
        assert_eq!(assignment.secrets["API_TOKEN"].as_str(), "example");
        assert_eq!(
            assignment_payload(&assignment).unwrap(),
            concat!(
                "job_00000000000000000000000001\n",
                "12\n",
                "test\n",
                "37208cbec478519c733385f5ca1676ee4e745fc6e6be08a88b1602b13d9decc1\n",
                "2026-11-25T12:00:00+04:00"
            )
            .as_bytes()
        );
    }
}
