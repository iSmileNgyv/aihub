use std::{
    ffi::CString,
    io::Write,
    fs::{self, File, OpenOptions},
    io::Read,
    os::unix::{
        ffi::OsStrExt,
        fs::{OpenOptionsExt, PermissionsExt},
    },
    path::{Component, Path, PathBuf},
    sync::{Arc, Mutex},
};

use async_trait::async_trait;
use ignore::WalkBuilder;
use nix::libc;
use runner_sdk::{
    JobContext, Registry, Tool,
    protocol::{JobError, Object},
};
use serde::Deserialize;
use tokio_util::sync::CancellationToken;
use zip::{ZipArchive, ZipWriter, write::SimpleFileOptions};

use super::{decode, encode, io_error};

const MAX_ARCHIVE: u64 = 256 * 1024 * 1024;
const MAX_EXPANDED: u64 = 1024 * 1024 * 1024;
const MAX_FILES: usize = 100_000;

#[derive(Clone, Copy)]
enum Operation {
    Pack,
    Sync,
    Commit,
    RemoveTask,
    Deploy,
    Rollback,
}

struct ArchiveTool {
    base: Arc<PathBuf>,
    mutations: Arc<Mutex<()>>,
    operation: Operation,
}

#[derive(Deserialize)]
struct Input {
    worktree_id: String,
    target: Option<String>,
    #[serde(default)]
    live: bool,
    #[serde(default)]
    delta: bool,
    #[serde(default)]
    tracked_paths: Vec<String>,
    #[serde(default)]
    full: bool,
}

pub(super) fn register(
    registry: &mut Registry,
    workspaces: &Path,
    agent: bool,
) -> anyhow::Result<()> {
    let base = Arc::new(workspaces.canonicalize()?);
    let mutations = Arc::new(Mutex::new(()));
    for operation in [
        Operation::Pack,
        Operation::Sync,
        Operation::Commit,
        Operation::RemoveTask,
        Operation::Deploy,
        Operation::Rollback,
    ] {
        if (!agent && matches!(operation, Operation::Pack | Operation::Commit))
            || (agent && matches!(operation, Operation::Sync | Operation::RemoveTask))
        {
            continue;
        }
        registry.register(ArchiveTool {
            base: base.clone(),
            mutations: mutations.clone(),
            operation,
        })?;
    }
    Ok(())
}

#[async_trait]
impl Tool for ArchiveTool {
    fn name(&self) -> &'static str {
        match self.operation {
            Operation::Pack => "runtime.archive.pack",
            Operation::Sync => "runtime.archive.sync",
            Operation::Commit => "runtime.archive.commit",
            Operation::RemoveTask => "runtime.archive.remove_task",
            Operation::Deploy => "runtime.archive.deploy",
            Operation::Rollback => "runtime.archive.rollback",
        }
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        let input: Input = decode(input)?;
        let task = task_worktree_id(&input.worktree_id);
        if !project_id(&input.worktree_id)
            && !(task
                && matches!(
                    self.operation,
                    Operation::Pack | Operation::Sync | Operation::Commit | Operation::RemoveTask
                ))
        {
            return Err(invalid("A project or task worktree is required"));
        }
        if (input.live || input.delta) && !task {
            return Err(invalid("Live synchronization requires a task worktree"));
        }
        let stop = context.cancellation();
        let root = self.base.join(&input.worktree_id);
        if matches!(self.operation, Operation::RemoveTask) {
            if !task {
                return Err(invalid("A task workspace is required"));
            }
            let previous = self
                .base
                .join(format!(".aihub-previous-{}", input.worktree_id));
            let lock = self.mutations.clone();
            return blocking(move || {
                let _guard = lock
                    .lock()
                    .map_err(|_| invalid("Archive lock unavailable"))?;
                check_cancelled(&stop)?;
                for directory in [root, previous] {
                    if directory_exists(&directory)? {
                        fs::remove_dir_all(directory).map_err(io_error)?;
                    }
                }
                encode(serde_json::json!({}))
            })
            .await;
        }
        if matches!(self.operation, Operation::Commit) {
            if project_id(&input.worktree_id) {
                return blocking(move || {
                    super::tracked_sync::commit(&root)?;
                    encode(serde_json::json!({}))
                })
                .await;
            }
            return blocking(move || super::live_workspace::commit(&root)).await;
        }
        if matches!(self.operation, Operation::Pack) {
            let (archive, changes) = blocking(move || {
                let mut archive = if input.live {
                    super::live_workspace::pack(&root, input.delta, &stop)?
                } else if project_id(&input.worktree_id) && !input.tracked_paths.is_empty() {
                    Some(pack_project(&root, &input.tracked_paths, input.full, &stop)?)
                } else {
                    Some(pack(&root, &stop)?)
                };
                let changes = if input.delta {
                    archive
                        .as_mut()
                        .map(|file| super::live_workspace::manifest(file, &stop))
                        .transpose()?
                } else {
                    None
                };
                Ok((archive, changes))
            })
            .await?;
            let Some(file) = archive else {
                return encode(serde_json::json!({ "changed": false }));
            };
            let key = context
                .secret("archive_key")
                .ok_or_else(|| invalid("Missing transfer capability"))?;
            context
                .blobs()
                .put_runtime_archive(key, tokio::fs::File::from_std(file))
                .await
                .map_err(transfer_error)?;
            return encode(serde_json::json!({ "changed": true, "changes": changes }));
        }

        let archive = if matches!(self.operation, Operation::Rollback) {
            None
        } else {
            let key = context
                .secret("archive_key")
                .ok_or_else(|| invalid("Missing transfer capability"))?;
            Some(
                context
                    .blobs()
                    .get_runtime_archive(key, MAX_ARCHIVE)
                    .await
                    .map_err(transfer_error)?
                    .into_std()
                    .await,
            )
        };
        if input.delta && matches!(self.operation, Operation::Sync) {
            let file = archive.ok_or_else(|| invalid("Missing delta archive"))?;
            return blocking(move || super::live_workspace::apply(&root, file, &stop)).await;
        }
        let (root, relative) = if matches!(self.operation, Operation::Sync) {
            (self.base.as_ref().clone(), PathBuf::from(input.worktree_id))
        } else {
            let target = input
                .target
                .as_deref()
                .ok_or_else(|| invalid("An artifact target is required"))?;
            (
                self.base.join(format!("{}-artifacts", input.worktree_id)),
                archive_path(target)?,
            )
        };
        let lock = self.mutations.clone();
        let source_snapshot = matches!(self.operation, Operation::Sync);
        let tracked = match (&archive, source_snapshot) {
            (Some(file), true) => super::tracked_sync::read_meta(file)?,
            _ => None,
        };
        let result = blocking(move || {
            let _guard = lock
                .lock()
                .map_err(|_| invalid("Archive lock unavailable"))?;
            check_cancelled(&stop)?;
            ensure_directory(&root)?;
            let parent = relative
                .parent()
                .ok_or_else(|| invalid("Invalid target directory"))?;
            let mut directory = root.clone();
            for part in parent.components() {
                directory.push(part);
                ensure_directory(&directory)?;
            }
            let destination = root.join(relative);
            let name = destination
                .file_name()
                .and_then(|value| value.to_str())
                .ok_or_else(|| invalid("Invalid target directory"))?;
            let previous = directory.join(format!(".aihub-previous-{name}"));
            let staging = tempfile::tempdir_in(&directory).map_err(io_error)?;
            let next = staging.path().join("next");
            if let Some(meta) = tracked.as_ref() {
                super::tracked_sync::check_baseline(&destination, meta)?;
            }
            if let Some(archive) = archive {
                fs::create_dir(&next).map_err(io_error)?;
                fs::set_permissions(&next, fs::Permissions::from_mode(0o755)).map_err(io_error)?;
                extract(archive, &next, source_snapshot, &stop)?;
            } else if !directory_exists(&previous)? || !directory_exists(&destination)? {
                return Err(JobError::new(
                    "not_found",
                    "There is no previous artifact release",
                ));
            }
            check_cancelled(&stop)?;
            if source_snapshot && next.is_dir() && directory_exists(&destination)? {
                carry_local_files(&destination, &next, tracked.as_ref(), &stop)?;
            }
            let incoming = if next.is_dir() { &next } else { &previous };
            replace_directory(&destination, &previous, incoming)?;
            Ok(destination)
        })
        .await?;
        encode(serde_json::json!({ "path": result }))
    }
}

fn replace_directory(destination: &Path, previous: &Path, incoming: &Path) -> Result<(), JobError> {
    if !directory_exists(destination)? {
        return fs::rename(incoming, destination).map_err(io_error);
    }
    if incoming == previous {
        // Rollback restores the previous release and keeps the displaced one as the next rollback target.
        return exchange(destination, previous);
    }

    let previous_exists = directory_exists(previous)?;
    exchange(destination, incoming)?;
    let backed_up = if previous_exists {
        exchange(incoming, previous)
    } else {
        fs::rename(incoming, previous).map_err(io_error)
    };
    if let Err(error) = backed_up {
        exchange(destination, incoming)?;
        return Err(error);
    }
    Ok(())
}

fn exchange(first: &Path, second: &Path) -> Result<(), JobError> {
    let first =
        CString::new(first.as_os_str().as_bytes()).map_err(|_| invalid("Invalid target path"))?;
    let second =
        CString::new(second.as_os_str().as_bytes()).map_err(|_| invalid("Invalid target path"))?;
    // Both names were verified to be real directories on the same filesystem.
    #[cfg(target_os = "linux")]
    let result = unsafe {
        libc::renameat2(
            libc::AT_FDCWD,
            first.as_ptr(),
            libc::AT_FDCWD,
            second.as_ptr(),
            libc::RENAME_EXCHANGE,
        )
    };
    #[cfg(target_os = "macos")]
    let result = unsafe { libc::renamex_np(first.as_ptr(), second.as_ptr(), libc::RENAME_SWAP) };
    if result == -1 {
        return Err(io_error(std::io::Error::last_os_error()));
    }
    Ok(())
}

fn entries(root: &Path) -> ignore::Walk {
    WalkBuilder::new(root)
        .standard_filters(false)
        .git_ignore(true)
        .git_exclude(true)
        .require_git(false)
        .filter_entry(|entry| !entry.file_name().to_str().is_some_and(private_name))
        .build()
}

pub(super) fn private_name(name: &str) -> bool {
    matches!(name, ".git" | ".vcs" | ".aihub" | "node_modules")
        || name == ".env"
        || name.starts_with(".env.") && !name.ends_with(".example")
}

pub(super) fn workspace_entries(
    root: &Path,
) -> Result<impl Iterator<Item = Result<PathBuf, JobError>> + '_, JobError> {
    let tracked: std::collections::BTreeSet<_> = super::vcs::tracked_workspace_entries(root)?
        .into_iter()
        .map(|path| root.join(path))
        .collect();
    let selected = tracked.clone();
    let standard = entries(root).skip(1).filter_map(move |entry| match entry {
        Ok(entry) if selected.contains(entry.path()) => None,
        Ok(entry) => Some(Ok(entry.into_path())),
        Err(_) => Some(Err(invalid("Could not scan the worktree"))),
    });
    // The archive walk prunes ignored parents. Enumerate the declared paths separately.
    Ok(standard.chain(tracked.into_iter().map(Ok)))
}

pub(super) fn pack(root: &Path, stop: &CancellationToken) -> Result<File, JobError> {
    write_archive(root, workspace_entries(root)?, None, stop)
}

/// Project snapshot where the plugin-declared tracked paths travel incrementally, ignore rules aside.
fn pack_project(
    root: &Path,
    tracked: &[String],
    full: bool,
    stop: &CancellationToken,
) -> Result<File, JobError> {
    let plan = super::tracked_sync::plan(root, tracked, full, stop)?;
    let standard = entries(root).skip(1).filter_map(|entry| match entry {
        Ok(entry) => match entry.path().strip_prefix(root) {
            Ok(relative) if plan.excludes(relative) => None,
            _ => Some(Ok(entry.into_path())),
        },
        Err(_) => Some(Err(invalid("Could not scan the worktree"))),
    });
    let changed: Vec<_> = plan.send.iter().map(|name| Ok(root.join(name))).collect();
    let meta = serde_json::to_vec(&plan.meta).map_err(|_| invalid("Invalid tracked metadata"))?;
    let file = write_archive(root, standard.chain(changed), Some(&meta), stop)?;
    plan.stage(root)?;
    Ok(file)
}

fn write_archive(
    root: &Path,
    entries: impl Iterator<Item = Result<PathBuf, JobError>>,
    metadata: Option<&[u8]>,
    stop: &CancellationToken,
) -> Result<File, JobError> {
    if !directory_exists(root)? {
        return Err(JobError::new("not_found", "Project worktree not found"));
    }
    let mut writer = ZipWriter::new(tempfile::tempfile().map_err(io_error)?);
    if let Some(metadata) = metadata {
        writer
            .start_file(super::tracked_sync::METADATA, SimpleFileOptions::default())
            .map_err(zip_error)?;
        writer.write_all(metadata).map_err(io_error)?;
    }
    let mut size = 0;
    let mut count = 0;
    for entry in entries {
        check_cancelled(stop)?;
        let entry = entry?;
        let path = entry
            .strip_prefix(root)
            .map_err(|_| invalid("Invalid worktree entry"))?;
        let name = path
            .to_str()
            .ok_or_else(|| invalid("Archive paths must be UTF-8"))?;
        archive_path(name)?;
        let kind = fs::symlink_metadata(&entry).map_err(io_error)?.file_type();
        count += 1;
        if count > MAX_FILES {
            return Err(invalid("Archive has too many entries"));
        }
        if kind.is_dir() {
            writer
                .add_directory(name, SimpleFileOptions::default())
                .map_err(zip_error)?;
            continue;
        }
        if kind.is_symlink() {
            let target = fs::read_link(&entry).map_err(io_error)?;
            validate_link(path, &target)?;
            let target = target
                .to_str()
                .ok_or_else(|| invalid("Link paths must be UTF-8"))?;
            writer
                .add_symlink(name, target, SimpleFileOptions::default())
                .map_err(zip_error)?;
            continue;
        }
        if !kind.is_file() {
            return Err(invalid("Project snapshot has an unsupported file type"));
        }
        let file = open_workspace_file(root, name)?;
        let info = file
            .metadata()
            .map_err(|error| workspace_file_error("inspect", name, error))?;
        if !info.is_file() || info.len() > MAX_EXPANDED - size {
            return Err(invalid("Project files exceed the expanded archive limit"));
        }
        let options = SimpleFileOptions::default()
            .compression_method(zip::CompressionMethod::Deflated)
            .unix_permissions(info.permissions().mode() & 0o755);
        writer.start_file(name, options).map_err(zip_error)?;
        size += std::io::copy(&mut file.take(info.len()), &mut writer)
            .map_err(|error| workspace_file_error("archive", name, error))?;
    }
    let mut file = writer.finish().map_err(zip_error)?;
    if file.metadata().map_err(io_error)?.len() > MAX_ARCHIVE {
        return Err(invalid("Project snapshot exceeds the archive limit"));
    }
    std::io::Seek::rewind(&mut file).map_err(io_error)?;
    Ok(file)
}

pub(super) fn open_workspace_file(root: &Path, name: &str) -> Result<File, JobError> {
    OpenOptions::new()
        .read(true)
        .custom_flags(libc::O_NOFOLLOW | libc::O_NONBLOCK)
        .open(root.join(name))
        .map_err(|error| workspace_file_error("open", name, error))
}

pub(super) fn workspace_file_error(operation: &str, name: &str, error: std::io::Error) -> JobError {
    let mut error = io_error(error);
    error.message = format!(
        "Could not {operation} workspace file {name:?}: {}",
        error.message
    );
    error
}

pub(super) fn extract(
    file: File,
    root: &Path,
    source_snapshot: bool,
    stop: &CancellationToken,
) -> Result<(), JobError> {
    let mut archive = ZipArchive::new(file).map_err(zip_error)?;
    if archive.len() > MAX_FILES || archive.is_empty() {
        return Err(invalid("Archive must contain between 1 and 100000 entries"));
    }
    let mut size = 0;
    let mut links = Vec::new();
    for index in 0..archive.len() {
        check_cancelled(stop)?;
        let mut entry = archive.by_index(index).map_err(zip_error)?;
        if source_snapshot && entry.name() == super::tracked_sync::METADATA {
            continue;
        }
        let relative = archive_path(entry.name().trim_end_matches('/'))?;
        let path = root.join(&relative);
        let mode = entry.unix_mode().unwrap_or(0o644);
        if entry.is_symlink() {
            if !source_snapshot || entry.size() > 4096 {
                return Err(invalid("Archive contains a symbolic link"));
            }
            let mut target = String::new();
            (&mut entry)
                .take(4097)
                .read_to_string(&mut target)
                .map_err(io_error)?;
            let target = PathBuf::from(target);
            validate_link(&relative, &target)?;
            links.push((path, target));
            continue;
        }
        if mode & 0o170000 != 0 && !matches!(mode & 0o170000, 0o100000 | 0o040000) {
            return Err(invalid("Archive contains a special file"));
        }
        if entry.is_dir() {
            fs::create_dir_all(path).map_err(io_error)?;
            continue;
        }
        if entry.size() > MAX_EXPANDED - size {
            return Err(invalid("Archive exceeds the expanded size limit"));
        }
        fs::create_dir_all(
            path.parent()
                .ok_or_else(|| invalid("Invalid archive entry"))?,
        )
        .map_err(io_error)?;
        let mut output = OpenOptions::new()
            .write(true)
            .create_new(true)
            .mode(shared_file_mode(mode))
            .open(path)
            .map_err(io_error)?;
        let declared = entry.size();
        let copied = std::io::copy(&mut entry.take(declared + 1), &mut output).map_err(io_error)?;
        if copied != declared {
            return Err(invalid("ZIP entry size mismatch"));
        }
        // The station's umask (0077 under systemd) must not make synchronized code unreadable to the services that run it.
        output
            .set_permissions(fs::Permissions::from_mode(shared_file_mode(mode)))
            .map_err(io_error)?;
        size += copied;
    }
    share_directories(root, stop)?;
    // Materialize links only after files, so no archive entry can write through a link.
    for (path, target) in links {
        check_cancelled(stop)?;
        fs::create_dir_all(path.parent().ok_or_else(|| invalid("Invalid link path"))?)
            .map_err(io_error)?;
        std::os::unix::fs::symlink(target, path).map_err(io_error)?;
    }
    Ok(())
}

/// Synchronized code keeps the repository's modes: readable by every service (`644`, or `755` when executable),
/// whatever umask the station runs under. Secrets never travel in archives (`.env*` and `.aihub` are excluded).
pub(super) fn shared_file_mode(mode: u32) -> u32 {
    if mode & 0o111 != 0 { 0o755 } else { 0o644 }
}

fn share_directories(root: &Path, stop: &CancellationToken) -> Result<(), JobError> {
    let mut pending = vec![root.to_path_buf()];
    while let Some(directory) = pending.pop() {
        check_cancelled(stop)?;
        fs::set_permissions(&directory, fs::Permissions::from_mode(0o755)).map_err(io_error)?;
        for entry in fs::read_dir(&directory).map_err(io_error)? {
            let entry = entry.map_err(io_error)?;
            if entry.file_type().map_err(io_error)?.is_dir() {
                pending.push(entry.path());
            }
        }
    }
    Ok(())
}

/// A snapshot replaces the tracked files of a workspace, but whatever the checkout keeps outside version control
/// (`.env`, gitignored build output, storage, `node_modules`, `.aihub`) was created on this machine and must survive.
fn carry_local_files(
    previous: &Path,
    next: &Path,
    tracked: Option<&super::tracked_sync::Meta>,
    stop: &CancellationToken,
) -> Result<(), JobError> {
    let synced: std::collections::HashSet<PathBuf> = entries(previous)
        .filter_map(Result::ok)
        .map(|entry| entry.into_path())
        .collect();
    let mut local: Vec<PathBuf> = Vec::new();
    let walk = WalkBuilder::new(previous)
        .standard_filters(false)
        .hidden(false)
        .follow_links(false)
        .build();
    for entry in walk.skip(1) {
        check_cancelled(stop)?;
        let Ok(entry) = entry else { continue };
        let path = entry.path();
        if synced.contains(path) || local.iter().any(|kept| path.starts_with(kept)) {
            continue;
        }
        let Ok(relative) = path.strip_prefix(previous) else {
            continue;
        };
        // Tracked paths follow the platform's deletions, so they are carried file by file below.
        if tracked.is_some_and(|meta| super::tracked_sync::covers(meta, relative)) {
            continue;
        }
        if fs::symlink_metadata(next.join(relative)).is_ok() {
            continue;
        }
        local.push(path.to_path_buf());
    }
    for path in local {
        let Ok(relative) = path.strip_prefix(previous) else {
            continue;
        };
        let target = next.join(relative);
        if let Some(parent) = target.parent() {
            fs::create_dir_all(parent).map_err(io_error)?;
        }
        fs::rename(&path, &target).map_err(io_error)?;
    }
    if let Some(meta) = tracked {
        super::tracked_sync::carry(previous, next, meta, stop)?;
    }
    Ok(())
}

fn validate_link(path: &Path, target: &Path) -> Result<(), JobError> {
    if target.as_os_str().is_empty() {
        return Err(invalid("Symbolic link target is empty"));
    }
    let mut depth = path.components().count() - 1;
    let mut descending = false;
    for part in target.components() {
        match part {
            Component::Normal(name) if !name.to_string_lossy().starts_with(".aihub") => {
                descending = true
            }
            Component::CurDir => {}
            Component::ParentDir if !descending && depth > 0 => depth -= 1,
            _ => return Err(invalid("Symbolic link target leaves the project workspace")),
        }
    }
    Ok(())
}

pub(super) fn task_worktree_id(id: &str) -> bool {
    task_worktree_project(id).is_some()
}

pub(super) fn task_worktree_project(id: &str) -> Option<&str> {
    let (project, task) = id.split_once('-')?;
    let suffix = task.strip_prefix("tsk_")?;
    (project_id(project)
        && suffix.len() == 26
        && suffix.bytes().all(|byte| byte.is_ascii_alphanumeric()))
    .then_some(project)
}

pub(super) fn project_id(id: &str) -> bool {
    id.strip_prefix("prj_").is_some_and(|suffix| {
        suffix.len() == 26 && suffix.bytes().all(|byte| byte.is_ascii_alphanumeric())
    })
}

pub(super) fn archive_path(value: &str) -> Result<PathBuf, JobError> {
    let path = Path::new(value);
    if value.is_empty() || value.contains('\\') || value.contains(':') || value.chars().any(char::is_control)
        || path.components().any(|part| !matches!(part, Component::Normal(name) if !name.to_string_lossy().starts_with(".aihub")))
    {
        return Err(invalid("Invalid or reserved archive path"));
    }
    Ok(path.to_path_buf())
}

fn ensure_directory(path: &Path) -> Result<(), JobError> {
    if !directory_exists(path)? {
        fs::create_dir(path).map_err(io_error)?;
    }
    Ok(())
}

pub(super) fn directory_exists(path: &Path) -> Result<bool, JobError> {
    match fs::symlink_metadata(path) {
        Ok(info) if info.is_dir() => Ok(true),
        Ok(_) => Err(invalid("Target must be a real directory")),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(false),
        Err(error) => Err(io_error(error)),
    }
}

async fn blocking<T: Send + 'static>(
    action: impl FnOnce() -> Result<T, JobError> + Send + 'static,
) -> Result<T, JobError> {
    tokio::task::spawn_blocking(action)
        .await
        .map_err(|_| invalid("Archive operation failed"))?
}

pub(super) fn check_cancelled(stop: &CancellationToken) -> Result<(), JobError> {
    if stop.is_cancelled() {
        return Err(JobError::new("cancelled", "Archive operation cancelled"));
    }
    Ok(())
}

pub(super) fn invalid(message: &str) -> JobError {
    JobError::new("invalid_archive", message)
}

pub(super) fn zip_error(error: zip::result::ZipError) -> JobError {
    JobError::new("invalid_archive", error.to_string())
}

fn transfer_error(_: anyhow::Error) -> JobError {
    JobError::new(
        "archive_transfer_failed",
        "Could not transfer the archive through the Hub",
    )
}

#[cfg(test)]
mod tests {
    use super::*;
    use std::io::{Seek, Write};

    #[test]
    fn task_worktree_id_uses_hub_tsk_prefix() {
        let project = "prj_01M8P7BGNGJDNHFJQYD58E4QCK";
        assert!(task_worktree_id(&format!(
            "{project}-tsk_01M8P7BGNGJDNHFJQYD58E4QCK"
        )));
        assert!(!task_worktree_id(&format!(
            "{project}-task_01M8P7BGNGJDNHFJQYD58E4QCK"
        )));
        assert!(!task_worktree_id(&format!("{project}-tsk_short")));
    }

    #[test]
    fn does_not_extract_traversal_or_links() {
        for (name, link) in [("../escape", false), ("nested/escape", true)] {
            let target = tempfile::tempdir().unwrap();
            let mut writer = ZipWriter::new(tempfile::tempfile().unwrap());
            if link {
                writer
                    .add_symlink(name, "../outside", SimpleFileOptions::default())
                    .unwrap();
            } else {
                writer
                    .start_file(name, SimpleFileOptions::default())
                    .unwrap();
                writer.write_all(b"blocked").unwrap();
            }
            let mut file = writer.finish().unwrap();
            file.rewind().unwrap();
            assert_eq!(
                extract(file, target.path(), false, &CancellationToken::new())
                    .unwrap_err()
                    .code,
                "invalid_archive"
            );
            assert_eq!(fs::read_dir(target.path()).unwrap().count(), 0);
        }
    }

    #[test]
    fn swaps_current_with_previous_release() {
        let directory = tempfile::tempdir().unwrap();
        let current = directory.path().join("current");
        let previous = directory.path().join("previous");
        let next = directory.path().join("next");
        fs::create_dir(&current).unwrap();
        fs::write(current.join("index.html"), "old").unwrap();
        fs::create_dir(&next).unwrap();
        fs::write(next.join("index.html"), "new").unwrap();

        replace_directory(&current, &previous, &next).unwrap();
        assert_eq!(
            fs::read_to_string(current.join("index.html")).unwrap(),
            "new"
        );
        assert_eq!(
            fs::read_to_string(previous.join("index.html")).unwrap(),
            "old"
        );

        replace_directory(&current, &previous, &previous).unwrap();
        assert_eq!(
            fs::read_to_string(current.join("index.html")).unwrap(),
            "old"
        );
        assert_eq!(
            fs::read_to_string(previous.join("index.html")).unwrap(),
            "new"
        );
    }

    #[test]
    fn extracted_files_keep_shared_modes_under_a_restrictive_umask() {
        let target = tempfile::tempdir().unwrap();
        let mut writer = ZipWriter::new(tempfile::tempfile().unwrap());
        for (name, mode) in [("public/index.php", 0o600), ("bin/run.sh", 0o700)] {
            writer
                .start_file(name, SimpleFileOptions::default().unix_permissions(mode))
                .unwrap();
            writer.write_all(b"x").unwrap();
        }
        let mut file = writer.finish().unwrap();
        file.rewind().unwrap();
        let previous = unsafe { libc::umask(0o077) };
        let result = extract(file, target.path(), true, &CancellationToken::new());
        unsafe { libc::umask(previous) };
        result.unwrap();
        let mode = |path: &str| {
            fs::metadata(target.path().join(path))
                .unwrap()
                .permissions()
                .mode()
                & 0o777
        };
        assert_eq!(mode("public/index.php"), 0o644);
        assert_eq!(mode("bin/run.sh"), 0o755);
        assert_eq!(mode("public"), 0o755);
    }

    #[test]
    fn sync_keeps_local_only_files_and_removes_deleted_tracked_ones() {
        let directory = tempfile::tempdir().unwrap();
        let old = directory.path().join("old");
        let next = directory.path().join("next");
        fs::create_dir_all(old.join("public_html/storage")).unwrap();
        fs::create_dir_all(old.join("node_modules/pkg")).unwrap();
        fs::write(old.join(".gitignore"), "storage/\n/dist\n").unwrap();
        fs::write(old.join("public_html/index.php"), "old").unwrap();
        fs::write(old.join("public_html/removed.php"), "gone upstream").unwrap();
        fs::write(old.join("public_html/.env"), "CORE_API_URL=x").unwrap();
        fs::write(old.join("public_html/storage/cache"), "local").unwrap();
        fs::create_dir_all(old.join("dist")).unwrap();
        fs::write(old.join("dist/app.js"), "built").unwrap();
        fs::write(old.join("node_modules/pkg/index.js"), "dep").unwrap();
        fs::create_dir_all(old.join(".aihub")).unwrap();
        fs::write(old.join(".aihub/app.env"), "SECRET=1").unwrap();
        fs::create_dir_all(next.join("public_html")).unwrap();
        fs::write(next.join(".gitignore"), "storage/\n/dist\n").unwrap();
        fs::write(next.join("public_html/index.php"), "new").unwrap();

        carry_local_files(&old, &next, None, &CancellationToken::new()).unwrap();

        let text = |path: &str| fs::read_to_string(next.join(path)).ok();
        assert_eq!(text("public_html/index.php").as_deref(), Some("new"));
        assert_eq!(text("public_html/.env").as_deref(), Some("CORE_API_URL=x"));
        assert_eq!(text("public_html/storage/cache").as_deref(), Some("local"));
        assert_eq!(text("dist/app.js").as_deref(), Some("built"));
        assert_eq!(text("node_modules/pkg/index.js").as_deref(), Some("dep"));
        assert_eq!(text(".aihub/app.env").as_deref(), Some("SECRET=1"));
        assert_eq!(text("public_html/removed.php"), None);
    }

    fn names(file: &File) -> Vec<String> {
        let mut archive = ZipArchive::new(file.try_clone().unwrap()).unwrap();
        (0..archive.len())
            .map(|index| archive.by_index(index).unwrap().name().to_owned())
            .filter(|name| !name.ends_with('/'))
            .collect()
    }

    fn deliver(source: &Path, target: &Path, tracked: &[String], full: bool) -> Vec<String> {
        let stop = CancellationToken::new();
        let file = pack_project(source, tracked, full, &stop).unwrap();
        let sent = names(&file);
        let meta = super::super::tracked_sync::read_meta(&file).unwrap();
        if let Some(meta) = &meta {
            super::super::tracked_sync::check_baseline(target, meta).unwrap();
        }
        let staging = tempfile::tempdir_in(target.parent().unwrap()).unwrap();
        let next = staging.path().join("next");
        fs::create_dir(&next).unwrap();
        extract(file, &next, true, &stop).unwrap();
        carry_local_files(target, &next, meta.as_ref(), &stop).unwrap();
        let previous = staging.path().join("previous");
        replace_directory(target, &previous, &next).unwrap();
        super::super::tracked_sync::commit(source).unwrap();
        sent
    }

    #[test]
    fn tracked_ignored_paths_sync_incrementally_and_keep_other_local_files() {
        let directory = tempfile::tempdir().unwrap();
        let source = directory.path().join("source");
        let target = directory.path().join("target");
        fs::create_dir_all(source.join("public_html/solutions/a")).unwrap();
        fs::create_dir_all(source.join("public_html/cache")).unwrap();
        fs::create_dir_all(&target).unwrap();
        fs::write(source.join(".gitignore"), "public_html/solutions/\npublic_html/cache/\n").unwrap();
        fs::write(source.join("public_html/index.php"), "code").unwrap();
        fs::write(source.join("public_html/solutions/a/one.json"), "1").unwrap();
        fs::write(source.join("public_html/solutions/two.json"), "2").unwrap();
        fs::write(source.join("public_html/cache/platform"), "ignored").unwrap();
        let tracked = vec!["public_html/solutions".to_owned()];

        let first = deliver(&source, &target, &tracked, false);
        assert!(first.contains(&"public_html/solutions/a/one.json".to_owned()));
        assert!(first.contains(&"public_html/index.php".to_owned()));
        assert!(!first.contains(&"public_html/cache/platform".to_owned()));
        assert_eq!(fs::read(target.join("public_html/solutions/two.json")).unwrap(), b"2");

        // An ignored file created on the target outside the tracked paths survives every sync.
        fs::create_dir_all(target.join("public_html/cache")).unwrap();
        fs::write(target.join("public_html/cache/vm"), "local").unwrap();

        let second = deliver(&source, &target, &tracked, false);
        assert!(second.iter().all(|name| !name.contains("solutions")), "{second:?}");
        assert_eq!(fs::read(target.join("public_html/solutions/a/one.json")).unwrap(), b"1");
        assert_eq!(fs::read(target.join("public_html/cache/vm")).unwrap(), b"local");

        fs::write(source.join("public_html/solutions/two.json"), "changed!").unwrap();
        fs::remove_file(source.join("public_html/solutions/a/one.json")).unwrap();
        let third = deliver(&source, &target, &tracked, false);
        assert!(third.contains(&"public_html/solutions/two.json".to_owned()));
        assert!(!third.contains(&"public_html/solutions/a/one.json".to_owned()));
        assert_eq!(fs::read(target.join("public_html/solutions/two.json")).unwrap(), b"changed!");
        assert!(!target.join("public_html/solutions/a/one.json").exists());
        assert_eq!(fs::read(target.join("public_html/cache/vm")).unwrap(), b"local");
    }

    #[test]
    fn lost_tracked_baseline_is_reported_and_a_full_transfer_restores_it() {
        let directory = tempfile::tempdir().unwrap();
        let source = directory.path().join("source");
        let target = directory.path().join("target");
        fs::create_dir_all(source.join("data")).unwrap();
        fs::create_dir_all(&target).unwrap();
        fs::write(source.join(".gitignore"), "data/\n").unwrap();
        fs::write(source.join("data/x"), "x").unwrap();
        fs::write(source.join("main.php"), "m").unwrap();
        let tracked = vec!["data".to_owned()];
        deliver(&source, &target, &tracked, false);
        fs::remove_dir_all(target.join("data")).unwrap();

        let stop = CancellationToken::new();
        let file = pack_project(&source, &tracked, false, &stop).unwrap();
        let meta = super::super::tracked_sync::read_meta(&file).unwrap().unwrap();
        let error = super::super::tracked_sync::check_baseline(&target, &meta).unwrap_err();
        assert_eq!(error.code, "tracked_baseline_missing");

        let sent = deliver(&source, &target, &tracked, true);
        assert!(sent.contains(&"data/x".to_owned()));
        assert_eq!(fs::read(target.join("data/x")).unwrap(), b"x");
    }
}
