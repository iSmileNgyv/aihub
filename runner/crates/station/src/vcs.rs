//! `vcs.*` tools: thin wrappers over the `git` and `chrono` (ChronoVCS) CLIs.
//!
//! Every call runs the CLI directly (no shell). Repositories are addressed by `repo_path` (relative to the workspaces
//! directory) or by `worktree_id` (a single directory name there); neither can leave the workspaces directory. The
//! engine is detected from the repository (`.git` or `.vcs`). Engine errors are classified into the stable codes of
//! the API's `VcsProblemCode` (`non_fast_forward`, `index_locked`, `dirty_checkout`, `protected_branch`,
//! `release_mode`, `detached_head`) so the center can show a human message with fixes.

use std::{
    collections::BTreeMap,
    path::{Component, Path, PathBuf},
    process::Stdio,
    sync::Arc,
    time::Duration,
};

use async_trait::async_trait;
use runner_sdk::{
    JobContext, Registry, Tool,
    protocol::{JobError, Object},
};
use serde::Deserialize;
use serde_json::{Value, json};
use tokio::{process::Command, time::timeout};

use super::{decode, encode};

mod tracked_paths;
pub(super) fn normalize_tracked_paths(paths: &[String]) -> Result<Vec<String>, JobError> {
    tracked_paths::normalize(paths)
}

pub(super) fn tracked_entries_in(root: &Path, roots: &[String]) -> Result<Vec<PathBuf>, JobError> {
    tracked_paths::entries_in(root, roots)
}

pub(super) fn tracked_workspace_entries(root: &Path) -> Result<Vec<PathBuf>, JobError> {
    tracked_paths::entries(root)
}

const COMMAND_TIMEOUT: Duration = Duration::from_secs(180);
const PATCH_LIMIT: usize = 256 * 1024;
const BINARY_SNIFF: usize = 8000;
const MAX_LOG: usize = 500;
pub(super) const TASK_INTERNAL_EXCLUDE: &str = ":(top,exclude).aihub";

pub(super) fn task_internal_path(path: &str) -> bool {
    path == ".aihub" || path.starts_with(".aihub/")
}

#[derive(Clone, Copy, PartialEq, Eq)]
enum Kind {
    Git,
    Chrono,
}

#[derive(Clone, Copy)]
enum Op {
    Status,
    Diff,
    Log,
    Show,
    Branches,
    Checkout,
    Commit,
    Pull,
    Push,
    Fetch,
    Stash,
    Reflog,
    Undo,
    Merge,
    MergeIsolated,
    MergeAbort,
    MergeContinue,
    Resolve,
    Tag,
    Rollback,
    Unlock,
    Discard,
    BranchDelete,
    WorktreeAdd,
    WorktreeRemove,
    WorktreeExchange,
}

struct Vcs {
    name: &'static str,
    op: Op,
    base: Arc<PathBuf>,
}

pub(super) fn register(registry: &mut Registry, workspaces_dir: &Path) -> anyhow::Result<()> {
    let base = Arc::new(std::fs::canonicalize(workspaces_dir)?);
    for (name, op) in [
        ("vcs.status", Op::Status),
        ("vcs.diff", Op::Diff),
        ("vcs.log", Op::Log),
        ("vcs.show", Op::Show),
        ("vcs.branches", Op::Branches),
        ("vcs.checkout", Op::Checkout),
        ("vcs.commit", Op::Commit),
        ("vcs.pull", Op::Pull),
        ("vcs.push", Op::Push),
        ("vcs.fetch", Op::Fetch),
        ("vcs.stash", Op::Stash),
        ("vcs.reflog", Op::Reflog),
        ("vcs.undo", Op::Undo),
        ("vcs.merge", Op::Merge),
        ("vcs.merge.isolated", Op::MergeIsolated),
        ("vcs.merge.abort", Op::MergeAbort),
        ("vcs.merge.continue", Op::MergeContinue),
        ("vcs.resolve", Op::Resolve),
        ("vcs.tag", Op::Tag),
        ("vcs.rollback", Op::Rollback),
        ("vcs.unlock", Op::Unlock),
        ("vcs.discard", Op::Discard),
        ("vcs.branch.delete", Op::BranchDelete),
        ("vcs.worktree.add", Op::WorktreeAdd),
        ("vcs.worktree.remove", Op::WorktreeRemove),
        ("vcs.worktree.exchange", Op::WorktreeExchange),
    ] {
        registry.register(Vcs {
            name,
            op,
            base: base.clone(),
        })?;
    }
    Ok(())
}

#[derive(Deserialize, Default)]
#[serde(default)]
struct Input {
    repo_path: Option<String>,
    worktree_id: Option<String>,
    task_id: Option<String>,
    import: bool,
    preserve: bool,
    drop_draft: bool,
    tracked_paths: Vec<String>,
    task_submission: bool,
    branch: Option<String>,
    #[serde(rename = "ref")]
    reference: Option<String>,
    start: Option<String>,
    create: bool,
    commit: Option<String>,
    from: Option<String>,
    to: Option<String>,
    path: Option<String>,
    paths: Vec<String>,
    message: Option<String>,
    author: Option<String>,
    allow_empty: bool,
    limit: Option<usize>,
    cursor: Option<String>,
    all: bool,
    staged: bool,
    action: Option<String>,
    strategy: Option<String>,
    dry_run: bool,
    /// The target branch for an isolated merge or dry run.
    onto: Option<String>,
    preserve_workspace: bool,
    keep_conflicts: bool,
    rebase: bool,
    force: bool,
    mode: Option<String>,
    name: Option<String>,
    delete: bool,
    entry_id: Option<String>,
    include_untracked: bool,
    resolutions: Vec<Resolution>,
}

#[derive(Deserialize)]
struct Resolution {
    path: String,
    take: String,
    content: Option<String>,
}

#[async_trait]
impl Tool for Vcs {
    fn name(&self) -> &'static str {
        self.name
    }

    async fn run(&self, input: Object, _context: &mut JobContext) -> Result<Object, JobError> {
        let mut input: Input = decode(input)?;
        let repo = self.repo(&input)?;
        let value = match self.op {
            Op::Status => repo.status().await?,
            Op::Diff => repo.diff(&input).await?,
            Op::Log => repo.log(&input).await?,
            Op::Show => repo.show(&input).await?,
            Op::Branches => repo.branches().await?,
            Op::Checkout => repo.checkout(&input).await?,
            Op::Commit => repo.commit(&input).await?,
            Op::Pull => repo.pull(&input).await?,
            Op::Push => repo.push(&input).await?,
            Op::Fetch => repo.fetch().await?,
            Op::Stash => repo.stash(&input).await?,
            Op::Reflog => repo.reflog(&input).await?,
            Op::Undo => repo.undo(&input).await?,
            Op::Merge | Op::MergeIsolated => {
                input.preserve_workspace = matches!(self.op, Op::MergeIsolated);
                self.merge(&repo, &input).await?
            }
            Op::MergeAbort => repo.merge_abort().await?,
            Op::MergeContinue => repo.merge_continue(&input).await?,
            Op::Resolve => repo.resolve(&input).await?,
            Op::Tag => repo.tag(&input).await?,
            Op::Rollback => repo.rollback(&input).await?,
            Op::Unlock => repo.unlock().await?,
            Op::Discard => repo.discard(&input).await?,
            Op::BranchDelete => repo.branch_delete(&input).await?,
            Op::WorktreeAdd | Op::WorktreeRemove | Op::WorktreeExchange => {
                self.task_worktree(&repo, &input).await?
            }
        };
        match value {
            Value::Object(object) => Ok(object),
            _ => Err(JobError::new("internal", "Could not encode tool output")),
        }
    }
}

fn invalid(message: impl Into<String>) -> JobError {
    JobError::new("invalid_input", message)
}

impl Vcs {
    async fn merge(&self, repo: &Repo, input: &Input) -> Result<Value, JobError> {
        let task = input
            .branch
            .as_deref()
            .and_then(|branch| branch.strip_prefix("task/"))
            .filter(|id| workspace_id(id));
        let project = input.worktree_id.as_deref().filter(|id| workspace_id(id));
        let overlay = match (task, project) {
            (Some(task), Some(project))
                if repo.kind == Kind::Git && repo.dir == self.base.join(project) =>
            {
                let dir = self.base.join(format!("{project}-{task}"));
                if std::fs::symlink_metadata(&dir).is_ok_and(|meta| meta.is_dir()) {
                    let worktree = Repo {
                        dir,
                        kind: Kind::Git,
                    };
                    tracked_paths::Merge::load(repo, &worktree).await?
                } else {
                    None
                }
            }
            _ => None,
        };
        let apply_overlay = !input.preserve_workspace
            || repo.status().await?["branch"].as_str() == input.onto.as_deref();
        if overlay.is_some() && !apply_overlay {
            return Err(JobError::new(
                "dirty_checkout",
                "Check out the target branch before applying tracked workspace paths",
            ));
        }
        if let Some(overlay) = &overlay {
            let conflicts = overlay.conflicts(repo).await?;
            if !conflicts.is_empty() {
                return Ok(
                    json!({"status": "conflict", "commit": null, "conflicts": conflicts, "dry_run": input.dry_run}),
                );
            }
        }
        let result = repo.merge(input).await?;
        if let Some(overlay) = overlay
            && !input.dry_run
            && result["status"] != "conflict"
        {
            overlay.apply(repo).await?;
        }
        Ok(result)
    }

    async fn task_worktree(&self, repo: &Repo, input: &Input) -> Result<Value, JobError> {
        let project = input
            .worktree_id
            .as_deref()
            .ok_or_else(|| invalid("worktree_id is required"))?;
        let task = input
            .task_id
            .as_deref()
            .ok_or_else(|| invalid("task_id is required"))?;
        if !workspace_id(project) || !workspace_id(task) || repo.dir != self.base.join(project) {
            return Err(invalid("Expected project and task workspace IDs"));
        }
        let id = format!("{project}-{task}");
        let dir = self.base.join(&id);
        let branch = format!("task/{task}");
        let git_draft = format!("refs/aihub/task-drafts/{task}");
        let chrono_draft = repo.dir.join(".vcs/aihub-task-drafts").join(task);
        let present = match std::fs::symlink_metadata(&dir) {
            Ok(meta) if meta.is_dir() && !meta.is_symlink() => true,
            Ok(_) => return Err(invalid("Invalid task worktree directory")),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => false,
            Err(error) => return Err(io_error(error)),
        };
        let roots = tracked_paths::normalize(&input.tracked_paths)?;
        if !roots.is_empty() && repo.kind != Kind::Git {
            return Err(invalid("Tracked workspace paths require a Git repository"));
        }
        match self.op {
            Op::WorktreeRemove => {
                if present {
                    let worktree = Repo {
                        dir: dir.clone(),
                        kind: repo.kind,
                    };
                    if input.preserve {
                        // The isolated external files and their submission refs live with this worktree.
                        if !tracked_paths::paths(&worktree)?.is_empty() {
                            return Ok(json!({"worktree_id": id}));
                        }
                        if repo.kind == Kind::Git {
                            save_git_draft(&worktree, &git_draft).await?;
                        } else {
                            save_chrono_draft(&worktree, repo, &branch, &chrono_draft).await?;
                        }
                    }
                    if repo.kind == Kind::Git {
                        repo.run(&["worktree", "remove", "--force", &dir.to_string_lossy()])
                            .await?;
                    } else {
                        std::fs::remove_dir_all(&dir).map_err(io_error)?;
                    }
                }
                if input.drop_draft {
                    if repo.kind == Kind::Git {
                        repo.run(&["update-ref", "-d", &git_draft]).await?;
                    } else if chrono_draft.is_file() {
                        std::fs::remove_file(&chrono_draft).map_err(io_error)?;
                    }
                }
            }
            Op::WorktreeAdd if !present => {
                let start = clean_ref(
                    input
                        .start
                        .as_deref()
                        .ok_or_else(|| invalid("start is required"))?,
                    "start",
                )?;
                if repo.kind == Kind::Git {
                    let task_ref = format!("refs/heads/{branch}");
                    if repo
                        .exec(&["show-ref", "--verify", "--quiet", &task_ref], &[])
                        .await?
                        .ok
                    {
                        repo.run(&["worktree", "add", &dir.to_string_lossy(), &branch])
                            .await?;
                    } else {
                        if repo.head().await.is_none() {
                            let empty = repo
                                .run(&["hash-object", "-w", "-t", "tree", "/dev/null"])
                                .await?;
                            let author = repo.author_env(None);
                            let commit = repo
                                .run_env(
                                    &["commit-tree", empty.trim(), "-m", "Initialize project"],
                                    &Repo::git_env(&author),
                                )
                                .await?;
                            let base_ref = format!("refs/heads/{start}");
                            repo.run(&["update-ref", &base_ref, commit.trim()]).await?;
                        }
                        repo.run(&[
                            "worktree",
                            "add",
                            "-b",
                            &branch,
                            &dir.to_string_lossy(),
                            &start,
                        ])
                        .await?;
                    }
                    let worktree = Repo {
                        dir: dir.clone(),
                        kind: repo.kind,
                    };
                    if !roots.is_empty()
                        && let Err(error) = tracked_paths::seed(repo, &worktree, &roots).await
                    {
                        let _ = repo
                            .run(&["worktree", "remove", "--force", &dir.to_string_lossy()])
                            .await;
                        return Err(error);
                    }
                    if let Ok(saved) = repo.run(&["rev-parse", "--verify", "-q", &git_draft]).await
                    {
                        if let Err(error) = worktree
                            .run(&["stash", "apply", "--index", saved.trim()])
                            .await
                        {
                            let _ = repo
                                .run(&["worktree", "remove", "--force", &dir.to_string_lossy()])
                                .await;
                            return Err(error);
                        }
                        repo.run(&["update-ref", "-d", &git_draft, saved.trim()])
                            .await?;
                    }
                } else {
                    let result =
                        create_chrono_worktree(repo, &dir, &branch, &start, &chrono_draft).await;
                    if result.is_err() {
                        let _ = std::fs::remove_dir_all(&dir);
                    }
                    result?;
                }
            }
            Op::WorktreeExchange if repo.kind == Kind::Chrono && present => {
                let reference = clean_ref(
                    input
                        .reference
                        .as_deref()
                        .ok_or_else(|| invalid("ref is required"))?,
                    "ref",
                )?;
                let (from, to) = if input.import {
                    (&dir, &repo.dir)
                } else {
                    (&repo.dir, &dir)
                };
                if input.import && reference != branch {
                    return Err(invalid("Can only import the task branch"));
                }
                copy_chrono_ref(from, to, &reference)?;
            }
            Op::WorktreeExchange if repo.kind == Kind::Chrono => {
                return Err(JobError::new("not_found", "Task worktree not found"));
            }
            _ => {}
        }
        if matches!(self.op, Op::WorktreeAdd) {
            let worktree = Repo {
                dir,
                kind: repo.kind,
            };
            let state = worktree.status().await?;
            if state["branch"].as_str() != Some(&branch) {
                return Err(JobError::new(
                    "task_branch_changed",
                    "The task worktree is on another branch",
                ));
            }
            if present && !roots.is_empty() && tracked_paths::paths(&worktree)?.is_empty() {
                tracked_paths::seed(repo, &worktree, &roots).await?;
            }
        }
        Ok(json!({"worktree_id": id, "tracked_paths_supported": true}))
    }

    fn repo(&self, input: &Input) -> Result<Repo, JobError> {
        let relative = match (&input.repo_path, &input.worktree_id) {
            (Some(path), _) => path.as_str(),
            (None, Some(id)) => id.as_str(),
            _ => return Err(invalid("repo_path or worktree_id is required")),
        };
        let relative = Path::new(relative);
        if relative.as_os_str().is_empty()
            || !relative
                .components()
                .all(|part| matches!(part, Component::Normal(_)))
        {
            return Err(invalid(
                "The repository path must stay inside the workspaces directory",
            ));
        }
        let dir = std::fs::canonicalize(self.base.join(relative))
            .map_err(|_| JobError::new("not_found", "Repository not found"))?;
        if !dir.starts_with(self.base.as_ref()) {
            return Err(invalid(
                "The repository path must stay inside the workspaces directory",
            ));
        }
        let kind = if dir.join(".git").exists() {
            Kind::Git
        } else if dir.join(".vcs").exists() {
            Kind::Chrono
        } else {
            return Err(JobError::new(
                "not_found",
                "The directory is not a git or ChronoVCS repository",
            ));
        };
        Ok(Repo { dir, kind })
    }
}

fn workspace_id(id: &str) -> bool {
    !id.is_empty() && id.len() <= 100 && id.bytes().all(|b| b.is_ascii_alphanumeric() || b == b'_')
}

fn io_error(error: std::io::Error) -> JobError {
    JobError::new("io_error", error.to_string())
}

async fn save_git_draft(worktree: &Repo, reference: &str) -> Result<(), JobError> {
    let before = worktree
        .run(&["rev-parse", "--verify", "-q", "refs/stash"])
        .await
        .ok();
    worktree
        .run(&[
            "stash",
            "push",
            "--include-untracked",
            "--message",
            reference,
        ])
        .await?;
    let after = worktree
        .run(&["rev-parse", "--verify", "-q", "refs/stash"])
        .await
        .ok();
    if let Some(saved) = after.filter(|saved| Some(saved) != before.as_ref()) {
        worktree
            .run(&["update-ref", reference, saved.trim()])
            .await?;
        worktree.run(&["stash", "drop", "stash@{0}"]).await?;
    }
    Ok(())
}

async fn save_chrono_draft(
    worktree: &Repo,
    base: &Repo,
    branch: &str,
    draft: &Path,
) -> Result<(), JobError> {
    let status = worktree.chrono_status_view().await?;
    if status["dirty"] == true {
        worktree.run(&["add", "-A"]).await?;
        worktree
            .run(&["stash", "push", "-m", "AI Hub task draft"])
            .await?;
        copy_chrono_ref(&worktree.dir, &base.dir, branch)?;
        std::fs::create_dir_all(draft.parent().expect("draft path has a parent"))
            .map_err(io_error)?;
        std::fs::copy(worktree.dir.join(".vcs/stash.json"), draft).map_err(io_error)?;
    } else {
        copy_chrono_ref(&worktree.dir, &base.dir, branch)?;
    }
    Ok(())
}

/// Chrono has no linked worktrees. Copy local history into a fresh metadata directory and
/// materialize the selected commit, so uncommitted files and credentials never get copied.
async fn create_chrono_worktree(
    base: &Repo,
    dir: &Path,
    branch: &str,
    start: &str,
    draft: &Path,
) -> Result<(), JobError> {
    std::fs::create_dir(dir).map_err(io_error)?;
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Chrono,
    };
    repo.run(&["init"]).await?;
    if base.head().await.is_none() {
        let author = base.author_env(None);
        base.run_env(
            &["commit", "--allow-empty", "-m", "Initialize project"],
            &[
                ("CHRONOVCS_AUTHOR_NAME", &author.0),
                ("CHRONOVCS_AUTHOR_EMAIL", &author.1),
            ],
        )
        .await?;
    }
    let existing = base.dir.join(".vcs/refs/heads").join(branch).is_file();
    let reference = if existing { branch } else { start };
    copy_chrono_ref(&base.dir, dir, reference)?;
    if !existing {
        repo.run(&["branch", branch, reference]).await?;
    }
    // Force materialization even when the local clone's initial branch is the selected ref.
    let head = dir.join(".vcs/HEAD");
    std::fs::write(head, format!("ref: refs/heads/{branch}")).map_err(io_error)?;
    repo.run(&["reset", "--hard", branch]).await?;
    if draft.is_file() {
        std::fs::copy(draft, dir.join(".vcs/stash.json")).map_err(io_error)?;
        repo.run(&["stash", "pop"]).await?;
        std::fs::remove_file(draft).map_err(io_error)?;
    }
    Ok(())
}

fn copy_chrono_ref(from: &Path, to: &Path, reference: &str) -> Result<(), JobError> {
    let from = from.join(".vcs");
    let to = to.join(".vcs");
    for name in ["objects", "commits"] {
        copy_history(&from.join(name), &to.join(name)).map_err(io_error)?;
    }
    let path = Path::new("refs/heads").join(reference);
    let data = std::fs::read(from.join(&path)).map_err(io_error)?;
    let dest = to.join(path);
    std::fs::create_dir_all(dest.parent().expect("branch ref has a parent")).map_err(io_error)?;
    let temp = dest.with_extension(format!("aihub-{}", rand_suffix()));
    std::fs::write(&temp, data).map_err(io_error)?;
    std::fs::rename(temp, dest).map_err(io_error)
}

fn copy_history(from: &Path, to: &Path) -> std::io::Result<()> {
    std::fs::create_dir_all(to)?;
    for entry in std::fs::read_dir(from)? {
        let entry = entry?;
        let target = to.join(entry.file_name());
        let kind = entry.file_type()?;
        if kind.is_dir() {
            copy_history(&entry.path(), &target)?;
        } else if kind.is_file() && !target.exists() {
            let temp = target.with_extension(format!("aihub-{}", rand_suffix()));
            std::fs::copy(entry.path(), &temp)?;
            std::fs::rename(temp, target)?;
        }
    }
    Ok(())
}

pub(super) async fn chrono_head(dir: &Path) -> Option<String> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Chrono,
    };
    repo.head().await
}

pub(super) async fn chrono_changes(dir: &Path, baseline: &str) -> Result<Vec<Value>, JobError> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Chrono,
    };
    let status = repo.chrono_status_view().await?;
    let mut files = Vec::new();
    let mut budget = PATCH_LIMIT;
    for item in status["changed"].as_array().into_iter().flatten() {
        let Some(path) = item["path"].as_str() else {
            continue;
        };
        if task_internal_path(path) {
            continue;
        }
        let old = repo.chrono_blob(baseline, path).await;
        let new = repo
            .file(path)
            .ok()
            .and_then(|file| std::fs::read(file).ok());
        let binary = old.as_deref().is_some_and(is_binary) || new.as_deref().is_some_and(is_binary);
        let mut patch = if binary {
            String::new()
        } else {
            diff_files(path, old, new).await
        };
        let additions = patch
            .lines()
            .filter(|line| line.starts_with('+') && !line.starts_with("+++ "))
            .count();
        let deletions = patch
            .lines()
            .filter(|line| line.starts_with('-') && !line.starts_with("--- "))
            .count();
        let mut length = patch.len().min(budget);
        while !patch.is_char_boundary(length) {
            length -= 1;
        }
        patch.truncate(length);
        budget -= length;
        files.push(
            json!({"path": path, "change": item["change"], "additions": additions,
            "deletions": deletions, "binary": binary, "unified_diff": patch}),
        );
    }
    Ok(files)
}

/// Returns the immutable submitted content, including deletions, without reading the working tree.
pub(super) async fn submitted_changes(
    dir: &Path,
    baseline: &str,
    commit: &str,
) -> Result<Object, JobError> {
    use sha2::{Digest, Sha256};
    use std::collections::BTreeSet;

    let kind = if dir.join(".vcs").is_dir() && !dir.join(".git").exists() {
        Kind::Chrono
    } else {
        Kind::Git
    };
    let repo = Repo {
        dir: dir.to_owned(),
        kind,
    };
    let revision = if kind == Kind::Git {
        tracked_paths::submitted_revision(&repo, commit).await
    } else {
        None
    };
    let commit = revision.as_deref().unwrap_or(commit);
    let mut paths = BTreeSet::new();
    if kind == Kind::Chrono {
        let mut cursor = commit.to_owned();
        for _ in 0..100 {
            if cursor == baseline {
                break;
            }
            let item = repo.chrono_revision(&cursor).await?;
            let files = item["files"]
                .as_array()
                .ok_or_else(|| invalid("Invalid revision files"))?;
            for file in files {
                let path = file["path"]
                    .as_str()
                    .ok_or_else(|| invalid("Invalid changed path"))?;
                paths.insert(clean_path(path)?);
            }
            let parents = item["parents"]
                .as_array()
                .ok_or_else(|| invalid("Invalid revision parents"))?;
            if parents.len() != 1 {
                return Err(invalid(
                    "The task change history must have one parent per revision",
                ));
            }
            cursor = clean_ref(
                parents[0]
                    .as_str()
                    .ok_or_else(|| invalid("Invalid revision parent"))?,
                "parent",
            )?;
        }
        if cursor != baseline {
            return Err(invalid(
                "The submitted task does not descend from its baseline",
            ));
        }
    } else {
        let text = repo
            .run(&[
                "diff-tree",
                "--no-commit-id",
                "-r",
                "--name-only",
                "--no-renames",
                "-z",
                baseline,
                commit,
            ])
            .await?;
        for path in text.split_terminator('\0') {
            paths.insert(clean_path(path)?);
        }
    }
    paths.retain(|path| !task_internal_path(path));
    if paths.len() > 128 {
        return Err(invalid("The task has too many changes for a plugin action"));
    }

    let mut changes = Vec::new();
    let mut size = 0;
    for path in paths {
        let (old, new) = if kind == Kind::Chrono {
            (
                repo.chrono_blob(baseline, &path).await,
                repo.chrono_blob(commit, &path).await,
            )
        } else {
            (
                repo.git_regular_blob(baseline, &path).await?,
                repo.git_regular_blob(commit, &path).await?,
            )
        };
        if old == new {
            continue;
        }
        let base_sha256 = old.map(|bytes| hex::encode(Sha256::digest(bytes)));
        let content = new
            .map(String::from_utf8)
            .transpose()
            .map_err(|_| invalid("Plugin action changes must be UTF-8"))?;
        let change = json!({"path": path, "base_sha256": base_sha256, "content": content});
        size += change.to_string().len();
        if size > 140_000 {
            return Err(invalid(
                "The task change set is too large for a plugin action",
            ));
        }
        changes.push(change);
    }
    encode(json!({"changes": changes}))
}

pub(super) async fn tracked_agent_baseline(
    dir: &Path,
    previous: Option<&str>,
) -> Result<Option<String>, JobError> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Git,
    };
    let paths = tracked_paths::paths(&repo)?;
    if paths.is_empty() {
        return Ok(None);
    }
    tracked_paths::agent_baseline(&repo, &paths, previous)
        .await
        .map(Some)
}

pub(super) async fn tracked_agent_snapshot(dir: &Path) -> Result<Option<String>, JobError> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Git,
    };
    let paths = tracked_paths::paths(&repo)?;
    if paths.is_empty() {
        return Ok(None);
    }
    tracked_paths::agent_snapshot(&repo, &paths).await.map(Some)
}

pub(super) async fn restore_tracked_path(
    dir: &Path,
    path: &str,
    tree: &str,
) -> Result<bool, JobError> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Git,
    };
    if !tracked_paths::contains(&tracked_paths::paths(&repo)?, path) {
        return Ok(false);
    }
    tracked_paths::restore(&repo, path, tree).await?;
    Ok(true)
}

pub(super) async fn chrono_restore(
    dir: &Path,
    baseline: &str,
    paths: &[String],
) -> Result<(), JobError> {
    let repo = Repo {
        dir: dir.to_owned(),
        kind: Kind::Chrono,
    };
    if repo.head().await.as_deref() != Some(baseline) {
        return Err(JobError::new(
            "revert_failed",
            "The task branch moved during a read-only run",
        ));
    }
    for path in paths {
        let full = repo.file(path)?;
        if let Some(content) = repo.chrono_blob(baseline, path).await {
            if let Some(parent) = full.parent() {
                std::fs::create_dir_all(parent).map_err(io_error)?;
            }
            std::fs::write(full, content).map_err(io_error)?;
        } else {
            match std::fs::remove_file(full) {
                Ok(()) => {}
                Err(error) if error.kind() == std::io::ErrorKind::NotFound => {}
                Err(error) => return Err(io_error(error)),
            }
        }
    }
    repo.run(&["reset", "--mixed", baseline]).await?;
    Ok(())
}

struct Out {
    ok: bool,
    stdout: String,
    stderr: String,
}

struct Repo {
    dir: PathBuf,
    kind: Kind,
}

fn clean_ref(value: &str, what: &str) -> Result<String, JobError> {
    let valid = !value.is_empty()
        && !value.starts_with('-')
        && !value.contains("..")
        && value.chars().all(|c| {
            c.is_ascii_alphanumeric()
                || matches!(c, '.' | '_' | '/' | '-' | '@' | '~' | '^' | '{' | '}')
        });
    if valid {
        Ok(value.to_owned())
    } else {
        Err(invalid(format!("{what} is not a valid ref name")))
    }
}

fn clean_path(value: &str) -> Result<String, JobError> {
    let path = Path::new(value);
    if value.is_empty()
        || value.contains('\0')
        || !path
            .components()
            .all(|part| matches!(part, Component::Normal(_)))
    {
        return Err(invalid(
            "Paths must be relative and stay inside the repository",
        ));
    }
    Ok(value.to_owned())
}

fn is_binary(bytes: &[u8]) -> bool {
    bytes.iter().take(BINARY_SNIFF).any(|byte| *byte == 0)
}

fn short(id: &str) -> String {
    id.chars().take(7).collect()
}

fn ok_status() -> Value {
    json!({"status": "ok"})
}

impl Repo {
    fn command(&self, extra_env: &[(&str, &str)]) -> Command {
        let mut command = match self.kind {
            Kind::Git => {
                let mut command = Command::new("git");
                command.arg("-C").arg(&self.dir);
                command
            }
            Kind::Chrono => {
                let binary = std::env::var("AIHUB_CHRONO_BIN").unwrap_or_else(|_| "chrono".into());
                let mut command = Command::new(binary);
                command.current_dir(&self.dir);
                command
            }
        };
        command.env_clear();
        let mut path = std::env::var("PATH").unwrap_or_else(|_| "/usr/bin:/bin".into());
        if let Some(home) = std::env::var_os("HOME") {
            path.push(':');
            path.push_str(&Path::new(&home).join(".local/bin").to_string_lossy());
            command.env("HOME", home);
        }
        command.env("PATH", path);
        for name in ["CHRONOVCS_TOKEN", "SSH_AUTH_SOCK"] {
            if let Some(value) = std::env::var_os(name) {
                command.env(name, value);
            }
        }
        command
            .env("LC_ALL", "C")
            .env("GIT_TERMINAL_PROMPT", "0")
            .env("GIT_EDITOR", "true")
            .env("GIT_MERGE_AUTOEDIT", "no")
            .env("GIT_PAGER", "cat");
        for (name, value) in extra_env {
            command.env(name, value);
        }
        command.stdin(Stdio::null()).kill_on_drop(true);
        command
    }

    async fn exec(&self, args: &[&str], env: &[(&str, &str)]) -> Result<Out, JobError> {
        let mut command = self.command(env);
        command.args(args);
        let output = timeout(COMMAND_TIMEOUT, command.output())
            .await
            .map_err(|_| JobError::new("timeout", "The version control command timed out"))?
            .map_err(|error| {
                if error.kind() == std::io::ErrorKind::NotFound {
                    JobError::new("unsupported", "The version control CLI is not installed")
                } else {
                    JobError::new("io_error", error.to_string())
                }
            })?;
        Ok(Out {
            ok: output.status.success(),
            stdout: String::from_utf8_lossy(&output.stdout).into_owned(),
            stderr: String::from_utf8_lossy(&output.stderr).into_owned(),
        })
    }

    /// Runs and returns stdout, or the classified engine error.
    async fn run(&self, args: &[&str]) -> Result<String, JobError> {
        self.run_env(args, &[]).await
    }

    async fn run_env(&self, args: &[&str], env: &[(&str, &str)]) -> Result<String, JobError> {
        let out = self.exec(args, env).await?;
        if out.ok {
            Ok(out.stdout)
        } else {
            Err(self.classify(&out))
        }
    }

    fn classify(&self, out: &Out) -> JobError {
        let text = format!("{}\n{}", out.stderr, out.stdout);
        let lower = text.to_lowercase();
        let message = text.trim().chars().take(2000).collect::<String>();
        let code = if lower.contains("index.lock") || lower.contains("another chronovcs process") {
            "index_locked"
        } else if lower.contains("non-fast-forward")
            || lower.contains("fetch first")
            || lower.contains("not a fast-forward")
            || lower.contains("tip of your current branch is behind")
            || (lower.contains("rejected") && lower.contains("behind"))
            || lower.contains("diverged")
        {
            "non_fast_forward"
        } else if lower.contains("would be overwritten")
            || lower.contains("commit your changes or stash")
            || lower.contains("local changes")
            || lower.contains("uncommitted changes")
            || lower.contains("work tree is dirty")
            || lower.contains("working tree is dirty")
            || lower.contains("dirty")
        {
            "dirty_checkout"
        } else if lower.contains("protected branch")
            || lower.contains("gh006")
            || lower.contains("pre-receive hook declined")
        {
            "protected_branch"
        } else if lower.contains("release mode")
            || lower.contains("release-mode")
            || (lower.contains("release") && lower.contains("read-only"))
        {
            "release_mode"
        } else if lower.contains("detached") && !lower.contains("detached head is not") {
            "detached_head"
        } else {
            "vcs_failed"
        };
        JobError::new(code, message)
    }

    fn file(&self, path: &str) -> Result<PathBuf, JobError> {
        let path = clean_path(path)?;
        let full = self.dir.join(&path);
        // Refuse to write through a symlink that leaves the repository.
        let parent = full.parent().unwrap_or(&self.dir);
        if let Ok(real) = std::fs::canonicalize(parent)
            && !real.starts_with(&self.dir)
        {
            return Err(invalid("The path leaves the repository"));
        }
        Ok(full)
    }

    async fn head(&self) -> Option<String> {
        match self.kind {
            Kind::Git => self
                .run(&["rev-parse", "--verify", "-q", "HEAD"])
                .await
                .ok()
                .map(|text| text.trim().to_owned()),
            Kind::Chrono => self
                .chrono_status()
                .await
                .ok()
                .and_then(|status| status["head"].as_str().map(str::to_owned)),
        }
    }

    async fn chrono_status(&self) -> Result<Value, JobError> {
        let text = self.run(&["status", "--json"]).await?;
        serde_json::from_str(&text).map_err(|error| JobError::new("vcs_failed", error.to_string()))
    }

    fn git_path(&self, name: &str) -> PathBuf {
        let git = self.dir.join(".git");
        let target = std::fs::read_to_string(&git)
            .ok()
            .and_then(|contents| contents.trim().strip_prefix("gitdir: ").map(PathBuf::from));
        target
            .map(|path| self.dir.join(path))
            .unwrap_or(git)
            .join(name)
    }

    // ---- status ---------------------------------------------------------------------------------------

    async fn status(&self) -> Result<Value, JobError> {
        match self.kind {
            Kind::Git => self.git_status().await,
            Kind::Chrono => self.chrono_status_view().await,
        }
    }

    async fn git_status(&self) -> Result<Value, JobError> {
        let text = self
            .run(&["status", "--porcelain=v2", "--branch", "-z", "-uall"])
            .await?;
        let mut branch = None;
        let mut head = String::new();
        let (mut ahead, mut behind) = (0, 0);
        let mut upstream = Value::Null;
        let mut changed = Vec::new();
        let mut unmerged: Vec<(String, String)> = Vec::new();
        let mut parts = text.split('\0').filter(|part| !part.is_empty());
        while let Some(line) = parts.next() {
            if let Some(rest) = line.strip_prefix("# branch.oid ") {
                head = if rest == "(initial)" {
                    String::new()
                } else {
                    rest.to_owned()
                };
            } else if let Some(rest) = line.strip_prefix("# branch.head ") {
                branch = (rest != "(detached)").then(|| rest.to_owned());
            } else if let Some(rest) = line.strip_prefix("# branch.upstream ") {
                upstream = json!(rest);
            } else if let Some(rest) = line.strip_prefix("# branch.ab ") {
                let mut numbers = rest.split(' ');
                ahead = numbers
                    .next()
                    .and_then(|n| n.trim_start_matches('+').parse().ok())
                    .unwrap_or(0);
                behind = numbers
                    .next()
                    .and_then(|n| n.trim_start_matches('-').parse().ok())
                    .unwrap_or(0);
            } else if let Some(rest) = line.strip_prefix("1 ") {
                let fields: Vec<&str> = rest.splitn(8, ' ').collect();
                if fields.len() == 8 {
                    changed.push(change(fields[7], None, fields[0], false));
                }
            } else if let Some(rest) = line.strip_prefix("2 ") {
                let fields: Vec<&str> = rest.splitn(9, ' ').collect();
                if fields.len() == 9 {
                    let old = parts.next().map(str::to_owned);
                    changed.push(change(fields[8], old, "R.", false));
                }
            } else if let Some(rest) = line.strip_prefix("u ") {
                let fields: Vec<&str> = rest.splitn(10, ' ').collect();
                if fields.len() == 10 {
                    unmerged.push((fields[9].to_owned(), fields[0].to_owned()));
                }
            } else if let Some(path) = line.strip_prefix("? ") {
                changed.push(change(path, None, "??", true));
            }
        }
        if !head.is_empty() {
            self.add_numstat(&mut changed).await;
        }
        let merging = self.git_path("MERGE_HEAD").exists();
        let mut conflicts = Vec::new();
        for (path, code) in &unmerged {
            conflicts.push(self.git_conflict(path, code));
        }
        let theirs = if merging {
            std::fs::read_to_string(self.git_path("MERGE_HEAD"))
                .ok()
                .map(|s| s.trim().to_owned())
        } else {
            None
        };
        let rebasing =
            self.git_path("rebase-merge").exists() || self.git_path("rebase-apply").exists();
        let merge = (merging || !unmerged.is_empty() || rebasing).then(|| {
            json!({"in_progress": true, "theirs": theirs, "rebase": rebasing, "conflicts": conflicts})
        });
        Ok(json!({
            "provider": "git",
            "branch": branch,
            "head": head,
            "detached": branch.is_none(),
            "upstream": upstream,
            "ahead": ahead,
            "behind": behind,
            "dirty": !changed.is_empty(),
            "changed": changed,
            "merge": merge,
        }))
    }

    async fn add_numstat(&self, changed: &mut [Value]) {
        let Ok(text) = self
            .run(&["diff", "HEAD", "--numstat", "--no-renames", "-z"])
            .await
        else {
            return;
        };
        let mut stats: BTreeMap<String, (i64, i64, bool)> = BTreeMap::new();
        for entry in text.split('\0').filter(|entry| !entry.is_empty()) {
            let mut fields = entry.splitn(3, '\t');
            if let (Some(add), Some(del), Some(path)) =
                (fields.next(), fields.next(), fields.next())
            {
                stats.insert(
                    path.to_owned(),
                    (
                        add.parse().unwrap_or(0),
                        del.parse().unwrap_or(0),
                        add == "-",
                    ),
                );
            }
        }
        for item in changed.iter_mut() {
            let path = item["path"].as_str().unwrap_or_default().to_owned();
            if let Some((add, del, binary)) = stats.get(&path) {
                item["additions"] = json!(add);
                item["deletions"] = json!(del);
                item["binary"] = json!(binary);
            }
        }
    }

    fn git_conflict(&self, path: &str, code: &str) -> Value {
        let kind = match code {
            "DU" | "UD" => "modify_delete",
            _ => {
                let binary = std::fs::read(self.dir.join(path))
                    .map(|bytes| is_binary(&bytes))
                    .unwrap_or(false);
                if binary { "binary" } else { "text" }
            }
        };
        json!({"path": path, "kind": kind})
    }

    async fn chrono_status_view(&self) -> Result<Value, JobError> {
        let status = self.chrono_status().await?;
        let mut changed: BTreeMap<String, Value> = BTreeMap::new();
        for (key, staged) in [("staged", true), ("unstaged", false)] {
            for item in status[key].as_array().into_iter().flatten() {
                let path = item["path"].as_str().unwrap_or_default().to_owned();
                let kind = match item["kind"].as_str() {
                    Some("added") => "added",
                    Some("deleted") => "deleted",
                    _ => "modified",
                };
                let entry = changed.entry(path.clone()).or_insert_with(|| {
                    json!({"path": path, "old_path": null, "change": kind, "staged": staged, "untracked": false})
                });
                if !staged {
                    entry["change"] = json!(kind);
                }
            }
        }
        for path in status["untracked"].as_array().into_iter().flatten() {
            if let Some(path) = path.as_str() {
                changed.insert(
                    path.to_owned(),
                    json!({"path": path, "old_path": null, "change": "added", "staged": false, "untracked": true}),
                );
            }
        }
        let upstream = &status["upstream"];
        let mut conflicts = Vec::new();
        let mut merge = Value::Null;
        if status["merge"].is_object() {
            let ours = status["merge"]["oursCommit"].as_str().unwrap_or_default();
            let theirs = status["merge"]["theirsCommit"].as_str().unwrap_or_default();
            for path in status["merge"]["conflicts"]
                .as_array()
                .into_iter()
                .flatten()
            {
                if let Some(path) = path.as_str() {
                    conflicts.push(self.chrono_conflict(path, ours, theirs).await);
                }
            }
            merge = json!({"in_progress": true, "theirs": theirs, "rebase": false, "conflicts": conflicts});
        }
        let head = status["head"].as_str().unwrap_or_default();
        Ok(json!({
            "provider": "chronovcs",
            "branch": status["branch"],
            "head": head,
            "detached": status["branch"].is_null(),
            "upstream": upstream["name"],
            "ahead": upstream["ahead"].as_i64().unwrap_or(0),
            "behind": upstream["behind"].as_i64().unwrap_or(0),
            "dirty": !changed.is_empty(),
            "changed": changed.into_values().collect::<Vec<_>>(),
            "merge": merge,
        }))
    }

    async fn chrono_conflict(&self, path: &str, ours: &str, theirs: &str) -> Value {
        let in_ours = self.chrono_blob(ours, path).await.is_some();
        let in_theirs = self.chrono_blob(theirs, path).await.is_some();
        let kind = if !in_ours || !in_theirs {
            "modify_delete"
        } else if self.dir.join(format!("{path}~theirs")).exists() {
            "binary"
        } else {
            "text"
        };
        json!({"path": path, "kind": kind})
    }

    async fn chrono_revision(&self, rev: &str) -> Result<Value, JobError> {
        let value: Value = serde_json::from_str(&self.run(&["show", "--json", rev]).await?)
            .map_err(|_| invalid("Could not read task revision"))?;
        if value["id"].as_str() != Some(rev) {
            return Err(invalid("Unexpected task revision"));
        }
        Ok(value)
    }

    async fn git_regular_blob(&self, rev: &str, path: &str) -> Result<Option<Vec<u8>>, JobError> {
        let literal = format!(":(literal){path}");
        let entry = self.run(&["ls-tree", "-z", rev, "--", &literal]).await?;
        if entry.is_empty() {
            return Ok(None);
        }
        let (meta, name) = entry
            .trim_end_matches('\0')
            .split_once('\t')
            .ok_or_else(|| invalid("Invalid task tree entry"))?;
        if name != path || !(meta.starts_with("100644 blob ") || meta.starts_with("100755 blob ")) {
            return Err(invalid("Plugin changes can only include regular files"));
        }
        let mut command = self.command(&[]);
        let output = command
            .args(["cat-file", "blob", &format!("{rev}:{path}")])
            .output()
            .await
            .map_err(io_error)?;
        if !output.status.success() {
            return Err(invalid("Could not read a task change"));
        }
        Ok(Some(output.stdout))
    }

    async fn chrono_blob(&self, rev: &str, path: &str) -> Option<Vec<u8>> {
        if rev.is_empty() {
            return None;
        }
        let mut command = self.command(&[]);
        command.args(["show", &format!("{rev}:{path}")]);
        let output = command.output().await.ok()?;
        output.status.success().then_some(output.stdout)
    }

    // ---- read: diff, log, show, branches ------------------------------------------------------------

    async fn diff(&self, input: &Input) -> Result<Value, JobError> {
        let mut paths = Vec::new();
        for path in &input.paths {
            paths.push(clean_path(path)?);
        }
        let task_diff = input.task_submission
            || [&input.from, &input.to]
                .into_iter()
                .flatten()
                .any(|reference| reference.starts_with("task/"))
            || self.status().await?["branch"]
                .as_str()
                .is_some_and(|branch| branch.starts_with("task/"));
        if task_diff {
            let selected = !paths.is_empty();
            paths.retain(|path| !task_internal_path(path));
            if selected && paths.is_empty() {
                return Ok(patch_value(String::new()));
            }
            if self.kind == Kind::Chrono && paths.is_empty() {
                let status = self.chrono_status_view().await?;
                paths.extend(
                    status["changed"]
                        .as_array()
                        .into_iter()
                        .flatten()
                        .filter_map(|item| item["path"].as_str())
                        .filter(|path| !task_internal_path(path))
                        .map(str::to_owned),
                );
                if paths.is_empty() {
                    return Ok(patch_value(String::new()));
                }
            }
        }
        let patch = match self.kind {
            Kind::Git => {
                let mut args = vec!["diff".to_owned(), "--no-color".into()];
                if input.staged {
                    args.push("--cached".into());
                } else if input.from.is_none() && input.to.is_none() {
                    args.push("HEAD".into());
                }
                if let Some(from) = &input.from {
                    args.push(clean_ref(from, "from")?);
                }
                if let Some(to) = &input.to {
                    args.push(clean_ref(to, "to")?);
                }
                args.push("--".into());
                args.extend(paths);
                if task_diff {
                    args.push(TASK_INTERNAL_EXCLUDE.into());
                }
                let refs: Vec<&str> = args.iter().map(String::as_str).collect();
                self.run(&refs).await.or_else(|error| {
                    // An unborn HEAD has nothing to diff against.
                    if error.code == "vcs_failed" {
                        Ok(String::new())
                    } else {
                        Err(error)
                    }
                })?
            }
            Kind::Chrono => {
                let mut text = String::new();
                for staged in [true, false] {
                    if staged != input.staged && input.staged {
                        continue;
                    }
                    let mut args = vec!["diff"];
                    if staged {
                        args.push("--staged");
                    }
                    args.extend(paths.iter().map(String::as_str));
                    text.push_str(&self.run(&args).await?);
                    if input.staged {
                        break;
                    }
                }
                text
            }
        };
        Ok(patch_value(patch))
    }

    async fn log(&self, input: &Input) -> Result<Value, JobError> {
        let limit = input.limit.unwrap_or(50).clamp(1, MAX_LOG);
        let skip: usize = input
            .cursor
            .as_deref()
            .and_then(|c| c.parse().ok())
            .unwrap_or(0);
        let branch = input
            .branch
            .as_deref()
            .map(|b| clean_ref(b, "branch"))
            .transpose()?;
        let path = input.path.as_deref().map(clean_path).transpose()?;
        let mut commits = Vec::new();
        match self.kind {
            Kind::Git => {
                if self.head().await.is_none() && !input.all {
                    return Ok(json!({"commits": [], "next_cursor": null}));
                }
                let skip_arg = format!("--skip={skip}");
                let count = format!("-n{}", limit + 1);
                let mut args = vec![
                    "log",
                    "--no-color",
                    "--date-order",
                    "--format=%H%x1f%an%x1f%P%x1f%cI%x1f%B%x1e",
                    &skip_arg,
                    &count,
                ];
                if input.all {
                    args.push("--all");
                } else if let Some(branch) = &branch {
                    args.push(branch);
                }
                args.push("--");
                if let Some(path) = &path {
                    args.push(path);
                }
                let text = self.run(&args).await?;
                for record in text.split('\x1e').filter(|r| !r.trim().is_empty()) {
                    let fields: Vec<&str> =
                        record.trim_start_matches('\n').splitn(5, '\x1f').collect();
                    if fields.len() == 5 {
                        commits.push(commit_value(
                            fields[0],
                            fields[4].trim(),
                            fields[1],
                            fields[2]
                                .split(' ')
                                .filter(|p| !p.is_empty())
                                .map(str::to_owned)
                                .collect(),
                            fields[3],
                        ));
                    }
                }
            }
            Kind::Chrono => {
                let count = (skip + limit + 1).to_string();
                let mut args = vec!["log", "--json", "-n", &count];
                if input.all {
                    args.push("--all");
                } else if let Some(branch) = &branch {
                    args.push("--rev");
                    args.push(branch);
                }
                if let Some(path) = &path {
                    args.push(path);
                }
                let text = self.run(&args).await?;
                let list: Vec<Value> = serde_json::from_str(&text).unwrap_or_default();
                for item in list.iter().skip(skip).take(limit + 1) {
                    commits.push(chrono_commit(item));
                }
            }
        }
        let next = (commits.len() > limit).then(|| (skip + limit).to_string());
        commits.truncate(limit);
        Ok(json!({"commits": commits, "next_cursor": next}))
    }

    async fn show(&self, input: &Input) -> Result<Value, JobError> {
        let commit = clean_ref(
            input
                .commit
                .as_deref()
                .ok_or_else(|| invalid("commit is required"))?,
            "commit",
        )?;
        match self.kind {
            Kind::Git => {
                let text = self
                    .run(&[
                        "show",
                        "--no-color",
                        "--format=%H%x1f%an%x1f%P%x1f%cI%x1f%B%x1e",
                        "--patch",
                        "--no-renames",
                        &commit,
                    ])
                    .await?;
                let (header, patch) = text.split_once('\x1e').unwrap_or((&text, ""));
                let fields: Vec<&str> = header.splitn(5, '\x1f').collect();
                if fields.len() != 5 {
                    return Err(JobError::new("vcs_failed", "Unexpected git output"));
                }
                let mut value = patch_value(patch.trim_start_matches('\n').to_owned());
                value["commit"] = commit_value(
                    fields[0],
                    fields[4].trim(),
                    fields[1],
                    fields[2]
                        .split(' ')
                        .filter(|p| !p.is_empty())
                        .map(str::to_owned)
                        .collect(),
                    fields[3],
                );
                Ok(value)
            }
            Kind::Chrono => {
                let text = self.run(&["show", "--json", &commit]).await?;
                let item: Value = serde_json::from_str(&text)
                    .map_err(|error| JobError::new("vcs_failed", error.to_string()))?;
                let parent = item["parents"][0].as_str().unwrap_or_default().to_owned();
                let id = item["id"].as_str().unwrap_or_default().to_owned();
                let mut patch = String::new();
                for file in item["files"].as_array().into_iter().flatten() {
                    let path = file["path"].as_str().unwrap_or_default();
                    if file["binary"].as_bool().unwrap_or(false) {
                        patch.push_str(&format!("Binary files a/{path} and b/{path} differ\n"));
                        continue;
                    }
                    let old = self.chrono_blob(&parent, path).await;
                    let new = self.chrono_blob(&id, path).await;
                    patch.push_str(&diff_files(path, old, new).await);
                }
                let mut value = patch_value(patch);
                value["commit"] = chrono_commit(&item);
                Ok(value)
            }
        }
    }

    async fn branches(&self) -> Result<Value, JobError> {
        let mut result = Vec::new();
        match self.kind {
            Kind::Git => {
                let text = self
                    .run(&[
                        "for-each-ref",
                        "--format=%(refname)%09%(objectname)%09%(HEAD)%09%(upstream:track,nobracket)",
                        "refs/heads",
                        "refs/remotes",
                    ])
                    .await?;
                for line in text.lines() {
                    let fields: Vec<&str> = line.split('\t').collect();
                    if fields.len() < 3 {
                        continue;
                    }
                    let (name, remote) = match fields[0].strip_prefix("refs/heads/") {
                        Some(name) => (name.to_owned(), false),
                        None => (
                            fields[0].trim_start_matches("refs/remotes/").to_owned(),
                            true,
                        ),
                    };
                    if name.ends_with("/HEAD") {
                        continue;
                    }
                    let track = fields.get(3).copied().unwrap_or("");
                    result.push(json!({
                        "name": name, "head": fields[1], "current": fields[2] == "*", "remote": remote,
                        "ahead": track_count(track, "ahead"), "behind": track_count(track, "behind"),
                    }));
                }
            }
            Kind::Chrono => {
                let status = self.chrono_status().await?;
                let text = self.run(&["branch", "--json"]).await?;
                let value: Value = serde_json::from_str(&text).unwrap_or(Value::Null);
                for item in value["branches"].as_array().into_iter().flatten() {
                    let current = item["current"].as_bool().unwrap_or(false);
                    let upstream = &status["upstream"];
                    result.push(json!({
                        "name": item["name"], "head": item["commit"].as_str().unwrap_or_default(),
                        "current": current, "remote": item["remote"].as_bool().unwrap_or(false),
                        "ahead": if current { upstream["ahead"].as_i64().unwrap_or(0) } else { 0 },
                        "behind": if current { upstream["behind"].as_i64().unwrap_or(0) } else { 0 },
                    }));
                }
            }
        }
        Ok(json!({"branches": result}))
    }

    // ---- writes ---------------------------------------------------------------------------------------

    async fn checkout(&self, input: &Input) -> Result<Value, JobError> {
        let reference = clean_ref(
            input
                .reference
                .as_deref()
                .ok_or_else(|| invalid("ref is required"))?,
            "ref",
        )?;
        let start = input
            .start
            .as_deref()
            .map(|s| clean_ref(s, "start"))
            .transpose()?;
        let mut args = vec!["checkout"];
        if input.create {
            args.push("-b");
        }
        args.push(&reference);
        if input.create
            && let Some(start) = &start
        {
            args.push(start);
        }
        self.run(&args).await?;
        Ok(json!({"status": "ok", "state": self.status().await?}))
    }

    fn author_env(&self, author: Option<&str>) -> (String, String) {
        let author = author.unwrap_or("AI Hub <aihub@localhost>");
        match author.split_once('<') {
            Some((name, rest)) => (
                name.trim().to_owned(),
                rest.trim_end_matches('>').trim().to_owned(),
            ),
            None => (author.trim().to_owned(), "aihub@localhost".to_owned()),
        }
    }

    async fn commit(&self, input: &Input) -> Result<Value, JobError> {
        let message = input
            .message
            .as_deref()
            .filter(|m| !m.trim().is_empty())
            .ok_or_else(|| invalid("message is required"))?;
        let mut paths = Vec::new();
        for path in &input.paths {
            paths.push(clean_path(path)?);
        }
        let task_commit = input.task_submission
            || self.status().await?["branch"]
                .as_str()
                .is_some_and(|branch| branch.starts_with("task/"));
        let selected_paths = !paths.is_empty();
        if task_commit {
            paths.retain(|path| !task_internal_path(path));
        }
        let (name, email) = self.author_env(input.author.as_deref());
        match self.kind {
            Kind::Git => {
                let roots = tracked_paths::paths(self)?;
                if !roots.is_empty() {
                    tracked_paths::ensure_untracked(self, &roots).await?;
                }
                let overlay = if input.task_submission && !roots.is_empty() {
                    Some(tracked_paths::snapshot(self, &roots).await?)
                } else {
                    None
                };
                let overlay_changed = match overlay.as_deref() {
                    Some(tree) => tracked_paths::changed_since_submit(self, tree).await?,
                    None => false,
                };
                if task_commit {
                    if self.head().await.is_some() {
                        self.run(&["reset", "-q", "HEAD", "--", ".aihub"]).await?;
                    } else {
                        self.run(&["rm", "--cached", "-rf", "--ignore-unmatch", "--", ".aihub"])
                            .await?;
                    }
                }
                if !selected_paths || !paths.is_empty() {
                    let mut add = vec!["add".to_owned(), "-A".into(), "--".into()];
                    if paths.is_empty() {
                        add.push(".".into());
                    } else {
                        add.extend(paths.iter().map(|p| format!(":(literal){p}")));
                    }
                    add.extend(tracked_paths::exclude(&roots));
                    if task_commit {
                        add.push(TASK_INTERNAL_EXCLUDE.into());
                    }
                    let refs: Vec<&str> = add.iter().map(String::as_str).collect();
                    self.run(&refs).await?;
                }
                let merging = self.git_path("MERGE_HEAD").exists();
                let has_head = self.head().await.is_some();
                let staged = if has_head {
                    !self.exec(&["diff", "--cached", "--quiet"], &[]).await?.ok
                } else {
                    !self.run(&["ls-files"]).await?.trim().is_empty()
                };
                if !staged && !merging && !input.allow_empty && !overlay_changed {
                    let head = self.head().await;
                    if let (Some(head), Some(overlay)) = (&head, &overlay) {
                        tracked_paths::remember_submission(self, head, overlay).await?;
                    }
                    return Ok(json!({"commit": head, "nothing_to_commit": true}));
                }
                let env = [
                    ("GIT_AUTHOR_NAME", name.as_str()),
                    ("GIT_AUTHOR_EMAIL", email.as_str()),
                    ("GIT_COMMITTER_NAME", name.as_str()),
                    ("GIT_COMMITTER_EMAIL", email.as_str()),
                ];
                let mut args = vec!["commit", "-m", message];
                if input.allow_empty || overlay_changed {
                    args.push("--allow-empty");
                }
                self.run_env(&args, &env).await?;
                if let Some(overlay) = overlay {
                    let head = self
                        .head()
                        .await
                        .ok_or_else(|| invalid("Missing task commit"))?;
                    tracked_paths::remember_submission(self, &head, &overlay).await?;
                }
            }
            Kind::Chrono => {
                if task_commit {
                    let status = self.chrono_status_view().await?;
                    let changed = status["changed"].as_array().into_iter().flatten();
                    let mut unstage = vec!["restore", "--staged", "--"];
                    unstage.extend(
                        changed
                            .clone()
                            .filter(|item| item["staged"] == true)
                            .filter_map(|item| item["path"].as_str())
                            .filter(|path| task_internal_path(path)),
                    );
                    if unstage.len() > 3 {
                        self.run(&unstage).await?;
                    }
                    let mut add = vec!["add", "--"];
                    add.extend(
                        changed
                            .filter_map(|item| item["path"].as_str())
                            .filter(|path| {
                                !task_internal_path(path)
                                    && (!selected_paths
                                        || paths.iter().any(|selected| {
                                            path == selected
                                                || path
                                                    .strip_prefix(selected)
                                                    .is_some_and(|tail| tail.starts_with('/'))
                                        }))
                            }),
                    );
                    if add.len() > 2 {
                        self.run(&add).await?;
                    }
                } else {
                    let mut add = vec!["add"];
                    if paths.is_empty() {
                        add.push("-A");
                    } else {
                        add.extend(paths.iter().map(String::as_str));
                    }
                    self.run(&add).await?;
                }
                let status = self.chrono_status().await?;
                let staged = status["staged"].as_array().is_some_and(|s| !s.is_empty());
                if !staged && status["merge"].is_null() && !input.allow_empty {
                    return Ok(json!({"commit": status["head"], "nothing_to_commit": true}));
                }
                let mut args = vec!["commit", "-m", message];
                if input.allow_empty {
                    args.push("--allow-empty");
                }
                self.run(&args).await?;
            }
        }
        Ok(json!({"commit": self.head().await, "nothing_to_commit": false}))
    }

    async fn fetch(&self) -> Result<Value, JobError> {
        match self.kind {
            Kind::Git => self.run(&["fetch", "--prune"]).await?,
            Kind::Chrono => self.run(&["fetch"]).await?,
        };
        Ok(ok_status())
    }

    async fn pull(&self, input: &Input) -> Result<Value, JobError> {
        let before = self.head().await;
        let state = self.status().await?;
        if state["detached"].as_bool().unwrap_or(false) {
            return Err(JobError::new("detached_head", "HEAD is detached"));
        }
        match self.kind {
            Kind::Git => {
                let branch = match &input.branch {
                    Some(branch) => clean_ref(branch, "branch")?,
                    None => state["branch"].as_str().unwrap_or("HEAD").to_owned(),
                };
                self.run(&["fetch", "--prune", "origin"]).await?;
                let target = format!("origin/{branch}");
                if self
                    .exec(&["rev-parse", "--verify", "-q", &target], &[])
                    .await?
                    .stdout
                    .trim()
                    .is_empty()
                {
                    return Ok(json!({"status": "up_to_date", "commit": before, "conflicts": []}));
                }
                if input.rebase {
                    let out = self
                        .exec(&["rebase", &target], &[("GIT_SEQUENCE_EDITOR", "true")])
                        .await?;
                    if !out.ok {
                        let state = self.status().await?;
                        let conflicts = state["merge"]["conflicts"].clone();
                        self.exec(&["rebase", "--abort"], &[]).await?;
                        if conflicts.as_array().is_some_and(|c| !c.is_empty()) {
                            return Ok(
                                json!({"status": "conflict", "commit": null, "conflicts": conflicts}),
                            );
                        }
                        return Err(self.classify(&out));
                    }
                } else {
                    let merged = self
                        .git_merge(
                            &target,
                            "merge",
                            None,
                            false,
                            input.keep_conflicts,
                            &self.author_env(None),
                        )
                        .await?;
                    if merged["status"] == "conflict" {
                        return Ok(merged);
                    }
                }
            }
            Kind::Chrono => {
                let out = self.exec(&["pull"], &[]).await?;
                if !out.ok {
                    let state = self.status().await?;
                    if state["merge"].is_object() {
                        let conflicts = state["merge"]["conflicts"].clone();
                        if !input.keep_conflicts {
                            self.exec(&["merge", "--abort"], &[]).await?;
                        }
                        return Ok(
                            json!({"status": "conflict", "commit": null, "conflicts": conflicts}),
                        );
                    }
                    return Err(self.classify(&out));
                }
            }
        }
        let after = self.head().await;
        let status = if before == after {
            "up_to_date"
        } else {
            "updated"
        };
        Ok(json!({"status": status, "commit": after, "conflicts": []}))
    }

    async fn push(&self, input: &Input) -> Result<Value, JobError> {
        let state = self.status().await?;
        if state["detached"].as_bool().unwrap_or(false) {
            return Err(JobError::new("detached_head", "HEAD is detached"));
        }
        match self.kind {
            Kind::Git => {
                let branch = match &input.branch {
                    Some(branch) => clean_ref(branch, "branch")?,
                    None => state["branch"].as_str().unwrap_or("HEAD").to_owned(),
                };
                if state["upstream"].is_null() {
                    self.run(&["push", "-u", "origin", &branch]).await?;
                } else {
                    self.run(&["push", "origin", &branch]).await?;
                }
            }
            Kind::Chrono => {
                self.run(&["push"]).await?;
            }
        }
        Ok(json!({"status": "ok", "commit": self.head().await}))
    }

    async fn stash(&self, input: &Input) -> Result<Value, JobError> {
        match input.action.as_deref().unwrap_or("push") {
            "list" => {
                let text = self.run(&["stash", "list"]).await.unwrap_or_default();
                Ok(json!({"entries": text.lines().collect::<Vec<_>>()}))
            }
            "pop" => {
                self.run(&["stash", "pop"]).await?;
                Ok(ok_status())
            }
            "push" => {
                let message = input.message.as_deref().unwrap_or("AI Hub stash");
                let before = self
                    .run(&["stash", "list"])
                    .await
                    .unwrap_or_default()
                    .lines()
                    .count();
                let mut args = vec!["stash", "push", "-m", message];
                if input.include_untracked && self.kind == Kind::Git {
                    args.push("-u");
                }
                let (name, email) = self.author_env(None);
                let env = [
                    ("GIT_AUTHOR_NAME", name.as_str()),
                    ("GIT_AUTHOR_EMAIL", email.as_str()),
                    ("GIT_COMMITTER_NAME", name.as_str()),
                    ("GIT_COMMITTER_EMAIL", email.as_str()),
                ];
                let out = self.exec(&args, &env).await?;
                if !out.ok && !out.stderr.to_lowercase().contains("nothing") {
                    return Err(self.classify(&out));
                }
                let after = self
                    .run(&["stash", "list"])
                    .await
                    .unwrap_or_default()
                    .lines()
                    .count();
                Ok(json!({"status": "ok", "stashed": after > before}))
            }
            other => Err(invalid(format!("Unknown stash action: {other}"))),
        }
    }

    async fn discard(&self, input: &Input) -> Result<Value, JobError> {
        let mut paths = Vec::new();
        for path in &input.paths {
            paths.push(clean_path(path)?);
        }
        let target: Vec<&str> = if paths.is_empty() {
            vec!["."]
        } else {
            paths.iter().map(String::as_str).collect()
        };
        match self.kind {
            Kind::Git => {
                let mut args = vec!["restore", "--source=HEAD", "--staged", "--worktree", "--"];
                args.extend(target);
                self.run(&args).await?;
            }
            Kind::Chrono => {
                let mut staged = vec!["restore", "--staged"];
                staged.extend(target.iter().copied());
                self.run(&staged).await?;
                let mut tree = vec!["restore"];
                tree.extend(target);
                self.run(&tree).await?;
            }
        }
        Ok(ok_status())
    }

    async fn unlock(&self) -> Result<Value, JobError> {
        let lock = match self.kind {
            Kind::Git => self.git_path("index.lock"),
            Kind::Chrono => self.dir.join(".vcs").join("index.lock"),
        };
        match std::fs::remove_file(&lock) {
            Ok(()) => Ok(json!({"status": "ok", "removed": true})),
            Err(error) if error.kind() == std::io::ErrorKind::NotFound => {
                Ok(json!({"status": "ok", "removed": false}))
            }
            Err(error) => Err(JobError::new("io_error", error.to_string())),
        }
    }

    async fn branch_delete(&self, input: &Input) -> Result<Value, JobError> {
        let branch = clean_ref(
            input
                .branch
                .as_deref()
                .ok_or_else(|| invalid("branch is required"))?,
            "branch",
        )?;
        self.run(&["branch", "-D", &branch]).await?;
        Ok(ok_status())
    }

    async fn tag(&self, input: &Input) -> Result<Value, JobError> {
        let Some(name) = &input.name else {
            if self.kind == Kind::Chrono {
                return Err(JobError::new(
                    "unsupported",
                    "ChronoVCS releases are listed by the server",
                ));
            }
            let text = self.run(&["tag", "--list", "--sort=-creatordate"]).await?;
            return Ok(json!({"tags": text.lines().collect::<Vec<_>>()}));
        };
        let name = clean_ref(name, "name")?;
        match self.kind {
            Kind::Git => {
                if input.delete {
                    self.run(&["tag", "-d", &name]).await?;
                } else {
                    let mut args = vec!["tag"];
                    let message;
                    if let Some(text) = &input.message {
                        message = text.clone();
                        args.extend(["-a", "-m", &message]);
                    }
                    args.push(&name);
                    let target = input
                        .reference
                        .as_deref()
                        .map(|r| clean_ref(r, "ref"))
                        .transpose()?;
                    if let Some(target) = &target {
                        args.push(target);
                    }
                    let (user, email) = self.author_env(None);
                    let env = [
                        ("GIT_COMMITTER_NAME", user.as_str()),
                        ("GIT_COMMITTER_EMAIL", email.as_str()),
                    ];
                    self.run_env(&args, &env).await?;
                }
            }
            Kind::Chrono => {
                let mut args = vec!["tag", name.as_str()];
                if input.delete {
                    args.push("-d");
                } else if let Some(message) = &input.message {
                    args.extend(["-m", message.as_str()]);
                }
                self.run(&args).await?;
            }
        }
        Ok(json!({"status": "ok", "name": name}))
    }

    async fn rollback(&self, input: &Input) -> Result<Value, JobError> {
        let commit = clean_ref(
            input
                .commit
                .as_deref()
                .ok_or_else(|| invalid("commit is required"))?,
            "commit",
        )?;
        let reset = input.mode.as_deref() == Some("reset");
        let (name, email) = self.author_env(None);
        let env = [
            ("GIT_AUTHOR_NAME", name.as_str()),
            ("GIT_AUTHOR_EMAIL", email.as_str()),
            ("GIT_COMMITTER_NAME", name.as_str()),
            ("GIT_COMMITTER_EMAIL", email.as_str()),
        ];
        match (self.kind, reset) {
            (Kind::Git, true) | (Kind::Chrono, true) => {
                self.run(&["reset", "--hard", &commit]).await?;
            }
            (Kind::Git, false) => {
                self.run_env(&["revert", "--no-edit", &commit], &env)
                    .await?;
            }
            (Kind::Chrono, false) => {
                return Err(JobError::new(
                    "unsupported",
                    "ChronoVCS has no revert commits; use reset or restore a release",
                ));
            }
        }
        Ok(json!({"status": "ok", "commit": self.head().await}))
    }

    // ---- reflog / undo ----------------------------------------------------------------------------------

    /// HEAD movements, newest first: `(to, timestamp_seconds, action, message)`.
    async fn reflog_rows(
        &self,
        max: usize,
    ) -> Result<Vec<(String, i64, String, String)>, JobError> {
        let mut rows = Vec::new();
        match self.kind {
            Kind::Git => {
                let count = format!("-n{max}");
                let text = self
                    .run(&[
                        "reflog",
                        "show",
                        "--format=%H%x1f%ct%x1f%gs%x1e",
                        "HEAD",
                        &count,
                    ])
                    .await
                    .unwrap_or_default();
                for record in text.split('\x1e').filter(|r| !r.trim().is_empty()) {
                    let fields: Vec<&str> = record.trim().splitn(3, '\x1f').collect();
                    if fields.len() == 3 {
                        let (action, message) =
                            fields[2].split_once(": ").unwrap_or((fields[2], ""));
                        rows.push((
                            fields[0].to_owned(),
                            fields[1].parse().unwrap_or(0),
                            action.split(' ').next().unwrap_or(action).to_owned(),
                            if message.is_empty() {
                                fields[2].to_owned()
                            } else {
                                message.to_owned()
                            },
                        ));
                    }
                }
            }
            Kind::Chrono => {
                let text =
                    std::fs::read_to_string(self.dir.join(".vcs/logs/HEAD")).unwrap_or_default();
                for line in text.lines().rev().take(max) {
                    let Some((head, message)) = line.split_once('\t') else {
                        continue;
                    };
                    let fields: Vec<&str> = head.splitn(4, ' ').collect();
                    if fields.len() == 4 {
                        rows.push((
                            fields[1].to_owned(),
                            fields[2].parse::<i64>().unwrap_or(0) / 1000,
                            fields[3].to_owned(),
                            message.to_owned(),
                        ));
                    }
                }
            }
        }
        Ok(rows)
    }

    async fn reflog(&self, input: &Input) -> Result<Value, JobError> {
        let limit = input.limit.unwrap_or(50).clamp(1, MAX_LOG);
        let skip: usize = input
            .cursor
            .as_deref()
            .and_then(|c| c.parse().ok())
            .unwrap_or(0);
        let rows = self.reflog_rows(skip + limit + 2).await?;
        let mut entries = Vec::new();
        for (index, row) in rows.iter().enumerate().skip(skip).take(limit) {
            let from = rows.get(index + 1).map(|older| older.0.clone());
            entries.push(json!({
                "id": reflog_id(row.1, &row.0),
                "action": row.2,
                "from": from,
                "to": row.0,
                "message": row.3,
                "actor": "",
                "at": rfc3339(row.1),
                "undoable": from.is_some(),
            }));
        }
        let next = (rows.len() > skip + limit + 1).then(|| (skip + limit).to_string());
        Ok(json!({"entries": entries, "next_cursor": next}))
    }

    async fn undo(&self, input: &Input) -> Result<Value, JobError> {
        let id = input
            .entry_id
            .as_deref()
            .ok_or_else(|| invalid("entry_id is required"))?;
        let rows = self.reflog_rows(1000).await?;
        let index = rows
            .iter()
            .position(|row| reflog_id(row.1, &row.0) == id)
            .ok_or_else(|| JobError::new("not_found", "Reflog entry not found"))?;
        let Some(older) = rows.get(index + 1) else {
            return Err(JobError::new(
                "invalid_input",
                "This entry cannot be undone",
            ));
        };
        let entry = &rows[index];
        if entry.2 == "checkout" {
            // "moving from <branch> to <target>": go back to where it started.
            let origin = entry
                .3
                .split("moving from ")
                .nth(1)
                .and_then(|r| r.split(" to ").next());
            return match origin {
                Some(origin) => {
                    self.checkout(&Input {
                        reference: Some(origin.to_owned()),
                        ..Input::default()
                    })
                    .await
                }
                None => Err(JobError::new(
                    "invalid_input",
                    "This entry cannot be undone",
                )),
            };
        }
        let from = clean_ref(&older.0, "from")?;
        match self.kind {
            Kind::Git => {
                self.run(&["reset", "--keep", &from]).await?;
            }
            Kind::Chrono => {
                if !self.chrono_status().await?["staged"]
                    .as_array()
                    .is_none_or(Vec::is_empty)
                    || !self.chrono_status().await?["unstaged"]
                        .as_array()
                        .is_none_or(Vec::is_empty)
                {
                    return Err(JobError::new(
                        "dirty_checkout",
                        "Uncommitted changes would be lost",
                    ));
                }
                self.run(&["reset", "--hard", &from]).await?;
            }
        }
        Ok(json!({"status": "ok", "state": self.status().await?}))
    }

    // ---- merge ------------------------------------------------------------------------------------------

    async fn merge(&self, input: &Input) -> Result<Value, JobError> {
        let branch = clean_ref(
            input
                .branch
                .as_deref()
                .ok_or_else(|| invalid("branch is required"))?,
            "branch",
        )?;
        let strategy = input.strategy.as_deref().unwrap_or("merge");
        let author = self.author_env(input.author.as_deref());
        if input.preserve_workspace {
            let onto = clean_ref(
                input
                    .onto
                    .as_deref()
                    .ok_or_else(|| invalid("onto is required"))?,
                "onto",
            )?;
            return match self.kind {
                Kind::Git => {
                    self.git_isolated_merge(&onto, &branch, input, &author)
                        .await
                }
                Kind::Chrono => self.chrono_preserving_merge(&onto, &branch, input).await,
            };
        }
        if input.dry_run
            && let Some(onto) = input.onto.as_deref()
        {
            let onto = clean_ref(onto, "onto")?;
            return self.dry_merge_onto(&onto, &branch).await;
        }
        match self.kind {
            Kind::Git => {
                if strategy == "rebase" {
                    return self.git_rebase_merge(&branch, input, &author).await;
                }
                self.git_merge(
                    &branch,
                    strategy,
                    input.message.as_deref(),
                    input.dry_run,
                    input.keep_conflicts,
                    &author,
                )
                .await
            }
            Kind::Chrono => self.chrono_merge(&branch, input).await,
        }
    }

    async fn git_isolated_merge(
        &self,
        onto: &str,
        branch: &str,
        input: &Input,
        author: &(String, String),
    ) -> Result<Value, JobError> {
        let target_ref = format!("refs/heads/{onto}");
        let source_ref = format!("refs/heads/{branch}");
        let target = self.run(&["rev-parse", "--verify", &target_ref]).await?;
        let source = self.run(&["rev-parse", "--verify", &source_ref]).await?;
        let (target, source) = (target.trim(), source.trim());
        if input.task_submission || branch.starts_with("task/") {
            let internal = self
                .run(&[
                    "log",
                    "--full-history",
                    "--diff-merges=combined",
                    "--name-only",
                    "--format=",
                    &format!("{target}..{source}"),
                    "--",
                    ".aihub",
                ])
                .await?;
            if !internal.trim().is_empty() {
                return Err(JobError::new(
                    "task_internal_changes",
                    "The task branch contains internal .aihub changes",
                ));
            }
        }
        if input.dry_run {
            return self.dry_merge_onto(target, source).await;
        }

        let temp = tempfile::tempdir().map_err(io_error)?;
        let dir = temp.path().join("merge");
        let path = dir
            .to_str()
            .ok_or_else(|| invalid("Invalid merge workspace path"))?;
        let scratch = format!("aihub-merge-{}", rand_suffix());
        self.run(&["worktree", "add", "-b", &scratch, path, target])
            .await?;
        let isolated = Repo {
            dir: dir.clone(),
            kind: Kind::Git,
        };
        let strategy = input.strategy.as_deref().unwrap_or("merge");
        let result = if strategy == "rebase" {
            isolated.git_rebase_detached(target, source, author).await
        } else {
            isolated
                .git_merge(
                    source,
                    strategy,
                    input.message.as_deref(),
                    false,
                    false,
                    author,
                )
                .await
        };
        let remove = self.run(&["worktree", "remove", "--force", path]).await;
        let delete = self.run(&["branch", "-D", &scratch]).await;
        let result = result?;
        remove?;
        delete?;
        let Some(commit) = result["commit"].as_str().filter(|commit| *commit != target) else {
            return Ok(result);
        };

        let status = self.git_status().await?;
        if status["branch"] == onto {
            if status["head"] != target || !status["merge"].is_null() {
                return Err(JobError::new(
                    "dirty_checkout",
                    "The target checkout changed during the merge",
                ));
            }
            let paths = self
                .run(&["diff", "--name-only", "--no-renames", "-z", target, commit])
                .await?;
            let overlaps = |local: &str| {
                paths.split_terminator('\0').any(|path| {
                    path == local
                        || path
                            .strip_prefix(local)
                            .is_some_and(|tail| tail.starts_with('/'))
                        || local
                            .strip_prefix(path)
                            .is_some_and(|tail| tail.starts_with('/'))
                })
            };
            if status["changed"]
                .as_array()
                .into_iter()
                .flatten()
                .any(|file| {
                    ["path", "old_path"]
                        .iter()
                        .any(|key| file[key].as_str().is_some_and(overlaps))
                })
            {
                return Err(JobError::new(
                    "dirty_checkout",
                    "Local changes overlap the pull request",
                ));
            }
            self.run_env(
                &[
                    "-c",
                    "merge.autostash=false",
                    "merge",
                    "--ff-only",
                    "--no-overwrite-ignore",
                    commit,
                ],
                &Self::git_env(author),
            )
            .await?;
        } else {
            let branches = self.run(&["worktree", "list", "--porcelain"]).await?;
            if branches
                .lines()
                .any(|line| line.strip_prefix("branch ") == Some(&target_ref))
            {
                return Err(JobError::new(
                    "dirty_checkout",
                    "The target branch is checked out in another workspace",
                ));
            }
            self.run(&["update-ref", &target_ref, commit, target])
                .await?;
        }
        Ok(result)
    }

    async fn git_rebase_detached(
        &self,
        target: &str,
        source: &str,
        author: &(String, String),
    ) -> Result<Value, JobError> {
        self.run(&["checkout", "--detach", source]).await?;
        let out = self
            .exec(&["rebase", target], &Self::git_env(author))
            .await?;
        if !out.ok {
            let conflicts = self.git_status().await?["merge"]["conflicts"].clone();
            return if conflicts.as_array().is_some_and(|items| !items.is_empty()) {
                Ok(json!({"status": "conflict", "commit": null, "conflicts": conflicts}))
            } else {
                Err(self.classify(&out))
            };
        }
        Ok(json!({"status": "merged", "commit": self.head().await, "conflicts": []}))
    }

    async fn chrono_preserving_merge(
        &self,
        onto: &str,
        branch: &str,
        input: &Input,
    ) -> Result<Value, JobError> {
        clean_path(onto)?;
        clean_path(branch)?;
        let target_ref = self.dir.join(".vcs/refs/heads").join(onto);
        let target = std::fs::read_to_string(&target_ref).map_err(io_error)?;
        if input.task_submission || branch.starts_with("task/") {
            self.check_chrono_task_history(onto, branch).await?;
        }
        let temp = tempfile::tempdir().map_err(io_error)?;
        let dir = temp.path().join("merge");
        create_chrono_worktree(self, &dir, onto, onto, &temp.path().join("no-draft")).await?;
        copy_chrono_ref(&self.dir, &dir, branch)?;
        let isolated = Repo {
            dir,
            kind: Kind::Chrono,
        };
        let result = isolated.chrono_merge(branch, input).await?;
        if input.dry_run || result["status"] != "merged" {
            return Ok(result);
        }
        if std::fs::read_to_string(target_ref).map_err(io_error)? != target {
            return Err(JobError::new(
                "dirty_checkout",
                "The target branch changed during the merge",
            ));
        }
        let state = self.chrono_status_view().await?;
        if state["branch"] == onto {
            if !state["merge"].is_null() {
                return Err(JobError::new(
                    "dirty_checkout",
                    "Finish the current merge first",
                ));
            }
            let commit = result["commit"]
                .as_str()
                .ok_or_else(|| invalid("Missing merge revision"))?;
            for path in state["changed"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|entry| entry["path"].as_str())
            {
                if isolated.chrono_blob(target.trim(), path).await
                    != isolated.chrono_blob(commit, path).await
                {
                    return Err(JobError::new(
                        "dirty_checkout",
                        "Local changes overlap the pull request",
                    ));
                }
            }
            let scratch = format!("aihub-merge-{}", rand_suffix());
            isolated.run(&["branch", &scratch]).await?;
            copy_chrono_ref(&isolated.dir, &self.dir, &scratch)?;
            let applied = self.run(&["merge", &scratch]).await;
            let deleted = self.run(&["branch", "-D", &scratch]).await;
            applied?;
            deleted?;
        } else {
            copy_chrono_ref(&isolated.dir, &self.dir, onto)?;
        }
        Ok(result)
    }

    async fn check_chrono_task_history(&self, target: &str, source: &str) -> Result<(), JobError> {
        let history = async |reference: &str| -> Result<Vec<Value>, JobError> {
            let output = self
                .run(&[
                    "log",
                    "--json",
                    "--rev",
                    reference,
                    "--max-count",
                    "2147483647",
                    "--",
                    ".aihub",
                ])
                .await?;
            serde_json::from_str(&output).map_err(|_| invalid("Could not read task history"))
        };
        let source = history(source).await?;
        if source.is_empty() {
            return Ok(());
        }
        let target = history(target).await?;
        for entry in source
            .iter()
            .filter(|entry| !target.iter().any(|base| base["id"] == entry["id"]))
        {
            let id = entry["id"]
                .as_str()
                .ok_or_else(|| invalid("Missing task revision"))?;
            let parents = entry["parents"]
                .as_array()
                .ok_or_else(|| invalid("Missing task revision parents"))?;
            let internal = || {
                JobError::new(
                    "task_internal_changes",
                    "The task branch contains internal .aihub changes",
                )
            };
            if parents.len() < 2 {
                return Err(internal());
            }
            let revision = self.chrono_revision(id).await?;
            for path in revision["files"]
                .as_array()
                .into_iter()
                .flatten()
                .filter_map(|file| file["path"].as_str())
                .filter(|path| task_internal_path(path))
            {
                let content = self.chrono_blob(id, path).await;
                let mut inherited = false;
                for parent in parents {
                    let parent = parent
                        .as_str()
                        .ok_or_else(|| invalid("Invalid task revision parent"))?;
                    if self.chrono_blob(parent, path).await == content {
                        inherited = true;
                        break;
                    }
                }
                if !inherited {
                    return Err(internal());
                }
            }
        }
        Ok(())
    }

    fn git_env(author: &(String, String)) -> [(&str, &str); 4] {
        [
            ("GIT_AUTHOR_NAME", author.0.as_str()),
            ("GIT_AUTHOR_EMAIL", author.1.as_str()),
            ("GIT_COMMITTER_NAME", author.0.as_str()),
            ("GIT_COMMITTER_EMAIL", author.1.as_str()),
        ]
    }

    /// Conflicts a merge of `branch` into HEAD would produce, without touching the work tree.
    async fn git_dry_conflicts(&self, onto: &str, branch: &str) -> Result<Vec<Value>, JobError> {
        let out = self
            .exec(
                &["merge-tree", "--write-tree", "--name-only", onto, branch],
                &[],
            )
            .await?;
        if out.ok {
            return Ok(Vec::new());
        }
        if out.stdout.trim().is_empty() {
            return Err(self.classify(&out));
        }
        let mut sections = out.stdout.split("\n\n");
        let head = sections.next().unwrap_or_default();
        let paths: Vec<&str> = head.lines().skip(1).collect();
        let messages = sections.collect::<Vec<_>>().join("\n");
        let mut conflicts = Vec::new();
        for path in paths {
            let kind = if messages.contains(&format!("Cannot merge binary files: {path}")) {
                "binary"
            } else if messages.lines().any(|line| {
                line.starts_with("CONFLICT (modify/delete)") && line.contains(path)
                    || line.starts_with("CONFLICT (delete/modify)") && line.contains(path)
            }) {
                "modify_delete"
            } else {
                "text"
            };
            conflicts.push(json!({"path": path, "kind": kind}));
        }
        Ok(conflicts)
    }

    async fn git_merge(
        &self,
        branch: &str,
        strategy: &str,
        message: Option<&str>,
        dry_run: bool,
        keep_conflicts: bool,
        author: &(String, String),
    ) -> Result<Value, JobError> {
        if self.status().await?["detached"].as_bool().unwrap_or(false) {
            return Err(JobError::new("detached_head", "HEAD is detached"));
        }
        let before = self.head().await;
        let conflicts = self.git_dry_conflicts("HEAD", branch).await?;
        if dry_run || (!conflicts.is_empty() && !keep_conflicts) {
            let status = if conflicts.is_empty() {
                "merged"
            } else {
                "conflict"
            };
            return Ok(
                json!({"status": status, "commit": null, "conflicts": conflicts, "dry_run": dry_run}),
            );
        }
        let env = Self::git_env(author);
        let default_message = format!("Merge branch '{branch}'");
        let message = message.unwrap_or(&default_message);
        match strategy {
            "squash" => {
                let out = self.exec(&["merge", "--squash", branch], &env).await?;
                if !out.ok {
                    if conflicts.is_empty() {
                        self.exec(&["reset", "--merge"], &[]).await?;
                        return Err(self.classify(&out));
                    }
                    return Ok(
                        json!({"status": "conflict", "commit": null, "conflicts": conflicts}),
                    );
                }
                if self.exec(&["diff", "--cached", "--quiet"], &[]).await?.ok {
                    return Ok(json!({"status": "up_to_date", "commit": before, "conflicts": []}));
                }
                self.run_env(&["commit", "-m", message], &env).await?;
            }
            "ff" | "fast_forward" => {
                self.run_env(&["merge", "--ff-only", branch], &env).await?;
            }
            _ => {
                let out = self
                    .exec(
                        &["merge", "--no-ff", "--no-edit", "-m", message, branch],
                        &env,
                    )
                    .await?;
                if !out.ok {
                    if self.git_path("MERGE_HEAD").exists() {
                        let state = self.git_status().await?;
                        let found = state["merge"]["conflicts"].clone();
                        return Ok(
                            json!({"status": "conflict", "commit": null, "conflicts": found}),
                        );
                    }
                    return Err(self.classify(&out));
                }
            }
        }
        let after = self.head().await;
        let status = if before == after {
            "up_to_date"
        } else {
            "merged"
        };
        Ok(json!({"status": status, "commit": after, "conflicts": []}))
    }

    /// Rebase `branch` onto HEAD's branch, then fast-forward; nothing changes when the rebase conflicts.
    async fn git_rebase_merge(
        &self,
        branch: &str,
        input: &Input,
        author: &(String, String),
    ) -> Result<Value, JobError> {
        let state = self.git_status().await?;
        let target = state["branch"]
            .as_str()
            .ok_or_else(|| JobError::new("detached_head", "HEAD is detached"))?
            .to_owned();
        let conflicts = self.git_dry_conflicts("HEAD", branch).await?;
        if input.dry_run || !conflicts.is_empty() {
            let status = if conflicts.is_empty() {
                "merged"
            } else {
                "conflict"
            };
            return Ok(
                json!({"status": status, "commit": null, "conflicts": conflicts, "dry_run": input.dry_run}),
            );
        }
        let env = Self::git_env(author);
        let before = self.head().await;
        let out = self.exec(&["rebase", &target, branch], &env).await?;
        if !out.ok {
            let found = self.git_status().await?["merge"]["conflicts"].clone();
            self.exec(&["rebase", "--abort"], &[]).await?;
            self.exec(&["checkout", &target], &[]).await?;
            return if found.as_array().is_some_and(|c| !c.is_empty()) {
                Ok(json!({"status": "conflict", "commit": null, "conflicts": found}))
            } else {
                Err(self.classify(&out))
            };
        }
        self.run(&["checkout", &target]).await?;
        self.run_env(&["merge", "--ff-only", branch], &env).await?;
        let after = self.head().await;
        let status = if before == after {
            "up_to_date"
        } else {
            "merged"
        };
        Ok(json!({"status": status, "commit": after, "conflicts": []}))
    }

    /// Conflicts of merging `branch` into `onto` without leaving a trace (git: no work tree access; ChronoVCS: briefly
    /// checks `onto` out and back, which needs a clean tree).
    async fn dry_merge_onto(&self, onto: &str, branch: &str) -> Result<Value, JobError> {
        let conflicts = match self.kind {
            Kind::Git => self.git_dry_conflicts(onto, branch).await?,
            Kind::Chrono => {
                let state = self.chrono_status().await?;
                let current = state["branch"].as_str().unwrap_or_default().to_owned();
                if current == onto {
                    let value = self
                        .chrono_merge(
                            branch,
                            &Input {
                                dry_run: true,
                                ..Input::default()
                            },
                        )
                        .await?;
                    return Ok(value);
                }
                self.run(&["checkout", onto]).await?;
                let result = self
                    .chrono_merge(
                        branch,
                        &Input {
                            dry_run: true,
                            ..Input::default()
                        },
                    )
                    .await;
                let back = if current.is_empty() {
                    None
                } else {
                    self.run(&["checkout", &current]).await.err()
                };
                let value = result?;
                if let Some(error) = back {
                    return Err(error);
                }
                return Ok(value);
            }
        };
        let status = if conflicts.is_empty() {
            "merged"
        } else {
            "conflict"
        };
        Ok(json!({"status": status, "commit": null, "conflicts": conflicts, "dry_run": true}))
    }

    async fn chrono_merge(&self, branch: &str, input: &Input) -> Result<Value, JobError> {
        let state = self.chrono_status().await?;
        if state["branch"].is_null() {
            return Err(JobError::new("detached_head", "HEAD is detached"));
        }
        if state["staged"].as_array().is_some_and(|s| !s.is_empty())
            || state["unstaged"].as_array().is_some_and(|s| !s.is_empty())
        {
            return Err(JobError::new(
                "dirty_checkout",
                "Uncommitted changes block the merge",
            ));
        }
        let before = state["head"].as_str().unwrap_or_default().to_owned();
        let out = self.exec(&["merge", branch], &[]).await?;
        let after_state = self.chrono_status().await?;
        if after_state["merge"].is_object() {
            let view = self.chrono_status_view().await?;
            let conflicts = view["merge"]["conflicts"].clone();
            if input.dry_run || !input.keep_conflicts {
                self.exec(&["merge", "--abort"], &[]).await?;
            }
            return Ok(
                json!({"status": "conflict", "commit": null, "conflicts": conflicts, "dry_run": input.dry_run}),
            );
        }
        if !out.ok {
            return Err(self.classify(&out));
        }
        let after = after_state["head"].as_str().unwrap_or_default().to_owned();
        if input.dry_run {
            if after != before {
                self.run(&["reset", "--hard", &before]).await?;
            }
            return Ok(
                json!({"status": "merged", "commit": null, "conflicts": [], "dry_run": true}),
            );
        }
        let status = if before == after {
            "up_to_date"
        } else {
            "merged"
        };
        Ok(json!({"status": status, "commit": after, "conflicts": []}))
    }

    async fn merge_abort(&self) -> Result<Value, JobError> {
        match self.kind {
            Kind::Git => {
                if self.git_path("rebase-merge").exists() || self.git_path("rebase-apply").exists()
                {
                    self.run(&["rebase", "--abort"]).await?;
                } else {
                    self.run(&["merge", "--abort"]).await?;
                }
            }
            Kind::Chrono => {
                self.run(&["merge", "--abort"]).await?;
            }
        }
        Ok(ok_status())
    }

    async fn merge_continue(&self, input: &Input) -> Result<Value, JobError> {
        let state = self.status().await?;
        let remaining = state["merge"]["conflicts"]
            .as_array()
            .cloned()
            .unwrap_or_default();
        if !remaining.is_empty() {
            return Ok(json!({"status": "conflict", "commit": null, "conflicts": remaining}));
        }
        let (name, email) = self.author_env(input.author.as_deref());
        match self.kind {
            Kind::Git => {
                let env = [
                    ("GIT_AUTHOR_NAME", name.as_str()),
                    ("GIT_AUTHOR_EMAIL", email.as_str()),
                    ("GIT_COMMITTER_NAME", name.as_str()),
                    ("GIT_COMMITTER_EMAIL", email.as_str()),
                ];
                if state["branch"]
                    .as_str()
                    .is_some_and(|branch| branch.starts_with("task/"))
                {
                    let internal_base = if self.git_path("MERGE_HEAD").exists() {
                        "MERGE_HEAD"
                    } else {
                        "HEAD"
                    };
                    self.run(&["reset", "-q", internal_base, "--", ".aihub"])
                        .await?;
                    self.run_env(&["add", "-A", "--", ".", TASK_INTERNAL_EXCLUDE], &env)
                        .await?;
                } else {
                    self.run_env(&["add", "-A"], &env).await?;
                }
                match input.message.as_deref() {
                    Some(message) => self.run_env(&["commit", "-m", message], &env).await?,
                    None => self.run_env(&["commit", "--no-edit"], &env).await?,
                };
            }
            Kind::Chrono => {
                self.run(&["merge", "--continue"]).await?;
            }
        }
        Ok(json!({"status": "merged", "commit": self.head().await, "conflicts": []}))
    }

    async fn resolve(&self, input: &Input) -> Result<Value, JobError> {
        let state = self.status().await?;
        if state["merge"].is_null() {
            return Err(JobError::new("invalid_input", "No merge is in progress"));
        }
        let (ours, theirs) = if self.kind == Kind::Chrono {
            let raw = self.chrono_status().await?;
            (
                raw["merge"]["oursCommit"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned(),
                raw["merge"]["theirsCommit"]
                    .as_str()
                    .unwrap_or_default()
                    .to_owned(),
            )
        } else {
            (String::new(), String::new())
        };
        for resolution in &input.resolutions {
            let path = clean_path(&resolution.path)?;
            let full = self.file(&path)?;
            match (resolution.take.as_str(), self.kind) {
                ("content", _) => {
                    let content = resolution
                        .content
                        .as_deref()
                        .ok_or_else(|| invalid("content is required"))?;
                    std::fs::write(&full, content)
                        .map_err(|e| JobError::new("io_error", e.to_string()))?;
                    self.run(&["add", "--", &path]).await?;
                }
                (side @ ("ours" | "theirs"), Kind::Git) => {
                    let flag = format!("--{side}");
                    let out = self.exec(&["checkout", &flag, "--", &path], &[]).await?;
                    if out.ok {
                        self.run(&["add", "--", &path]).await?;
                    } else {
                        // The chosen side deleted the file.
                        self.run(&["rm", "-f", "--", &path]).await?;
                    }
                }
                (side @ ("ours" | "theirs"), Kind::Chrono) => {
                    let rev = if side == "ours" { &ours } else { &theirs };
                    match self.chrono_blob(rev, &path).await {
                        Some(bytes) => {
                            std::fs::write(&full, bytes)
                                .map_err(|e| JobError::new("io_error", e.to_string()))?;
                            self.run(&["add", &path]).await?;
                        }
                        None => {
                            let _ = std::fs::remove_file(&full);
                            self.run(&["rm", "--", &path]).await?;
                        }
                    }
                    let _ = std::fs::remove_file(self.dir.join(format!("{path}~theirs")));
                }
                _ => return Err(invalid("take must be ours, theirs or content")),
            }
        }
        let after = self.status().await?;
        let remaining = after["merge"]["conflicts"].clone();
        Ok(json!({"status": "ok", "conflicts": remaining, "state": after}))
    }
}

fn change(path: &str, old: Option<String>, xy: &str, untracked: bool) -> Value {
    let mut chars = xy.chars();
    let (x, y) = (chars.next().unwrap_or('.'), chars.next().unwrap_or('.'));
    let kind = if untracked || x == 'A' {
        "added"
    } else if x == 'D' || y == 'D' {
        "deleted"
    } else if x == 'R' {
        "renamed"
    } else {
        "modified"
    };
    json!({
        "path": path, "old_path": old, "change": kind,
        "staged": x != '.' && !untracked, "untracked": untracked,
    })
}

fn track_count(track: &str, word: &str) -> i64 {
    track
        .split(',')
        .map(str::trim)
        .find_map(|part| part.strip_prefix(word))
        .and_then(|rest| rest.trim().parse().ok())
        .unwrap_or(0)
}

fn commit_value(id: &str, message: &str, author: &str, parents: Vec<String>, at: &str) -> Value {
    json!({
        "id": id, "short_id": short(id), "message": message, "author": author,
        "parents": parents, "committed_at": at,
    })
}

fn chrono_commit(item: &Value) -> Value {
    let id = item["id"].as_str().unwrap_or_default();
    let parents: Vec<String> = item["parents"]
        .as_array()
        .into_iter()
        .flatten()
        .filter_map(|p| p.as_str().map(str::to_owned))
        .collect();
    commit_value(
        id,
        item["message"].as_str().unwrap_or_default(),
        item["author"].as_str().unwrap_or_default(),
        parents,
        item["timestamp"].as_str().unwrap_or_default(),
    )
}

fn patch_value(patch: String) -> Value {
    if patch.len() > PATCH_LIMIT {
        let mut end = PATCH_LIMIT;
        while !patch.is_char_boundary(end) {
            end -= 1;
        }
        json!({"patch": &patch[..end], "truncated": true})
    } else {
        json!({"patch": patch, "truncated": false})
    }
}

fn reflog_id(at: i64, to: &str) -> String {
    format!("{at}-{}", to.chars().take(12).collect::<String>())
}

fn rfc3339(seconds: i64) -> String {
    // Civil-from-days conversion (UTC), so no date crate is needed.
    let days = seconds.div_euclid(86_400);
    let rest = seconds.rem_euclid(86_400);
    let z = days + 719_468;
    let era = z.div_euclid(146_097);
    let doe = z.rem_euclid(146_097);
    let yoe = (doe - doe / 1460 + doe / 36_524 - doe / 146_096) / 365;
    let year = yoe + era * 400;
    let doy = doe - (365 * yoe + yoe / 4 - yoe / 100);
    let mp = (5 * doy + 2) / 153;
    let day = doy - (153 * mp + 2) / 5 + 1;
    let month = if mp < 10 { mp + 3 } else { mp - 9 };
    let year = if month <= 2 { year + 1 } else { year };
    format!(
        "{year:04}-{month:02}-{day:02}T{:02}:{:02}:{:02}Z",
        rest / 3600,
        rest % 3600 / 60,
        rest % 60
    )
}

/// Unified diff of two blobs through `diff -u` (no shell; temp files in the OS temp dir).
async fn diff_files(path: &str, old: Option<Vec<u8>>, new: Option<Vec<u8>>) -> String {
    let dir = std::env::temp_dir().join(format!(
        "aihub-diff-{}-{}",
        std::process::id(),
        rand_suffix()
    ));
    if std::fs::create_dir_all(&dir).is_err() {
        return String::new();
    }
    let (a, b) = (dir.join("a"), dir.join("b"));
    let _ = std::fs::write(&a, old.as_deref().unwrap_or_default());
    let _ = std::fs::write(&b, new.as_deref().unwrap_or_default());
    let output = Command::new("diff")
        .args(["-u", "--label"])
        .arg(if old.is_some() {
            format!("a/{path}")
        } else {
            "/dev/null".to_owned()
        })
        .arg("--label")
        .arg(if new.is_some() {
            format!("b/{path}")
        } else {
            "/dev/null".to_owned()
        })
        .arg(&a)
        .arg(&b)
        .output()
        .await;
    let _ = std::fs::remove_dir_all(&dir);
    match output {
        Ok(output) => format!(
            "diff --git a/{path} b/{path}\n{}",
            String::from_utf8_lossy(&output.stdout)
        ),
        Err(_) => String::new(),
    }
}

fn rand_suffix() -> u128 {
    std::time::SystemTime::now()
        .duration_since(std::time::UNIX_EPOCH)
        .map(|d| d.as_nanos())
        .unwrap_or(0)
}

#[cfg(test)]
mod tests {
    use super::*;

    #[test]
    fn rfc3339_formats_epoch_and_leap_day() {
        assert_eq!(rfc3339(0), "1970-01-01T00:00:00Z");
        assert_eq!(rfc3339(1_709_210_096), "2024-02-29T12:34:56Z");
    }

    #[test]
    fn refs_and_paths_are_confined() {
        assert!(clean_ref("task/tsk_01", "x").is_ok());
        assert!(clean_ref("-rf", "x").is_err());
        assert!(clean_ref("a..b", "x").is_err());
        assert!(clean_path("src/a.rs").is_ok());
        assert!(clean_path("../a").is_err());
        assert!(clean_path("/etc/passwd").is_err());
    }

    #[test]
    fn tracking_counts_parse() {
        assert_eq!(track_count("ahead 2, behind 1", "ahead"), 2);
        assert_eq!(track_count("ahead 2, behind 1", "behind"), 1);
        assert_eq!(track_count("", "ahead"), 0);
    }
}

#[cfg(test)]
mod repo_tests {
    use super::*;

    fn sh(dir: &Path, program: &str, args: &[&str]) {
        let status = std::process::Command::new(program)
            .args(args)
            .current_dir(dir)
            .env("GIT_AUTHOR_NAME", "t")
            .env("GIT_AUTHOR_EMAIL", "t@t")
            .env("GIT_COMMITTER_NAME", "t")
            .env("GIT_COMMITTER_EMAIL", "t@t")
            .status()
            .unwrap();
        assert!(status.success(), "{program} {args:?}");
    }

    fn put(dir: &Path, name: &str, text: &str) {
        std::fs::write(dir.join(name), text).unwrap();
    }

    fn input(json: Value) -> Input {
        serde_json::from_value(json).unwrap()
    }

    fn git_repo(dir: &Path) -> Repo {
        sh(dir, "git", &["init", "-q", "-b", "main"]);
        put(dir, "a.txt", "one\ntwo\nthree\n");
        sh(dir, "git", &["add", "."]);
        sh(dir, "git", &["commit", "-q", "-m", "init"]);
        Repo {
            dir: std::fs::canonicalize(dir).unwrap(),
            kind: Kind::Git,
        }
    }

    #[tokio::test]
    async fn pull_request_merge_preserves_staged_and_untracked_workspace_files() {
        let temp = tempfile::tempdir().unwrap();
        let repo = git_repo(temp.path());
        put(&repo.dir, ".gitignore", "ignored.yml\n");
        sh(&repo.dir, "git", &["add", ".gitignore"]);
        sh(&repo.dir, "git", &["commit", "-qm", "ignore local file"]);
        sh(&repo.dir, "git", &["checkout", "-qb", "feature"]);
        put(&repo.dir, "feature.txt", "feature");
        put(&repo.dir, "ignored.yml", "tracked by PR");
        sh(&repo.dir, "git", &["add", "feature.txt"]);
        sh(&repo.dir, "git", &["commit", "-qm", "feature"]);
        sh(&repo.dir, "git", &["add", "-f", "ignored.yml"]);
        sh(&repo.dir, "git", &["commit", "-qm", "ignored collision"]);
        sh(&repo.dir, "git", &["branch", "collision"]);
        sh(&repo.dir, "git", &["reset", "--hard", "HEAD~1"]);
        sh(&repo.dir, "git", &["checkout", "main"]);

        put(&repo.dir, ".gitignore", "ignored.yml\nlocal-cache/\n");
        sh(&repo.dir, "git", &["add", ".gitignore"]);
        put(
            &repo.dir,
            ".gitignore",
            "ignored.yml\nlocal-cache/\nunstaged/\n",
        );
        put(&repo.dir, "aihub.yaml", "local configuration");
        put(&repo.dir, "ignored.yml", "ignored local configuration");
        let before = repo.head().await.unwrap();
        let status = repo.run(&["status", "--porcelain"]).await.unwrap();

        let blocked = input(
            json!({"branch": "collision", "onto": "main", "preserve_workspace": true, "strategy": "squash"}),
        );
        assert!(repo.merge(&blocked).await.is_err());
        assert_eq!(repo.head().await.unwrap(), before);
        put(&repo.dir, "feature.txt", "overlapping untracked file");
        let valid = input(
            json!({"branch": "feature", "onto": "main", "preserve_workspace": true, "strategy": "squash"}),
        );
        assert_eq!(repo.merge(&valid).await.unwrap_err().code, "dirty_checkout");
        assert_eq!(repo.head().await.unwrap(), before);
        std::fs::remove_file(repo.dir.join("feature.txt")).unwrap();

        assert_eq!(repo.merge(&valid).await.unwrap()["status"], "merged");
        assert_eq!(repo.run(&["status", "--porcelain"]).await.unwrap(), status);
        assert_eq!(
            repo.run(&["show", "HEAD:.gitignore"]).await.unwrap(),
            "ignored.yml\n"
        );
        assert_eq!(
            repo.run(&["show", ":.gitignore"]).await.unwrap(),
            "ignored.yml\nlocal-cache/\n"
        );
        assert_eq!(
            std::fs::read_to_string(repo.dir.join(".gitignore")).unwrap(),
            "ignored.yml\nlocal-cache/\nunstaged/\n"
        );
        assert_eq!(
            std::fs::read_to_string(repo.dir.join("aihub.yaml")).unwrap(),
            "local configuration"
        );
        assert_eq!(
            std::fs::read_to_string(repo.dir.join("ignored.yml")).unwrap(),
            "ignored local configuration"
        );
        assert_eq!(
            std::fs::read_to_string(repo.dir.join("feature.txt")).unwrap(),
            "feature"
        );
        assert!(repo.run(&["stash", "list"]).await.unwrap().is_empty());
    }

    #[tokio::test]
    async fn task_submission_excludes_internal_files_even_when_staged() {
        let temp = tempfile::tempdir().unwrap();
        let repo = git_repo(temp.path());
        std::fs::create_dir(repo.dir.join(".aihub")).unwrap();
        put(&repo.dir, ".aihub/existing.json", "original");
        sh(&repo.dir, "git", &["add", "."]);
        sh(
            &repo.dir,
            "git",
            &["commit", "-qm", "legacy tracked internal"],
        );
        sh(&repo.dir, "git", &["checkout", "-qb", "task/tsk_fixture"]);
        let before = repo.head().await.unwrap();
        put(&repo.dir, ".aihub/existing.json", "changed");
        put(&repo.dir, ".aihub/live-sync.next.json", "pending");
        put(&repo.dir, "feature.txt", "feature");
        sh(&repo.dir, "git", &["add", "-A"]);

        let result = repo
            .commit(&input(
                json!({"message": "Task changes", "task_submission": true}),
            ))
            .await
            .unwrap();
        let commit = result["commit"].as_str().unwrap();
        let diff = repo
            .run(&["diff", "--name-only", &before, commit])
            .await
            .unwrap();
        assert_eq!(diff.trim(), "feature.txt");
        assert_eq!(
            std::fs::read_to_string(repo.dir.join(".aihub/live-sync.next.json")).unwrap(),
            "pending"
        );
        assert_eq!(
            std::fs::read_to_string(repo.dir.join(".aihub/existing.json")).unwrap(),
            "changed"
        );
        let files = super::super::agent::git_changes(&repo.dir, &before, Some(commit)).await;
        assert_eq!(files.len(), 1);
        assert_eq!(files[0]["path"], "feature.txt");

        sh(&repo.dir, "git", &["add", ".aihub"]);
        sh(
            &repo.dir,
            "git",
            &["commit", "-qm", "legacy leaked changes"],
        );
        let legacy = repo.head().await.unwrap();
        assert_eq!(
            super::super::agent::git_changes(&repo.dir, &before, Some(&legacy))
                .await
                .len(),
            1
        );
        sh(&repo.dir, "git", &["checkout", "main"]);
        let pr = input(
            json!({"branch": "task/tsk_fixture", "onto": "main", "preserve_workspace": true, "task_submission": true}),
        );
        assert!(repo.merge(&pr).await.is_err());
        assert_eq!(repo.head().await.unwrap(), before);
    }

    #[tokio::test]
    async fn chrono_pull_request_preserves_local_files_and_excludes_internal_changes() {
        if !chrono_available() {
            return;
        }
        let temp = tempfile::tempdir().unwrap();
        let dir = temp.path().canonicalize().unwrap();
        let repo = Repo {
            dir: dir.clone(),
            kind: Kind::Chrono,
        };
        sh(&dir, "chrono", &["init"]);
        put(&dir, ".gitignore", "cache/\n");
        put(&dir, "tracked.txt", "base");
        sh(&dir, "chrono", &["add", "-A"]);
        sh(&dir, "chrono", &["commit", "-m", "base"]);
        sh(&dir, "chrono", &["branch", "task/tsk_fixture"]);
        sh(&dir, "chrono", &["checkout", "task/tsk_fixture"]);
        std::fs::create_dir(dir.join(".aihub")).unwrap();
        put(&dir, ".aihub/live-sync.next.json", "pending");
        put(&dir, "feature.txt", "feature");
        sh(&dir, "chrono", &["add", "-A"]);
        repo.commit(&input(
            json!({"message": "Task changes", "task_submission": true}),
        ))
        .await
        .unwrap();
        assert!(
            repo.run(&["show", "HEAD:.aihub/live-sync.next.json"])
                .await
                .is_err()
        );
        assert_eq!(
            std::fs::read_to_string(dir.join(".aihub/live-sync.next.json")).unwrap(),
            "pending"
        );

        sh(&dir, "chrono", &["checkout", "main"]);
        put(&dir, ".aihub/base.json", "already in base history");
        sh(&dir, "chrono", &["add", ".aihub/base.json"]);
        sh(&dir, "chrono", &["commit", "-m", "base runtime file"]);
        sh(&dir, "chrono", &["checkout", "task/tsk_fixture"]);
        sh(&dir, "chrono", &["merge", "main"]);
        sh(&dir, "chrono", &["checkout", "main"]);
        put(&dir, "main.txt", "divergence");
        sh(&dir, "chrono", &["add", "main.txt"]);
        sh(&dir, "chrono", &["commit", "-m", "diverge"]);
        put(&dir, ".gitignore", "cache/\nlocal-cache/\n");
        sh(&dir, "chrono", &["add", ".gitignore"]);
        put(&dir, "aihub.yaml", "local configuration");
        let status = repo.chrono_status().await.unwrap();
        let pr = input(
            json!({"branch": "task/tsk_fixture", "onto": "main", "preserve_workspace": true, "task_submission": true}),
        );
        put(&dir, "feature.txt", "feature");
        assert_eq!(repo.merge(&pr).await.unwrap_err().code, "dirty_checkout");
        assert_eq!(repo.head().await.as_deref(), status["head"].as_str());
        std::fs::remove_file(dir.join("feature.txt")).unwrap();
        assert_eq!(repo.merge(&pr).await.unwrap()["status"], "merged");
        let after = repo.chrono_status().await.unwrap();
        for key in ["staged", "unstaged", "untracked"] {
            assert_eq!(status[key], after[key]);
        }
        assert_eq!(
            std::fs::read_to_string(dir.join(".gitignore")).unwrap(),
            "cache/\nlocal-cache/\n"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("aihub.yaml")).unwrap(),
            "local configuration"
        );
        assert_eq!(
            std::fs::read_to_string(dir.join("feature.txt")).unwrap(),
            "feature"
        );
        assert!(
            repo.run(&["show", "HEAD:.aihub/live-sync.next.json"])
                .await
                .is_err()
        );
    }

    #[test]
    fn tracked_path_declarations_are_confined_and_deduplicated() {
        let normalize = |items: &[&str]| {
            tracked_paths::normalize(
                &items
                    .iter()
                    .map(|item| item.to_string())
                    .collect::<Vec<_>>(),
            )
        };
        assert_eq!(
            normalize(&["site/data/", "site/data/obj", "site/data"]).unwrap(),
            ["site/data"]
        );
        for bad in [
            "",
            ".",
            "../data",
            "site/../data",
            "/site/data",
            "site//data",
            "site/*",
            "site/.git",
            "site/node_modules",
        ] {
            assert!(normalize(&[bad]).is_err(), "{bad}");
        }
    }

    #[tokio::test]
    async fn ignored_workspace_changes_survive_submission_and_merge() {
        let temp = tempfile::tempdir().unwrap();
        let root = temp.path().canonicalize().unwrap();
        let project = root.join("project");
        std::fs::create_dir(&project).unwrap();
        let base = git_repo(&project);
        put(&project, ".gitignore", "/site/*\n");
        base.commit(&input(json!({"message": "Ignore local project data"})))
            .await
            .unwrap();
        std::fs::create_dir_all(project.join("site/data/obj")).unwrap();
        put(&project, "site/data/obj/existing.obj", "original\r\n");
        put(&project, "site/data/remove.txt", "remove me");
        // Enough generated files to exercise the bulk-copy path when rsync is available.
        for index in 0..130 {
            put(&project, &format!("site/data/obj/{index}.obj"), "generated");
        }
        put(&project, "site/data/obj/.env", "private fixture");
        std::fs::create_dir_all(project.join("site/scratch")).unwrap();
        put(&project, "site/scratch/local.txt", "local only");

        let mut vcs = Vcs {
            name: "vcs.worktree.add",
            op: Op::WorktreeAdd,
            base: Arc::new(root.clone()),
        };
        let task_args = input(
            json!({"worktree_id": "project", "task_id": "task1", "start": "main", "tracked_paths": ["site/data/"]}),
        );
        assert_eq!(
            vcs.task_worktree(&base, &task_args).await.unwrap()["tracked_paths_supported"],
            true
        );
        let dir = root.join("project-task1");
        let task = Repo {
            dir: dir.clone(),
            kind: Kind::Git,
        };
        assert_eq!(
            std::fs::read(dir.join("site/data/obj/existing.obj")).unwrap(),
            b"original\r\n"
        );
        assert!(!dir.join("site/scratch").exists());
        assert!(dir.join("site/data/obj/129.obj").is_file());
        assert!(!dir.join("site/data/obj/.env").exists());
        let before = tracked_agent_snapshot(&dir).await.unwrap().unwrap();
        put(&dir, "site/data/obj/existing.obj", "updated\r\n");
        put(&dir, "site/data/new.txt", "new");
        std::fs::remove_file(dir.join("site/data/remove.txt")).unwrap();
        std::fs::create_dir(dir.join("site/scratch")).unwrap();
        put(&dir, "site/scratch/local.txt", "leave the base alone");
        assert_eq!(
            std::fs::read(project.join("site/data/obj/existing.obj")).unwrap(),
            b"original\r\n"
        );

        let after = tracked_agent_snapshot(&dir).await.unwrap().unwrap();
        let files = crate::agent::git_changes(&dir, &before, Some(&after)).await;
        assert_eq!(
            files
                .iter()
                .map(|file| file["path"].as_str().unwrap())
                .collect::<Vec<_>>(),
            [
                "site/data/new.txt",
                "site/data/obj/existing.obj",
                "site/data/remove.txt"
            ]
        );
        assert_eq!(files[2]["change"], "deleted");
        assert!(
            restore_tracked_path(&dir, "site/data/new.txt", &before)
                .await
                .unwrap()
        );
        assert!(!dir.join("site/data/new.txt").exists());
        put(&dir, "site/data/new.txt", "new");

        let commit_args = input(json!({"message": "Task changes", "task_submission": true}));
        let submission = task.commit(&commit_args).await.unwrap();
        assert_eq!(submission["nothing_to_commit"], false);
        let commit = submission["commit"].as_str().unwrap();
        assert_eq!(
            task.run(&["diff-tree", "--no-commit-id", "-r", "--name-only", commit])
                .await
                .unwrap(),
            ""
        );
        let changes = submitted_changes(&dir, &before, commit).await.unwrap();
        assert_eq!(changes["changes"].as_array().unwrap().len(), 3);
        assert_eq!(changes["changes"][1]["content"], "updated\r\n");
        assert_eq!(
            task.commit(&commit_args).await.unwrap()["nothing_to_commit"],
            true
        );
        let archive =
            crate::runtime_archive::pack(&dir, &tokio_util::sync::CancellationToken::new())
                .unwrap();
        let mut archive = zip::ZipArchive::new(archive).unwrap();
        assert!(archive.by_name("site/data/obj/existing.obj").is_ok());
        assert!(archive.by_name("site/scratch/local.txt").is_err());

        let old_baseline = task.run(&["rev-parse", "HEAD^{tree}"]).await.unwrap();
        let migrated = tracked_agent_baseline(&dir, Some(old_baseline.trim()))
            .await
            .unwrap()
            .unwrap();
        assert_eq!(migrated, before);
        assert_eq!(
            tracked_agent_baseline(&dir, None).await.unwrap().as_deref(),
            Some(before.as_str())
        );

        vcs.op = Op::WorktreeRemove;
        vcs.task_worktree(
            &base,
            &input(json!({"worktree_id": "project", "task_id": "task1", "preserve": true})),
        )
        .await
        .unwrap();
        assert!(dir.exists());
        vcs.op = Op::WorktreeAdd;
        vcs.task_worktree(&base, &task_args).await.unwrap();
        assert!(!dir.join("site/data/remove.txt").exists());

        // A conflict leaves the base untouched, including other files in this submission.
        let merge =
            input(json!({"worktree_id": "project", "branch": "task/task1", "strategy": "squash"}));
        put(&project, "site/data/obj/existing.obj", "concurrent change");
        assert_eq!(
            vcs.merge(&base, &merge).await.unwrap()["status"],
            "conflict"
        );
        assert!(!project.join("site/data/new.txt").exists());
        put(&project, "site/data/obj/existing.obj", "original\r\n");
        put(&project, "site/data/unrelated.txt", "independent edit");
        assert_ne!(
            vcs.merge(&base, &merge).await.unwrap()["status"],
            "conflict"
        );
        assert_ne!(
            vcs.merge(&base, &merge).await.unwrap()["status"],
            "conflict"
        );
        assert_eq!(
            std::fs::read(project.join("site/data/obj/existing.obj")).unwrap(),
            b"updated\r\n"
        );
        assert_eq!(
            std::fs::read(project.join("site/data/new.txt")).unwrap(),
            b"new"
        );
        assert!(!project.join("site/data/remove.txt").exists());
        assert_eq!(
            std::fs::read(project.join("site/scratch/local.txt")).unwrap(),
            b"local only"
        );
        assert_eq!(
            std::fs::read(project.join("site/data/unrelated.txt")).unwrap(),
            b"independent edit"
        );
        assert_eq!(base.run(&["ls-files", "--", "site"]).await.unwrap(), "");

        vcs.op = Op::WorktreeRemove;
        vcs.task_worktree(
            &base,
            &input(json!({"worktree_id": "project", "task_id": "task1", "drop_draft": true})),
        )
        .await
        .unwrap();
        assert!(!dir.exists());

        vcs.op = Op::WorktreeAdd;
        let clean_args = input(
            json!({"worktree_id": "project", "task_id": "clean", "start": "main", "tracked_paths": ["site/data/"]}),
        );
        vcs.task_worktree(&base, &clean_args).await.unwrap();
        let clean_dir = root.join("project-clean");
        let clean = Repo {
            dir: clean_dir.clone(),
            kind: Kind::Git,
        };
        let baseline = tracked_agent_snapshot(&clean_dir).await.unwrap();
        std::fs::create_dir(clean_dir.join("site/scratch")).unwrap();
        put(&clean_dir, "site/scratch/local.txt", "still ignored");
        assert_eq!(tracked_agent_snapshot(&clean_dir).await.unwrap(), baseline);
        assert_eq!(
            clean.commit(&commit_args).await.unwrap()["nothing_to_commit"],
            true
        );
        vcs.op = Op::WorktreeRemove;
        vcs.task_worktree(
            &base,
            &input(json!({"worktree_id": "project", "task_id": "clean", "drop_draft": true})),
        )
        .await
        .unwrap();
        assert!(!clean_dir.exists());
    }

    #[tokio::test]
    async fn submitted_changes_read_committed_bytes_and_include_deletions() {
        let tmp = tempfile::tempdir().unwrap();
        let repo = git_repo(tmp.path());
        let baseline = repo.head().await.unwrap();
        std::fs::remove_file(repo.dir.join("a.txt")).unwrap();
        put(&repo.dir, "allowed.txt", "submitted bytes");
        sh(&repo.dir, "git", &["add", "-A"]);
        sh(&repo.dir, "git", &["commit", "-q", "-m", "task"]);
        let commit = repo.head().await.unwrap();
        put(&repo.dir, "allowed.txt", "unsaved bytes");

        let output = Value::Object(
            submitted_changes(&repo.dir, &baseline, &commit)
                .await
                .unwrap(),
        );
        assert_eq!(output["changes"][0]["path"], "a.txt");
        assert!(output["changes"][0]["content"].is_null());
        assert_eq!(
            output["changes"][0]["base_sha256"].as_str().unwrap().len(),
            64
        );
        assert_eq!(output["changes"][1]["path"], "allowed.txt");
        assert_eq!(output["changes"][1]["content"], "submitted bytes");
        assert!(output["changes"][1]["base_sha256"].is_null());

        std::os::unix::fs::symlink("allowed.txt", repo.dir.join("alias")).unwrap();
        sh(&repo.dir, "git", &["add", "alias"]);
        sh(&repo.dir, "git", &["commit", "-q", "-m", "alias"]);
        let alias = repo.head().await.unwrap();
        assert!(submitted_changes(&repo.dir, &commit, &alias).await.is_err());
    }

    #[tokio::test]
    async fn git_conflict_resolve_and_merge() {
        let tmp = tempfile::tempdir().unwrap();
        let repo = git_repo(tmp.path());
        repo.checkout(&input(json!({"ref": "task/t1", "create": true})))
            .await
            .unwrap();
        put(&repo.dir, "a.txt", "one\nagent\nthree\n");
        let commit = repo
            .commit(&input(json!({"message": "task", "author": "Agent <a@a>"})))
            .await
            .unwrap();
        assert_eq!(commit["nothing_to_commit"], false);
        let again = repo
            .commit(&input(json!({"message": "task"})))
            .await
            .unwrap();
        assert_eq!(again["nothing_to_commit"], true);
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();
        put(&repo.dir, "a.txt", "one\nhuman\nthree\n");
        repo.commit(&input(json!({"message": "main edit"})))
            .await
            .unwrap();

        let dry = repo
            .merge(&input(json!({"branch": "task/t1", "dry_run": true})))
            .await
            .unwrap();
        assert_eq!(dry["status"], "conflict");
        assert_eq!(dry["conflicts"][0]["kind"], "text");
        assert_eq!(
            repo.status().await.unwrap()["merge"],
            Value::Null,
            "dry run changes nothing"
        );

        let onto = repo
            .merge(&input(
                json!({"branch": "task/t1", "onto": "main", "dry_run": true}),
            ))
            .await
            .unwrap();
        assert_eq!(onto["status"], "conflict");

        let started = repo
            .merge(&input(json!({"branch": "task/t1", "keep_conflicts": true})))
            .await
            .unwrap();
        assert_eq!(started["status"], "conflict");
        assert_eq!(
            repo.merge_continue(&input(json!({}))).await.unwrap()["status"],
            "conflict"
        );
        repo.resolve(&input(json!({"resolutions": [{"path": "a.txt", "take": "content", "content": "one\nboth\nthree\n"}]}))).await.unwrap();
        let done = repo.merge_continue(&input(json!({}))).await.unwrap();
        assert_eq!(done["status"], "merged");
        assert_eq!(
            std::fs::read_to_string(repo.dir.join("a.txt")).unwrap(),
            "one\nboth\nthree\n"
        );

        let reflog = repo.reflog(&input(json!({}))).await.unwrap();
        assert!(reflog["entries"].as_array().unwrap().len() >= 4);
        let first = reflog["entries"][0]["id"].as_str().unwrap().to_owned();
        repo.undo(&input(json!({"entry_id": first}))).await.unwrap();
        assert_eq!(repo.status().await.unwrap()["merge"], Value::Null);
    }

    #[tokio::test]
    async fn git_modify_delete_binary_and_squash() {
        let tmp = tempfile::tempdir().unwrap();
        let repo = git_repo(tmp.path());
        std::fs::write(repo.dir.join("b.bin"), [0u8, 1, 2]).unwrap();
        sh(&repo.dir, "git", &["add", "."]);
        sh(&repo.dir, "git", &["commit", "-q", "-m", "bin"]);
        repo.checkout(&input(json!({"ref": "feature", "create": true})))
            .await
            .unwrap();
        std::fs::write(repo.dir.join("b.bin"), [0u8, 9, 9]).unwrap();
        put(&repo.dir, "a.txt", "changed\n");
        repo.commit(&input(json!({"message": "feature"})))
            .await
            .unwrap();
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();
        std::fs::write(repo.dir.join("b.bin"), [0u8, 7, 7]).unwrap();
        sh(&repo.dir, "git", &["rm", "-q", "a.txt"]);
        repo.commit(&input(json!({"message": "main"})))
            .await
            .unwrap();
        let dry = repo
            .merge(&input(json!({"branch": "feature", "dry_run": true})))
            .await
            .unwrap();
        let kinds: BTreeMap<String, String> = dry["conflicts"]
            .as_array()
            .unwrap()
            .iter()
            .map(|c| {
                (
                    c["path"].as_str().unwrap().to_owned(),
                    c["kind"].as_str().unwrap().to_owned(),
                )
            })
            .collect();
        assert_eq!(kinds["b.bin"], "binary");
        assert_eq!(kinds["a.txt"], "modify_delete");
        repo.merge(&input(json!({"branch": "feature", "keep_conflicts": true})))
            .await
            .unwrap();
        repo.resolve(&input(json!({"resolutions": [
            {"path": "b.bin", "take": "theirs"}, {"path": "a.txt", "take": "ours"}]})))
            .await
            .unwrap();
        assert!(
            repo.status().await.unwrap()["merge"]["conflicts"]
                .as_array()
                .unwrap()
                .is_empty()
        );
        repo.merge_abort().await.unwrap();
        assert_eq!(
            std::fs::read(repo.dir.join("b.bin")).unwrap(),
            vec![0u8, 7, 7]
        );

        repo.checkout(&input(json!({"ref": "sq", "create": true})))
            .await
            .unwrap();
        put(&repo.dir, "c.txt", "c\n");
        repo.commit(&input(json!({"message": "sq"}))).await.unwrap();
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();
        let merged = repo
            .merge(&input(
                json!({"branch": "sq", "strategy": "squash", "message": "squashed"}),
            ))
            .await
            .unwrap();
        assert_eq!(merged["status"], "merged");
    }

    #[tokio::test]
    async fn git_push_rejected_when_remote_moved_and_dirty_checkout() {
        let tmp = tempfile::tempdir().unwrap();
        let bare = tmp.path().join("remote.git");
        std::fs::create_dir(&bare).unwrap();
        sh(&bare, "git", &["init", "-q", "--bare", "-b", "main"]);
        let work = tmp.path().join("work");
        std::fs::create_dir(&work).unwrap();
        let repo = git_repo(&work);
        sh(
            &repo.dir,
            "git",
            &["remote", "add", "origin", bare.to_str().unwrap()],
        );
        repo.push(&input(json!({}))).await.unwrap();
        let other = tmp.path().join("other");
        sh(
            tmp.path(),
            "git",
            &["clone", "-q", bare.to_str().unwrap(), "other"],
        );
        put(&other, "x.txt", "x\n");
        sh(&other, "git", &["add", "."]);
        sh(&other, "git", &["commit", "-q", "-m", "x"]);
        sh(&other, "git", &["push", "-q"]);
        put(&repo.dir, "y.txt", "y\n");
        repo.commit(&input(json!({"message": "y"}))).await.unwrap();
        let error = repo.push(&input(json!({}))).await.unwrap_err();
        assert_eq!(error.code, "non_fast_forward");
        let pulled = repo.pull(&input(json!({}))).await.unwrap();
        assert_eq!(pulled["status"], "updated");
        repo.push(&input(json!({}))).await.unwrap();

        repo.checkout(&input(json!({"ref": "other", "create": true})))
            .await
            .unwrap();
        put(&repo.dir, "a.txt", "other\n");
        repo.commit(&input(json!({"message": "other"})))
            .await
            .unwrap();
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();
        put(&repo.dir, "a.txt", "dirty\n");
        let error = repo
            .checkout(&input(json!({"ref": "other"})))
            .await
            .unwrap_err();
        assert_eq!(error.code, "dirty_checkout");
        std::fs::write(repo.git_path("index.lock"), "").unwrap();
        let error = repo
            .commit(&input(json!({"message": "z"})))
            .await
            .unwrap_err();
        assert_eq!(error.code, "index_locked");
        repo.unlock().await.unwrap();
        repo.stash(&input(json!({}))).await.unwrap();
        assert_eq!(repo.status().await.unwrap()["dirty"], false);
        sh(&repo.dir, "git", &["checkout", "-q", "--detach"]);
        assert_eq!(
            repo.push(&input(json!({}))).await.unwrap_err().code,
            "detached_head"
        );
    }

    fn chrono_available() -> bool {
        std::process::Command::new(
            std::env::var("AIHUB_CHRONO_BIN").unwrap_or_else(|_| "chrono".into()),
        )
        .arg("--version")
        .output()
        .is_ok()
    }

    #[tokio::test]
    async fn submitted_changes_read_chrono_content_from_the_saved_revision() {
        if !chrono_available() {
            eprintln!("chrono CLI not installed; skipping");
            return;
        }
        let tmp = tempfile::tempdir().unwrap();
        let dir = std::fs::canonicalize(tmp.path()).unwrap();
        sh(&dir, "chrono", &["init", "."]);
        let repo = Repo {
            dir: dir.clone(),
            kind: Kind::Chrono,
        };
        put(&dir, "a.txt", "before");
        repo.commit(&input(json!({"message": "baseline"})))
            .await
            .unwrap();
        let baseline = repo.head().await.unwrap();

        put(&dir, "a.txt", "submitted");
        repo.commit(&input(json!({"message": "task"})))
            .await
            .unwrap();
        let commit = repo.head().await.unwrap();
        put(&dir, "a.txt", "unsaved");

        let output = Value::Object(submitted_changes(&dir, &baseline, &commit).await.unwrap());
        assert_eq!(output["changes"][0]["path"], "a.txt");
        assert_eq!(output["changes"][0]["content"], "submitted");
        assert_eq!(
            output["changes"][0]["base_sha256"].as_str().unwrap().len(),
            64
        );
    }

    #[tokio::test]
    async fn chrono_conflicts_resolve_and_undo() {
        if !chrono_available() {
            eprintln!("chrono CLI not installed; skipping");
            return;
        }
        let tmp = tempfile::tempdir().unwrap();
        let dir = std::fs::canonicalize(tmp.path()).unwrap();
        sh(&dir, "chrono", &["init", "."]);
        let repo = Repo {
            dir: dir.clone(),
            kind: Kind::Chrono,
        };
        put(&dir, "a.txt", "one\ntwo\nthree\n");
        std::fs::write(dir.join("b.bin"), [0u8, 1, 2]).unwrap();
        repo.commit(&input(json!({"message": "init"})))
            .await
            .unwrap();
        repo.checkout(&input(json!({"ref": "task/t1", "create": true})))
            .await
            .unwrap();
        put(&dir, "a.txt", "one\nagent\nthree\n");
        std::fs::write(dir.join("b.bin"), [0u8, 9, 9]).unwrap();
        repo.commit(&input(json!({"message": "task"})))
            .await
            .unwrap();
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();
        put(&dir, "a.txt", "one\nhuman\nthree\n");
        std::fs::write(dir.join("b.bin"), [0u8, 7, 7]).unwrap();
        repo.commit(&input(json!({"message": "main"})))
            .await
            .unwrap();
        assert_eq!(
            repo.commit(&input(json!({"message": "none"})))
                .await
                .unwrap()["nothing_to_commit"],
            true
        );

        let dry = repo
            .merge(&input(json!({"branch": "task/t1", "dry_run": true})))
            .await
            .unwrap();
        assert_eq!(dry["status"], "conflict");
        assert!(repo.status().await.unwrap()["merge"].is_null());
        let kinds: BTreeMap<String, String> = dry["conflicts"]
            .as_array()
            .unwrap()
            .iter()
            .map(|c| {
                (
                    c["path"].as_str().unwrap().to_owned(),
                    c["kind"].as_str().unwrap().to_owned(),
                )
            })
            .collect();
        assert_eq!(kinds["a.txt"], "text");
        assert_eq!(kinds["b.bin"], "binary");

        repo.checkout(&input(json!({"ref": "task/t1"})))
            .await
            .unwrap();
        let onto = repo
            .merge(&input(
                json!({"branch": "task/t1", "onto": "main", "dry_run": true}),
            ))
            .await
            .unwrap();
        assert_eq!(onto["status"], "conflict");
        assert_eq!(repo.status().await.unwrap()["branch"], "task/t1");
        repo.checkout(&input(json!({"ref": "main"}))).await.unwrap();

        repo.merge(&input(json!({"branch": "task/t1", "keep_conflicts": true})))
            .await
            .unwrap();
        repo.resolve(&input(json!({"resolutions": [
            {"path": "b.bin", "take": "theirs"},
            {"path": "a.txt", "take": "content", "content": "one\nboth\nthree\n"}]})))
            .await
            .unwrap();
        let done = repo.merge_continue(&input(json!({}))).await.unwrap();
        assert_eq!(done["status"], "merged", "{done}");
        assert_eq!(std::fs::read(dir.join("b.bin")).unwrap(), vec![0u8, 9, 9]);

        let log = repo.log(&input(json!({"limit": 10}))).await.unwrap();
        assert!(log["commits"].as_array().unwrap().len() >= 4);
        let show = repo
            .show(&input(json!({"commit": log["commits"][1]["id"]})))
            .await
            .unwrap();
        assert!(show["patch"].as_str().unwrap().contains("@@"));
        let reflog = repo.reflog(&input(json!({}))).await.unwrap();
        let first = reflog["entries"][0]["id"].as_str().unwrap().to_owned();
        repo.undo(&input(json!({"entry_id": first}))).await.unwrap();
        assert_eq!(
            repo.status().await.unwrap()["head"],
            log["commits"][1]["id"]
        );
        let branches = repo.branches().await.unwrap();
        assert!(
            branches["branches"]
                .as_array()
                .unwrap()
                .iter()
                .any(|b| b["name"] == "task/t1")
        );
    }
}
