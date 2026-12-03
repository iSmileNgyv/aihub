//! Incremental archive transport for the task worktree. The source checkpoint is promoted
//! only after the guest applies the transfer, so a failed delivery retransmits the same files.
use runner_sdk::protocol::{JobError, Object};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use std::{
    collections::BTreeMap,
    fs::{self, File},
    io::{Read, Seek, Write},
    os::unix::fs::PermissionsExt,
    path::{Path, PathBuf},
    time::UNIX_EPOCH,
};
use tokio_util::sync::CancellationToken;
use zip::{ZipWriter, write::SimpleFileOptions};

use super::{
    encode, io_error,
    runtime_archive::{
        self as archive, archive_path, check_cancelled, directory_exists, invalid,
        open_workspace_file, workspace_file_error, zip_error,
    },
};

const LIMIT: usize = 100_000;
const BATCH_LIMIT: usize = 128;
const MAX_DELTA_BYTES: u64 = 64 * 1024 * 1024;
const PATCH_METADATA: &str = ".aihub-delta.json";
const CHECKPOINT: &str = ".aihub/live-sync.json";
const NEXT: &str = ".aihub/live-sync.next.json";

#[derive(Clone, Serialize, Deserialize, PartialEq, Eq)]
pub(super) struct Stamp {
    pub(super) mtime: u128,
    pub(super) length: u64,
    pub(super) mode: u32,
}

#[derive(Serialize, Deserialize)]
struct Patch {
    deleted: Vec<String>,
}

type Snapshot = BTreeMap<String, Stamp>;

pub(super) fn tracking_json<T: for<'de> Deserialize<'de> + Default>(path: &Path) -> Result<T, JobError> {
    match fs::read(path) {
        Ok(data) => serde_json::from_slice(&data).map_err(|_| invalid("Invalid source checkpoint")),
        Err(error) if error.kind() == std::io::ErrorKind::NotFound => Ok(T::default()),
        Err(error) => Err(io_error(error)),
    }
}

fn ledger(root: &Path) -> Result<(), JobError> {
    if !directory_exists(root)? {
        return Err(invalid("Task worktree is missing"));
    }
    let directory = root.join(".aihub");
    if !directory_exists(&directory)? {
        fs::create_dir(directory).map_err(io_error)?;
    }
    Ok(())
}

fn scan(root: &Path, stop: &CancellationToken) -> Result<Snapshot, JobError> {
    let mut result = Snapshot::new();
    for entry in archive::workspace_entries(root)? {
        check_cancelled(stop)?;
        let entry = entry?;
        let metadata = fs::symlink_metadata(&entry).map_err(io_error)?;
        if !metadata.is_file() {
            continue;
        }
        let name = entry
            .strip_prefix(root)
            .ok()
            .and_then(Path::to_str)
            .ok_or_else(|| invalid("Archive paths must be UTF-8"))?;
        archive_path(name)?;
        let mtime = metadata
            .modified()
            .map_err(io_error)?
            .duration_since(UNIX_EPOCH)
            .unwrap_or_default()
            .as_nanos();
        result.insert(
            name.into(),
            Stamp {
                mtime,
                length: metadata.len(),
                mode: metadata.permissions().mode(),
            },
        );
        if result.len() > LIMIT {
            return Err(invalid("Task worktree has too many files"));
        }
    }
    Ok(result)
}

pub(super) fn pack(
    root: &Path,
    delta: bool,
    stop: &CancellationToken,
) -> Result<Option<File>, JobError> {
    ledger(root)?;
    let mut snapshot = scan(root, stop)?;
    let file = if delta {
        let mut previous: Snapshot = tracking_json(&root.join(CHECKPOINT))?;
        let deleted = previous
            .keys()
            .filter(|name| !snapshot.contains_key(*name))
            .take(BATCH_LIMIT)
            .cloned()
            .collect::<Vec<_>>();
        let changes = snapshot
            .iter()
            .filter(|(name, stamp)| previous.get(*name) != Some(*stamp))
            .take(BATCH_LIMIT - deleted.len())
            .map(|(name, stamp)| (name.clone(), stamp.clone()))
            .collect::<Vec<_>>();
        if changes.is_empty() && deleted.is_empty() {
            return Ok(None);
        }
        for name in &deleted {
            previous.remove(name);
        }
        let mut zip = ZipWriter::new(tempfile::tempfile().map_err(io_error)?);
        let options =
            SimpleFileOptions::default().compression_method(zip::CompressionMethod::Deflated);
        zip.start_file(PATCH_METADATA, options).map_err(zip_error)?;
        serde_json::to_writer(&mut zip, &Patch { deleted })
            .map_err(|_| invalid("Could not write task delta metadata"))?;
        let mut size = 0;
        for (name, stamp) in changes {
            check_cancelled(stop)?;
            size += stamp.length;
            if size > MAX_DELTA_BYTES {
                if previous.get(&name) != Some(&stamp) && stamp.length > MAX_DELTA_BYTES {
                    return Err(invalid(
                        "A changed task file exceeds the transfer size limit",
                    ));
                }
                break;
            }
            let file = open_workspace_file(root, &name)?;
            let metadata = file
                .metadata()
                .map_err(|error| workspace_file_error("inspect", &name, error))?;
            if !metadata.is_file() {
                return Err(invalid("A synchronized file changed type"));
            }
            zip.start_file(name.as_str(), options.unix_permissions(stamp.mode & 0o755))
                .map_err(zip_error)?;
            if std::io::copy(&mut file.take(stamp.length + 1), &mut zip)
                .map_err(|error| workspace_file_error("archive", &name, error))?
                != stamp.length
            {
                return Err(invalid("A file changed while its patch was being packed"));
            }
            previous.insert(name, stamp);
        }
        snapshot = previous;
        let mut file = zip.finish().map_err(zip_error)?;
        file.rewind().map_err(io_error)?;
        file
    } else {
        archive::pack(root, stop)?
    };

    let mut pending = tempfile::NamedTempFile::new_in(root.join(".aihub")).map_err(io_error)?;
    serde_json::to_writer(pending.as_file_mut(), &snapshot)
        .map_err(|_| invalid("Could not write source checkpoint"))?;
    pending
        .persist(root.join(NEXT))
        .map_err(|error| io_error(error.error))?;
    Ok(Some(file))
}

pub(super) fn manifest(
    file: &mut File,
    stop: &CancellationToken,
) -> Result<Vec<serde_json::Value>, JobError> {
    let mut archive = zip::ZipArchive::new(&mut *file).map_err(zip_error)?;
    let patch: Patch = serde_json::from_reader(archive.by_name(PATCH_METADATA).map_err(zip_error)?)
        .map_err(|_| invalid("Invalid task delta metadata"))?;
    let mut entries: Vec<_> = patch
        .deleted
        .into_iter()
        .map(|path| serde_json::json!({"path": path, "change": "deleted"}))
        .collect();
    for index in 0..archive.len() {
        check_cancelled(stop)?;
        let mut entry = archive.by_index(index).map_err(zip_error)?;
        let name = entry.name().to_owned();
        if name != PATCH_METADATA {
            let mut hash = Sha256::new();
            std::io::copy(&mut entry, &mut hash).map_err(io_error)?;
            entries.push(serde_json::json!({"path": name, "sha256": hex::encode(hash.finalize()), "change": "modified"}));
        }
    }
    drop(archive);
    file.rewind().map_err(io_error)?;
    Ok(entries)
}

pub(super) fn commit(root: &Path) -> Result<Object, JobError> {
    ledger(root)?;
    fs::rename(root.join(NEXT), root.join(CHECKPOINT)).map_err(io_error)?;
    encode(serde_json::json!({}))
}

pub(super) fn apply(root: &Path, file: File, stop: &CancellationToken) -> Result<Object, JobError> {
    if !directory_exists(root)? {
        return Err(invalid("Task runtime worktree is missing"));
    }
    let mut zip = zip::ZipArchive::new(file).map_err(zip_error)?;
    if zip.len() > LIMIT {
        return Err(invalid("Too many task changes"));
    }
    let patch: Patch = {
        let entry = zip.by_name(PATCH_METADATA).map_err(zip_error)?;
        if entry.size() > 16 * 1024 * 1024 {
            return Err(invalid("Task delta metadata is too large"));
        }
        serde_json::from_reader(entry).map_err(|_| invalid("Invalid task delta metadata"))?
    };
    let staged = tempfile::tempdir_in(root).map_err(io_error)?;
    let mut operations = Vec::new();
    let mut changed = Vec::new();
    let mut size = 0;
    for index in 0..zip.len() {
        check_cancelled(stop)?;
        let entry = zip.by_index(index).map_err(zip_error)?;
        let name = entry.name().to_owned();
        if name == PATCH_METADATA {
            continue;
        }
        let path = archive_path(&name)?;
        let mode = entry.unix_mode().unwrap_or(0o644);
        if entry.is_dir()
            || entry.is_symlink()
            || mode & 0o170000 != 0 && mode & 0o170000 != 0o100000
        {
            return Err(invalid("A task delta can replace only regular files"));
        }
        let destination = confined(root, &path, true)?;
        let mut temporary = tempfile::NamedTempFile::new_in(staged.path()).map_err(io_error)?;
        temporary
            .as_file()
            .set_permissions(fs::Permissions::from_mode(
                super::runtime_archive::shared_file_mode(mode),
            ))
            .map_err(io_error)?;
        let declared = entry.size();
        size += declared;
        if size > MAX_DELTA_BYTES {
            return Err(invalid("Task delta is too large"));
        }
        let mut hash = Sha256::new();
        let mut input = entry.take(declared + 1);
        let mut bytes = [0; 32 * 1024];
        let mut copied = 0;
        loop {
            check_cancelled(stop)?;
            let count = input.read(&mut bytes).map_err(io_error)?;
            if count == 0 {
                break;
            }
            temporary
                .as_file_mut()
                .write_all(&bytes[..count])
                .map_err(io_error)?;
            hash.update(&bytes[..count]);
            copied += count as u64;
        }
        if copied != declared {
            return Err(invalid("Task delta size mismatch"));
        }
        let digest = hex::encode(hash.finalize());
        changed.push(serde_json::json!({ "path": name, "sha256": digest }));
        operations.push((temporary, destination));
    }
    let deleted = patch
        .deleted
        .iter()
        .map(|name| {
            let path = archive_path(name)?;
            confined(root, &path, false)
        })
        .collect::<Result<Vec<_>, _>>()?;
    check_cancelled(stop)?;
    for (temporary, destination) in operations {
        temporary
            .persist(destination)
            .map_err(|error| io_error(error.error))?;
    }
    for path in deleted {
        match fs::remove_file(path) {
            Ok(()) => {}
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
            Err(error) => return Err(io_error(error)),
        }
    }
    encode(serde_json::json!({ "changed": changed }))
}

fn confined(root: &Path, relative: &Path, create: bool) -> Result<PathBuf, JobError> {
    let mut path = root.to_owned();
    let parent = relative
        .parent()
        .ok_or_else(|| invalid("Invalid task delta path"))?;
    for part in parent.components() {
        path.push(part);
        if !directory_exists(&path)? && create {
            fs::create_dir(&path).map_err(io_error)?;
        }
    }
    path.push(
        relative
            .file_name()
            .ok_or_else(|| invalid("Invalid task delta filename"))?,
    );
    match fs::symlink_metadata(&path) {
        Ok(info) if !info.is_file() => {
            return Err(invalid("A task delta cannot overwrite a link or directory"));
        }
        Err(error) if error.kind() != std::io::ErrorKind::NotFound => return Err(io_error(error)),
        _ => {}
    }
    Ok(path)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn unreadable_file_fails_full_and_delta_packs_with_its_relative_path() {
        let source = tempfile::tempdir().unwrap();
        let relative = "backup/config.bak";
        let file = source.path().join(relative);
        fs::create_dir(source.path().join("backup")).unwrap();
        fs::write(&file, b"backup").unwrap();
        fs::set_permissions(&file, fs::Permissions::from_mode(0o000)).unwrap();
        // A privileged test process can bypass the file's mode bits.
        if File::open(&file).is_ok() {
            return;
        }

        for delta in [false, true] {
            let error = pack(source.path(), delta, &CancellationToken::new()).unwrap_err();
            assert_eq!(error.code, "invalid_input");
            assert!(error.message.contains("Could not open workspace file"));
            assert!(error.message.contains(relative));
            assert!(!error.message.contains(source.path().to_str().unwrap()));
            assert!(!source.path().join(NEXT).exists());
        }
    }

    #[test]
    fn applies_changed_files_inside_the_existing_runtime_tree() {
        let source = tempfile::tempdir().unwrap();
        let target = tempfile::tempdir().unwrap();
        let stop = CancellationToken::new();
        fs::create_dir_all(source.path().join("public")).unwrap();
        fs::write(source.path().join("public/main.php"), b"original").unwrap();
        fs::write(source.path().join("delete.php"), b"remove").unwrap();
        archive::extract(
            pack(source.path(), false, &stop).unwrap().unwrap(),
            target.path(),
            true,
            &stop,
        )
        .unwrap();
        commit(source.path()).unwrap();

        fs::write(source.path().join("public/main.php"), b"changed version").unwrap();
        fs::remove_file(source.path().join("delete.php")).unwrap();
        let mut patch = pack(source.path(), true, &stop).unwrap().unwrap();
        let entries = manifest(&mut patch, &stop).unwrap();
        assert_eq!(entries[0]["path"], "delete.php");
        assert_eq!(entries[0]["change"], "deleted");
        let changed = apply(target.path(), patch, &stop).unwrap();
        assert_eq!(changed["changed"][0]["path"], "public/main.php");
        assert_eq!(entries[1]["sha256"], changed["changed"][0]["sha256"]);
        assert_eq!(
            fs::read(target.path().join("public/main.php")).unwrap(),
            b"changed version"
        );
        assert!(!target.path().join("delete.php").exists());
        assert!(pack(source.path(), true, &stop).unwrap().is_some());
        commit(source.path()).unwrap();
        assert!(pack(source.path(), true, &stop).unwrap().is_none());
    }
}
