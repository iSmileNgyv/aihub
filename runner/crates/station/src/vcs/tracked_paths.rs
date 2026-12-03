//! Task-owned snapshots for directories managed outside the repository index.

use std::{
    collections::{BTreeMap, BTreeSet},
    fs::{self, File},
    io::{ErrorKind, Write},
    os::unix::fs::PermissionsExt,
    path::{Path, PathBuf},
    process::Stdio,
};

use runner_sdk::protocol::JobError;
use serde_json::{Value, json};

use super::{COMMAND_TIMEOUT, Kind, Repo, invalid, io_error};

const CONFIG: &str = "aihub-tracked-paths.json";
const BASELINE: &str = "refs/worktree/aihub-tracked-base";
const AGENT_BASELINE: &str = "refs/worktree/aihub-agent-base";
const SUBMITTED: &str = "refs/worktree/aihub-tracked-latest";

fn private_component(name: &str) -> bool {
    let name = name.to_ascii_lowercase();
    matches!(name.as_str(), ".git" | ".vcs" | ".aihub" | "node_modules")
        || name == ".env"
        || name.starts_with(".env.") && !name.ends_with(".example")
}

pub(super) fn normalize(paths: &[String]) -> Result<Vec<String>, JobError> {
    let mut roots = BTreeSet::new();
    for path in paths {
        let path = path.strip_suffix('/').unwrap_or(path);
        if path.len() > 512
            || !path.split('/').all(|segment| {
                !segment.starts_with('.')
                    && !segment.is_empty()
                    && !private_component(segment)
                    && segment
                        .bytes()
                        .all(|byte| byte.is_ascii_alphanumeric() || b"._-".contains(&byte))
            })
        {
            return Err(invalid("Invalid tracked workspace directory"));
        }
        roots.insert(path.to_owned());
    }
    let mut selected: Vec<String> = Vec::new();
    for root in roots {
        if !contains(&selected, &root) {
            selected.push(root);
        }
    }
    Ok(selected)
}

pub(super) fn contains(roots: &[String], name: &str) -> bool {
    roots.iter().any(|root| Path::new(name).starts_with(root))
}

pub(super) fn paths(repo: &Repo) -> Result<Vec<String>, JobError> {
    if repo.kind != Kind::Git || !repo.dir.join(".git").is_file() {
        return Ok(Vec::new());
    }
    match fs::read(repo.git_path(CONFIG)) {
        Ok(bytes) => {
            let paths: Vec<String> = serde_json::from_slice(&bytes)
                .map_err(|_| tracking_error("Invalid tracked workspace configuration"))?;
            normalize(&paths)
        }
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(Vec::new()),
        Err(error) => Err(io_error(error)),
    }
}

fn tracking_error(message: &str) -> JobError {
    JobError::new("tracking_unavailable", message)
}

// Walk from the workspace root so a symlink in an ancestor cannot redirect the operation.
fn metadata(root: &Path, name: &Path) -> Result<Option<fs::Metadata>, JobError> {
    let mut current = root.to_path_buf();
    let mut parts = name.components().peekable();
    while let Some(part) = parts.next() {
        current.push(part);
        let entry = match fs::symlink_metadata(&current) {
            Ok(entry) => entry,
            Err(error) if error.kind() == ErrorKind::NotFound => return Ok(None),
            Err(error) => return Err(io_error(error)),
        };
        if entry.is_symlink() || parts.peek().is_some() && !entry.is_dir() {
            return Err(tracking_error(
                "A tracked path crosses a symbolic link or non-directory",
            ));
        }
        if parts.peek().is_none() {
            return Ok(Some(entry));
        }
    }
    Err(invalid("Expected a workspace path"))
}

fn walk(
    root: &Path,
    path: &Path,
    visit: &mut impl FnMut(&Path, &fs::Metadata) -> Result<(), JobError>,
) -> Result<(), JobError> {
    let Some(info) = metadata(root, path)? else {
        return Ok(());
    };
    visit(path, &info)?;
    if info.is_dir() {
        for entry in fs::read_dir(root.join(path)).map_err(io_error)? {
            let name = entry.map_err(io_error)?.file_name();
            let name = name
                .to_str()
                .filter(|name| !name.contains(['\n', '\r', '\\']))
                .ok_or_else(|| invalid("Invalid tracked filename"))?;
            if !private_component(name) {
                walk(root, &path.join(name), visit)?;
            }
        }
    } else if !info.is_file() {
        return Err(invalid("Unsupported tracked workspace file type"));
    }
    Ok(())
}

pub(super) async fn ensure_untracked(repo: &Repo, roots: &[String]) -> Result<(), JobError> {
    let specs: Vec<_> = roots
        .iter()
        .map(|root| format!(":(literal){root}"))
        .collect();
    let mut args = vec!["ls-files", "-z", "--"];
    args.extend(specs.iter().map(String::as_str));
    if !repo.run(&args).await?.is_empty() {
        return Err(tracking_error(
            "A tracked workspace directory overlaps Git index files",
        ));
    }
    Ok(())
}

pub(super) async fn seed(base: &Repo, task: &Repo, roots: &[String]) -> Result<(), JobError> {
    ensure_untracked(base, roots).await?;
    ensure_untracked(task, roots).await?;
    let baseline = snapshot(base, roots).await?;
    copy_directories(base, task, roots).await?;
    task.run(&["update-ref", BASELINE, &baseline]).await?;
    let config = task.git_path(CONFIG);
    let parent = config
        .parent()
        .ok_or_else(|| invalid("Invalid tracked path state directory"))?;
    let mut temporary = tempfile::NamedTempFile::new_in(parent).map_err(io_error)?;
    serde_json::to_writer(temporary.as_file_mut(), roots)
        .map_err(|_| tracking_error("Could not encode tracked paths"))?;
    temporary
        .persist(config)
        .map_err(|error| io_error(error.error))?;
    Ok(())
}

async fn copy_directories(base: &Repo, task: &Repo, roots: &[String]) -> Result<(), JobError> {
    let mut entries = Vec::new();
    let mut size = 0_u64;
    for root in roots {
        let root = Path::new(root);
        if metadata(&base.dir, root)?.is_some_and(|info| !info.is_dir()) {
            return Err(invalid("Tracked workspace paths must be directories"));
        }
        walk(&base.dir, root, &mut |name, info| {
            let current = metadata(&task.dir, name)?;
            if info.is_dir() || current.is_none() {
                entries.push((name.to_owned(), info.is_dir()));
                size = size.saturating_add(info.len());
            }
            Ok(())
        })?;
    }
    if (entries.len() >= 128 || size >= 16 * 1024 * 1024) && rsync(base, task, &entries).await? {
        return Ok(());
    }

    // Use independent copies on stations without rsync as well.
    for (name, directory) in entries {
        let destination = task.dir.join(&name);
        if directory {
            fs::create_dir_all(destination).map_err(io_error)?;
        } else {
            fs::copy(base.dir.join(name), destination).map_err(io_error)?;
        }
    }
    Ok(())
}

async fn rsync(base: &Repo, task: &Repo, entries: &[(PathBuf, bool)]) -> Result<bool, JobError> {
    let mut list = tempfile::tempfile().map_err(io_error)?;
    for (name, _) in entries {
        list.write_all(name.as_os_str().as_encoded_bytes())
            .map_err(io_error)?;
        list.write_all(b"\0").map_err(io_error)?;
    }
    std::io::Seek::rewind(&mut list).map_err(io_error)?;
    let output = tokio::time::timeout(
        COMMAND_TIMEOUT,
        tokio::process::Command::new("rsync")
            .args([
                "--dirs",
                "--perms",
                "--no-implied-dirs",
                "--ignore-existing",
                "--from0",
                "--files-from=-",
                "--",
            ])
            .arg("./")
            .arg(&task.dir)
            .current_dir(&base.dir)
            .stdin(Stdio::from(list))
            .kill_on_drop(true)
            .output(),
    )
    .await
    .map_err(|_| tracking_error("Copying the tracked workspace directories timed out"))?;
    match output {
        Ok(output) if output.status.success() => Ok(true),
        Ok(_) => Err(tracking_error(
            "Could not copy the tracked workspace directories",
        )),
        Err(error) if error.kind() == ErrorKind::NotFound => Ok(false),
        Err(error) => Err(io_error(error)),
    }
}

pub(super) fn exclude(roots: &[String]) -> Vec<String> {
    roots
        .iter()
        .flat_map(|root| {
            // A literal negative pathspec still makes git add report a matching ignored path.
            // A single-character class keeps the match exact without naming the ignored path literally.
            let (prefix, last) = root.split_at(root.len() - 1);
            let pattern = format!(":(exclude,glob){prefix}[{last}]");
            [format!("{pattern}/**"), pattern]
        })
        .collect()
}

pub(super) fn entries(root: &Path) -> Result<Vec<PathBuf>, JobError> {
    let repo = Repo {
        dir: root.to_owned(),
        kind: Kind::Git,
    };
    entries_in(root, &paths(&repo)?)
}

pub(super) fn entries_in(root: &Path, roots: &[String]) -> Result<Vec<PathBuf>, JobError> {
    let mut entries = Vec::new();
    for path in roots {
        walk(root, Path::new(path), &mut |name, _| {
            entries.push(name.to_owned());
            Ok(())
        })?;
    }
    Ok(entries)
}

async fn git_input(
    repo: &Repo,
    args: &[&str],
    env: &[(&str, &str)],
    input: File,
) -> Result<String, JobError> {
    let output = tokio::time::timeout(
        COMMAND_TIMEOUT,
        repo.command(env)
            .args(args)
            .stdin(Stdio::from(input))
            .output(),
    )
    .await
    .map_err(|_| tracking_error("The tracked workspace snapshot timed out"))?
    .map_err(io_error)?;
    if !output.status.success() {
        return Err(tracking_error(
            "Could not record the tracked workspace snapshot",
        ));
    }
    String::from_utf8(output.stdout).map_err(|_| tracking_error("Invalid Git snapshot response"))
}

// Raw blob hashes preserve generated and binary files even when the repo defines Git filters.
async fn add_to_index(repo: &Repo, roots: &[String], env: &[(&str, &str)]) -> Result<(), JobError> {
    let mut names = tempfile::tempfile().map_err(io_error)?;
    let mut files = Vec::new();
    for root in roots {
        walk(&repo.dir, Path::new(root), &mut |name, info| {
            if info.is_file() {
                let name = name
                    .to_str()
                    .ok_or_else(|| invalid("Tracked paths must be UTF-8"))?;
                writeln!(names, "{name}").map_err(io_error)?;
                files.push((name.to_owned(), file_mode(info)));
            }
            Ok(())
        })?;
    }
    if files.is_empty() {
        return Ok(());
    }
    std::io::Seek::rewind(&mut names).map_err(io_error)?;
    let hashes = git_input(
        repo,
        &["hash-object", "-w", "--no-filters", "--stdin-paths"],
        env,
        names,
    )
    .await?;
    if hashes.lines().count() != files.len() {
        return Err(tracking_error(
            "Git did not record all tracked workspace files",
        ));
    }
    let mut records = tempfile::tempfile().map_err(io_error)?;
    for ((name, mode), hash) in files.iter().zip(hashes.lines()) {
        write!(records, "{mode:o} {hash}\t{name}\0").map_err(io_error)?;
    }
    std::io::Seek::rewind(&mut records).map_err(io_error)?;
    git_input(repo, &["update-index", "-z", "--index-info"], env, records).await?;
    Ok(())
}

fn file_mode(info: &fs::Metadata) -> u32 {
    if info.permissions().mode() & 0o100 != 0 {
        0o100755
    } else {
        0o100644
    }
}

/// Capture the working files under the configured roots only.
pub(super) async fn snapshot(repo: &Repo, roots: &[String]) -> Result<String, JobError> {
    let temp = tempfile::tempdir().map_err(io_error)?;
    let index = temp.path().join("index");
    let env = [(
        "GIT_INDEX_FILE",
        index
            .to_str()
            .ok_or_else(|| invalid("Invalid index path"))?,
    )];
    repo.run_env(&["read-tree", "--empty"], &env).await?;
    add_to_index(repo, roots, &env).await?;
    Ok(repo.run_env(&["write-tree"], &env).await?.trim().to_owned())
}

pub(super) async fn agent_snapshot(repo: &Repo, roots: &[String]) -> Result<String, JobError> {
    let temp = tempfile::tempdir().map_err(io_error)?;
    let index = temp.path().join("index");
    let env = [(
        "GIT_INDEX_FILE",
        index
            .to_str()
            .ok_or_else(|| invalid("Invalid index path"))?,
    )];
    ensure_untracked(repo, roots).await?;
    repo.run_env(&["read-tree", "HEAD"], &env).await?;
    let exclude = exclude(roots);
    let mut add = vec!["add", "-A", "--", ".", super::TASK_INTERNAL_EXCLUDE];
    add.extend(exclude.iter().map(String::as_str));
    repo.run_env(&add, &env).await?;
    add_to_index(repo, roots, &env).await?;
    Ok(repo.run_env(&["write-tree"], &env).await?.trim().to_owned())
}

pub(super) async fn agent_baseline(
    repo: &Repo,
    roots: &[String],
    previous: Option<&str>,
) -> Result<String, JobError> {
    if let Ok(baseline) = repo
        .run(&["rev-parse", "--verify", "-q", AGENT_BASELINE])
        .await
    {
        return Ok(baseline.trim().to_owned());
    }
    let baseline = match previous {
        // An older task can already have a normal Git snapshot when these paths are enabled.
        Some(tree) => combine(repo, tree, BASELINE).await?,
        None => agent_snapshot(repo, roots).await?,
    };
    repo.run(&["update-ref", AGENT_BASELINE, &baseline]).await?;
    Ok(baseline)
}

pub(super) async fn changed_since_submit(repo: &Repo, overlay: &str) -> Result<bool, JobError> {
    let baseline = repo.run(&["rev-parse", "--verify", BASELINE]).await?;
    let previous = repo.run(&["rev-parse", "--verify", SUBMITTED]).await.ok();
    Ok(previous.as_deref().unwrap_or(&baseline).trim() != overlay)
}

async fn combine(repo: &Repo, tree: &str, overlay: &str) -> Result<String, JobError> {
    let temp = tempfile::tempdir().map_err(io_error)?;
    let index = temp.path().join("index");
    let env = [(
        "GIT_INDEX_FILE",
        index
            .to_str()
            .ok_or_else(|| invalid("Invalid index path"))?,
    )];
    repo.run_env(&["read-tree", tree], &env).await?;

    let mut records = tempfile::tempfile().map_err(io_error)?;
    records
        .write_all(repo.run(&["ls-tree", "-rz", overlay]).await?.as_bytes())
        .map_err(io_error)?;
    std::io::Seek::rewind(&mut records).map_err(io_error)?;
    git_input(repo, &["update-index", "-z", "--index-info"], &env, records).await?;
    Ok(repo.run_env(&["write-tree"], &env).await?.trim().to_owned())
}

pub(super) async fn remember_submission(
    repo: &Repo,
    head: &str,
    overlay: &str,
) -> Result<(), JobError> {
    let combined = combine(repo, head, overlay).await?;
    let mut refs = tempfile::tempfile().map_err(io_error)?;
    writeln!(
        refs,
        "update refs/worktree/aihub-full/{head} {}",
        combined.trim()
    )
    .map_err(io_error)?;
    writeln!(refs, "update {SUBMITTED} {overlay}").map_err(io_error)?;
    std::io::Seek::rewind(&mut refs).map_err(io_error)?;
    git_input(repo, &["update-ref", "--stdin"], &[], refs).await?;
    Ok(())
}

pub(super) async fn submitted_revision(repo: &Repo, commit: &str) -> Option<String> {
    repo.run(&[
        "rev-parse",
        "--verify",
        "-q",
        &format!("refs/worktree/aihub-full/{commit}"),
    ])
    .await
    .ok()
    .map(|tree| tree.trim().to_owned())
}

#[derive(Debug, PartialEq, Eq)]
struct Blob {
    mode: u32,
    hash: String,
}

async fn blobs(repo: &Repo, tree: &str) -> Result<BTreeMap<String, Blob>, JobError> {
    let mut blobs = BTreeMap::new();
    let raw = repo.run(&["ls-tree", "-rz", tree]).await?;
    for record in raw.split_terminator('\0') {
        let (description, name) = record
            .split_once('\t')
            .ok_or_else(|| invalid("Invalid tracked tree"))?;
        let mut parts = description.split(' ');
        let mode = parts
            .next()
            .and_then(|mode| u32::from_str_radix(mode, 8).ok());
        let kind = parts.next();
        let hash = parts.next();
        match (mode, kind, hash) {
            (Some(mode @ (0o100644 | 0o100755)), Some("blob"), Some(hash)) => {
                super::clean_path(name)?;
                blobs.insert(
                    name.to_owned(),
                    Blob {
                        mode,
                        hash: hash.to_owned(),
                    },
                );
            }
            _ => return Err(invalid("Invalid tracked tree entry")),
        }
    }
    Ok(blobs)
}

async fn current_blob(repo: &Repo, name: &str) -> Result<Option<Blob>, JobError> {
    let Some(info) = metadata(&repo.dir, Path::new(name))? else {
        return Ok(None);
    };
    if !info.is_file() {
        return Err(JobError::new(
            "merge_conflict",
            format!("Tracked path is no longer a file: {name}"),
        ));
    }
    let hash = repo
        .run(&["hash-object", "--no-filters", "--", name])
        .await?;
    Ok(Some(Blob {
        mode: file_mode(&info),
        hash: hash.trim().to_owned(),
    }))
}

async fn replace(repo: &Repo, name: &str, blob: Option<&Blob>) -> Result<(), JobError> {
    let current = metadata(&repo.dir, Path::new(name))?;
    let destination = repo.file(name)?;
    let Some(blob) = blob else {
        if current.is_some() {
            fs::remove_file(destination).map_err(io_error)?;
        }
        return Ok(());
    };
    let parent = destination
        .parent()
        .ok_or_else(|| invalid("Expected a file path"))?;
    fs::create_dir_all(parent).map_err(io_error)?;
    let temporary = tempfile::NamedTempFile::new_in(parent).map_err(io_error)?;
    let output = temporary.reopen().map_err(io_error)?;
    let status = tokio::time::timeout(
        COMMAND_TIMEOUT,
        repo.command(&[])
            .args(["cat-file", "blob", &blob.hash])
            .stdout(Stdio::from(output))
            .status(),
    )
    .await
    .map_err(|_| tracking_error("Could not read the tracked file in time"))?
    .map_err(io_error)?;
    if !status.success() {
        return Err(tracking_error("Could not read the tracked file"));
    }
    let mode = current.map_or(0o644, |info| info.permissions().mode() & 0o666);
    let executable = if blob.mode == 0o100755 { 0o111 } else { 0 };
    temporary
        .as_file()
        .set_permissions(fs::Permissions::from_mode(mode | executable))
        .map_err(io_error)?;
    temporary
        .persist(destination)
        .map_err(|error| io_error(error.error))?;
    Ok(())
}

pub(super) async fn restore(repo: &Repo, name: &str, tree: &str) -> Result<(), JobError> {
    let entry = repo
        .run(&["ls-tree", "-rz", tree, "--", &format!(":(literal){name}")])
        .await?;
    let blob = match entry.split_once('\t') {
        Some((description, _)) => {
            let parts: Vec<_> = description.split(' ').collect();
            if let [mode @ ("100644" | "100755"), "blob", hash] = parts.as_slice() {
                Some(Blob {
                    mode: u32::from_str_radix(mode, 8).map_err(|_| invalid("Invalid file mode"))?,
                    hash: (*hash).to_owned(),
                })
            } else {
                return Err(invalid("Invalid tracked file in the baseline"));
            }
        }
        None if entry.is_empty() => None,
        None => return Err(invalid("Invalid tracked file in the baseline")),
    };
    replace(repo, name, blob.as_ref()).await
}

pub(super) struct Merge {
    changes: Vec<(String, Option<Blob>, Option<Blob>)>,
}

impl Merge {
    pub(super) async fn load(base: &Repo, task: &Repo) -> Result<Option<Self>, JobError> {
        let roots = paths(task)?;
        if roots.is_empty() {
            return Ok(None);
        }
        ensure_untracked(base, &roots).await?;
        let submitted = task
            .run(&["rev-parse", "--verify", SUBMITTED])
            .await
            .map_err(|_| {
                tracking_error("Submit the tracked workspace changes before merging the task")
            })?;
        let before = blobs(task, BASELINE).await?;
        let after = blobs(task, submitted.trim()).await?;
        let names: BTreeSet<_> = before.keys().chain(after.keys()).cloned().collect();
        let mut before = before;
        let mut after = after;
        let mut changes = Vec::new();
        for name in names {
            if !contains(&roots, &name) {
                return Err(invalid(
                    "Tracked snapshot contains a path outside its declared directories",
                ));
            }
            let old = before.remove(&name);
            let new = after.remove(&name);
            if old != new {
                changes.push((name, old, new));
            }
        }
        Ok(Some(Self { changes }))
    }

    pub(super) async fn conflicts(&self, base: &Repo) -> Result<Vec<Value>, JobError> {
        let mut conflicts = Vec::new();
        for (name, old, new) in &self.changes {
            match current_blob(base, name).await {
                Ok(current) if &current == old || &current == new => continue,
                Ok(_) => {}
                Err(error) if error.code == "merge_conflict" => {}
                Err(error) => return Err(error),
            }
            conflicts.push(json!({"path": name, "kind": "content"}));
        }
        Ok(conflicts)
    }

    pub(super) async fn apply(&self, base: &Repo) -> Result<(), JobError> {
        for (name, old, new) in &self.changes {
            let current = current_blob(base, name).await?;
            if &current == new {
                continue;
            }
            if &current != old {
                return Err(JobError::new(
                    "merge_conflict",
                    format!("Tracked file changed in the base workspace: {name}"),
                ));
            }
            replace(base, name, new.as_ref()).await?;
        }
        Ok(())
    }
}
