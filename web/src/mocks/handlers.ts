import { HttpHandler, HttpResponse, delay, http as rawHttp, type RequestHandler } from "msw";
import { createOpenApiHttp } from "openapi-msw";
import type { paths } from "@/lib/api/schema";
import type { AgentTaskInput, ReviewDecision } from "@/lib/api/extensions";
import type { Schemas } from "@/lib/api/client";
import { isTerminalEvent } from "@/lib/realtime/types";
import { db, ME_ID, nextId, permissionCatalog, pushEvent, TENANT_ID } from "./db";
import { detectionHandlers } from "./handlers-detection";
import { homeHandlers, homeScenario } from "./handlers-home";
import { envHandlers } from "./handlers-env";
import { extensionHandlers } from "./handlers-ext";
import { businessHandlers } from "./handlers-business";
import { sourceHandlers } from "./handlers-source";
import { deployHandlers } from "./handlers-deploy";
import { serverHandlers } from "./handlers-server";
import { latency, mockRole, notFound, page, problem } from "./http-utils";
import { decisionScenario, inputScenario, planDecisionScenario, resumeScenario, startScenario } from "./scenario";

type SecretMetadata = NonNullable<import("@/lib/api/schema").operations["getProjectsSecrets"]["responses"][200]["content"]["application/json"]>[number];

const demoSecrets: SecretMetadata[] = [
  { name: "DATABASE_URL", app: "api", set: true, updated_at: "2026-11-20T10:00:00Z" },
  { name: "JWT_SECRET", app: "api", set: true, updated_at: "2026-11-18T10:00:00Z" },
  { name: "SMTP_PASSWORD", app: "worker", set: false },
];
const failedChatSends = new Set<string>();
const projectSecrets = new Map<string, SecretMetadata[]>();

/**
 * MSW handlers implementing contracts/api/openapi-v1.yaml. Paths, params and bodies are typed
 * from the generated schema, so a contract change that breaks a mock fails `npm run typecheck`.
 * Workspace fixtures are split across task extensions, business, and runner handlers.
 */
function previewScenario() {
  try {
    return localStorage.getItem("aihub_mock_preview");
  } catch {
    return null;
  }
}

/** Builds the handler list for the runtime API URL; `skip` drops endpoints served by the real backend. */
export function createHandlers(baseUrl: string, skip: readonly string[] = []): RequestHandler[] {
  const sizes = [{ id: "small", cpus: 1, memory_mib: 2048, disk_gib: 20 }];
  const vps = new Map<string, Schemas["ManagedVps"]>();
  const remoteServers = new Map<string, import("@/lib/api/client").Schemas["ProjectRemoteServer"]>();
  const http = createOpenApiHttp<paths>({ baseUrl });
  const skipped = new Set(skip.map((path) => `${baseUrl}${path.replace(/\{(\w+)\}/g, ":$1")}`));
  const handlers = [
  http.get("/vps", ({ response }) => response(200).json({ sizes, slots: 2, instances: [...vps.values()] })),
  http.post("/vps", async ({ request, response }) => {
    const body = await request.json();
    const size = sizes.find((item) => item.id === body.size) ?? sizes[0];
    const instance: Schemas["ManagedVps"] = { id: nextId("vps"), name: body.name, size,
      status: "running", busy: false, online: true, cpu_count: 4,
      mem_used_bytes: 1_900_000_000, mem_total_bytes: 2_000_000_000, disk_used_bytes: 20_000_000_000, disk_total_bytes: 40_000_000_000 };
    vps.set(instance.id, instance);
    return response(202).json(instance);
  }),
  http.post("/vps/{vps_id}/actions", async ({ params, request, response }) => {
    const current = vps.get(params.vps_id)!;
    const { action } = await request.json();
    if (action === "delete") vps.delete(params.vps_id);
    if (action === "stop" || action === "start") {
      current.online = action === "start";
      current.status = current.online ? "running" : "stopped";
    }
    return response(202).json(current);
  }),
  /* ---------- Hesab ---------- */
  http.get("/projects/{project_id}/remote-server", ({ params, response }) => response(200).json(remoteServers.get(params.project_id) ?? {})),
  http.put("/projects/{project_id}/remote-server", async ({ params, request, response }) => {
    const { host, port, user, host_key } = await request.json();
    const target = { host, port, user, host_key };
    remoteServers.set(params.project_id, target);
    return response(200).json(target);
  }),
  http.delete("/projects/{project_id}/remote-server", ({ params, response }) => {
    remoteServers.delete(params.project_id);
    return response(204).empty();
  }),
  http.get("/me", async ({ response }) => {
    await latency();
    return response(200).json(db.me);
  }),
  http.post("/tenants", async ({ request, response }) => {
    const body = await request.json();
    return response(201).json({ id: nextId("ten"), name: body.name, plan: "Başlanğıc", created_at: new Date().toISOString() });
  }),
  http.get("/members", async ({ query, response }) => {
    await latency();
    return response(200).json(page(db.members, query.get("cursor"), query.get("limit")));
  }),
  http.post("/members", async ({ request, response }) => {
    const body = await request.json();
    const invitation: Schemas["Invitation"] = {
      id: nextId("inv"),
      email: body.email,
      roles: body.roles,
      invited_by: ME_ID,
      status: "pending",
      created_at: new Date().toISOString(),
      expires_at: new Date(Date.now() + 7 * 24 * 3600_000).toISOString(),
    };
    db.invitations.unshift(invitation);
    const member: Schemas["Member"] = { user_id: null, invitation_id: invitation.id, email: body.email, name: body.email, roles: body.roles, status: "invited" };
    db.members.push(member);
    return response(201).json(member);
  }),

  /* ---------- Giriş hüquqları ---------- */
  http.get("/me/permissions", async ({ query, response }) => {
    await latency();
    const role = db.roles.find((r) => r.id === mockRole()) ?? db.roles[0];
    const resource = query.get("resource");
    const resourceRole = role.id === "owner" || role.id === "admin" ? "owner" : role.id === "viewer" ? "viewer" : "editor";
    const hasTaskGrant = !!resource?.startsWith("task:") && db.taskOwners[resource.slice(5)] === ME_ID;
    const projectPerms = resource?.startsWith("project:")
      ? permissionCatalog.resource_roles?.find((r) => r.resource_type === "project" && r.role === resourceRole)?.permissions ?? []
      : [];
    const resourcePerms = hasTaskGrant ? ["approvals.read", "approvals.decide"] : projectPerms;
    return response(200).json({
      tenant_id: TENANT_ID,
      platform_admin: role.id === "owner",
      permissions: role.permissions,
      resource: resource ? { ref: resource, roles: hasTaskGrant ? ["approval_requester"] : resource.startsWith("project:") ? [resourceRole] : [], permissions: resourcePerms } : null,
      version: 7,
    });
  }),
  http.get("/permissions", ({ response }) => response(200).json(permissionCatalog)),
  http.get("/roles", async ({ response }) => {
    await latency();
    for (const role of db.roles) role.member_count = db.members.filter((m) => m.roles?.includes(role.id ?? "")).length;
    return response(200).json(db.roles);
  }),
  http.post("/roles", async ({ request, response }) => {
    const body = await request.json();
    const role: Schemas["TenantRole"] = { ...body, id: nextId("rol"), builtin: false, member_count: 0 };
    db.roles.push(role);
    return response(201).json(role);
  }),
  http.put("/roles/{role_id}", async ({ params, request, response }) => {
    const role = db.roles.find((r) => r.id === params.role_id);
    if (!role) return notFound("Rol");
    if (role.builtin) return problem(409, "Hazır rol dəyişdirilmir", "builtin_role", undefined, [{ label: "Yeni rol yarat", method: "GET", href: "/settings?section=members" }]);
    Object.assign(role, await request.json());
    return response(200).json(role);
  }),
  http.delete("/roles/{role_id}", ({ params, response }) => {
    db.roles = db.roles.filter((r) => r.id !== params.role_id || r.builtin);
    return response(204).empty();
  }),
  http.put("/members/{user_id}/roles", async ({ params, request, response }) => {
    const member = db.members.find((m) => m.user_id === params.user_id);
    if (!member) return notFound("Üzv");
    const body = await request.json();
    if (member.user_id === ME_ID && !body.roles.includes("owner") && db.members.filter((m) => m.roles?.includes("owner")).length === 1) {
      return problem(409, "Son sahib rolunu itirə bilməz", "last_owner", "Əvvəlcə başqa üzvə sahib rolu verin.");
    }
    member.roles = body.roles;
    return response(200).json(member);
  }),
  http.get("/grants", ({ query, response }) =>
    response(200).json([
      { id: "grt_01JA", subject: `user:${ME_ID}`, resource: query.get("resource") ?? "", role: "owner", granted_by: "system", created_at: new Date().toISOString() },
    ]),
  ),
  http.post("/grants", async ({ request, response }) => {
    const body = await request.json();
    return response(201).json({ ...body, id: nextId("grt"), granted_by: ME_ID, created_at: new Date().toISOString() });
  }),
  http.delete("/grants/{grant_id}", ({ response }) => response(204).empty()),

  /* ---------- Agentlər ---------- */
  http.get("/agents", async ({ query, response }) => {
    await latency();
    return response(200).json(page(db.agents, query.get("cursor"), query.get("limit")));
  }),
  http.post("/agents", async ({ request, response }) => {
    const body = await request.json();
    const agent: Schemas["Agent"] = { ...body, id: nextId("agt"), version: 1, source: "custom", created_at: new Date().toISOString(), updated_at: new Date().toISOString() };
    db.agents.push(agent);
    return response(201).json(agent);
  }),
  http.get("/agents/{agent_id}", async ({ params, response }) => {
    await latency();
    const agent = db.agents.find((a) => a.id === params.agent_id);
    return agent ? response(200).json(agent) : notFound("Agent");
  }),
  http.patch("/agents/{agent_id}", async ({ params, request, response }) => {
    const agent = db.agents.find((a) => a.id === params.agent_id);
    if (!agent) return notFound("Agent");
    Object.assign(agent, await request.json(), { version: (agent.version ?? 0) + 1, updated_at: new Date().toISOString() });
    return response(200).json(agent);
  }),
  http.delete("/agents/{agent_id}", ({ params, response }) => {
    db.agents = db.agents.filter((a) => a.id !== params.agent_id);
    return response(204).empty();
  }),

  /* ---------- Tapşırıqlar ---------- */
  http.get("/tasks", async ({ query, response }) => {
    await latency();
    const status = query.get("status");
    const projectId = query.get("project_id");
    const active = query.get("active") === "true";
    const activeStates = ["queued", "running", "waiting_approval", "waiting_input", "waiting_plan_approval", "paused"];
    const items = (homeScenario()?.startsWith("empty") ? [] : db.tasks).filter((t) =>
      (!status || t.status === status) && (!projectId || t.project_id === projectId) && (!active || activeStates.includes(t.status ?? "")));
    return response(200).json(page(items, query.get("cursor"), query.get("limit")));
  }),
  http.post("/tasks", async ({ request, response }) => {
    const body: AgentTaskInput = await request.json();
    const requestId = request.headers.get("Idempotency-Key") ?? undefined;
    if (body.input === "Stream the chat fixture") await delay(2200);
    if (body.input === "Retry the chat fixture" && requestId && !failedChatSends.has(requestId)) {
      failedChatSends.add(requestId);
      return problem(503, "Fixture send failed", "fixture_send_failed");
    }
    const task: (typeof db.tasks)[number] = {
      id: nextId("task"),
      agent_id: body.agent_id,
      project_id: body.project_id ?? null,
      conversation_id: null,
      status: "queued",
      mode: body.mode ?? "agent",
      review: null,
      engine: body.engine ?? db.agents.find((a) => a.id === body.agent_id)?.engine,
      summary: body.input,
      cost: "0.00",
      created_at: new Date().toISOString(),
    };
    task.prompt = body.input;
    if (task.id) db.taskOwners[task.id] = ME_ID;
    db.tasks.unshift(task);
    startScenario(task, body.input, requestId);
    return response(202).json(task);
  }),
  http.get("/tasks/{task_id}", async ({ params, response }) => {
    await latency();
    const task = db.tasks.find((t) => t.id === params.task_id);
    return task ? response(200).json(task.status === "succeeded" ? task : { ...task, prompt: undefined }) : notFound("Tapşırıq");
  }),
  http.post("/tasks/{task_id}/input", async ({ params, request, response }) => {
    const task = db.tasks.find((t) => t.id === params.task_id);
    if (!task) return notFound("Tapşırıq");
    const body = await request.json();
    if (task.status !== "waiting_input" && task.status !== "succeeded") {
      return problem(409, "Task cannot receive input in its current state", "task_input_conflict");
    }
    task.status = "queued";
    task.finished_at = null;
    task.stop_reason = null;
    pushEvent(params.task_id, { kind: "status", actor: "system", data: { status: "queued" } });
    inputScenario(task, body.content, request.headers.get("Idempotency-Key") ?? undefined);
    return response(202).empty();
  }),
  rawHttp.post(`${baseUrl}/tasks/:task_id/review`, async ({ params, request }) => {
    const id = String(params.task_id);
    const task = db.tasks.find((item) => item.id === id);
    if (!task) return notFound("Tapşırıq");
    const role = db.roles.find((item) => item.id === mockRole()) ?? db.roles[0];
    if (!role.permissions?.includes("tasks.input")) return problem(403, "Permission denied", "forbidden");
    const body = await request.json() as { decision?: ReviewDecision };
    if (body.decision !== "accept" && body.decision !== "reject") return problem(422, "Invalid review decision", "invalid_review");
    if (task.review !== "pending") return problem(409, "No pending changes to review", "review_conflict");
    task.review = body.decision === "accept" ? "accepted" : "rejected";
    if (body.decision === "reject") db.rejectedFileEvents[id] = db.events[id]?.length ?? 0;
    return new HttpResponse(null, { status: 204 });
  }),
  http.post("/projects/{project_id}/preview/console-errors", async ({ request, response }) => {
    const body = await request.json();
    if (!body.message?.trim()) return problem(422, "A message is required", "validation_failed");
    return response(202).empty();
  }),
  http.post("/projects/{project_id}/preview/access", async ({ params, response }) => {
    const project = db.projects.find((p) => p.id === params.project_id);
    if (!project) return notFound("Layihə");
    const state = (previewScenario() ?? "ready") as "ready" | "stopped" | "unreachable" | "error" | "unavailable";
    const url = "/mock/checkout.html";
    return response(200).json(state === "ready"
      ? { state, url, entry_url: url, upstream_status: 200 }
      : { state, url: null, entry_url: null, upstream_status: state === "error" ? 502 : null });
  }),
  http.post("/tasks/{task_id}/plan", async ({ params, request, response }) => {
    const task = db.tasks.find((t) => t.id === params.task_id);
    if (!task) return notFound("Tapşırıq");
    const body = await request.json();
    if (task.status !== "waiting_plan_approval") return problem(409, "The task has no plan waiting for approval", "task_state_conflict");
    planDecisionScenario(task, body.decision, body.plan);
    return response(202).json(task);
  }),
  http.post("/tasks/{task_id}/cancel", ({ params, response }) => {
    const task = db.tasks.find((t) => t.id === params.task_id);
    if (!task) return notFound("Tapşırıq");
    task.status = "cancelled";
    task.stop_reason = "cancelled";
    task.finished_at = new Date().toISOString();
    pushEvent(task.id ?? "", { kind: "status", actor: "user", data: { status: "cancelled", reason: null } });
    return response(202).json(task);
  }),
  http.post("/tasks/{task_id}/resume", async ({ params, request, response }) => {
    const task = db.tasks.find((t) => t.id === params.task_id);
    if (!task) return notFound("Tapşırıq");
    if (task.status === "running") return problem(409, "Tapşırıq artıq işləyir", "task_running");
    const body = (await request.json().catch(() => ({}))) as { from_checkpoint?: string };
    task.status = "queued";
    task.finished_at = null;
    resumeScenario(task, body.from_checkpoint);
    return response(202).json(task);
  }),

  /* ---------- Təsdiqlər ---------- */
  http.get("/approvals", async ({ query, response }) => {
    await latency();
    const role = db.roles.find((item) => item.id === mockRole()) ?? db.roles[0];
    const taskId = new URLSearchParams(query.toString()).get("task_id");
    const ownTasks = new Set(Object.keys(db.taskOwners).filter((id) => db.taskOwners[id] === ME_ID));
    const mayReadAll = role.permissions?.includes("approvals.read");
    if (!mayReadAll && (taskId ? !ownTasks.has(taskId) : ownTasks.size === 0)) {
      return problem(403, "Forbidden", "forbidden", "You cannot read approvals.");
    }
    return response(200).json(page(db.approvals.filter((a) => a.status === "pending"
      && (!taskId || a.task_id === taskId) && (mayReadAll || !!a.task_id && ownTasks.has(a.task_id))), query.get("cursor"), query.get("limit")));
  }),
  http.post("/approvals/{approval_id}/decision", async ({ params, request, response }) => {
    await latency();
    const approval = db.approvals.find((a) => a.id === params.approval_id);
    if (!approval) return notFound("Təsdiq");
    const body = await request.json();
    const role = db.roles.find((item) => item.id === mockRole()) ?? db.roles[0];
    if (!role.permissions?.includes("approvals.decide")
      && (body.always_allow || !approval.task_id || db.taskOwners[approval.task_id] !== ME_ID)) {
      return problem(403, "Forbidden", "forbidden");
    }
    if (approval.status !== "pending") return problem(409, "Təsdiq artıq cavablandırılıb", "approval_decided");
    if (body.decision === "approve" && approval.requires_otp && !/^\d{6}$/.test(body.otp ?? "")) {
      return problem(422, "2FA kodu yanlışdır", "otp_invalid", "6 rəqəmli kodu authenticator tətbiqindən daxil edin.", [
        { label: "Kodu yenidən göndər", method: "POST", href: `/approvals/${approval.id}/decision` },
      ]);
    }
    if (body.always_allow) {
      const rule = approval.suggested_rule;
      const projectId = db.tasks.find(({ id }) => id === approval.task_id)?.project_id;
      if (!rule || !projectId || body.decision !== "approve" || approval.requires_otp || approval.risk === "money" || approval.risk === "destroy") {
        return problem(422, "Bu əmr üçün daimi icazə verilmir", "command_rule_invalid");
      }
      const permissions = db.agentPermissionOverrides[projectId] ??= { project_id: projectId, categories: {}, rules: [] };
      if (!permissions.rules?.some((item) => item.pattern === rule.pattern && item.action === rule.action)) {
        (permissions.rules ??= []).push({ ...rule, id: nextId("rule"), created_at: new Date().toISOString() });
      }
    }
    approval.status = body.decision === "approve" ? "approved" : "rejected";
    approval.decided_by = ME_ID;
    if (body.edited_input) approval.input = body.edited_input;
    decisionScenario(approval);
    return response(200).json(approval);
  }),

  http.get("/agent-permissions", ({ query, response }) => {
    const projectId = query.get("project_id");
    return response(200).json(db.agentPermissionOverrides[projectId ?? ""] ?? { project_id: projectId, categories: {}, rules: [] });
  }),

  http.put("/agent-permissions", async ({ query, request, response }) => {
    const id = query.get("project_id");
    const input = await request.json();
    const record: Schemas["AgentPermissions"] = { project_id: id, categories: input.categories ?? {}, rules: (input.rules ?? []).map((rule) => ({ ...rule, id: rule.id ?? nextId("rule") })) };
    db.agentPermissionOverrides[id ?? ""] = record;
    return response(200).json(record);
  }),
  http.post("/agent-permissions/rules", async ({ query, request, response }) => {
    const projectId = query.get("project_id");
    const rule = await request.json();
    const permissions = db.agentPermissionOverrides[projectId ?? ""] ??= { project_id: projectId, categories: {}, rules: [] };
    (permissions.rules ??= []).push({ ...rule, id: nextId("rule"), source: rule.source ?? "manual" });
    return response(201).json(permissions);
  }),
  http.get("/projects/{project_id}/secrets", ({ params, response }) => {
    if (!db.projects.some(({ id }) => id === params.project_id)) return notFound("Layihə");
    return response(200).json(projectSecrets.get(params.project_id) ?? demoSecrets);
  }),
  http.put("/projects/{project_id}/secrets", async ({ params, request, response }) => {
    if (!db.projects.some(({ id }) => id === params.project_id)) return notFound("Layihə");
    const { app, values } = await request.json();
    const entries = [...(projectSecrets.get(params.project_id) ?? demoSecrets)];
    for (const [name, value] of Object.entries(values)) {
      const index = entries.findIndex((entry) => entry.app === app && entry.name === name);
      const entry = { app, name, set: value !== null, updated_at: new Date().toISOString() };
      if (index < 0) entries.push(entry);
      else entries[index] = entry;
    }
    projectSecrets.set(params.project_id, entries);
    return response(204).empty();
  }),

  /* ---------- Layihələr ---------- */
  http.get("/resources", async ({ response }) => response(200).json({ items: [], next_cursor: null })),
  http.post("/resources", async ({ response }) => response(202).json({ id: "res_fixture_upload", scope: "personal" } as never)),
  http.post("/tasks/{task_id}/resources", async ({ response }) => response(200).json({} as never)),
  http.get("/resources/suggestions", async ({ response }) => response(200).json([])),
  http.get("/tasks/{task_id}/resources", async ({ response }) => response(200).json([])),

  http.get("/projects", async ({ query, response }) => {
    await latency();
    const scenario = homeScenario();
    const projects = scenario?.startsWith("empty") ? [] : db.projects.map((project) =>
      scenario === "suggestions" && project.id === "prj_01JREZERV"
        ? { ...project, runtime: { ...project.runtime, state: "crashed" as const } } : project);
    return response(200).json(page(projects, query.get("cursor"), query.get("limit")));
  }),
  http.post("/projects", async ({ request, response }) => {
    const { name, source } = await request.json();
    const href = source.kind === "git" ? source.url : source.kind === "chronovcs" ? source.repo : undefined;
    const project: Schemas["Project"] = {
      id: nextId("prj"),
      name,
      repo: href ? {
        url: href,
        vcs: source.kind === "chronovcs" ? "chronovcs" : href.includes("gitlab") ? "gitlab" : "github",
        default_branch: "main",
      } : undefined,
      profile_status: "detecting",
      created_at: new Date().toISOString(),
    };
    db.projects.unshift(project);
    return response(202).json(project);
  }),
  http.put("/projects/{project_id}/profile", async ({ request, params, response }) => {
    const project = db.projects.find(({ id }) => id === params.project_id);
    if (!project) return notFound("Layihə");
    const body = await request.json();
    if (typeof body !== "object" || body === null || Array.isArray(body)) return problem(422, "Konfiqurasiya etibarsızdır", "invalid_profile");
    Object.assign(project, { profile: body, profile_status: "confirmed" });
    return response(200).json(project);
  }),
  http.get("/projects/{project_id}", async ({ params, response }) => {
    await latency();
    const project = db.projects.find((p) => p.id === params.project_id);
    // Scenario: the project runs on a VPS, so the workspace asks the preview gateway whether the page can load.
    return project ? response(200).json(previewScenario() ? { ...project, runtime: { ...project.runtime, server_id: project.runtime?.server_id ?? db.runners[0]?.id, vps_id: "vps_mock" } } : project) : notFound("Layihə");
  }),
  /* ---------- Runner-lər ---------- */
  http.get("/runners", async ({ response }) => {
    await latency();
    return response(200).json(homeScenario() === "empty" ? [] : db.runners);
  }),
  http.post("/runners/enrollments", async ({ request, response }) => {
    const body = await request.json();
    const token = `enr_${Math.random().toString(36).slice(2, 12)}`;
    return response(201).json({
      enroll_token: token,
      expires_at: new Date(Date.now() + 15 * 60_000).toISOString(),
      install_command: `curl -fsSL https://ai.iso.com.az/install.sh | sudo sh -s -- --token ${token} --kind ${body.kind}${body.name ? ` --name ${body.name}` : ""}`,
    });
  }),
  http.delete("/runners/{runner_id}", ({ params, response }) => {
    const runner = db.runners.find((r) => r.id === params.runner_id);
    if (runner) runner.status = "revoked";
    return response(204).empty();
  }),

  /* ---------- Model hesabları ---------- */
  http.get("/model-accounts", async ({ response }) => {
    await latency();
    return response(200).json(homeScenario() === "empty" ? db.modelAccounts.filter(({ own }) => !own) : db.modelAccounts);
  }),
  http.post("/model-accounts", async ({ request, response }) => {
    const body = await request.json();
    const account = { id: nextId("acc"), provider: body.provider, label: body.label ?? body.provider, owner: "tenant" as const, own: true, status: "active" as const, auth_kind: body.provider === "anthropic" ? "api_key" : "oauth_token" };
    db.modelAccounts.push(account);
    return response(201).json(account);
  }),

  /* ---------- İnteqrasiya ---------- */
  http.post("/blobs", async ({ request, response }) => {
    const form = await request.formData();
    const file = form.get("file");
    if (!(file instanceof File)) return problem(422, "Fayl göndərilməyib", "validation_failed");
    if (file.size > 25 * 1024 * 1024) {
      return problem(413, "Fayl 25 MB-dan böyükdür", "payload_too_large", "Böyük fayllar hissə-hissə yüklənir.", [{ label: "Hissə-hissə yüklə", method: "POST", href: "/blob-uploads" }]);
    }
    const blob: Schemas["Blob"] = {
      blob_id: nextId("blb"),
      filename: file.name,
      size: file.size,
      sha256: "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855",
      content_type: file.type || "application/octet-stream",
      created_at: new Date().toISOString(),
    };
    db.blobs[blob.blob_id ?? ""] = blob;
    db.blobContents[blob.blob_id ?? ""] = file;
    return response(201).json(blob);
  }),
  /* ---------- Canlı axın: GET /tasks/{id}/events (SSE + JSON) ---------- */
  rawHttp.get(`${baseUrl}/tasks/:task_id/events`, ({ params, request }) => {
    const taskId = String(params.task_id);
    if (!db.tasks.some((t) => t.id === taskId)) return notFound("Tapşırıq");
    const log = () => db.events[taskId] ?? [];
    if (!request.headers.get("Accept")?.includes("text/event-stream")) {
      return HttpResponse.json({ items: log(), next_cursor: null });
    }
    const lastId = request.headers.get("Last-Event-ID");
    let index = lastId ? log().findIndex((e) => e.id === lastId) + 1 : 0;
    let cancelled = false;
    const encoder = new TextEncoder();
    const stream = new ReadableStream<Uint8Array>({
      async start(controller) {
        const startedAt = Date.now();
        while (!cancelled && Date.now() - startedAt < 120_000) {
          const events = log();
          while (index < events.length) {
            const event = events[index++];
            controller.enqueue(encoder.encode(`id: ${event.id}\nevent: ${event.kind}\ndata: ${JSON.stringify(event)}\n\n`));
            if (isTerminalEvent(event) && index >= events.length) {
              controller.close();
              return;
            }
          }
          await delay(200);
        }
        if (!cancelled) controller.close();
      },
      cancel() {
        cancelled = true;
      },
    });
    return new HttpResponse(stream, { headers: { "Content-Type": "text/event-stream", "Cache-Control": "no-cache" } });
  }),
];
  handlers.push(
    rawHttp.get(`${baseUrl}/model-accounts/pool-status`, async () => {
      await latency();
      return HttpResponse.json({ available: true, reason_code: null, reason: null, engines: ["claude-code", "codex", "gemini"] });
    }),
    rawHttp.get(`${baseUrl}/me/subscription`, async () => {
      await latency();
      return HttpResponse.json({
        plan: { id: "spl_mock", name: "Pro", engines: ["claude-code", "codex", "gemini"], five_hour_share_percent: 30, weekly_share_percent: 25 },
        expires_at: "2027-01-01T00:00:00Z", active: true,
        pool: [
          { provider: "claude-code", five_hour_used_percent: 22, five_hour_resets_at: "2030-01-01T05:00:00Z", weekly_used_percent: 43, weekly_resets_at: "2030-01-07T00:00:00Z", observed_at: "2029-12-31T23:00:00Z", five_hour_share_used_percent: 40, weekly_share_used_percent: 12 },
          { provider: "codex", five_hour_used_percent: 94, five_hour_resets_at: "2030-01-01T05:00:00Z", weekly_used_percent: 15, weekly_resets_at: "2030-01-07T00:00:00Z", observed_at: "2029-12-31T23:00:00Z" },
        ],
      });
    }),
  );
  handlers.push(...homeHandlers(http), ...extensionHandlers(http, baseUrl), ...envHandlers(baseUrl), ...businessHandlers(http), ...serverHandlers(http), ...sourceHandlers(http), ...deployHandlers(http), ...detectionHandlers(http));
  return handlers.filter((handler) => !(handler instanceof HttpHandler && skipped.has(String(handler.info.path))));
}
