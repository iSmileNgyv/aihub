mod agent;
mod agent_engines;
mod codex_command;
mod codex_session;
mod codex_stream;
mod docker;
mod exec;
mod files;
mod hand_files;
mod live_workspace;
mod remote_ssh;
mod runtime_archive;
mod tracked_sync;
mod vcs;
mod vps;

#[doc(hidden)]
pub use codex_command::proxy as codex_command_proxy;

use std::{io, path::Path, sync::Arc};

use cap_std::{ambient_authority, fs::Dir};
use runner_sdk::{
    Registry,
    protocol::{JobError, Object},
};
use serde::{Serialize, de::DeserializeOwned};

#[derive(Clone, Copy, Default, serde::Deserialize)]
#[serde(rename_all = "snake_case")]
pub enum StationMode {
    #[default]
    Agent,
    Host,
    Hand,
}

impl StationMode {
    pub fn kind(self) -> &'static str {
        match self {
            Self::Agent => "station",
            Self::Host => "vps_host",
            Self::Hand => "vps_hand",
        }
    }
}

/// Register the station tools rooted at the configured workspace directory.
pub fn registry(workspaces_dir: &Path) -> anyhow::Result<Registry> {
    registry_for(workspaces_dir, StationMode::Agent)
}

pub fn registry_for(workspaces_dir: &Path, mode: StationMode) -> anyhow::Result<Registry> {
    let mut registry = Registry::default();
    if matches!(mode, StationMode::Host) {
        vps::register(&mut registry)?;
        return Ok(registry);
    }

    let root = Arc::new(Dir::open_ambient_dir(workspaces_dir, ambient_authority())?);
    files::register(&mut registry, &root)?;
    registry.register(exec::Exec(root.clone()))?;
    let agent = matches!(mode, StationMode::Agent);
    docker::register(&mut registry, workspaces_dir, !agent)?;
    runtime_archive::register(&mut registry, workspaces_dir, agent)?;
    if matches!(mode, StationMode::Agent) {
        agent::register(&mut registry, &root, workspaces_dir)?;
        vcs::register(&mut registry, workspaces_dir)?;
    } else {
        hand_files::register(&mut registry, workspaces_dir.join("main"))?;
    }
    Ok(registry)
}

fn decode<T: DeserializeOwned>(input: Object) -> Result<T, JobError> {
    serde_json::from_value(input.into())
        .map_err(|error| JobError::new("invalid_input", error.to_string()))
}

fn encode<T: Serialize>(value: T) -> Result<Object, JobError> {
    match serde_json::to_value(value) {
        Ok(serde_json::Value::Object(object)) => Ok(object),
        _ => Err(JobError::new("internal", "Could not encode tool output")),
    }
}

fn io_error(error: io::Error) -> JobError {
    let code = match error.kind() {
        io::ErrorKind::NotFound => "not_found",
        io::ErrorKind::PermissionDenied | io::ErrorKind::InvalidInput => "invalid_input",
        _ => "io_error",
    };
    JobError::new(code, error.to_string())
}

#[cfg(test)]
mod tests {
    use runner_sdk::protocol::Load;
    use serde_json::json;

    #[test]
    fn load_cpu_count_is_optional_on_the_wire() {
        let old: Load = serde_json::from_value(json!({ "cpu": 0.25 })).unwrap();
        assert!(old.cpu_count.is_none());
        assert!(
            serde_json::to_value(old)
                .unwrap()
                .get("cpu_count")
                .is_none()
        );

        let load: Load = serde_json::from_value(json!({ "cpu_count": 8 })).unwrap();
        assert_eq!(load.cpu_count.unwrap().get(), 8);
        assert_eq!(serde_json::to_value(load).unwrap()["cpu_count"], 8);
    }
}
