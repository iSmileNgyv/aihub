import type { Schemas } from "@/lib/api/client";
import { db, nextId, pushEvent, REZERV_PROJECT_ID } from "./db";
import { homeScenario } from "./handlers-home";
import type { OpenApiHttp } from "./handlers-ext";
import { notFound, now, page, problem } from "./http-utils";
import { workspaceConflicts } from "./workspace-vcs";

const syncStates = new Map<string, Schemas["SyncState"]>();
const pullRequests = new Map<string, Schemas["PullRequest"][]>();
const pullRequestTasks = new Set<string>();

export function isSourceDemoTask(taskId: string) {
  return pullRequestTasks.has(taskId);
}

function project(id: string) { return db.projects.find((item) => item.id === id); }
function engine(id: string) { const item = project(id); return item?.engine ?? (item?.repo?.vcs === "chronovcs" ? "chronovcs" : "git"); }

function syncState(id: string) {
  const current = syncStates.get(id);
  if (current) return current;
  const branch = project(id)?.repo?.default_branch ?? "main";
  const seed: Schemas["SyncState"] = { status: "diverged", ahead: 2, behind: 2, branch };
  syncStates.set(id, seed);
  return seed;
}

export function startMockMerge(id: string, paths?: string[]) {
  const state = syncState(id);
  state.status = "conflicted";
  state.conflicts = paths?.length ? paths.map((path) => workspaceConflicts.find((file) => file.path === path) ?? { path, kind: "text" }) : structuredClone(workspaceConflicts);
}

export function rebaseMockBranch(id: string) {
  const state = syncState(id);
  Object.assign(state, { status: "ahead", behind: 0, conflicts: [], last_synced_at: now() });
}

export function abortMockMerge(id: string) {
  const state = syncState(id);
  state.conflicts = [];
  state.status = state.behind ? "diverged" : "in_sync";
}

function prs(id: string) {
  const current = pullRequests.get(id);
  if (current) return current;
  const generator = (number: number, fields: Schemas["PullRequest"]): Schemas["PullRequest"] => ({
    id: `${id}-pr-${number}`, number, project_id: id, engine: engine(id),
    target_branch: "main", state: "open", created_at: now(),
    allowed_merge_methods: engine(id) === "chronovcs" ? ["merge"] : ["merge", "squash", "rebase"], ...fields,
  });
  const taskId = `${id}-source-review`;
  pullRequestTasks.add(taskId);
  db.tasks.push({ id: taskId, project_id: id, agent_id: "agt_01JCODE", status: "waiting_input", created_at: now() });
  const items = [
    generator(14, {
      title: "Supplier status filter", description: "Adds All / Active / Pending / Blocked chips above the suppliers table and keeps the selected status in ?status=. Suppliers without a status are treated as Pending.",
      source_branch: "feat/supplier-filter", task_id: taskId, opened_automatically: true,
      opened_by: { type: "agent", id: "agt_01JCODE", name: "Claude Code" }, mergeable: false, conflicts: structuredClone(workspaceConflicts),
      checks: [{ name: "build", status: "passed", summary: "38 s" }, { name: "tests", status: "failed", summary: "14 passed · 1 failed" }],
    }),
    generator(13, { title: "Fix VAT rounding in invoices", source_branch: "fix/vat-rounding", mergeable: true, opened_by: { type: "agent", id: "agt_01JCODE", name: "Codex CLI" }, checks: [{ name: "tests", status: "passed" }] }),
    generator(12, { title: "Login page redesign", source_branch: "feat/login", state: "merged", merged_method: "merge" }),
  ];
  pullRequests.set(id, items);
  return items;
}

function findPr(id: string) {
  return [...pullRequests.values()].flat().find((pr) => pr.id === id);
}

export function sourceHandlers(http: OpenApiHttp) {
  return [
    http.get("/projects/{project_id}/sync", ({ params, response }) =>
      project(params.project_id) ? response(200).json(syncState(params.project_id)) : notFound("Layihə")),
    http.post("/projects/{project_id}/sync", async ({ params, request, response }) => {
      const id = params.project_id;
      if (!project(id)) return notFound("Layihə");
      const { action, branch } = await request.json();
      const state = syncState(id);
      if (branch) state.branch = branch;
      if (state.conflicts?.length) return problem(409, "Merge already in progress", "merge_in_progress");
      if (action === "push" && state.branch === "main" && !state.behind) {
        const chrono = engine(id) === "chronovcs";
        return problem(403, "Direct push rejected", chrono ? "release_mode" : "protected_branch",
          chrono ? "403 permission_denied · release mode is on" : "remote: protected branch update failed", [
            { href: "#new-branch", method: "GET" }, { href: "#pr", method: "GET" },
          ]);
      }
      if (action === "push" && state.behind) {
        return problem(409, "Push rejected", "non_fast_forward", engine(id) === "chronovcs" ? "409 non_fast_forward · currentHead 5d10" : "! [rejected] (fetch first)", [
          { href: "#pull", method: "POST" },
          ...(engine(id) === "git" ? [{ href: "#rebase", method: "POST" }] : []),
          { href: "#history", method: "GET" },
        ]);
      }
      if (action === "pull" && state.behind) startMockMerge(id);
      if (action === "push") Object.assign(state, { ahead: 0, status: "in_sync" });
      state.last_synced_at = now();
      return response(202).json(state);
    }),
    http.post("/projects/{project_id}/sync/resolve", async ({ params, request, response }) => {
      const id = params.project_id;
      const state = syncState(id);
      const { resolutions } = await request.json();
      if (!state.conflicts?.length) return problem(409, "No active merge", "merge_inactive");
      const resolved = new Set(resolutions.map(({ path }) => path));
      state.conflicts = state.conflicts.filter(({ path }) => !path || !resolved.has(path));
      if (!state.conflicts.length) {
        Object.assign(state, { status: "ahead", behind: 0, last_synced_at: now() });
        for (const pr of prs(id)) {
          if (pr.state !== "open" || !pr.conflicts?.length) continue;
          if (pr.conflicts.every(({ path }) => path && resolved.has(path))) {
            pr.conflicts = [];
            pr.mergeable = !pr.checks?.some((check) => check.status === "failed");
          }
        }
      }
      return response(200).json(state);
    }),
    http.get("/projects/{project_id}/pull-requests", ({ params, query, response }) => {
      if (!project(params.project_id)) return notFound("Layihə");
      const state = query.get("state");
      if (state === "open" && homeScenario() === "suggestions" && params.project_id !== REZERV_PROJECT_ID) {
        return response(200).json({ items: [] });
      }
      return response(200).json(page(prs(params.project_id).filter((pr) => !state || pr.state === state), query.get("cursor"), query.get("limit")));
    }),
    http.post("/projects/{project_id}/pull-requests", async ({ params, request, response }) => {
      const item = project(params.project_id);
      if (!item) return notFound("Layihə");
      const input = await request.json();
      const list = prs(params.project_id);
      const existing = list.find((pr) => pr.state === "open" && pr.source_branch === input.source_branch && pr.target_branch === (input.target_branch ?? "main"));
      if (existing) return response(201).json(existing);
      const pr: Schemas["PullRequest"] = {
        ...input, title: input.title || input.source_branch, target_branch: input.target_branch ?? item.repo?.default_branch ?? "main",
        id: nextId("pr"), number: Math.max(0, ...list.map((entry) => entry.number ?? 0)) + 1, project_id: params.project_id,
        engine: engine(params.project_id), state: "open", mergeable: true, created_at: now(),
        allowed_merge_methods: engine(params.project_id) === "chronovcs" ? ["merge"] : ["merge", "squash", "rebase"],
      };
      list.unshift(pr);
      return response(201).json(pr);
    }),
    http.get("/pull-requests/{pr_id}", ({ params, response }) => {
      const pr = findPr(params.pr_id);
      return pr ? response(200).json(pr) : notFound("Pull request");
    }),
    http.post("/pull-requests/{pr_id}/merge", async ({ params, request, response }) => {
      const pr = findPr(params.pr_id);
      if (!pr) return notFound("Pull request");
      const { method } = await request.json();
      if (!pr.allowed_merge_methods?.includes(method)) return problem(422, "Unsupported merge method", "validation_failed");
      if (pr.state !== "open" || !pr.mergeable || pr.conflicts?.length) return problem(409, "Merge blocked", "merge_blocked");
      Object.assign(pr, { state: "merged", merged_method: method, merged_at: now() });
      return response(200).json(pr);
    }),
    http.post("/pull-requests/{pr_id}/request-changes", async ({ params, request, response }) => {
      const pr = findPr(params.pr_id);
      if (!pr) return notFound("Pull request");
      if (pr.state !== "open" || !pr.task_id) return problem(409, "No active agent review", "review_inactive");
      const { comment } = await request.json();
      pr.changes_requested = true;
      pr.mergeable = false;
      const task = db.tasks.find(({ id }) => id === pr.task_id);
      if (task) task.status = "running";
      pushEvent(pr.task_id, { kind: "status", actor: "system", data: { status: "running" } });
      pushEvent(pr.task_id, { kind: "log", actor: "system", data: { stream: "stdout", line: comment } });
      return response(200).json(pr);
    }),
    http.post("/pull-requests/{pr_id}/close", ({ params, response }) => {
      const pr = findPr(params.pr_id);
      if (!pr) return notFound("Pull request");
      pr.state = "closed";
      return response(200).json(pr);
    }),
  ];
}
