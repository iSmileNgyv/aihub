use std::{
    fs::OpenOptions,
    io::{Read, Write},
    os::unix::fs::OpenOptionsExt,
    path::PathBuf,
};

use async_trait::async_trait;
use nix::libc;
use runner_sdk::{
    JobContext, Registry, Tool,
    protocol::{JobError, Object},
};
use serde::Deserialize;
use serde_json::json;

use super::{decode, encode, io_error};

const LIMIT: usize = 65_536;

pub(super) fn register(registry: &mut Registry, directory: PathBuf) -> anyhow::Result<()> {
    registry.register(FileTool {
        directory: directory.clone(),
        write: false,
    })?;
    registry.register(FileTool {
        directory,
        write: true,
    })?;
    Ok(())
}

struct FileTool {
    directory: PathBuf,
    write: bool,
}

#[derive(Deserialize)]
struct Input {
    path: PathBuf,
    content: Option<String>,
}

#[async_trait]
impl Tool for FileTool {
    fn name(&self) -> &'static str {
        if self.write {
            "fs.server_write"
        } else {
            "fs.server_read"
        }
    }

    async fn run(&self, input: Object, _: &mut JobContext) -> Result<Object, JobError> {
        let input: Input = decode(input)?;
        let path = self.directory.join(input.path);
        let write = self.write;
        tokio::task::spawn_blocking(move || access(path, input.content, write))
            .await
            .map_err(|_| JobError::new("io_error", "The VPS file operation did not complete"))?
    }
}

fn access(path: PathBuf, content: Option<String>, write: bool) -> Result<Object, JobError> {
    let invalid = || {
        JobError::new(
            "invalid_input",
            "The VPS file operation requires a regular file and up to 64 KiB of text",
        )
    };
    let content = if write {
        Some(
            content
                .filter(|value| value.len() <= LIMIT)
                .ok_or_else(invalid)?,
        )
    } else {
        None
    };
    let mut file = OpenOptions::new()
        .read(!write)
        .write(write)
        .create(write)
        .truncate(false)
        .custom_flags(libc::O_NONBLOCK)
        .open(path)
        .map_err(io_error)?;
    if !file.metadata().map_err(io_error)?.is_file() {
        return Err(invalid());
    }
    if let Some(content) = content {
        file.set_len(0).map_err(io_error)?;
        file.write_all(content.as_bytes()).map_err(io_error)?;
        return encode(json!({"bytes_written":content.len()}));
    }

    let mut bytes = Vec::new();
    file.take((LIMIT + 1) as u64)
        .read_to_end(&mut bytes)
        .map_err(io_error)?;
    let truncated = bytes.len() > LIMIT;
    bytes.truncate(LIMIT);
    encode(json!({"content":String::from_utf8_lossy(&bytes),"truncated":truncated}))
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn reads_and_writes_regular_guest_files() {
        let directory = tempfile::tempdir().unwrap();
        let path = directory.path().join("fixture");
        let result = access(path.clone(), Some("fixture text".into()), true).unwrap();
        assert_eq!(result["bytes_written"], 12);
        let result = access(path, None, false).unwrap();
        assert_eq!(result["content"], "fixture text");
        assert_eq!(result["truncated"], false);
        assert!(access(directory.path().to_path_buf(), None, false).is_err());
    }
}
