import type { Schemas } from "@/lib/api/client";
import type { AgentMode } from "@/lib/api/extensions";
import type { TaskEvent, TaskEventDraft } from "@/lib/realtime/types";
import { codeDemoProjects, MENU_PROJECT_ID, REZERV_PROJECT_ID } from "./code-demo";

export { REZERV_PROJECT_ID } from "./code-demo";

/**
 * In-memory backend for mock mode. Sample data is taken from the design mockups
 * (Baku Bistro Group). State lives for the lifetime of the browser tab.
 */
type Agent = Schemas["Agent"];
type Project = Schemas["Project"];
type Task = Schemas["Task"] & { mode?: AgentMode; review?: import("@/lib/api/extensions").AgentTask["review"] };
type Approval = Schemas["Approval"];
type Message = Schemas["Message"];

const now = Date.now();
const ago = (minutes: number) => new Date(now - minutes * 60_000).toISOString();

export const TENANT_ID = "ten_01JBAKUBISTRO";
export const ME_ID = "usr_01JLEYLA";
export const FAILED_TASK_ID = "task_01JSMSOTP";
const WORKSPACE_APPROVAL_TASK = "task_01JWORKSPACE";

export const permissionCatalog: Schemas["PermissionCatalog"] = {
  permissions: [
    { code: "prompt_templates.self", module: "prompt_templates", description: "Şəxsi prompt şablonları" },
    { code: "inbox.self", module: "inbox", description: "Şəxsi Inbox təklifləri" },
    { code: "work_items.write", module: "work_items", description: "Tapşırıqları redaktə etmək" },
    { code: "work_items.assign_agent", module: "work_items", description: "Tapşırığı agentə vermək" },
    { code: "extractions.run", module: "extractions", description: "Çıxarışı hazırlamaq və yoxlamaq" },
    { code: "extractions.commit", module: "extractions", description: "Təsdiqlənmiş sətirləri cədvələ yazmaq" },
    { code: "runners.files.read", module: "runners", description: "Server fayllarını oxumaq" },
    { code: "runners.vcs.read", module: "runners", description: "Repozitorini oxumaq" },
    { code: "runners.files.write", module: "runners", description: "Server fayllarını yazmaq" },
    { code: "runners.files.delete", module: "runners", description: "Server faylları üçün silmə qaralaması" },
    { code: "runners.docker.read", module: "runners", description: "Konteynerləri oxumaq" },
    { code: "runners.docker.manage", module: "runners", description: "Konteynerləri idarə etmək" },
    { code: "runners.docker.remove", module: "runners", description: "Konteyner üçün silmə qaralaması" },
    { code: "runners.docker.exec", module: "runners", description: "Konteyner terminalını açmaq" },
    { code: "runners.vcs.write", module: "runners", description: "Repozitori dəyişikliklərini qeyd etmək" },
    { code: "runners.vcs.rollback", module: "runners", description: "Əvvəlki versiyaya qayıtmaq" },
    { code: "runners.vcs.deploy", module: "runners", description: "Server üçün yayımlama qaralaması" },
    { code: "agents.permissions", module: "agents", description: "Agent icazələrini idarə etmək" },
    { code: "agents.create", module: "agents", description: "Agent yaratmaq" },
    { code: "agents.update", module: "agents", description: "Agenti dəyişmək" },
    { code: "agents.archive", module: "agents", description: "Agenti arxivləmək" },
    { code: "tasks.input", module: "tasks", description: "Send task input and review changes" },
    { code: "tasks.create", module: "tasks", description: "Tapşırıq vermək, mesaj göndərmək" },
    { code: "tasks.cancel", module: "tasks", description: "Tapşırığı dayandırmaq" },
    { code: "tasks.resume", module: "tasks", description: "Tapşırığı davam etdirmək" },
    { code: "approvals.read", module: "approvals", description: "Təsdiqləri oxumaq" },
    { code: "tenancy.members.read", module: "tenancy", description: "Üzvləri oxumaq" },
    { code: "tenancy.roles.read", module: "tenancy", description: "Rolları oxumaq" },
    { code: "tenancy.roles.manage", module: "tenancy", description: "Rolları idarə etmək" },
    { code: "runners.read", module: "runners", description: "Serverləri oxumaq" },
    { code: "approvals.decide", module: "approvals", description: "Təsdiqləmək və rədd etmək" },
    { code: "projects.create", module: "projects", description: "Layihə yaratmaq" },
    { code: "projects.update", module: "projects", description: "Profili dəyişmək" },
    { code: "projects.deploy", module: "projects", description: "Yayımlamaq" },
    { code: "projects.doctor", module: "projects", description: "Doctor bərpa əməliyyatları" },
    { code: "projects.secrets.read", module: "projects", description: "Mühit dəyişənlərinin siyahısı" },
    { code: "projects.containers.read", module: "projects", description: "Konteynerlər, resurs istifadəsi və loglar" },
    { code: "projects.containers.manage", module: "projects", description: "Konteynerləri başlatmaq/dayandırmaq" },
    { code: "projects.containers.exec", module: "projects", description: "Konteynerdə əmr icra etmək" },
    { code: "projects.secrets.write", module: "projects", description: "Sirləri yazmaq" },
    { code: "projects.secrets.reveal", module: "projects", description: "Sirrin dəyərini göstərmək (audit olunur)" },
    { code: "projects.secrets.production", module: "projects", description: "Production dəyərlərini dəyişmək" },
    { code: "runners.enroll", module: "runners", description: "Server/runner qoşmaq" },
    { code: "runners.revoke", module: "runners", description: "Runner-i ləğv etmək" },
    { code: "models.accounts.create", module: "models", description: "Model hesablarını qoşmaq" },
    { code: "apikeys.manage", module: "integration", description: "API açarları" },
    { code: "webhooks.manage", module: "integration", description: "Webhook-lar" },
    { code: "members.invite", module: "tenancy", description: "Üzv dəvət etmək" },
    { code: "members.roles", module: "tenancy", description: "Üzvlərin rollarını dəyişmək" },
    { code: "members.remove", module: "tenancy", description: "Üzvü çıxarmaq, dəvəti ləğv etmək" },
    { code: "projects.pull_requests.read", module: "projects", description: "Pull request-ləri oxumaq" },
    { code: "projects.pull_requests.merge", module: "projects", description: "Pull request-i nəzərdən keçirmək və birləşdirmək" },
    { code: "projects.sync", module: "projects", description: "Repo sinxronlaşdırma, konflikt həlli" },
    { code: "projects.preview", module: "projects", description: "Preview qurmaq/söndürmək" },
    { code: "tasks.read_files", module: "tasks", description: "Tapşırığın fayl, diff və testlərini görmək" },
    { code: "runners.metrics", module: "runners", description: "Server metrikaları" },
    { code: "runners.terminal", module: "runners", description: "Terminal sessiyası (audit olunur)" },
    { code: "evals.manage", module: "evals", description: "Eval dəstlərini idarə etmək" },
    { code: "evals.run", module: "evals", description: "Eval işə salmaq" },
    { code: "blobs.upload", module: "integration", description: "Fayl yükləmək" },
    { code: "usage.read", module: "billing", description: "Xərc hesabatı" },
  ],
  resource_roles: [
    { resource_type: "project", role: "owner", permissions: ["projects.update", "projects.detect", "projects.deploy", "projects.doctor", "projects.secrets.read", "projects.secrets.write", "projects.secrets.reveal", "projects.secrets.production", "projects.sync", "projects.preview", "projects.containers.read", "projects.containers.manage", "projects.containers.exec", "agents.permissions"] },
    { resource_type: "project", role: "editor", permissions: ["projects.update", "projects.doctor", "projects.sync", "projects.preview", "projects.containers.read", "projects.containers.manage"] },
    { resource_type: "project", role: "viewer", permissions: [] },
    { resource_type: "agent", role: "user", permissions: ["tasks.create"] },
  ],
};

const defaultRead = ["agents.list", "models.accounts.list", "work_items.read", "tasks.read"];
const allCodes = [...defaultRead, ...(permissionCatalog.permissions ?? []).map((p) => p.code ?? "")];

export const roles: Schemas["TenantRole"][] = [
  { id: "owner", name: "Sahib", builtin: true, member_count: 1, permissions: allCodes },
  { id: "admin", name: "Admin", builtin: true, member_count: 0, permissions: allCodes },
  {
    id: "member",
    name: "Üzv",
    builtin: true,
    member_count: 1,
    permissions: [...defaultRead, "approvals.read", "tenancy.members.read", "tenancy.roles.read", "runners.read", "prompt_templates.self", "inbox.self", "tasks.create", "tasks.input", "tasks.cancel", "tasks.resume", "tasks.read_files", "approvals.decide", "projects.create", "projects.pull_requests.read", "projects.sync", "projects.preview", "evals.manage", "evals.run", "blobs.upload"],
  },
  { id: "developer", name: "Developer", builtin: false, member_count: 1,
    permissions: [...defaultRead, "tasks.create", "tasks.input", "tasks.read_files", "inbox.self", "prompt_templates.self",
      "runners.read", "projects.containers.read", "work_items.write"] },
  { id: "viewer", name: "Baxan", builtin: true, member_count: 1, permissions: [...defaultRead, "approvals.read", "tenancy.members.read", "tenancy.roles.read", "runners.read", "prompt_templates.self", "inbox.self"] },
  {
    id: "rol_01JMUHASIB",
    name: "Mühasib",
    description: "ERP qaralamalarını təsdiqləyir, xərc hesabatını görür",
    builtin: false,
    member_count: 1,
    permissions: ["tasks.create", "approvals.decide", "usage.read"],
  },
];

export const db = {
  me: {
    user_id: ME_ID,
    email: "leyla@bakubistro.az",
    name: "Leyla Abbasova",
    locale: "az",
    tenants: [{ id: TENANT_ID, name: "Baku Bistro Group", plan: "Komanda", created_at: ago(60 * 24 * 90), roles: ["owner"] }],
  } satisfies Schemas["Me"],

  members: [
    { user_id: ME_ID, email: "leyla@bakubistro.az", name: "Leyla Abbasova", roles: ["owner"], status: "active" },
    { user_id: "usr_01JELNUR", email: "elnur@bakubistro.az", name: "Elnur Məmmədov", roles: ["member"], status: "active" },
    { user_id: "usr_01JNIGAR", email: "nigar@bakubistro.az", name: "Nigar Həsənova", roles: ["rol_01JMUHASIB"], status: "active" },
    { user_id: null, invitation_id: "inv_01JKAMRAN", email: "kamran@devstudio.az", name: "kamran@devstudio.az", roles: ["viewer"], status: "invited" },
  ] as Schemas["Member"][],

  roles,

  agents: [
    {
      id: "agt_01JBIZNES",
      name: "Biznes köməkçisi",
      description: "Biznes · ProcuraX + iiko",
      instructions:
        "ERP və iiko datasını həmişə tutuşdur. Sistemə yazmazdan əvvəl hər əməliyyatı redaktə olunan qaralama kimi göstər və açıq təsdiq al. Normadan kənar miqdarı işarələ, mənbəni (qaimə şəkli, iiko hesabatı) yanında göstər.",
      engine: { kind: "api", provider: "anthropic", model: "claude-sonnet-5-5", effort: "high" },
      tools: ["iiko.reports.read", "procurax.document.draft", "procurax.document.create", "files.excel.create"],
      skills: ["Qaimə OCR", "Təchizat qaydaları"],
      budget: { max_cost: "4.00", max_turns: 40 },
      approval_policy: { read: "auto", write: "ask", deploy: "ask", money: "deny", destroy: "ask" },
      version: 5,
      source: "template",
      created_at: ago(60 * 24 * 40),
      updated_at: ago(60 * 3),
    },
    {
      id: "agt_01JKOD",
      name: "Kod köməkçisi",
      description: "Kod · layihələr, testlər, yayım",
      instructions: "Hər dəyişiklikdən sonra testləri işlət. Main-ə yalnız testlər yaşıl olanda birləşdir; sındırsan checkpoint-ə qayıt.",
      engine: { kind: "cli", provider: "claude-code", model: "claude-opus-5-5", effort: "high" },
      tools: ["fs.read", "fs.write", "agent.cli", "tests.run", "preview.deploy", "project.deploy"],
      skills: ["Laravel", "Next.js"],
      budget: { max_cost: "6.00", max_minutes: 60 },
      approval_policy: { read: "auto", write: "auto", deploy: "ask", money: "deny", destroy: "ask" },
      version: 12,
      source: "template",
      created_at: ago(60 * 24 * 60),
      updated_at: ago(60 * 24 * 2),
    },
    {
      id: "agt_01JVIDEO",
      name: "Video montajçı",
      description: "Video · kəsmə, altyazı",
      instructions: "Səssiz yerləri kəs, ritmə uyğun montaj et, brend rənglərini saxla.",
      engine: { kind: "api", provider: "anthropic", model: "claude-sonnet-5-5", effort: "medium" },
      tools: ["video.cut", "video.subtitles", "video.render"],
      version: 3,
      source: "template",
      created_at: ago(60 * 24 * 30),
      updated_at: ago(60 * 24 * 5),
    },
    {
      id: "agt_01JDIZAYN",
      name: "Dizayner",
      description: "Şəkil · postlar, fon silmə",
      instructions: "Brend rənglərindən çıxma. Hər dərcdən əvvəl önizləmə göstər.",
      engine: { kind: "api", provider: "openai", model: "gpt-image-2", effort: "medium" },
      tools: ["image.generate", "image.remove_bg", "instagram.schedule"],
      version: 2,
      source: "template",
      created_at: ago(60 * 24 * 30),
      updated_at: ago(60 * 24 * 6),
    },
    {
      id: "agt_01JTEST",
      name: "Test mühəndisi",
      description: "Test · API və UI ssenariləri",
      instructions: "Ssenarini repoda YAML kimi saxla; sınan testi izah et və düzəliş təklif et.",
      engine: { kind: "cli", provider: "codex", model: "gpt-5-codex", effort: "high" },
      tools: ["tests.run", "browser.drive", "fs.write"],
      version: 1,
      source: "custom",
      created_at: ago(60 * 24 * 3),
      updated_at: ago(60 * 24 * 1),
    },
    {
      id: "agt_01JSERVER",
      name: "Server köməkçisi",
      description: "VPS · əmrlər 2FA ilə",
      instructions: "Serverdə hər dəyişdirici əmrdən əvvəl təsirini izah et və 2FA ilə təsdiq al.",
      engine: { kind: "cli", provider: "claude-code", model: "claude-opus-5-5", effort: "high" },
      tools: ["server.exec", "server.files.read"],
      approval_policy: { read: "auto", write: "ask", deploy: "ask", money: "deny", destroy: "ask" },
      version: 4,
      source: "template",
      created_at: ago(60 * 24 * 20),
      updated_at: ago(60 * 24 * 4),
    },
  ] as Agent[],

  projects: [
    ...codeDemoProjects,
    {
      id: REZERV_PROJECT_ID,
      name: "az-pay-checkout",
      engine: "chronovcs",
      repo: { vcs: "chronovcs", url: "chronovcs://bakubistro/rezerv-sayti", default_branch: "feat/oauth-refresh", mirror: "github.com/bakubistro/rezerv-sayti" },
      profile: { version: 1, kind: "web", stack: "laravel", description: "Rezervasiya ödənişlərinin təsdiqi və statusunun izlənməsi.", apps: [{ name: "web", path: "." }] },
      profile_status: "confirmed",
      readiness: [
        { step: "code", status: "ready", message: "ChronoVCS · main" },
        { step: "secrets", status: "ready", message: "6/6 sirr yazılıb" },
        { step: "build", status: "ready", message: "Son build 4 dəq əvvəl" },
        { step: "test", status: "error", message: "UI testləri 7/8", action: { label: "düzəlt", method: "GET", href: "?tab=tests" } },
        { step: "preview", status: "ready", message: "Test mühiti işləyir" },
        { step: "deploy", status: "not_configured", message: "Server seçilməyib", action: { label: "qur", method: "GET", href: "/code?tab=servers" } },
      ],
      preview_url: "/mock/checkout.html",
      created_at: ago(60 * 24 * 7),
    },
    {
      id: MENU_PROJECT_ID,
      name: "Menyu tərcüməçisi",
      engine: "git",
      repo: { vcs: "github", url: "github.com/bakubistro/menu-i18n", default_branch: "main", mirror: null },
      profile: { version: 1, kind: "web", stack: "nextjs", description: "Restoran menyusunu Azərbaycan, ingilis və rus dillərində göstərir." },
      profile_status: "confirmed",
      readiness: [
        { step: "code", status: "ready" },
        { step: "secrets", status: "ready" },
        { step: "build", status: "ready" },
        { step: "test", status: "ready" },
        { step: "preview", status: "ready" },
        { step: "deploy", status: "ready" },
      ],
      preview_url: "/mock/preview-bistro.html",
      created_at: ago(60 * 24 * 21),
    },
  ] as Project[],


  messages: {
    conv_01JREZERV: [
      {
        id: "msg_01JREZ1",
        role: "user",
        content: "SMS təsdiqi əlavə et, saat seçimi 30 dəqiqəlik olsun.",
        task_id: FAILED_TASK_ID,
        author_id: ME_ID,
        created_at: ago(5),
      },
    ],
    conv_01JINSTA: [
      {
        id: "msg_01JINS1",
        role: "user",
        content: "Novruz üçün 5 post hazırla, brend rənglərimizlə. Cümə axşamı dərc olunsun.",
        task_id: "task_01JINSTA",
        author_id: ME_ID,
        created_at: ago(32),
      },
    ],
  } as Record<string, Message[]>,

  tasks: [
    {
      id: FAILED_TASK_ID,
      review: "pending",
      agent_id: "agt_01JKOD",
      agent_version: 12,
      conversation_id: "conv_01JREZERV",
      project_id: REZERV_PROJECT_ID,
      status: "failed",
      engine: { kind: "cli", provider: "claude-code", model: "claude-opus-5-5", effort: "high" },
      stop_reason: "error",
      summary: "1 UI test sındı — sayt köhnə versiyada işləyir",
      cost: "0.62",
      usage: { input_tokens: 182_000, output_tokens: 21_400, cached_tokens: 120_000, runner_seconds: 240, cost: "0.62" },
      created_at: ago(5),
      started_at: ago(5),
      finished_at: ago(1),
    },
    {
      id: "task_01JREEL",
      agent_id: "agt_01JVIDEO",
      agent_version: 3,
      conversation_id: null,
      project_id: null,
      status: "running",
      summary: "Novruz reel montaj olunur",
      cost: "0.31",
      created_at: ago(9),
      started_at: ago(9),
      finished_at: null,
    },
    {
      id: "task_01JNGINX",
      agent_id: "agt_01JSERVER",
      agent_version: 4,
      conversation_id: null,
      project_id: null,
      status: "waiting_approval",
      summary: "Serverdə əmr: nginx-i yenidən başlat",
      cost: "0.04",
      created_at: ago(1),
      started_at: ago(1),
      finished_at: null,
    },
    {
      id: "task_01JWO2041",
      agent_id: "agt_01JBIZNES",
      agent_version: 5,
      conversation_id: null,
      project_id: null,
      status: "waiting_approval",
      summary: "Silinmə aktı #WO-2041 yoxlanmalı",
      cost: "0.12",
      created_at: ago(14),
      started_at: ago(14),
      finished_at: null,
    },
    {
      id: "task_01JINSTA",
      agent_id: "agt_01JDIZAYN",
      agent_version: 2,
      conversation_id: "conv_01JINSTA",
      project_id: null,
      status: "waiting_approval",
      summary: "5 Instagram postu hazırdır — planlaşdırma təsdiq gözləyir",
      cost: "0.48",
      created_at: ago(32),
      started_at: ago(32),
      finished_at: null,
    },
    {
      id: WORKSPACE_APPROVAL_TASK, agent_id: "agt_01JKOD", project_id: REZERV_PROJECT_ID,
      status: "waiting_approval", summary: "Ödəniş testinin işə salınmasını təsdiqlə", created_at: ago(6),
    },
    { id: "task_01JINV884", agent_id: "agt_01JBIZNES", status: "succeeded", stop_reason: "done", summary: "Faktura #INV-884 ERP-yə yazıldı", cost: "0.08", created_at: ago(60 * 20), finished_at: ago(60 * 20) },
    { id: "task_01JSALES", agent_id: "agt_01JBIZNES", status: "succeeded", stop_reason: "done", summary: "Noyabr satış hesabatı (Excel)", cost: "0.21", created_at: ago(60 * 22), finished_at: ago(60 * 22) },
    { id: "task_01JPOSTS", agent_id: "agt_01JDIZAYN", status: "succeeded", stop_reason: "done", summary: "5 Instagram postu planlaşdırıldı", cost: "0.52", created_at: ago(60 * 48), finished_at: ago(60 * 48) },
    {
      id: "task_01JSLOT",
      mode: "ask",
      prompt: "Menyu səhifəsindəki mətni nəzərdən keçir.",
      agent_id: "agt_01JKOD",
      conversation_id: "conv_01JREZERV",
      project_id: REZERV_PROJECT_ID,
      status: "succeeded",
      stop_reason: "done",
      summary: "Menyu səhifəsinin mətni yeniləndi",
      cost: "0.09",
      created_at: ago(60 * 26),
      finished_at: ago(60 * 26),
    },
  ] as Task[],

  taskOwners: { [WORKSPACE_APPROVAL_TASK]: ME_ID } as Record<string, string>,

  rejectedFileEvents: {} as Record<string, number>,

  agentPermissionOverrides: {} as Record<string, Schemas["AgentPermissions"]>,

  approvals: [
    {
      id: "apr_01JWORKSPACE", task_id: WORKSPACE_APPROVAL_TASK, tool: "exec.run", risk: "write",
      suggested_rule: { pattern: "npm test -- checkout", action: "allow", source: "approval" },
      status: "pending", requires_otp: false, created_at: ago(6), input: { category: "run_commands", command: "npm test -- checkout" },
    },
    {
      id: "apr_01JNGINX",
      task_id: "task_01JNGINX",
      tool: "server.exec",
      risk: "deploy",
      status: "pending",
      requires_otp: true,
      decided_by: null,
      created_at: ago(1),
      input: { runner: "bistro-prod", command: "sudo systemctl restart nginx", impact: "Sayt ~3 saniyə əlçatmaz olacaq" },
    },
    {
      id: "apr_01JWO2041",
      task_id: "task_01JWO2041",
      tool: "procurax.document.create",
      risk: "write",
      status: "pending",
      requires_otp: false,
      decided_by: null,
      created_at: ago(14),
      input: {
        title: "Silinmə aktı #WO-2041",
        location: "Mərkəzi mətbəx",
        currency: "AZN",
        lines: [
          { name: "Avokado Hass", qty: 28, unit_price: 3.0, check: "warn", sources: { invoice: 20, iiko: 21 } },
          { name: "Qızılbalıq filesi", qty: 3.8, unit_price: 38.0, check: "edited" },
          { name: "Mozzarella pendiri", qty: 3.5, unit_price: 19.0, check: "ok" },
          { name: "Kərə yağı 82%", qty: 4.8, unit_price: 21.33, check: "ok" },
          { name: "Qaymaq 33%", qty: 2, unit_price: 6.5, check: "ok" },
          { name: "Süd 3.2%", qty: 6, unit_price: 1.6, check: "ok" },
        ],
      },
    },
    {
      id: "apr_01JINSTA",
      task_id: "task_01JINSTA",
      tool: "instagram.schedule",
      risk: "write",
      status: "pending",
      requires_otp: false,
      decided_by: null,
      created_at: ago(28),
      input: { account: "@bakubistro", posts: 5, starts_at: "2027-03-20T12:00:00+04:00", interval: "2 saat" },
    },
  ] as Approval[],

  runners: [
    { id: "run_01JBROWSER", name: "browser-test-01", kind: "browser", status: "online" },
    {
      id: "run_01JBISTROPROD",
      name: "prod-baku-01",
      kind: "station",
      version: "1.4.0",
      status: "online",
      capabilities: ["docker", "deploy", "terminal"],
      host: { os: "Ubuntu 24.04", arch: "x86_64", hostname: "prod-baku-01" },
      last_seen_at: ago(0),
    },
    {
      id: "run_01JBISTROSTG",
      name: "staging-eu-02",
      kind: "station",
      version: "1.6.0",
      status: "online",
      capabilities: ["docker"],
      host: { os: "Ubuntu 24.04", arch: "x86_64", hostname: "staging-eu-02" },
      last_seen_at: ago(2),
    },
    {
      id: "run_01JRENDER",
      name: "backup-db-03",
      kind: "station",
      version: "1.6.0",
      status: "offline",
      capabilities: ["ffmpeg", "gpu"],
      host: { os: "Ubuntu 24.04", arch: "x86_64", hostname: "backup-db-03" },
      last_seen_at: ago(0),
    },
  ] as Schemas["Runner"][],

  modelAccounts: [
    { id: "acc_01JCC1", provider: "claude-code", auth_kind: "oauth_token", label: "Claude Code · sistem 1", owner: "system", status: "active" },
    { id: "acc_01JCC2", provider: "claude-code", auth_kind: "oauth_token", label: "Claude Code · sistem 2", owner: "system", status: "active" },
    { id: "acc_01JCODEX", provider: "codex", auth_kind: "oauth_token", label: "Codex · ChatGPT girişi", owner: "system", status: "rate_limited" },
    { id: "acc_01JANTH", provider: "anthropic", auth_kind: "api_key", label: "Anthropic API açarı", owner: "system", status: "active" },
    { id: "acc_01JBYOK", provider: "anthropic", auth_kind: "api_key", label: "Öz Anthropic açarım", owner: "tenant", own: true, status: "active" },
  ] as (Schemas["ModelAccount"] & { auth_kind: string })[],




  invitations: [
    { id: "inv_01JKAMRAN", email: "kamran@devstudio.az", roles: ["viewer"], invited_by: ME_ID, status: "pending", created_at: ago(60 * 26), expires_at: ago(-60 * 24 * 6) },
  ] as Schemas["Invitation"][],


  /** GET /tasks/{id}/tests — newest first. */
  testRuns: {
    [FAILED_TASK_ID]: [
      {
        id: "tst_01JUI",
        task_id: FAILED_TASK_ID,
        command: "argus run .argus/ui",
        status: "failed",
        totals: { passed: 7, failed: 1, skipped: 1 },
        duration_ms: 38_900,
        coverage: null,
        cases: [
          {
            name: "Rezervasiya → SMS təsdiqi",
            suite: "ui/dev · telefon 390×844",
            status: "failed",
            duration_ms: 5_000,
            message: "«SMS ilə təsdiqlə» düyməsi görünən sahədən kənardadır — yeni saat seçicisi 6 sıra düymə əlavə edib, forma ekrandan uzanıb.",
            stack: "step 6/7: click \"SMS ilə təsdiqlə\"\n  element is outside of the viewport (y=902 > 844)\n  at .argus/ui/dev/rezerv-sms.yaml:9",
          },
          { name: "Ödəniş (söndürülüb)", suite: "ui/dev", status: "skipped", duration_ms: 0, message: "spec-də yoxdur", stack: null },
        ],
        log_blob_id: "blb_01JUILOG",
        started_at: ago(2),
        finished_at: ago(1),
      },
      {
        id: "tst_01JAPI",
        task_id: FAILED_TASK_ID,
        command: "php artisan test",
        status: "passed",
        totals: { passed: 12, failed: 0, skipped: 0 },
        duration_ms: 18_400,
        coverage: 81.2,
        cases: [],
        log_blob_id: null,
        started_at: ago(3),
        finished_at: ago(3),
      },
    ],
  } as Record<string, Schemas["TestRun"][]>,



  terminals: [] as Schemas["TerminalSession"][],




  /** Eval suites per agent id (unknown agents — e.g. real backend ids — start empty). */

  /** Eval runs per suite id — newest first. */

  blobContents: {} as Record<string, Blob>,
  blobAssets: {} as Record<string, string>,
  uploadParts: {} as Record<string, Record<number, Blob>>,
  blobs: {} as Record<string, Schemas["Blob"]>,
  uploads: {} as Record<string, { filename: string; size: number; content_type: string; parts: number }>,

  /** Live timelines per task (the SSE stream tails these). */
  events: {} as Record<string, TaskEvent[]>,
};

let seq = 0;
export function nextId(prefix: string): string {
  seq += 1;
  return `${prefix}_01JMOCK${String(seq).padStart(4, "0")}`;
}

export function pushEvent(taskId: string, event: TaskEventDraft): TaskEvent {
  const full = { id: nextId("evt"), at: new Date().toISOString(), ...event } as TaskEvent;
  (db.events[taskId] ??= []).push(full);
  return full;
}

/* Seed timelines for existing tasks (contract `TaskEventTyped` shapes). */
function seed(taskId: string, items: TaskEventDraft[]) {
  for (const item of items) pushEvent(taskId, item);
}

seed(WORKSPACE_APPROVAL_TASK, [
  { kind: "message", actor: "user", data: { content: "Ödəniş testinin işə salınmasını təsdiqlə", format: "text" } },
  { kind: "log", actor: "agent", data: { line: "Waiting for permission to run tests", stream: "stdout" } },
  { kind: "approval", actor: "agent", data: { approval_id: "apr_01JWORKSPACE", state: "requested", tool: "exec.run", risk: "write" } },
  { kind: "status", actor: "system", data: { status: "waiting_approval" } },
]);
seed(FAILED_TASK_ID, [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "file_change", actor: "agent", data: { path: "resources/views/booking/slots.blade.php", change: "modified", additions: 18, deletions: 6 } },
  { kind: "checkpoint", actor: "system", data: { checkpoint_id: "chk_01", label: "Checkpoint 1", commit: "a1c9e02", turn: 4 } },
  { kind: "file_change", actor: "agent", data: { path: "app/Http/Requests/BookingRequest.php", change: "modified", additions: 3, deletions: 1 } },
  { kind: "file_change", actor: "agent", data: { path: "config/sms.php", change: "added", additions: 9, deletions: 0 } },
  { kind: "checkpoint", actor: "system", data: { checkpoint_id: "chk_02", label: "Checkpoint 2", commit: "7be41d3", turn: 9 } },
  { kind: "tool_call", actor: "agent", data: { call_id: "call_api", tool: "tests.run", input: { command: "php artisan test" }, risk: "read" } },
  { kind: "tool_result", actor: "agent", data: { call_id: "call_api", ok: true, output: { summary: "API testləri 12/12" }, duration_ms: 18_400 } },
  { kind: "tool_call", actor: "agent", data: { call_id: "call_ui", tool: "tests.run", input: { command: "argus run .argus/ui" }, risk: "read" } },
  {
    kind: "error",
    actor: "agent",
    data: { code: "tests_failed", message: "UI testləri 7/8", detail: "Telefonda «Təsdiqlə» düyməsi ekrandan aşağı düşüb.", retryable: true },
  },
  { kind: "usage", actor: "system", data: { input_tokens: 182_000, output_tokens: 21_400, cached_tokens: 120_000, runner_seconds: 240, cost: "0.62", model: "claude-opus-5-5" } },
  { kind: "status", actor: "system", data: { status: "failed", reason: "UI testləri 7/8" } },
]);
seed("task_01JINSTA", [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "artifact", actor: "agent", data: { blob_id: "blb_01JPOSTS", name: "novruz_postlar.zip", content_type: "application/zip", size: 6_200_000 } },
  { kind: "approval", actor: "agent", data: { approval_id: "apr_01JINSTA", state: "requested", tool: "instagram.schedule", risk: "write" } },
  { kind: "status", actor: "system", data: { status: "waiting_approval" } },
]);
seed("task_01JREEL", [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "progress", actor: "agent", data: { text: "Reel üçün kadrlar hazırlanır…", percent: 40 } },
]);
seed("task_01JNGINX", [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "approval", actor: "agent", data: { approval_id: "apr_01JNGINX", state: "requested", tool: "server.exec", risk: "deploy" } },
  { kind: "status", actor: "system", data: { status: "waiting_approval" } },
]);
seed("task_01JWO2041", [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "approval", actor: "agent", data: { approval_id: "apr_01JWO2041", state: "requested", tool: "procurax.document.create", risk: "write" } },
  { kind: "status", actor: "system", data: { status: "waiting_approval" } },
]);
