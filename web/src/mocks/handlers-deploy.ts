import type { Schemas } from "@/lib/api/client";
import { db, nextId, pushEvent } from "./db";
import { MENU_PROJECT_ID } from "./code-demo";
import type { OpenApiHttp } from "./handlers-ext";
import { mockSourceRefs } from "./workspace-vcs";
import { later, notFound, now, page, problem } from "./http-utils";

const states = new Map<string, ReturnType<typeof seed>>();
const emptyPluginProject = () => typeof window !== "undefined" && window.localStorage.getItem("aihub_mock_deploy") === "empty_plugin";
const steps = ["checkout", "install", "build", "migrate", "health_check", "switch_traffic"];
const logs = ["Snapshot checked out", "Dependencies installed", "Build complete", "Migrations applied", "Health endpoint returned 200", "Traffic switched"];

function seed(id: string) {
  const project = db.projects.find((entry) => entry.id === id);
  const environments: Schemas["Environment"][] = [
    { id: "staging", kind: "staging", name: "staging", server_id: "run_01JBISTROSTG", url: "https://staging.example.test", current_deployment_id: "v58", default_source: { type: "branch", name: "main" } },
    { id: "production", kind: "production", name: "production", server_id: "run_01JBISTROPROD", url: "https://production.example.test", current_deployment_id: "v42", protected: true, default_source: { type: "branch", name: "main" } },
  ];
  function historicalStep(version: string, name: string, index: number, status: Schemas["DeployStep"]["status"]) {
    const logId = `${id}-${version}-${name}`;
    if (status !== "skipped") db.blobContents[logId] = new Blob([status === "failed" ? "Health check failed" : logs[index]], { type: "text/plain" });
    return { name, status, log_blob_id: status === "skipped" ? null : logId };
  }
  const seeded = project?.repo && !emptyPluginProject();
  const deployment = (version: string, env: Schemas["Environment"], status: Schemas["Deployment"]["status"], date: string): Schemas["Deployment"] => ({
    id: version, project_id: id, environment_id: env.id, status, kind: "production", url: env.url, source: env.default_source,
    commit: "5d10", triggered_by: "Claude Code", created_at: date, finished_at: date.replace(":00Z", ":38Z"),
    steps: steps.map((name, index) => historicalStep(version, name, index, "succeeded")),
  });
  return { environments: seeded ? environments : [], deployments: seeded ? [
    deployment("v58", environments[0], "live", "2026-11-26T05:40:00Z"),
    deployment("v42", environments[1], "live", "2026-11-24T14:05:00Z"),
    { ...deployment("v57", environments[0], "failed", "2026-11-24T11:12:00Z"), error: "Health check failed",
      steps: steps.map((name, index) => historicalStep("v57", name, index, index < 4 ? "succeeded" : index === 4 ? "failed" : "skipped")) } satisfies Schemas["Deployment"],
    deployment("v41", environments[1], "superseded", "2026-11-20T07:30:00Z"),
  ] : [], keys: new Map<string, Schemas["Deployment"]>(), version: 58 };
}

function state(id: string) {
  if (!db.projects.some((project) => project.id === id)) return;
  let item = states.get(id);
  if (!item) { item = seed(id); states.set(id, item); }
  return item;
}

function checks(input: Schemas["DeployRequest"]): Schemas["DeployCheck"][] {
  const failing = input.source?.name.startsWith("feat/");
  return [
    { name: "build", status: "passed", message: "38 s" },
    { name: "tests", status: failing ? "failed" : "passed", blocking: failing && input.environment_id === "production", message: failing ? "14 passed · 1 failed" : "15 passed" },
    { name: "migrations", status: "warning", message: "supplier_status" },
    { name: "secrets", status: "passed", message: "9/9" },
  ];
}

function sourceCommit(id: string, source?: Schemas["DeploySource"]) {
  if (source?.type === "release" || source?.type === "tag") return mockSourceRefs(id).find(({ name }) => name === source.name)?.commit;
  if (source?.type === "commit") return source.name;
  return source?.name === "main" ? "5d10" : "c9e1";
}

function launch(id: string, data: ReturnType<typeof seed>, env: Schemas["Environment"], input: Schemas["DeployRequest"], rollback?: Schemas["Deployment"]) {
  const taskId = nextId("deploy-task");
  const checkResults = checks(input);
  const item: Schemas["Deployment"] = {
    id: `v${++data.version}`, project_id: id, kind: input.kind, environment_id: env.id,
    status: "queued", source: input.source, ref: input.source?.name ?? input.ref, commit: rollback?.commit ?? sourceCommit(id, input.source),
    task_id: taskId, url: env.url, triggered_by: db.me.name, created_at: now(), checks: checkResults, rollback_of: rollback?.id,
    steps: steps.map((name) => ({ name, status: "pending" })),
  };
  data.deployments.unshift(item);
  const task: Schemas["Task"] = { id: taskId, status: "running", created_at: now() };
  db.tasks.push(task);
  pushEvent(taskId, { kind: "status", actor: "system", data: { status: "running" } });
  let index = 0;
  function advance() {
    if (item.status === "stopped") return;
    const previous = item.steps?.[index - 1];
    if (previous) {
      const logId = `${id}-${item.id}-${previous.name}`;
      db.blobContents[logId] = new Blob([logs[index - 1]], { type: "text/plain" });
      Object.assign(previous, { status: "succeeded", finished_at: now(), log_blob_id: logId });
      pushEvent(taskId, { kind: "log", actor: "system", data: { stream: "stdout", line: logs[index - 1] } });
    }
    const current = item.steps?.[index];
    if (current) {
      item.status = index < 3 ? "building" : "deploying";
      Object.assign(current, { status: "running", started_at: now() });
      index += 1;
      later(650, advance);
      return;
    }
    const live = data.deployments.find(({ id }) => id === env.current_deployment_id);
    if (live) live.status = rollback ? "rolled_back" : "superseded";
    item.status = "live";
    item.finished_at = now();
    env.current_deployment_id = item.id;
    task.status = "succeeded";
    pushEvent(taskId, { kind: "status", actor: "system", data: { status: "succeeded" } });
  }
  later(500, advance);
  return item;
}

function isBusy(data: ReturnType<typeof seed>, env: Schemas["Environment"]) {
  return data.deployments.some((item) => item.environment_id === env.id && ["queued", "building", "deploying"].includes(item.status ?? ""));
}

export function deployHandlers(http: OpenApiHttp) {
  return [
    http.get("/projects/{project_id}/deployments/staging-suggestion", ({ params, response }) => {
      const data = state(params.project_id);
      if (!data) return notFound("Layihə");
      const branch = db.projects.find(({ id }) => id === params.project_id)?.repo?.default_branch;
      const env = data.environments.find(({ kind }) => kind === "staging");
      const current = data.deployments.find(({ id }) => id === env?.current_deployment_id);
      return response(200).json(params.project_id === MENU_PROJECT_ID && env?.id && branch && current?.id === "v58"
        ? { environment_id: env.id, branch } : {});
    }),
    http.get("/projects/{project_id}/environments", ({ params, response }) => {
      const data = state(params.project_id);
      return data ? response(200).json(data.environments) : notFound("Layihə");
    }),
    http.get("/projects/{project_id}/environments/targets", ({ params, response }) =>
      state(params.project_id)
        ? response(200).json(emptyPluginProject() ? [{ id: "plugin:custom", label: "Custom cloud" }] : [])
        : notFound("Layihə")),
    http.put("/projects/{project_id}/environments", async ({ params, request, response }) => {
      const data = state(params.project_id);
      if (!data) return notFound("Layihə");
      const input = await request.json();
      data.environments = input.map((item, index) => ({ ...item, id: item.id ?? nextId("env"), current_deployment_id: data.environments.find(({ id }) => id === item.id)?.current_deployment_id ?? null, port: item.port ?? 4300 + index }));
      return response(200).json(data.environments);
    }),
    http.get("/projects/{project_id}/deployments", ({ params, query, response }) => {
      const data = state(params.project_id);
      const kind = query.get("kind");
      return data ? response(200).json(page(data.deployments.filter((item) => !kind || item.kind === kind), query.get("cursor"), query.get("limit"))) : notFound("Layihə");
    }),
    http.post("/projects/{project_id}/deployments/precheck", async ({ params, request, response }) => {
      const data = state(params.project_id);
      const input = await request.json();
      if (!data?.environments.some(({ id }) => id === input.environment_id)) return notFound("Mühit");
      const results = checks(input);
      return response(200).json({ ok: !results.some(({ blocking }) => blocking), source: input.source, checks: results, commit: sourceCommit(params.project_id, input.source) });
    }),
    http.post("/projects/{project_id}/deployments", async ({ params, request, response }) => {
      const data = state(params.project_id);
      const input = await request.json();
      const env = data?.environments.find(({ id }) => id === input.environment_id);
      if (!data || !env) return notFound("Mühit");
      const key = request.headers.get("Idempotency-Key");
      const previous = key && data.keys.get(key);
      if (previous) return response(202).json(previous);
      if (isBusy(data, env)) return problem(409, "Deployment in progress", "deployment_in_progress");
      if (checks(input).some(({ blocking }) => blocking)) return problem(409, "Deployment checks failed", "checks_failed");
      const item = launch(params.project_id, data, env, input);
      if (key) data.keys.set(key, item);
      return response(202).json(item);
    }),
    http.get("/projects/{project_id}/deployments/{deployment_id}", ({ params, response }) => {
      const item = state(params.project_id)?.deployments.find(({ id }) => id === params.deployment_id);
      return item ? response(200).json(item) : notFound("Versiya");
    }),
    http.delete("/projects/{project_id}/deployments/{deployment_id}", ({ params, response }) => {
      const item = state(params.project_id)?.deployments.find(({ id }) => id === params.deployment_id);
      if (!item) return notFound("Versiya");
      if (item.kind !== "preview") return problem(409, "Production deployment cannot be stopped", "invalid_kind");
      item.status = "stopped";
      const task = db.tasks.find(({ id }) => id === item.task_id);
      if (task?.id) {
        task.status = "cancelled";
        pushEvent(task.id, { kind: "status", actor: "system", data: { status: "cancelled" } });
      }
      return response(204).empty();
    }),
    http.post("/projects/{project_id}/deployments/{deployment_id}/rollback", ({ params, response }) => {
      const data = state(params.project_id);
      const item = data?.deployments.find(({ id }) => id === params.deployment_id);
      const env = data?.environments.find(({ id }) => id === item?.environment_id);
      if (!data || !env || !item || !["live", "superseded", "rolled_back"].includes(item.status ?? "")) return notFound("Versiya");
      if (isBusy(data, env)) return problem(409, "Deployment in progress", "deployment_in_progress");
      return response(202).json(launch(params.project_id, data, env, { kind: item.kind, source: item.source ?? undefined, ref: item.ref }, item));
    }),
  ];
}
