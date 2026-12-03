use std::{collections::BTreeMap, sync::Arc};

use async_trait::async_trait;
use chrono::Utc;
use tokio::sync::mpsc;
use tokio_util::sync::CancellationToken;

use crate::{
    BlobClient,
    outbox::Outbox,
    protocol::{Blob, Event, JobError, JobRef, Limits, Message, Object, Secrets},
};

/// A cooperative tool. Dropping its future must stop any work it owns.
#[async_trait]
pub trait Tool: Send + Sync {
    fn name(&self) -> &'static str;

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError>;
}

#[derive(Default)]
pub struct Registry(BTreeMap<&'static str, Arc<dyn Tool>>);

impl Registry {
    pub fn register(&mut self, tool: impl Tool + 'static) -> anyhow::Result<()> {
        let name = tool.name();
        anyhow::ensure!(
            !self.0.contains_key(name),
            "Tool already registered: {name}"
        );
        self.0.insert(name, Arc::new(tool));
        Ok(())
    }

    pub fn capabilities(&self) -> Vec<String> {
        self.0.keys().map(|name| name.to_string()).collect()
    }

    pub(crate) fn get(&self, name: &str) -> Option<Arc<dyn Tool>> {
        self.0.get(name).cloned()
    }
}

pub struct JobContext {
    pub(crate) job: JobRef,
    pub(crate) checkpoint: Option<Object>,
    pub(crate) limits: Option<Limits>,
    pub(crate) secrets: Secrets,
    pub(crate) cancellation: CancellationToken,
    pub(crate) input: mpsc::Receiver<Object>,
    pub(crate) outbox: Arc<Outbox>,
    pub(crate) blobs: BlobClient,
}

impl JobContext {
    pub fn blobs(&self) -> &BlobClient {
        &self.blobs
    }

    pub fn cancellation(&self) -> CancellationToken {
        self.cancellation.clone()
    }

    pub fn initial_checkpoint(&self) -> Option<&Object> {
        self.checkpoint.as_ref()
    }

    pub fn limits(&self) -> Option<&Limits> {
        self.limits.as_ref()
    }

    /// Borrow a secret for this job. Tools must keep it out of logs, checkpoints and results.
    pub fn secret(&self, name: &str) -> Option<&str> {
        self.secrets.get(name).map(|value| value.as_str())
    }

    pub async fn next_input(&mut self) -> Option<Object> {
        self.input.recv().await
    }

    pub fn event(&self, event: Event) -> Result<(), JobError> {
        self.persist(|reference| Message::JobEvent {
            reference,
            at: Utc::now().to_rfc3339(),
            event,
        })
    }

    pub fn checkpoint(&self, state: Object, blob: Option<Blob>) -> Result<(), JobError> {
        self.persist(|reference| Message::JobCheckpoint {
            reference,
            state,
            blob,
        })
    }

    fn persist(
        &self,
        build: impl FnOnce(crate::protocol::SeqRef) -> Message,
    ) -> Result<(), JobError> {
        self.outbox
            .append(&self.job, false, |reference| {
                let message = build(reference);
                ensure_no_secrets(&message, &self.secrets)?;
                Ok(message)
            })
            .map_err(|error| {
                error
                    .downcast::<JobError>()
                    .unwrap_or_else(|_| JobError::new("internal", "Could not persist job message"))
            })
    }
}

pub(crate) fn ensure_no_secrets(message: &Message, secrets: &Secrets) -> Result<(), JobError> {
    if secrets.is_empty() {
        return Ok(());
    }
    let value = serde_json::to_value(message)
        .map_err(|_| JobError::new("internal", "Could not encode job message"))?;
    let fields = ["text", "agent", "blob", "state", "output", "error", "usage"];
    if secrets.values().any(|secret| {
        !secret.is_empty()
            && fields.iter().any(|field| {
                value
                    .get(field)
                    .is_some_and(|value| contains(value, secret))
            })
    }) {
        return Err(JobError::new(
            "secret_in_output",
            "Job message contains a secret",
        ));
    }
    Ok(())
}

fn contains(value: &serde_json::Value, secret: &str) -> bool {
    use serde_json::Value;
    match value {
        Value::String(value) => value.contains(secret),
        Value::Array(values) => values.iter().any(|value| contains(value, secret)),
        Value::Object(values) => values
            .iter()
            .any(|(key, value)| key.contains(secret) || contains(value, secret)),
        _ => false,
    }
}
