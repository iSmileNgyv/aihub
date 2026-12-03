import type { Schemas } from "@/lib/api/client";
import { db, ME_ID, nextId } from "./db";
import type { OpenApiHttp } from "./handlers-ext";
import { notFound, now, page, problem } from "./http-utils";

import { mockProjectAllocations } from "./code-demo";
import { workspaceChanges, workspaceCommits, workspaceDiffs } from "./workspace-vcs";

const root = "/var/www/app";
const modified = "2026-11-25T04:12:00Z";
const configuration = "server {\n    listen 443 ssl;\n    server_name api.lifehub.az;\n\n    location / {\n        proxy_pass http://127.0.0.1:8080;\n    }\n}\n";
const composeText = "services:\n  api:\n    image: ghcr.io/aihub/api:v1.8.2\n    ports: [\"8080:8080\"]\n  worker:\n    image: ghcr.io/aihub/worker:v1.8.2\n";
const folder = (path: string): Schemas["FsEntry"] => ({ path, name: path.split("/").at(-1), kind: "dir", mode: "0755", owner: "root", modified_at: modified });
const file = (path: string, content: Blob, mode = "0644"): Schemas["FsEntry"] => ({
  path, name: path.split("/").at(-1), kind: "file", size: content.size, mode, owner: "root", modified_at: modified, mime: content.type,
});
const textFile = (value: string, type = "text/plain") => new Blob([value], { type });
const containerSeed: Schemas["DockerContainer"][] = [
  { id: "ctr_api", name: "lifehub-api", image: "ghcr.io/aihub/api:v1.8.2", state: "running", status: "14 gün 2 saat", ports: ["8080:8080"], compose_project: "lifehub" },
  { id: "ctr_worker", name: "lifehub-worker", image: "ghcr.io/aihub/worker:v1.8.2", state: "restarting", status: "12 s", ports: [], compose_project: "lifehub" },
  { id: "ctr_seed", name: "lifehub-seed", image: "postgres:16-alpine", state: "exited", ports: [], compose_project: "lifehub" },
];
const commitSeed: Schemas["VcsCommit"][] = [
  { id: "a3f9c14f841234", short_id: "a3f9c1", message: "feat: OAuth2 token refresh queue", author: "Kod Agenti", deployed: true, committed_at: "2026-11-25T03:00:00Z", parents: ["9d4e2082421a25"] },
  { id: "9d4e2082421a25", short_id: "9d4e20", message: "Merge PR #81: Qəbz PDF şablonu", author: "Elçin", committed_at: "2026-11-24T13:00:00Z", parents: ["4b12f819201a67"] },
  { id: "4b12f819201a67", short_id: "4b12f8", message: "fix: iiko anbar sinxronizasiya gecikməsi", author: "Murad", committed_at: "2026-11-22T10:00:00Z" },
];

const versionDiff: Schemas["FileDiff"][] = [
  { path: "src/auth/refresh.ts", hunks: [{ old_start: 0, old_lines: 0, new_start: 1, new_lines: 4, lines: [
    { op: "add", text: "export function createSessionClient() {" }, { op: "add", text: "  const queue: Promise<string>[] = [];" },
    { op: "add", text: "  return { queue };" }, { op: "add", text: "}" },
  ] }] },
  { path: "src/app.tsx", hunks: [{ old_start: 14, old_lines: 3, new_start: 14, new_lines: 3, lines: [
    { op: "del", text: "const token = localStorage.getItem('access_token');" },
    { op: "del", text: "if (!token) throw new Error('Unauthorized');" },
    { op: "add", text: "const client = createSessionClient({" }, { op: "add", text: "  autoRefresh: true, retryOn401: 1," },
    { op: "context", text: "});" },
  ] }] },
];

type ServerState = ReturnType<typeof seedRunner>;
const states = new Map<string, ServerState>();

function seedRunner(runnerId: string) {
  const contents = new Map<string, Blob>([
    [`${root}/nginx.conf`, textFile(configuration)], [`${root}/docker-compose.yml`, textFile(composeText, "text/yaml")],
    [`${root}/.env.production`, textFile("APP_ENV=production\n")], [`${root}/logs/app.log`, textFile("[08:55:01] Tətbiq hazırdır.\n")],
  ]);
  const entries = new Map<string, Schemas["FsEntry"]>();
  for (const path of ["/var", "/var/www", root, `${root}/dist`, `${root}/logs`]) entries.set(path, folder(path));
  for (const [path, blob] of contents) entries.set(path, file(path, blob, path.includes(".env") ? "0600" : "0644"));
  const repos: Schemas["VcsRepo"][] = [
    { id: "repo_api", path: `${root}/lifehub-api`, provider: "chronovcs", branch: "main", head: commitSeed[0].id, dirty: true, ahead: 0, behind: 0 },
    { id: "repo_web", path: `${root}/lifehub-web`, provider: "git", branch: "main", head: commitSeed[1].id, dirty: false, ahead: 0, behind: 0 },
  ];
  const demoProjects = db.projects.filter((item) => item.repo?.url &&
    (item.runtime?.server_id ?? item.profile?.runner_id ??
      mockProjectAllocations[item.id ?? ""]?.runnerId) === runnerId);
  for (const project of demoProjects) {
    repos.push({ id: project.id, path: `${root}/${project.name}`, provider: project.engine ?? (project.repo?.vcs === "chronovcs" ? "chronovcs" : "git"),
      remote_url: project.repo?.url, branch: project.repo?.default_branch ?? "main", head: "c9e1", dirty: true, ahead: 2, behind: 2 });
  }
  const branches: Schemas["VcsBranch"][] = [{ name: "main", head: commitSeed[0].id, current: true }, { name: "feat/oauth-refresh", head: commitSeed[0].id, current: false }];
  const changed: Schemas["ChangedFile"][] = [
    { path: "src/auth/refresh.ts", change: "added", additions: 14, deletions: 0 },
    { path: "src/app.tsx", change: "modified", additions: 4, deletions: 4 },
    { path: "tests/checkout.e2e.ts", change: "modified", additions: 8, deletions: 0 },
  ];
  return {
    entries, contents, containers: structuredClone(containerSeed), repos,
    histories: new Map(repos.map((repo) => {
      const demo = !!repo.remote_url;
      const demoBranches: Schemas["VcsBranch"][] = [
        { name: repo.branch, head: "c9e1", current: true, ahead: 2, behind: 2 },
        ...(repo.branch === "main" ? [] : [{ name: "main", head: "5d10" }]),
        { name: "fix/vat-rounding", head: "5d10", ahead: 1 }, { name: "feat/invoice-pdf", head: "7a2f", ahead: 3, behind: 1 },
        { name: "origin/feat/orders-status", head: "a41c", remote: true },
      ];
      return [repo.id, {
        branches: structuredClone(demo ? demoBranches : branches), commits: structuredClone(demo ? workspaceCommits : commitSeed),
        changed: repo.dirty ? structuredClone(demo ? workspaceChanges : changed) : [],
        commitFiles: new Map<string, Schemas["FileDiff"][]>(),
        commitKeys: new Map<string, Schemas["VcsCommit"]>(),
        reflog: demo ? [{ id: "reflog-demo", action: "reset", from: "7a2f", to: "5d10", message: "Reset main after the supplier table update", actor: "Claude Code", at: modified, undoable: true }] as Schemas["VcsReflogEntry"][] : [],
      }];
    })),
  };
}

function state(id: string) {
  if (!db.runners.some((runner) => runner.id === id)) return undefined;
  let current = states.get(id);
  if (!current) { current = seedRunner(id); states.set(id, current); }
  return current;
}

export function mockWorkingTree(runnerId: string, repoId: string) {
  return state(runnerId)?.histories.get(repoId);
}

export function createMockBranchAt(runnerId: string, repoId: string, name: string, head: string) {
  const runner = state(runnerId);
  const repo = runner?.repos.find(({ id }) => id === repoId);
  const history = runner?.histories.get(repoId);
  if (!repo || !history || !history.commits.some(({ id }) => id === head)) return false;
  if (history.branches.some((branch) => branch.name === name)) return false;
  history.branches.push({ name, head });
  return true;
}

export function mockCommitOperation(runnerId: string, repoId: string, id: string, operation: "reset" | "revert" | "cherryPick") {
  const runner = state(runnerId);
  const history = runner?.histories.get(repoId);
  const repo = runner?.repos.find((item) => item.id === repoId);
  const commit = history?.commits.find((entry) => entry.id === id);
  if (!history || !repo || !commit) throw new Error("Commit unavailable");
  const previous = repo.head;
  if (operation === "reset") {
    repo.head = id;
    history.commits = [commit, ...history.commits.filter((entry) => entry !== commit)];
  } else {
    repo.head = nextId("rev");
    history.commits.unshift({ ...commit, id: repo.head, parents: previous ? [previous] : [], committed_at: now(),
      message: operation === "revert" ? `Revert "${commit.message}"` : commit.message });
  }
  const branch = history.branches.find(({ current }) => current);
  if (branch) branch.head = repo.head;
  history.reflog.unshift({ id: nextId("ref"), action: operation, from: previous, to: repo.head, message: commit.message, at: now(), undoable: !!previous });
}

function parent(path: string) { return path.slice(0, path.lastIndexOf("/")) || "/"; }
function sizeInfo(id: string): Schemas["DockerStats"] {
  const worker = id === "ctr_worker";
  return { cpu_percent: worker ? 38 : 14.2, mem_bytes: (worker ? 840 : 512) * 1024 ** 2, mem_limit_bytes: 2 * 1024 ** 3, pids: worker ? 8 : 13, at: now() };
}

function compose(status: ServerState): Schemas["DockerComposeProject"] {
  return { name: "lifehub", working_dir: root, status: status.containers.every((container) => container.state === "running") ? "running" : "partial",
    services: status.containers.map((container) => ({ name: container.name, state: container.state, container_id: container.id })),
  };
}

const projectContainers: Record<string, { id: string; state: string }[]> = {};
const mockProjectContainers = (projectId: string): Schemas["ProjectContainer"][] => ([
  { id: "a1b2c3d4e5f6a7b8", name: `aihub-${projectId.toLowerCase()}-web-1`, image: "nginx:1.27-alpine", state: "running", status: "Up 3 hours (healthy)", health: "healthy", service: "web", ports: ["127.0.0.1:8080->80/tcp"], links: [{ port: 8080, container_port: 80, url: "https://prj-mock--8080.preview.iso.com.az/" }], running_for: "3 hours ago", exit_code: null, cpu_percent: 0.4, mem_bytes: 18_000_000, mem_limit_bytes: 1_000_000_000 },
  { id: "b2c3d4e5f6a7b8c9", name: `aihub-${projectId.toLowerCase()}-mysql-1`, image: "mariadb:10.5", state: "running", status: "Up 3 hours", health: null, service: "mysql", ports: ["3306/tcp"], links: [], running_for: "3 hours ago", exit_code: null, cpu_percent: 1.2, mem_bytes: 210_000_000, mem_limit_bytes: 1_000_000_000 },
] satisfies Schemas["ProjectContainer"][]).map((row) => ({ ...row, state: projectContainers[projectId]?.find((entry) => entry.id === row.id)?.state ?? row.state }));

export function serverHandlers(http: OpenApiHttp) {
  return [
    http.get("/projects/{project_id}/containers", ({ params, response }) => {
      if (!db.projects.some((project) => project.id === params.project_id)) return notFound("Layihə");
      const containers = mockProjectContainers(params.project_id);
      return response(200).json({ project_id: params.project_id, compose_project: `aihub-${params.project_id.toLowerCase()}`, containers, total_mem_bytes: containers.reduce((sum, row) => sum + (row.mem_bytes ?? 0), 0) });
    }),
    http.post("/projects/{project_id}/containers/{container_id}/actions", async ({ params, request, response }) => {
      const body = await request.json();
      const rows = projectContainers[params.project_id] ??= [];
      const state = body.action === "stop" ? "exited" : "running";
      const known = rows.find((row) => row.id === params.container_id);
      if (known) known.state = state; else rows.push({ id: params.container_id, state });
      const row = mockProjectContainers(params.project_id).find((entry) => entry.id === params.container_id) ?? mockProjectContainers(params.project_id)[0];
      return response(200).json({ ...row, state });
    }),
    http.post("/projects/{project_id}/containers/{container_id}/exec", async ({ request, response }) => {
      const body = await request.json();
      return response(200).json({ exit_code: 0, stdout: { text: `ran: ${body.command}\n`, truncated: false }, stderr: { text: "", truncated: false } });
    }),
    http.post("/projects/{project_id}/containers/ports/{port}/access", ({ params, response }) =>
      response(200).json({ state: "ready", url: `https://prj-mock--${params.port}.preview.iso.com.az/`, entry_url: "/mock/checkout.html", message: null })),

    http.get("/runners/{runner_id}/files", ({ params, query, response }) => {
      const data = state(params.runner_id);
      const path = query.get("path");
      if (!data || !path || (path !== "/" && data.entries.get(path)?.kind !== "dir")) return notFound("Qovluq");
      return response(200).json({ path, entries: [...data.entries.values()].filter((entry) => entry.path && parent(entry.path) === path && (query.get("hidden") === "true" || !entry.name?.startsWith("."))), next_cursor: null });
    }),
    http.get("/runners/{runner_id}/files/content", ({ params, query, response }) => {
      const data = state(params.runner_id);
      const path = query.get("path") ?? "";
      const blob = data?.contents.get(path);
      if (!blob) return notFound("Fayl");
      return response.untyped(new Response(blob, { headers: { ETag: data?.entries.get(path)?.sha256 ?? "" } }));
    }),
    http.put("/runners/{runner_id}/files/content", async ({ params, query, request, response }) => {
      const data = state(params.runner_id);
      const path = query.get("path") ?? "";
      if (!data || !path || (parent(path) !== "/" && !data.entries.has(parent(path)))) return notFound("Qovluq");
      const entry = data.entries.get(path);
      if (entry?.kind === "dir") return problem(409, "Bu adda qovluq var", "file_conflict");
      if (request.headers.get("If-Match") && request.headers.get("If-Match") !== entry?.sha256) return problem(409, "Fayl dəyişdirilib", "stale_file");
      const blob = await request.blob();
      const sha256 = Array.from(new Uint8Array(await crypto.subtle.digest("SHA-256", await blob.arrayBuffer())), (byte) => byte.toString(16).padStart(2, "0")).join("");
      const result = { ...file(path, blob, entry?.mode), sha256, modified_at: now() };
      data.contents.set(path, blob);
      data.entries.set(path, result);
      return response(200).json(result);
    }),
    http.post("/runners/{runner_id}/files/mkdir", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      if (!data) return notFound("Server");
      const { path } = await request.json();
      if (data.entries.has(path)) return problem(409, "Bu adda fayl və ya qovluq var", "file_conflict");
      const result = { ...folder(path), modified_at: now() };
      data.entries.set(path, result);
      return response(201).json(result);
    }),
    http.post("/runners/{runner_id}/files/rename", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const { from, to } = await request.json();
      const entry = data?.entries.get(from);
      if (!data || !entry) return notFound("Fayl");
      if (data.entries.has(to)) return problem(409, "Bu adda fayl və ya qovluq var", "file_conflict");
      const renamed = { ...entry, path: to, name: to.split("/").at(-1), modified_at: now() };
      data.entries.delete(from);
      data.entries.set(to, renamed);
      const blob = data.contents.get(from);
      if (blob) { data.contents.delete(from); data.contents.set(to, blob); }
      return response(200).json(renamed);
    }),
    http.post("/runners/{runner_id}/files/chmod", async ({ params, request, response }) => {
      const { path, mode } = await request.json();
      const entry = state(params.runner_id)?.entries.get(path);
      if (!entry) return notFound("Fayl");
      if (!/^[0-7]{3,4}$/.test(mode)) return problem(422, "İcazə kodu düzgün deyil", "invalid_mode");
      entry.mode = mode;
      return response(200).json(entry);
    }),
    http.post("/runners/{runner_id}/files/upload", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const { path, blob_id, overwrite, mode } = await request.json();
      const blob = db.blobContents[blob_id];
      if (!data || !blob) return notFound("Fayl");
      if (!overwrite && data.entries.has(path)) return problem(409, "Bu adda fayl mövcuddur", "file_conflict");
      const result = { ...file(path, blob, mode), modified_at: now() };
      data.contents.set(path, blob);
      data.entries.set(path, result);
      return response(201).json(result);
    }),
    http.get("/runners/{runner_id}/docker/containers", ({ params, query, response }) => {
      const data = state(params.runner_id);
      if (!data) return notFound("Server");
      return response(200).json(data.containers.filter((entry) => (query.get("all") === "true" || entry.state === "running") && (!query.get("compose_project") || query.get("compose_project") === entry.compose_project)));
    }),
    http.post("/runners/{runner_id}/docker/containers/{container_id}/actions", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const entry = data?.containers.find((container) => container.id === params.container_id);
      if (!data || !entry) return notFound("Konteyner");
      const { action } = await request.json();
      if (action === "remove") {
        if (entry.state === "running" || entry.state === "restarting") return problem(409, "Konteyneri əvvəlcə dayandırın", "container_running");
        data.containers.splice(data.containers.indexOf(entry), 1);
        return response(200).json(entry);
      }
      entry.state = action === "stop" ? "exited" : "running";
      entry.status = action === "stop" ? "Dayandırılıb" : "İndi başladı";
      return response(200).json(entry);
    }),
    http.get("/runners/{runner_id}/docker/containers/{container_id}/logs", ({ params, response }) => {
      const entry = state(params.runner_id)?.containers.find((container) => container.id === params.container_id);
      if (!entry) return notFound("Konteyner");
      const output = `[08:55:01] INFO ${entry.name} işə düşdü\n[08:55:14] INFO POST /api/v1/invoices/parse 200 (184ms)\n[08:55:19] INFO Redis bağlantısı hazırdır (4/16)\n`;
      return response.untyped(new Response(output, { headers: { "Content-Type": "text/plain" } }));
    }),
    http.get("/runners/{runner_id}/docker/containers/{container_id}/stats", ({ params, response }) => {
      const entry = state(params.runner_id)?.containers.find((container) => container.id === params.container_id);
      return entry ? response(200).json(sizeInfo(params.container_id)) : notFound("Konteyner");
    }),
    http.post("/runners/{runner_id}/docker/containers/{container_id}/exec", async ({ params, request, response }) => {
      const entry = state(params.runner_id)?.containers.find((container) => container.id === params.container_id);
      if (!entry) return notFound("Konteyner");
      if (entry.state !== "running") return problem(409, "Konteyner işləmir", "container_not_running");
      const body = await request.json();
      const session: Schemas["TerminalSession"] = { id: nextId("trm"), runner_id: params.runner_id, cols: body?.cols ?? 120, rows: body?.rows ?? 30, status: "open", hub: "/hubs/terminal", opened_by: ME_ID, created_at: now() };
      db.terminals.push(session);
      return response(201).json(session);
    }),
    http.get("/runners/{runner_id}/docker/images", ({ params, response }) => {
      const data = state(params.runner_id);
      if (!data) return notFound("Server");
      return response(200).json(data.containers.map((entry, index) => ({ id: `img_${index + 1}`, tags: entry.image ? [entry.image] : [], size: (145 - index * 18) * 1024 ** 2, in_use: true, created_at: modified })));
    }),
    http.get("/runners/{runner_id}/docker/volumes", ({ params, response }) => state(params.runner_id) ? response(200).json([
      { name: "lifehub_pgdata", driver: "local", mountpoint: "/var/lib/docker/volumes/lifehub_pgdata/_data", size: 3 * 1024 ** 3, in_use_by: ["lifehub-api"] },
    ]) : notFound("Server")),
    http.get("/runners/{runner_id}/docker/networks", ({ params, response }) => state(params.runner_id) ? response(200).json([
      { id: "net_lifehub", name: "lifehub_default", driver: "bridge", subnet: "172.19.0.0/16", containers: ["lifehub-api", "lifehub-worker"] },
    ]) : notFound("Server")),
    http.get("/runners/{runner_id}/docker/compose", ({ params, response }) => {
      const data = state(params.runner_id);
      return data ? response(200).json([compose(data)]) : notFound("Server");
    }),
    http.post("/runners/{runner_id}/docker/compose/{project_name}/actions", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      if (!data || params.project_name !== "lifehub") return notFound("Compose layihəsi");
      const { action, services } = await request.json();
      const selected = data.containers.filter((entry) => !services?.length || services.includes(entry.name ?? ""));
      if (action === "down") {
        data.containers = data.containers.filter((entry) => !selected.includes(entry));
        return response(200).json(compose(data));
      }
      for (const entry of selected) { entry.state = action === "stop" ? "exited" : "running"; entry.status = action === "stop" ? "Dayandırılıb" : "İndi başladı"; }
      return response(200).json(compose(data));
    }),
    http.get("/runners/{runner_id}/vcs/repos", ({ params, response }) => {
      const data = state(params.runner_id);
      return data ? response(200).json(data.repos) : notFound("Server");
    }),
    http.get("/runners/{runner_id}/vcs/repos/{repo_id}/branches", ({ params, response }) => {
      const history = state(params.runner_id)?.histories.get(params.repo_id);
      return history ? response(200).json(history.branches) : notFound("Repozitori");
    }),
    http.get("/runners/{runner_id}/vcs/repos/{repo_id}/commits", ({ params, query, response }) => {
      const history = state(params.runner_id)?.histories.get(params.repo_id);
      if (!history) return notFound("Repozitori");
      const branch = history.branches.find((entry) => entry.name === query.get("branch"));
      const start = branch ? Math.max(0, history.commits.findIndex((entry) => entry.id === branch.head)) : 0;
      return response(200).json(page(history.commits.slice(start), query.get("cursor"), query.get("limit")));
    }),
    http.post("/runners/{runner_id}/vcs/repos/{repo_id}/commits", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const history = data?.histories.get(params.repo_id);
      const repo = data?.repos.find((entry) => entry.id === params.repo_id);
      if (!history || !repo) return notFound("Repozitori");
      const key = request.headers.get("Idempotency-Key");
      const saved = key && history.commitKeys.get(key);
      if (saved) return response(201).json(saved);
      const { message, paths } = await request.json();
      const files = history.changed.filter(({ path }) => !paths || (path && paths.includes(path)));
      if (!files.length) return problem(409, "Commit üçün dəyişiklik yoxdur", "clean_worktree");
      const previous = repo.head;
      const commit: Schemas["VcsCommit"] = { id: nextId("rev"), message, author: db.me.name, committed_at: now(), parents: repo.head ? [repo.head] : [] };
      history.commits.unshift(commit);
      history.commitFiles.set(commit.id!, (repo.remote_url ? workspaceDiffs : versionDiff).filter(({ path }) => files.some((file) => file.path === path)));
      if (key) history.commitKeys.set(key, commit);
      history.changed = history.changed.filter((file) => !files.includes(file));
      const branch = history.branches.find((entry) => entry.current);
      if (branch) branch.head = commit.id;
      Object.assign(repo, { head: commit.id, dirty: !!history.changed.length });
      history.reflog.unshift({ id: nextId("ref"), action: "commit", from: previous, to: commit.id, message, actor: db.me.name, at: now(), undoable: !!previous });
      return response(201).json(commit);
    }),
    http.get("/runners/{runner_id}/vcs/repos/{repo_id}/commits/{commit}", ({ params, response }) => {
      const history = state(params.runner_id)?.histories.get(params.repo_id);
      const selected = history?.commits.find((entry) => entry.id === params.commit);
      if (!selected) return notFound("Commit");
      const files = history?.commitFiles.get(params.commit) ?? (params.repo_id.startsWith("prj_") ?
        workspaceDiffs.filter((_, index) => index % 2 === (selected.id === "c9e1" ? 1 : 0)) : versionDiff);
      return response(200).json({ commit: selected, files });
    }),
    http.get("/runners/{runner_id}/vcs/repos/{repo_id}/status", ({ params, response }) => {
      const data = state(params.runner_id);
      const history = data?.histories.get(params.repo_id);
      const repo = data?.repos.find((entry) => entry.id === params.repo_id);
      return history && repo ? response(200).json({ branch: repo.branch, head: repo.head, changed: history.changed, ahead: repo.ahead, behind: repo.behind }) : notFound("Repozitori");
    }),
    http.get("/runners/{runner_id}/vcs/repos/{repo_id}/reflog", ({ params, query, response }) => {
      const history = state(params.runner_id)?.histories.get(params.repo_id);
      return history ? response(200).json(page(history.reflog, query.get("cursor"), query.get("limit"))) : notFound("Repozitori");
    }),
    http.post("/runners/{runner_id}/vcs/repos/{repo_id}/undo", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const history = data?.histories.get(params.repo_id);
      const repo = data?.repos.find(({ id }) => id === params.repo_id);
      const { entry_id } = await request.json();
      const entry = history?.reflog.find(({ id }) => id === entry_id);
      if (!history || !repo || !entry?.undoable || !entry.from) return notFound("Reflog");
      const previous = repo.head;
      repo.head = entry.from;
      const branch = history.branches.find(({ current }) => current);
      if (branch) branch.head = repo.head;
      entry.undoable = false;
      history.reflog.unshift({ id: nextId("ref"), action: "undo", from: previous, to: repo.head, message: entry.message, actor: db.me.name, at: now() });
      return response(200).json({ branch: repo.branch, head: repo.head, changed: history.changed });
    }),
    http.post("/runners/{runner_id}/vcs/repos/{repo_id}/pull", ({ params, response }) => {
      const repo = state(params.runner_id)?.repos.find((entry) => entry.id === params.repo_id);
      return repo ? response(200).json({ status: "up_to_date", commit: repo.head }) : notFound("Repozitori");
    }),
    http.post("/runners/{runner_id}/vcs/repos/{repo_id}/rollback", async ({ params, request }) => {
      const history = state(params.runner_id)?.histories.get(params.repo_id);
      const { commit, mode } = await request.json();
      if (!history?.commits.some(({ id }) => id === commit)) return notFound("Commit");
      mockCommitOperation(params.runner_id, params.repo_id, commit, mode === "reset" ? "reset" : "revert");
      return new Response(null, { status: 204 });
    }),
    http.post("/runners/{runner_id}/vcs/repos/{repo_id}/checkout", async ({ params, request, response }) => {
      const data = state(params.runner_id);
      const history = data?.histories.get(params.repo_id);
      const repo = data?.repos.find((entry) => entry.id === params.repo_id);
      if (!history || !repo) return notFound("Repozitori");
      const input = await request.json();
      if (!input.create && history.changed.length) return problem(409, "Checkout blocked", "dirty_checkout", "error: checkout would overwrite local changes", [
        { href: "#stash-switch", method: "POST" }, { href: "#changes", method: "GET" },
      ]);
      let branch = history.branches.find((entry) => entry.name === input.ref);
      if (input.create && branch) return problem(409, "Bu adda branch mövcuddur", "branch_exists");
      if (input.create) { branch = { name: input.ref, head: repo.head }; history.branches.push(branch); }
      const detached = !branch && history.commits.find((entry) => entry.id === input.ref);
      if (!branch && !detached) return notFound("Branch");
      for (const entry of history.branches) entry.current = entry === branch;
      const head = branch?.head ?? (detached || undefined)?.id;
      history.reflog.unshift({ id: nextId("ref"), action: "checkout", from: repo.head, to: head, message: input.ref, actor: db.me.name, at: now(), undoable: !!repo.head });
      Object.assign(repo, { branch: branch?.name ?? "", head });
      return response(200).json({ branch: repo.branch, head: repo.head, changed: history.changed });
    }),
  ];
}

db.terminals.push({
  id: "trm_01JDEMO", runner_id: db.runners[0]?.id, status: "open", cols: 120, rows: 30, opened_by: ME_ID, hub: "/hubs/terminal", created_at: modified,
});
