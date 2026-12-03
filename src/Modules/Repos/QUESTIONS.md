# Repos — open questions and deviations

Contracts are law; these are the places where the code goes beyond or differs from them.

## Endpoints not in `openapi-v1.yaml` (additive, needed by the problem banners)
- `POST /runners/{r}/vcs/repos/{id}/stash` `{action: push|pop, message?}`, `…/unlock` (clears `index.lock`), `…/discard` `{paths?}`
  (restore from HEAD; `runners.vcs.rollback`), `GET|POST …/tags` (git tags; ChronoVCS releases use the server API),
  `POST /projects/{id}/sync/abort`. `POST …/pull?rebase=true` rebases instead of merging (git only).
- Banner `actions[]` use the UI's anchors (`#pull`, `#rebase`, `#history`, `#unlock`, `#stash-switch`, `#changes`, `#new-branch`, `#pr`,
  `#back-branch`, `#resolve`) with the labels in English; the contract's az labels are the UI's job.
- `GET …/status` also returns `detached`, `dirty`, `upstream` and `merge{conflicts[]}`; `GET …/commits` takes `all=true` (graph over all branches).

## Decisions
- **repo_id = project id** (one repository per project, `repo_…` ids are not minted). `GET /runners/{id}/vcs/repos` lists the project repos of that
  server, not every repository on disk (no `vcs.repos` scan tool yet).
- **Worktree per task**. Agents and manual tasks run independently. Shared refs and target branch merges are serialized across host roles. Resolve a task PR in its source worktree using the sync route with the source branch.
- **Review = pull request.** Submission commits the task's work and opens its PR while the preview stays on the task branch. Merge and cancel return the preview to base and retain the task branch. Reject returns to base, closes the PR, and deletes the branch. Follow-ups reuse the branch and an open PR.
- A dirty checkout saves changes with a named stash. If the engine cannot stash all changes (for example untracked files on a ChronoVCS version without untracked stash support), the switch stops with `dirty_checkout`. Saved changes can be recovered through the existing stash operation.
- **Conflicts are resolved on the PR branch**: `POST /projects/{id}/sync {action: pull, branch: <PR source>}` checks the source out and merges the
  target into it, so `ours` = the PR's side, `theirs` = the target (the UI's "main side"); main is untouched until the PR merges. Resolving the
  last file records the merge commit automatically.
- `runners.vcs.*`, `projects.sync`, `projects.pull_requests.*` follow `authz/AUTHZ.md`; PR create uses `projects.update`. Rollback/undo/discard run
  immediately (AUTHZ: user's own server, plain confirm dialog); an agent-started destroy is not routed through approvals yet.
- Station `vcs.*` tools take `worktree_id` or `repo_path` (relative to the workspaces dir, never outside). Tools: status, diff, log, show,
  branches, checkout, commit, pull, push, fetch, stash, reflog, undo, merge (dry_run, `onto`, `keep_conflicts`), merge.abort, merge.continue,
  resolve, tag, rollback, unlock, discard, branch.delete. `vcs.merge` differs from TOOLS-station.md (`branch`/`strategy` merge|squash|rebase|ff, not
  `onto`/`rebase|merge` + temp copy); `vcs.clone`, `vcs.worktree.*`, `vcs.repos`, `vcs.resolve {take}` (kept) and `vcs.push {remote_branch}`
  (now `branch`) need a contract pass.

## Open
- Resolution `strategy: agent` answers 422 (no agent hand-off yet).
- Checks: `conflicts` is computed (git `merge-tree`, ChronoVCS merge + abort/reset on a clean tree); test checks come from the task's recorded test
  rows (`status`/`name` fields) when present; build results are not collected yet.
- Authenticated remotes use the Projects credential resolver through `IProjectRepositoryRemote` and the station `exec.run` secret environment. Worktree merges and PRs use the selected VCS engine. A project bound to a personal ChronoVCS connection requires that connection's owner for remote operations. Use a shared connection to collaborate.
- ChronoVCS release creation snapshots the server default branch. Arbitrary ref selection and release deletion have no matching server endpoint.
- `deployed` on commits is always false until Deploy exists. `protected_branch` comes from the engine's/remote's refusal text only; the center has
  no branch-protection setting.
