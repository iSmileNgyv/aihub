"use client";
import { useState } from "react";
import { toast } from "sonner";
import { useTranslations } from "next-intl";
import { useAction } from "@/lib/use-action";
import { $api, fetchClient, idempotencyKey, isProblem, type Problem, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { abortMockMerge, rebaseMockBranch, startMockMerge } from "@/mocks/handlers-source";
import { createMockBranchAt, mockCommitOperation, mockWorkingTree } from "@/mocks/handlers-server";
import { createMockRef, mockSourceRefs, workspaceChanges } from "@/mocks/workspace-vcs";
import type { Attachment } from "../workspace-data";
import { ConfirmVersionAction, SideList, VersionHeading } from "../VersionPanels";
import { PullRequests } from "./PullRequests";
import { SourceChanges } from "./SourceChanges";
import { SourceHistory, SourceReflog, type HistoryAction } from "./SourceHistory";
import { SourceMerge, type Resolution } from "./SourceMerge";
import { SourceBranches, SourceRefs, SourceStash, type MockStash, type StashAction } from "./SourceTables";
import { projectEngine, useSourceRepo, useSourceWrites, type RepoPath } from "./use-source";
import { Empty, Icon, PendingBadge, ProblemNotice, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Input } from "@/components/ui/input";
import { Textarea } from "@/components/ui/textarea";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
const tabs = ["changes", "history", "branches", "prs", "refs", "stash", "undo"] as const;
type Tab = (typeof tabs)[number] | "merge";
const codes = ["non_fast_forward", "index_locked", "dirty_checkout", "protected_branch", "release_mode", "detached_head"] as const;
const recoveryLabels = {
  "#pull": "pullMerge", "#rebase": "pullRebase", "#history": "showCommits", "#changes": "commitFirst",
  "#stash-switch": "stashSwitch", "#unlock": "clearLock", "#pr": "openPr", "#new-branch": "newBranch", "#back-branch": "backToBranch",
} as const;
const stashes = new Map<string, MockStash[]>();
export function SourceView({ projectId, project, path, send, onDeploy, initialPr }: {
  projectId: string; project?: Schemas["Project"]; path?: RepoPath; initialPr?: string; send: (attachment: Attachment) => void; onDeploy: (source: Schemas["DeploySource"]) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const [tab, setTab] = useState<Tab>(initialPr ? "prs" : "changes");
  const [drawer, setDrawer] = useState(false);
  const [prId, setPrId] = useState(initialPr);
  const [dismissed, setDismissed] = useState<unknown>();
  const [checkoutProblem, setCheckoutProblem] = useState<Problem>();
  const [mergeBranch, setMergeBranch] = useState<string>();
  const [mergeTarget, setMergeTarget] = useState<string>();
  const [refTarget, setRefTarget] = useState("");
  const [confirm, setConfirm] = useState<{ label: string; detail?: string; destructive?: boolean; run: () => Promise<void> }>();
  const [form, setForm] = useState<"pr" | "branch" | "ref">();
  const [formText, setFormText] = useState("");
  const [formRef, setFormRef] = useState("");
  const mock = publicConfig().mockApi;
  const [refs, setRefs] = useState(() => mock ? mockSourceRefs(projectId) : []);
  const [formBase, setFormBase] = useState("");
  const engine = projectEngine(project);
  const chrono = engine === "chronovcs";
  const projectAccess = usePermissions(`project:${projectId}`);
  const runnerAccess = usePermissions(path && `runner:${path.runner_id}`);
  const writable = !!path && runnerAccess.can(P.runnerVcsWrite);
  const destructive = !!path && runnerAccess.can(P.runnerVcsRollback);
  const canSync = projectAccess.can(P.projectsSync);
  const canCreatePr = projectAccess.can(P.projectsUpdate);
  const syncQuery = $api.useQuery("get", "/projects/{project_id}/sync", { params: { path: { project_id: projectId }, query: mergeBranch ? { branch: mergeBranch } : undefined } }, { enabled: !!engine, refetchInterval: (query) => query.state.data?.status === "syncing" ? 1500 : false });
  const prQuery = $api.useQuery("get", "/projects/{project_id}/pull-requests", { params: { path: { project_id: projectId } } }, { enabled: !!engine && projectAccess.can(P.pullRequestsRead) });
  const repo = useSourceRepo(path, runnerAccess.can(P.runnerVcsRead));
  const writes = useSourceWrites(projectId, path);
  const action = useAction();
  const status = repo.status.data;
  const sync = syncQuery.data;
  const conflicts = sync?.conflicts ?? [];
  const changes = status?.changed ?? [];
  const prs = prQuery.data?.items ?? [];
  const branches = repo.branches.data ?? [];
  const commits = repo.commits.data?.items ?? [];
  const active = tab === "merge" && !conflicts.length ? "changes" : tab;
  const branch = status ? status.branch || undefined : sync?.branch ?? project?.repo?.default_branch;
  const defaultBranch = branches.some(({ name }) => name === "main") ? "main" : project?.repo?.default_branch ?? "main";
  const problem = checkoutProblem ?? action.error;
  const code = isProblem(problem) ? codes.find((value) => value === problem.code) : undefined;
  const [stash, setStash] = useState<MockStash[]>(() => stashes.get(projectId) ?? (mock ? [{
    id: "stash-demo", label: "WIP: supplier status filter", branch: project?.repo?.default_branch, date: "2026-11-26T08:00:00Z", files: workspaceChanges.slice(-1),
  }] : []));
  function changeStash(items: MockStash[]) { stashes.set(projectId, items); setStash(items); }
  function choose(next: Tab) { setTab(next); if (next === "prs") setPrId(undefined); setDrawer(false); }
  function run(operation: () => Promise<void>) {
    setDismissed(undefined);
    setCheckoutProblem(undefined);
    void action.run(operation);
  }
  function ask(label: string, operation: () => Promise<void>, detail?: string, destructive = false) {
    setConfirm({ label, detail, destructive, run: operation });
  }
  function syncAction(kind: "pull" | "push", target = branch) {
    if (!canSync || !target) return;
    const key = idempotencyKey();
    const operation = async () => {
      const result = await writes.sync(kind, target, key);
      if (result?.conflicts?.length) {
        setMergeBranch(target);
        setMergeTarget(defaultBranch);
        choose("merge");
      }
    };
    if (kind === "push") ask(t("push"), operation, target);
    else run(operation);
  }
  function checkout(target: string, isCommit = false) {
    if (!writable) return;
    setRefTarget(target);
    run(async () => {
      await writes.checkout(target);
      if (isCommit && mock) setCheckoutProblem({
        type: "about:blank", status: 409, title: t("detached_head"), code: "detached_head",
        detail: `HEAD detached at ${target}`, actions: [{ href: "#new-branch" }, { href: "#back-branch" }],
      });
    });
  }
  function openCreate(kind: "pr" | "branch" | "ref", ref = branch ?? "") {
    setForm(kind); setFormText(""); setFormRef(ref); setFormBase(kind === "ref" ? "" : defaultBranch);
  }
  function submitCreate() {
    const input = formText.trim();
    if (!input || !form || (form === "pr" && (!formRef || !formBase || formRef === formBase))) return;
    const kind = form;
    const key = idempotencyKey();
    setForm(undefined);
    run(async () => {
      if (kind === "branch") {
        if (mock && path && commits.some(({ id }) => id === formRef)) {
          if (!createMockBranchAt(path.runner_id, path.repo_id, input, formRef)) {
            throw { type: "about:blank", title: t("duplicateRef"), status: 409 } satisfies Problem;
          }
          await writes.refreshRepo();
        } else {
          if (formRef && formRef !== branch && formRef !== status?.head) await writes.checkout(formRef);
          await writes.checkout(input, true);
        }
        choose("branches");
        return;
      }
      if (kind === "ref") {
        if (!status?.head) return;
        const created = createMockRef(projectId, { name: input, commit: status.head, notes: formBase.trim(), date: new Date().toISOString() });
        if (!created) throw { type: "about:blank", title: t("duplicateRef"), status: 409 } satisfies Problem;
        setRefs(mockSourceRefs(projectId));
        return;
      }
      const result = await fetchClient.POST("/projects/{project_id}/pull-requests", {
        params: { path: { project_id: projectId }, header: { "Idempotency-Key": key } },
        body: { title: input, source_branch: formRef, target_branch: formBase },
      });
      if (!result.response.ok) throw result.error;
      await writes.refreshPrs();
      choose("prs"); setPrId(result.data?.id);
    });
  }
  function history(kind: HistoryAction, id: string) {
    if (kind === "checkout") return checkout(id, true);
    if (kind === "newBranch") return openCreate("branch", id);
    if (!path) return;
    ask(t(kind), async () => {
      if (kind === "cherryPick" && mock) mockCommitOperation(path.runner_id, path.repo_id, id, kind);
      if (kind !== "cherryPick") {
        const result = await fetchClient.POST("/runners/{runner_id}/vcs/repos/{repo_id}/rollback", {
          params: { path }, body: { commit: id, mode: kind },
        });
        if (!result.response.ok) throw result.error;
      }
      await writes.refreshRepo();
    }, id, kind !== "cherryPick");
  }
  function tree() {
    if (!mock || !path) throw new Error("Working tree unavailable");
    const current = mockWorkingTree(path.runner_id, path.repo_id);
    if (!current) throw new Error("Working tree unavailable");
    return current;
  }
  function saveStash() {
    const current = tree();
    if (!current.changed.length) return;
    changeStash([{ id: idempotencyKey(), label: t("stashSnapshot"), branch, date: new Date().toISOString(), files: current.changed }, ...stash]);
    current.changed = [];
  }
  function applyStash(kind: StashAction, entry: MockStash) {
    const operation = async () => {
      if (kind !== "dropStash") {
        const current = tree();
        const existing = new Set(current.changed.map(({ path }) => path));
        current.changed = [...current.changed, ...entry.files.filter(({ path }) => !existing.has(path))];
        await writes.refreshRepo();
      }
      if (kind !== "applyStash") changeStash(stash.filter(({ id }) => id !== entry.id));
    };
    if (kind === "applyStash") run(operation);
    else ask(t(kind), operation, entry.label, kind === "dropStash");
  }
  function recover(item: NonNullable<Problem["actions"]>[number]) {
    const href = item.href;
    if (href === "#history") choose("history");
    else if (href === "#changes") choose("changes");
    else if (href === "#pull" && canSync) syncAction("pull");
    else if (href === "#rebase" && !chrono && canSync) run(async () => {
      if (mock) rebaseMockBranch(projectId); else await writes.rebase();
      await syncQuery.refetch();
    });
    else if (href === "#unlock" && writable) run(async () => { await writes.unlock(); });
    else if (href === "#pr" && canCreatePr) openCreate("pr", branch === defaultBranch ? "" : branch);
    else if (href === "#new-branch" && writable) openCreate("branch");
    else if (href === "#back-branch" && writable) checkout(defaultBranch);
    else if (href === "#stash-switch" && writable) run(async () => { if (mock) saveStash(); else await writes.stash(); await writes.checkout(refTarget); });
    else return false;
    setDismissed(problem);
    return true;
  }
  function resolve(items: Resolution[]) {
    run(async () => {
      const result = await fetchClient.POST("/projects/{project_id}/sync/resolve", {
        params: { path: { project_id: projectId }, query: { branch: mergeBranch } }, body: { resolutions: items },
      });
      if (!result.response.ok) throw result.error;
      await Promise.all([syncQuery.refetch(), writes.refreshPrs(), writes.refreshRepo()]);
      if (!result.data?.conflicts?.length) {
        setMergeBranch(undefined);
        setTab(prId ? "prs" : "changes");
      }
    });
  }
  async function startMerge(target: string, paths?: string[], source = branch ?? defaultBranch) {
    if (!mock) {
      const data = await writes.sync("pull", source);
      if (!data?.conflicts?.length) return;
    } else {
      startMockMerge(projectId, paths);
      await syncQuery.refetch();
    }
    setMergeBranch(source);
    setMergeTarget(target);
    choose("merge");
  }
  const tabLabel = (value: Tab) => t(value === "refs" ? chrono ? "releases" : "tags" : value === "merge" ? "mergeInProgress" : value);
  const counts: Partial<Record<Tab, number>> = { changes: changes.length, prs: prs.filter(({ state }) => state === "open").length, branches: branches.length, ...(mock ? { refs: refs.length, stash: stash.length } : {}), merge: conflicts.length };
  if (!engine) return <Empty>{t("repositoryMissing")}</Empty>;
  return <div className="relative flex min-h-0 min-w-0 flex-1">
    <SideList label={t("sections")} open={drawer} close={() => setDrawer(false)}>
      <div className="px-1"><Badge variant="default">{chrono ? "ChronoVCS" : "Git"}</Badge>
        <Tooltip><TooltipTrigger render={<p className="mt-1 break-all font-mono text-label-md text-muted" />}>{project?.repo?.url ?? "—"}</TooltipTrigger>
          {project?.repo?.url && <TooltipContent>{project.repo.url}</TooltipContent>}</Tooltip>
      </div>
      <Card className="gap-0 py-0 space-y-2 p-2">
        <div className="flex flex-wrap items-center gap-1"><Icon name="alt_route" />
          <span className="min-w-0 flex-1 font-mono text-label-md wrap-anywhere">{branch ?? t("detached_head")}</span>
          <Badge variant="secondary"><span className="font-mono">↓{sync?.behind ?? status?.behind ?? 0} ↑{sync?.ahead ?? status?.ahead ?? 0}</span></Badge>
        </div>
        {canSync && <div className="flex flex-wrap gap-1">
          <Button variant="secondary" type="button" size="sm" disabled={!branch || action.pending || !!conflicts.length} onClick={() => syncAction("pull")}>{t("pull")}</Button>
          <Button variant="secondary" type="button" size="sm" disabled={!branch || action.pending || !!conflicts.length} onClick={() => syncAction("push")}>{t("push")}</Button>
        </div>}
      </Card>
      <nav className="flex flex-col gap-1">
        {[...tabs, ...(conflicts.length ? ["merge" as const] : [])].filter((value) => value !== "prs" || projectAccess.can(P.pullRequestsRead)).map((value) =>
          <button type="button" key={value} aria-current={active === value ? "page" : undefined} onClick={() => choose(value)}
            className="flex items-center gap-2 rounded-md px-2 py-1.5 text-left text-muted hover:bg-control aria-[current=page]:bg-accent-tint aria-[current=page]:text-text">
            <span className={`size-1.5 shrink-0 rounded-full ${value === "merge" ? "bg-error" : value === active ? "bg-accent" : "bg-outline"}`} />
            <span className="flex-1">{tabLabel(value)}</span>{counts[value] ? <span className="font-mono text-label-md">{counts[value]}</span> : null}
          </button>)}
      </nav>
      {chrono && <div className="mt-auto">{mock ? <Button variant="ghost" type="button" disabled={!status?.head} onClick={() => toast.success(t("healthyRepo"))}><Icon name="verified" />{t("healthCheck")}</Button> : <PendingBadge showLabel label={t("healthCheck")} />}
      </div>}
    </SideList>
    <div className="@container flex min-h-0 min-w-0 flex-1 flex-col">
      <div className="flex items-center gap-2 border-b border-line px-3 py-2 xl:hidden">
        <Button variant="secondary" type="button" size="sm" onClick={() => setDrawer(true)}><Icon name="menu" />{t("sections")}</Button>
        <Badge variant="default">{chrono ? "ChronoVCS" : "Git"}</Badge>
      </div>
      {problem != null && problem !== dismissed && <ProblemNotice key={code ?? "operation"} error={problem} className="m-2 shrink-0"
        onRetry={checkoutProblem ? undefined : action.retry} display={code ? { title: t(code), summary: t(`${code}Hint`), dismiss: () => setDismissed(problem), onAction: recover,
          actionLabel: (item) => { const key = recoveryLabels[item.href as keyof typeof recoveryLabels]; return key ? t(key) : undefined; } } : undefined} />}
      {[syncQuery, repo.status, ...(active === "history" || active === "branches" ? [repo.branches, repo.commits] : []), ...(active === "prs" ? [prQuery] : [])]
        .map((query, index) => (query.isLoading || query.isError) && <QueryNotice key={index} query={query} />)}
      <div className={active === "changes" ? "flex min-h-0 min-w-0 flex-1" : "hidden"}><SourceChanges changes={changes} writable={writable} busy={action.pending} mock={mock} send={projectAccess.can(P.tasksCreate) ? send : undefined}
        commit={(message, paths, key, done) => run(async () => { await writes.commit(message, paths, key); done(); })}
        discard={(file) => ask(t("discard"), async () => {
          if (!mock) { await writes.discard([file]); return; }
          const current = tree(); current.changed = current.changed.filter(({ path }) => path !== file); await writes.refreshRepo();
        }, file, true)} /></div>
      {active === "history" && <SourceHistory path={path} commits={commits} branches={branches} head={status?.head} refs={refs} mock={mock} chrono={chrono} writable={writable} destructive={destructive} action={history} />}
      {active === "prs" && <PullRequests prs={prs} selected={prId} pick={setPrId} chrono={chrono} writable={projectAccess.can(P.pullRequestsMerge)}
        canDiff={projectAccess.can(P.tasksReadFiles)} canResolve={canSync && !action.pending}
        create={canCreatePr ? () => openCreate("pr") : undefined}
        resolve={(pr) => conflicts.length && mergeBranch === pr.source_branch ? choose("merge") : run(() => startMerge(pr.target_branch ?? defaultBranch, pr.conflicts?.flatMap(({ path }) => path ? [path] : []), pr.source_branch ?? branch))}
        refresh={writes.refreshPrs} />}
      {active === "merge" && <SourceMerge key={conflicts.map(({ path }) => path).join("|")} files={conflicts} branch={branch} target={mergeTarget ?? defaultBranch} mock={mock} writable={canSync} busy={action.pending} onContinue={resolve}
        onAbort={() => ask(t("abortMerge"), async () => { if (mock) abortMockMerge(projectId); else await writes.abortMerge(mergeBranch); await syncQuery.refetch(); setMergeBranch(undefined); setTab(prId ? "prs" : "changes"); }, undefined, true)} />}
      {(active === "branches" || active === "refs" || active === "stash" || active === "undo") && <>
        <VersionHeading title={tabLabel(active)}>
          {active === "refs" && mock && chrono && <Badge variant="success">{t("releaseMode")}</Badge>}
          {active === "refs" && mock && writable && status?.head && <Button variant="default" type="button" onClick={() => openCreate("ref", status.head)}>{t(chrono ? "createRelease" : "createTag")}</Button>}
          {active === "branches" && writable && <Button variant="secondary" type="button" onClick={() => openCreate("branch")}>{t("newBranch")}</Button>}
        </VersionHeading>
        <div className="min-h-0 flex-1 overflow-auto p-3">
          {active === "branches" && <SourceBranches mock={mock} branches={branches} commits={commits} prs={prs} chrono={chrono} writable={writable}
            canCreatePr={canCreatePr} canMerge={mock && canSync && !conflicts.length}
            checkout={checkout} createPr={(ref) => openCreate("pr", ref)} merge={(ref) => run(() => startMerge(ref))} />}
          {active === "refs" && (mock ? <SourceRefs refs={refs} chrono={chrono} deploy={projectAccess.can(P.projectsDeploy) ? (name) => onDeploy({ type: chrono ? "release" : "tag", name }) : undefined} canCheckout={writable} canReset={destructive}
            checkout={(ref) => checkout(ref, true)} reset={(ref) => history("reset", ref)} /> : <PendingBadge showLabel label={tabLabel(active)} />)}
          {active === "stash" && (mock ? <SourceStash entries={stash} writable={writable} chrono={chrono} onAction={applyStash}
            save={writable && changes.length ? () => run(async () => { saveStash(); await writes.refreshRepo(); }) : undefined} /> : <PendingBadge showLabel label={tabLabel(active)} />)}
          {active === "undo" && <SourceReflog path={runnerAccess.can(P.runnerVcsRead) ? path : undefined} canRestore={destructive} onRestore={(entry_id, detail) => {
            if (!path) return;
            ask(t("restore"), async () => {
              const result = await fetchClient.POST("/runners/{runner_id}/vcs/repos/{repo_id}/undo", { params: { path }, body: { entry_id } });
              if (!result.response.ok) throw result.error;
              await writes.refreshRepo();
            }, detail, true);
          }} />}
        </div>
      </>}
    </div>
    {form && <Dialog open onOpenChange={(open) => { if (!open) setForm(undefined); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t(form === "pr" ? "openPr" : form === "ref" ? chrono ? "createRelease" : "createTag" : "newBranch")}</DialogTitle></DialogHeader>
        <DialogBody>
          {form === "pr" ? <div className="grid gap-2">
            <label>{t("sourceBranch")}<Input className="mt-1" value={formRef} onChange={(event) => setFormRef(event.target.value)} /></label>
            <label>{t("targetBranch")}<Input className="mt-1" value={formBase} onChange={(event) => setFormBase(event.target.value)} /></label>
          </div> : formRef && <p className="font-mono wrap-anywhere">{formRef}</p>}
          {form === "ref" && <label>{t("description")}<Textarea className="mt-1" value={formBase} onChange={(event) => setFormBase(event.target.value)} /></label>}
          <label>{t(form === "pr" ? "title" : form === "ref" ? "refName" : "branch")}<Input autoFocus className="mt-1" value={formText} onChange={(event) => setFormText(event.target.value)} /></label>
        </DialogBody>
        <DialogFooter>
          <Button variant="default" type="button" disabled={!formText.trim() || (form === "pr" && (!formRef || !formBase || formRef === formBase))} onClick={submitCreate}>{t("confirm")}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>}
    {confirm && <ConfirmVersionAction title={confirm.label} detail={confirm.detail} destructive={confirm.destructive} pending={action.pending} onClose={() => setConfirm(undefined)}
      onConfirm={() => { setConfirm(undefined); run(confirm.run); }} />}
  </div>;
}
