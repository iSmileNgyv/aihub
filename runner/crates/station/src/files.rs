use std::{
    ffi::OsStr,
    io::{self, BufRead, BufReader, Cursor, Read, SeekFrom, Write},
    path::{Component, Path, PathBuf},
    sync::{Arc, Mutex},
};

use async_trait::async_trait;
use cap_std::fs::{Dir, File, OpenOptions, OpenOptionsExt};
use ignore::{
    Match,
    gitignore::{Gitignore, GitignoreBuilder},
};
use nix::libc;
use runner_sdk::{
    BlobClient, JobContext, Registry, Tool,
    protocol::{Blob, JobError, Object, sha256_hex},
};
use serde::{Deserialize, Serialize};
use sha2::{Digest, Sha256};
use tokio::{
    fs,
    io::{AsyncReadExt, AsyncSeekExt},
};
use tokio_util::sync::CancellationToken;

const INLINE_LIMIT: u64 = 256 * 1024;
const TREE_LIMIT: usize = 4096;
const DEPTH_LIMIT: usize = 64;

#[derive(Clone, Copy)]
enum Operation {
    Tree,
    Read,
    Write,
    Delete,
}

struct Files {
    base: Arc<Dir>,
    mutations: Arc<Mutex<()>>,
    operation: Operation,
}

pub(super) fn register(registry: &mut Registry, base: &Arc<Dir>) -> anyhow::Result<()> {
    let mutations = Arc::new(Mutex::new(()));
    for operation in [
        Operation::Tree,
        Operation::Read,
        Operation::Write,
        Operation::Delete,
    ] {
        registry.register(Files {
            base: base.clone(),
            mutations: mutations.clone(),
            operation,
        })?;
    }
    Ok(())
}

#[async_trait]
impl Tool for Files {
    fn name(&self) -> &'static str {
        match self.operation {
            Operation::Tree => "fs.tree",
            Operation::Read => "fs.read",
            Operation::Write => "fs.write",
            Operation::Delete => "fs.delete",
        }
    }

    async fn run(&self, input: Object, context: &mut JobContext) -> Result<Object, JobError> {
        use super::decode;
        let input: WorktreeInput = decode(input)?;
        let base = self.base.clone();
        let root = blocking(move || worktree(&base, &input.worktree_id)).await?;
        let stop = context.cancellation();
        match self.operation {
            Operation::Tree => {
                let params = decode(input.params)?;
                blocking(move || tree(&root, params, &stop)).await
            }
            Operation::Read => {
                tokio::select! {
                    biased;
                    () = stop.cancelled() => Err(JobError::new("cancelled", "File read cancelled")),
                    result = read(root, decode(input.params)?, context.blobs()) => result,
                }
            }
            Operation::Write => {
                let params: WriteInput = decode(input.params)?;
                relative(&params.path, false)?;
                let content = tokio::select! {
                    biased;
                    () = stop.cancelled() => return Err(JobError::new("cancelled", "File write cancelled")),
                    result = write_content(params.content, params.blob, context.blobs()) => result?,
                };
                let mutations = self.mutations.clone();
                blocking(move || {
                    let _lock = file_lock(&mutations)?;
                    write(
                        &root,
                        &params.path,
                        params.expected_sha256.as_deref(),
                        content,
                        &stop,
                    )
                })
                .await
            }
            Operation::Delete => {
                let params = decode(input.params)?;
                let mutations = self.mutations.clone();
                blocking(move || {
                    let _lock = file_lock(&mutations)?;
                    cancelled(&stop)?;
                    delete(&root, params, &stop)
                })
                .await
            }
        }
    }
}

async fn blocking<T: Send + 'static>(
    operation: impl FnOnce() -> Result<T, JobError> + Send + 'static,
) -> Result<T, JobError> {
    tokio::task::spawn_blocking(operation)
        .await
        .map_err(|_| JobError::new("internal", "File operation failed"))?
}

fn file_lock(lock: &Mutex<()>) -> Result<std::sync::MutexGuard<'_, ()>, JobError> {
    lock.lock()
        .map_err(|_| JobError::new("internal", "File lock poisoned"))
}

#[derive(Deserialize)]
struct WorktreeInput {
    worktree_id: String,
    #[serde(flatten)]
    params: Object,
}

#[derive(Deserialize)]
struct TreeInput {
    path: String,
    depth: usize,
    ignore_gitignored: bool,
}

#[derive(Deserialize)]
struct ReadInput {
    path: String,
    #[serde(default)]
    offset: u64,
    length: Option<u64>,
    blob_id: Option<String>,
}

#[derive(Deserialize)]
struct WriteInput {
    path: String,
    content: Option<String>,
    blob: Option<Blob>,
    expected_sha256: Option<String>,
}

#[derive(Deserialize)]
struct DeleteInput {
    paths: Vec<String>,
}

#[derive(Serialize)]
struct Entry {
    path: String,
    kind: &'static str,
    size: u64,
}

pub(super) fn worktree(base: &Dir, id: &str) -> Result<Dir, JobError> {
    let path = relative(id, false)?;
    if path.file_name() != Some(OsStr::new(id)) {
        return Err(invalid("Worktree ID must be a single path component"));
    }
    open_directory(base, path)
}

fn open_directory(base: &Dir, path: &Path) -> Result<Dir, JobError> {
    let mut options = OpenOptions::new();
    options
        .read(true)
        .custom_flags(libc::O_DIRECTORY | libc::O_NOFOLLOW);
    base.open_with(path, &options)
        .map(|file| Dir::from_std_file(file.into_std()))
        .map_err(path_error)
}

pub(super) fn relative(path: &str, root_allowed: bool) -> Result<&Path, JobError> {
    let path = Path::new(path);
    if path
        .components()
        .any(|part| !matches!(part, Component::Normal(_) | Component::CurDir))
        || (!root_allowed
            && !path
                .components()
                .any(|part| matches!(part, Component::Normal(_))))
    {
        return Err(invalid("Path must stay inside the worktree"));
    }
    Ok(if path.as_os_str().is_empty() {
        Path::new(".")
    } else {
        path
    })
}

fn invalid(message: &str) -> JobError {
    JobError::new("invalid_input", message)
}

fn path_error(error: io::Error) -> JobError {
    if matches!(error.raw_os_error(), Some(libc::ELOOP | libc::ENOTDIR)) {
        return invalid("Path has a symbolic link or non-directory where a directory is required");
    }
    super::io_error(error)
}

fn cancelled(stop: &CancellationToken) -> Result<(), JobError> {
    if stop.is_cancelled() {
        return Err(JobError::new("cancelled", "File operation cancelled"));
    }
    Ok(())
}

pub(super) fn resolve(root: &Dir, path: &Path) -> Result<PathBuf, JobError> {
    root.canonicalize(path).map_err(path_error)
}

fn open_file(root: &Dir, path: &Path) -> Result<File, JobError> {
    let mut options = OpenOptions::new();
    options.read(true).custom_flags(libc::O_NONBLOCK);
    let file = root.open_with(path, &options).map_err(path_error)?;
    if !file.metadata().map_err(path_error)?.is_file() {
        return Err(invalid("Path must refer to a regular file"));
    }
    Ok(file)
}

fn tree(root: &Dir, input: TreeInput, stop: &CancellationToken) -> Result<Object, JobError> {
    if input.depth > DEPTH_LIMIT {
        return Err(invalid("Tree depth exceeds the station limit"));
    }
    let requested = relative(&input.path, true)?;
    resolve(root, requested)?;
    let mut walker = Tree {
        root,
        stop,
        entries: Vec::new(),
    };
    let rules = input.ignore_gitignored.then(Vec::new);
    let mut current_rules = rules;
    if let Some(rules) = &mut current_rules {
        for parent in requested
            .ancestors()
            .skip(1)
            .collect::<Vec<_>>()
            .into_iter()
            .rev()
        {
            add_rules(root, parent, rules)?;
        }
    }
    walker.walk(requested, input.depth, current_rules)?;
    super::encode(serde_json::json!({ "entries": walker.entries }))
}

struct Tree<'a> {
    root: &'a Dir,
    stop: &'a CancellationToken,
    entries: Vec<Entry>,
}

impl Tree<'_> {
    fn walk(
        &mut self,
        path: &Path,
        depth: usize,
        mut rules: Option<Vec<Gitignore>>,
    ) -> Result<(), JobError> {
        cancelled(self.stop)?;
        if depth == 0 {
            return Ok(());
        }
        if let Some(rules) = &mut rules {
            add_rules(self.root, path, rules)?;
        }
        let mut entries = self
            .root
            .read_dir(path)
            .map_err(path_error)?
            .take(TREE_LIMIT + 1)
            .collect::<Result<Vec<_>, _>>()
            .map_err(path_error)?;
        if entries.len() > TREE_LIMIT {
            return Err(invalid("Tree exceeds the station entry limit"));
        }
        entries.sort_unstable_by_key(|entry| entry.file_name());
        for entry in entries {
            cancelled(self.stop)?;
            let child = path.join(entry.file_name());
            let path = strip_dot(&child);
            let metadata = entry.metadata().map_err(path_error)?;
            let kind = metadata.file_type();
            // With ignore rules on, repository metadata is never project content.
            if rules.is_some()
                && kind.is_dir()
                && matches!(entry.file_name().to_str(), Some(".git" | ".vcs"))
            {
                continue;
            }
            if rules
                .as_ref()
                .is_some_and(|rules| ignored(rules, path, kind.is_dir()))
            {
                continue;
            }
            if self.entries.len() == TREE_LIMIT {
                return Err(invalid("Tree exceeds the station entry limit"));
            }
            self.entries.push(Entry {
                path: path.to_string_lossy().into_owned(),
                kind: if kind.is_symlink() {
                    "symlink"
                } else if kind.is_dir() {
                    "directory"
                } else if kind.is_file() {
                    "file"
                } else {
                    "other"
                },
                size: metadata.len(),
            });
            if kind.is_dir() && depth > 1 {
                self.walk(path, depth - 1, rules.clone())?;
            }
        }
        Ok(())
    }
}

fn strip_dot(path: &Path) -> &Path {
    path.strip_prefix(".").unwrap_or(path)
}

fn add_rules(root: &Dir, directory: &Path, rules: &mut Vec<Gitignore>) -> Result<(), JobError> {
    let path = directory.join(".gitignore");
    let file = match open_file(root, &path) {
        Ok(file) => file,
        Err(error) if error.code == "not_found" => return Ok(()),
        Err(error) => return Err(error),
    };
    if file.metadata().map_err(path_error)?.len() > INLINE_LIMIT {
        return Err(invalid("Gitignore file exceeds the station size limit"));
    }
    let mut builder = GitignoreBuilder::new(strip_dot(directory));
    for line in BufReader::new(file.take(INLINE_LIMIT)).lines() {
        builder
            .add_line(None, &line.map_err(path_error)?)
            .map_err(|error| JobError::new("invalid_input", error.to_string()))?;
    }
    rules.push(
        builder
            .build()
            .map_err(|error| JobError::new("invalid_input", error.to_string()))?,
    );
    Ok(())
}

fn ignored(rules: &[Gitignore], path: &Path, directory: bool) -> bool {
    rules
        .iter()
        .rev()
        .find_map(|rule| match rule.matched(path, directory) {
            Match::None => None,
            Match::Ignore(_) => Some(true),
            Match::Whitelist(_) => Some(false),
        })
        .unwrap_or(false)
}

async fn read(root: Dir, input: ReadInput, blobs: &BlobClient) -> Result<Object, JobError> {
    let file = blocking(move || {
        let path = resolve(&root, relative(&input.path, false)?)?;
        open_file(&root, &path)
    })
    .await?;
    let mut file = fs::File::from_std(file.into_std());
    file.seek(SeekFrom::Start(input.offset))
        .await
        .map_err(path_error)?;
    let mut reader = file.take(input.length.unwrap_or(u64::MAX));
    let mut prefix = Vec::new();
    (&mut reader)
        .take(INLINE_LIMIT + 1)
        .read_to_end(&mut prefix)
        .await
        .map_err(path_error)?;
    if prefix.len() as u64 <= INLINE_LIMIT
        && let Ok(content) = std::str::from_utf8(&prefix)
    {
        return super::encode(serde_json::json!({ "content": content }));
    }
    let blob = blobs
        .upload(
            AsyncReadExt::chain(Cursor::new(prefix), reader),
            input.blob_id.as_deref(),
        )
        .await
        .map_err(blob_error)?;
    super::encode(serde_json::json!({ "blob": blob }))
}

enum Content {
    Inline(String),
    Blob(std::fs::File, String),
}

async fn write_content(
    content: Option<String>,
    blob: Option<Blob>,
    blobs: &BlobClient,
) -> Result<Content, JobError> {
    match (content, blob) {
        (Some(content), None) if content.len() as u64 <= INLINE_LIMIT => {
            Ok(Content::Inline(content))
        }
        (Some(_), None) => Err(JobError::new(
            "blob_required",
            "Write is too large for inline content",
        )),
        (None, Some(blob)) => {
            let file = blobs.download(&blob).await.map_err(blob_error)?;
            Ok(Content::Blob(file.into_std().await, blob.sha256))
        }
        _ => Err(invalid("Provide exactly one of content or blob")),
    }
}

fn blob_error(error: anyhow::Error) -> JobError {
    JobError::new("blob_transfer", error.to_string())
}

fn write(
    root: &Dir,
    path: &str,
    expected: Option<&str>,
    content: Content,
    stop: &CancellationToken,
) -> Result<Object, JobError> {
    cancelled(stop)?;
    let path = relative(path, false)?;
    let (parent, name) = parent(root, path)?;
    let existing = match parent.symlink_metadata(name) {
        Ok(metadata) if metadata.is_file() => Some(metadata),
        Ok(_) => return Err(invalid("Write target must be a regular file")),
        Err(error) if error.kind() == io::ErrorKind::NotFound => None,
        Err(error) => return Err(path_error(error)),
    };
    let mut temporary = cap_tempfile::TempFile::new(&parent).map_err(path_error)?;
    let hash = match content {
        Content::Inline(content) => {
            temporary
                .as_file_mut()
                .write_all(content.as_bytes())
                .map_err(path_error)?;
            sha256_hex(content.as_bytes())
        }
        Content::Blob(mut file, hash) => {
            let mut buffer = [0; 64 * 1024];
            loop {
                cancelled(stop)?;
                let count = file.read(&mut buffer).map_err(path_error)?;
                if count == 0 {
                    break;
                }
                temporary
                    .as_file_mut()
                    .write_all(&buffer[..count])
                    .map_err(path_error)?;
            }
            hash
        }
    };
    if let Some(metadata) = &existing {
        temporary
            .as_file()
            .set_permissions(metadata.permissions())
            .map_err(path_error)?;
    }
    temporary.as_file().sync_all().map_err(path_error)?;
    cancelled(stop)?;
    if let Some(expected) = expected
        && (existing.is_none()
            || hash_file(open_file(&parent, Path::new(name))?, stop)? != expected)
    {
        return Err(JobError::new("conflict", "File has changed"));
    }
    cancelled(stop)?;
    temporary.replace(name).map_err(path_error)?;
    super::encode(serde_json::json!({ "sha256": hash }))
}

fn hash_file(mut file: File, stop: &CancellationToken) -> Result<String, JobError> {
    let mut hash = Sha256::new();
    let mut chunk = [0; 8192];
    loop {
        cancelled(stop)?;
        let size = file.read(&mut chunk).map_err(path_error)?;
        if size == 0 {
            return Ok(hex::encode(hash.finalize()));
        }
        hash.update(&chunk[..size]);
    }
}

fn parent<'a>(root: &Dir, path: &'a Path) -> Result<(Dir, &'a OsStr), JobError> {
    let name = path
        .file_name()
        .ok_or_else(|| invalid("Missing file name"))?;
    let parent = path
        .parent()
        .filter(|path| !path.as_os_str().is_empty())
        .unwrap_or(Path::new("."));
    let parent = resolve(root, parent)?;
    Ok((root.open_dir(parent).map_err(path_error)?, name))
}

fn delete(root: &Dir, input: DeleteInput, stop: &CancellationToken) -> Result<Object, JobError> {
    let targets = input
        .paths
        .iter()
        .map(|path| {
            let path = relative(path, false)?;
            let (parent, name) = parent(root, path)?;
            let metadata = parent.symlink_metadata(name).map_err(path_error)?;
            if metadata.is_symlink() {
                resolve(root, path)?;
            }
            Ok((parent, name, metadata.is_dir()))
        })
        .collect::<Result<Vec<_>, JobError>>()?;
    for (parent, name, directory) in targets {
        cancelled(stop)?;
        if directory {
            let directory = open_directory(&parent, Path::new(name))?;
            delete_contents(&directory, stop)?;
            parent.remove_dir(name).map_err(path_error)?;
        } else {
            parent.remove_file(name).map_err(path_error)?;
        }
    }
    Ok(Object::new())
}

fn delete_contents(directory: &Dir, stop: &CancellationToken) -> Result<(), JobError> {
    for entry in directory.entries().map_err(path_error)? {
        cancelled(stop)?;
        let entry = entry.map_err(path_error)?;
        if entry.file_type().map_err(path_error)?.is_dir() {
            let child = open_directory(directory, Path::new(&entry.file_name()))?;
            delete_contents(&child, stop)?;
            entry.remove_dir().map_err(path_error)?;
        } else {
            entry.remove_file().map_err(path_error)?;
        }
    }
    Ok(())
}
