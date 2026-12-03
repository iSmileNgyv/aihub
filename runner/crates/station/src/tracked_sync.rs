//! Incremental transport of plugin-declared tracked paths in a project workspace sync.
//! The source checkpoint is promoted only after the target applied the transfer.
use std::{
    collections::{BTreeMap, HashSet},
    fs::{self, File},
    os::unix::fs::PermissionsExt,
    path::{Path, PathBuf},
    time::UNIX_EPOCH,
};

use runner_sdk::protocol::JobError;
use serde::{Deserialize, Serialize};
use tokio_util::sync::CancellationToken;

use super::{
    io_error,
    live_workspace::{Stamp, tracking_json},
    runtime_archive::{archive_path, check_cancelled, directory_exists, invalid, private_name},
};

pub(super) const METADATA: &str = ".aihub-tracked.json";
const CHECKPOINT: &str = ".aihub/tracked-sync.json";
const NEXT: &str = ".aihub/tracked-sync.next.json";

type Snapshot = BTreeMap<String, Stamp>;

#[derive(Serialize, Deserialize)]
pub(super) struct Meta {
    pub roots: Vec<String>,
    /// Roots that held files on the source, so a missing target directory proves a lost baseline.
    pub populated: Vec<String>,
    pub deleted: Vec<String>,
    pub incremental: bool,
}

pub(super) struct Plan {
    pub meta: Meta,
    /// Changed tracked files (workspace-relative), in addition to the standard entries.
    pub send: Vec<PathBuf>,
    pub roots: Vec<String>,
    snapshot: Snapshot,
}

impl Plan {
    pub fn excludes(&self, relative: &Path) -> bool {
        self.roots.iter().any(|root| relative.starts_with(root))
    }

    /// Records the full source state as the pending checkpoint.
    pub fn stage(&self, root: &Path) -> Result<(), JobError> {
        let mut pending = tempfile::NamedTempFile::new_in(root.join(".aihub")).map_err(io_error)?;
        serde_json::to_writer(pending.as_file_mut(), &self.snapshot)
            .map_err(|_| invalid("Could not write tracked checkpoint"))?;
        pending
            .persist(root.join(NEXT))
            .map_err(|error| io_error(error.error))?;
        Ok(())
    }
}

pub(super) fn plan(
    root: &Path,
    roots: &[String],
    full: bool,
    stop: &CancellationToken,
) -> Result<Plan, JobError> {
    let roots = super::vcs::normalize_tracked_paths(roots)?;
    if !directory_exists(root)? {
        return Err(JobError::new("not_found", "Project worktree not found"));
    }
    let ledger = root.join(".aihub");
    if !directory_exists(&ledger)? {
        fs::create_dir(&ledger).map_err(io_error)?;
    }
    let mut snapshot = Snapshot::new();
    for relative in super::vcs::tracked_entries_in(root, &roots)? {
        check_cancelled(stop)?;
        let metadata = fs::symlink_metadata(root.join(&relative)).map_err(io_error)?;
        if !metadata.is_file() {
            continue;
        }
        let name = relative
            .to_str()
            .ok_or_else(|| invalid("Archive paths must be UTF-8"))?;
        archive_path(name)?;
        let mtime = metadata
            .modified()
            .map_err(io_error)?
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        snapshot.insert(
            name.to_owned(),
            Stamp {
                mtime,
                length: metadata.len(),
                mode: metadata.permissions().mode(),
            },
        );
    }
    let known = root.join(CHECKPOINT).exists();
    let incremental = !full && known;
    let previous: Snapshot = if incremental {
        tracking_json(&root.join(CHECKPOINT))?
    } else {
        Snapshot::new()
    };
    let inside = |name: &str| roots.iter().any(|root| Path::new(name).starts_with(root));
    let deleted = previous
        .keys()
        .filter(|name| inside(name) && !snapshot.contains_key(*name))
        .cloned()
        .collect();
    let send = snapshot
        .iter()
        .filter(|(name, stamp)| previous.get(*name) != Some(*stamp))
        .map(|(name, _)| PathBuf::from(name))
        .collect();
    let populated = roots
        .iter()
        .filter(|root| snapshot.keys().any(|name| Path::new(name).starts_with(root)))
        .cloned()
        .collect();
    Ok(Plan {
        meta: Meta {
            roots: roots.clone(),
            populated,
            deleted,
            incremental,
        },
        send,
        roots,
        snapshot,
    })
}

pub(super) fn commit(root: &Path) -> Result<(), JobError> {
    match fs::rename(root.join(NEXT), root.join(CHECKPOINT)) {
        Err(error) if error.kind() != std::io::ErrorKind::NotFound => Err(io_error(error)),
        _ => Ok(()),
    }
}

pub(super) fn read_meta(file: &File) -> Result<Option<Meta>, JobError> {
    let mut archive = zip::ZipArchive::new(file.try_clone().map_err(io_error)?)
        .map_err(super::runtime_archive::zip_error)?;
    let Ok(entry) = archive.by_name(METADATA) else {
        return Ok(None);
    };
    if entry.size() > 16 * 1024 * 1024 {
        return Err(invalid("Tracked metadata is too large"));
    }
    let meta: Meta =
        serde_json::from_reader(entry).map_err(|_| invalid("Invalid tracked metadata"))?;
    for path in meta.roots.iter().chain(&meta.populated).chain(&meta.deleted) {
        archive_path(path)?;
    }
    Ok(Some(meta))
}

/// An incremental transfer assumes the target still holds what an earlier sync delivered.
pub(super) fn check_baseline(destination: &Path, meta: &Meta) -> Result<(), JobError> {
    if meta.incremental
        && meta.populated.iter().any(|root| {
            fs::symlink_metadata(destination.join(root)).map_or(true, |info| !info.is_dir())
        })
    {
        return Err(JobError::new(
            "tracked_baseline_missing",
            "The target lost tracked workspace files; a full transfer is required",
        ));
    }
    Ok(())
}

pub(super) fn covers(meta: &Meta, relative: &Path) -> bool {
    meta.roots.iter().any(|root| {
        relative.starts_with(root) || Path::new(root).starts_with(relative)
    })
}

/// Moves the previous release's tracked files that the transfer did not replace. A full transfer is
/// authoritative for everything inside a tracked root except private files created on the target.
pub(super) fn carry(
    previous: &Path,
    next: &Path,
    meta: &Meta,
    stop: &CancellationToken,
) -> Result<(), JobError> {
    let deleted: HashSet<&str> = meta.deleted.iter().map(String::as_str).collect();
    for root in &meta.roots {
        let mut pending = vec![previous.join(root)];
        if !matches!(fs::symlink_metadata(&pending[0]), Ok(info) if info.is_dir()) {
            continue;
        }
        while let Some(directory) = pending.pop() {
            for entry in fs::read_dir(&directory).map_err(io_error)? {
                check_cancelled(stop)?;
                let entry = entry.map_err(io_error)?;
                let path = entry.path();
                if entry.file_type().map_err(io_error)?.is_dir() {
                    pending.push(path);
                    continue;
                }
                let Ok(relative) = path.strip_prefix(previous) else {
                    continue;
                };
                let private = relative
                    .components()
                    .any(|part| part.as_os_str().to_str().is_some_and(private_name));
                let keep = if meta.incremental {
                    relative.to_str().is_none_or(|name| !deleted.contains(name))
                } else {
                    private
                };
                let target = next.join(relative);
                if !keep || fs::symlink_metadata(&target).is_ok() {
                    continue;
                }
                if let Some(parent) = target.parent() {
                    fs::create_dir_all(parent).map_err(io_error)?;
                }
                fs::rename(&path, &target).map_err(io_error)?;
            }
        }
    }
    Ok(())
}
