use std::{process::Stdio, sync::Arc};

use async_trait::async_trait;
use runner_sdk::{
    JobContext, Registry, Tool,
    protocol::{JobError, Object},
};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{io::AsyncWriteExt, process::Command, sync::Mutex};

use super::{decode, encode};

const IMAGE: &str = "images:ubuntu/24.04/cloud";
const OPERATIONS: [&str; 5] = [
    "vps.create",
    "vps.start",
    "vps.stop",
    "vps.delete",
    "vps.status",
];

pub(super) fn register(registry: &mut Registry) -> anyhow::Result<()> {
    let lock = Arc::new(Mutex::new(()));
    for operation in OPERATIONS {
        registry.register(Incus {
            operation,
            lock: lock.clone(),
        })?;
    }
    Ok(())
}

struct Incus {
    operation: &'static str,
    lock: Arc<Mutex<()>>,
}

#[derive(Deserialize)]
struct Input {
    name: String,
    cpus: Option<u32>,
    memory_mib: Option<u32>,
    disk_gib: Option<u32>,
}

#[async_trait]
impl Tool for Incus {
    fn name(&self) -> &'static str {
        self.operation
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        let input: Input = decode(input)?;
        if !valid_name(&input.name) {
            return Err(JobError::new(
                "invalid_input",
                "Invalid managed instance name",
            ));
        }
        let stop = context.cancellation();
        let user_data = context.secret("user_data");
        tokio::select! {
            () = stop.cancelled() => Err(JobError::new("cancelled", "VPS operation cancelled")),
            result = async {
                let _guard = self.lock.lock().await;
                self.apply(input, user_data).await
            } => result,
        }
    }
}

impl Incus {
    async fn apply(&self, input: Input, user_data: Option<&str>) -> Result<Object, JobError> {
        let name = input.name.as_str();
        let mut current = status(name).await?;
        if self.operation == "vps.create" && current == "missing" {
            let cpus = size(input.cpus, 1..=32)?;
            let memory = size(input.memory_mib, 512..=65536)?;
            let disk = size(input.disk_gib, 10..=1024)?;
            let user_data = user_data
                .filter(|data| data.starts_with("#cloud-config\n") && data.len() <= 65536)
                .ok_or_else(|| JobError::new("invalid_input", "Missing guest bootstrap"))?;
            let configuration = json!({"config":{
                "cloud-init.user-data":user_data,
                "limits.cpu":cpus.to_string(),
                "limits.memory":format!("{memory}MiB"),
                "security.secureboot":"false"
            }});
            call(
                &[
                    "init",
                    IMAGE,
                    name,
                    "--vm",
                    "-d",
                    &format!("root,size={disk}GiB"),
                ],
                Some(configuration.to_string().as_bytes()),
            )
            .await?;
            current = "stopped";
        }

        match (self.operation, current) {
            ("vps.create" | "vps.start", "stopped") => {
                call(&["start", name], None).await?;
            }
            ("vps.stop", "running") => {
                call(&["stop", name, "--timeout", "60"], None).await?;
            }
            ("vps.delete", "running" | "stopped") => {
                call(&["delete", name, "--force"], None).await?;
            }
            _ => return encode(json!({"status":current})),
        }
        encode(json!({"status":status(name).await?}))
    }
}

fn valid_name(name: &str) -> bool {
    name.strip_prefix("ah-").is_some_and(|id| {
        id.len() == 26
            && id
                .bytes()
                .all(|b| b"0123456789abcdefghjkmnpqrstvwxyz".contains(&b))
    })
}

fn size(value: Option<u32>, bounds: std::ops::RangeInclusive<u32>) -> Result<u32, JobError> {
    value
        .filter(|n| bounds.contains(n))
        .ok_or_else(|| JobError::new("invalid_input", "Invalid VPS size"))
}

async fn status(name: &str) -> Result<&'static str, JobError> {
    let bytes = call(&["list", name, "--format", "json"], None).await?;
    parse_status(&bytes, name)
}

fn parse_status(bytes: &[u8], name: &str) -> Result<&'static str, JobError> {
    let rows: Vec<Value> = serde_json::from_slice(bytes)
        .map_err(|_| JobError::new("incus_invalid_status", "Incus returned an invalid list"))?;
    let found = rows.iter().find(|row| row["name"].as_str() == Some(name));
    match found.map(|row| row["status"].as_str()) {
        None => Ok("missing"),
        Some(Some("Running")) => Ok("running"),
        Some(Some("Stopped")) => Ok("stopped"),
        _ => Err(JobError::new(
            "incus_invalid_status",
            "The instance is in an unsupported state",
        )),
    }
}

async fn call(args: &[&str], input: Option<&[u8]>) -> Result<Vec<u8>, JobError> {
    let failed = |_| JobError::new("incus_failed", "The Incus command could not run");
    let mut child = Command::new("incus")
        .args(args)
        .stdin(if input.is_some() {
            Stdio::piped()
        } else {
            Stdio::null()
        })
        .stdout(Stdio::piped())
        .stderr(Stdio::null())
        .kill_on_drop(true)
        .spawn()
        .map_err(failed)?;
    if let Some(input) = input {
        child
            .stdin
            .take()
            .expect("piped stdin")
            .write_all(input)
            .await
            .map_err(failed)?;
    }
    let output = child.wait_with_output().await.map_err(failed)?;
    if output.status.success() {
        Ok(output.stdout)
    } else {
        Err(JobError::new(
            "incus_failed",
            format!("Incus {} failed", args[0]),
        ))
    }
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn accepts_only_hub_generated_names() {
        assert!(valid_name("ah-01arz3ndektsv4rrffq69g5fav"));
        for name in [
            "ah-123",
            "lifehub-vps-host",
            "--force",
            "a:b",
            "ah-01ARZ3NDEKTSV4RRFFQ69G5FAV",
        ] {
            assert!(!valid_name(name));
        }
    }

    #[test]
    fn parses_exact_instance_status_and_handles_empty_list() {
        let data = br#"[{"name":"other","status":"Running"},{"name":"target","status":"Stopped"}]"#;
        assert_eq!(parse_status(data, "target").unwrap(), "stopped");
        assert_eq!(parse_status(data, "absent").unwrap(), "missing");
        assert!(parse_status(b"broken", "target").is_err());
    }
}
