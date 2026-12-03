import type { Schemas } from "@/lib/api/client";
import { db, nextId } from "./db";
import type { OpenApiHttp } from "./handlers-ext";
import { notFound, problem } from "./http-utils";

/**
 * Detection and AI setup for repositories whose address contains "mock-live" (the wizard runs its real flow for them, see AddProject).
 * A repository containing "noagent" has no AI agent configured.
 */
type Service = Schemas["ProjectService"];
const saved = new Map<string, Service[]>();
const runs = new Map<string, { project: string; polls: number }>();

const stackOptions = ["php", "laravel", "node", "python", "go", "rust", "spring", "dotnet-web", "other"];
const unknown = (name: string, path: string): Service => ({
  name, kind: "app", role: "backend", path, stack_id: "other", port: null, preview: true, enabled: true, confidence: 0.5, needs_input: true, source: "compose",
});

function repoOf(projectId: string) { return db.projects.find(({ id }) => id === projectId)?.repo?.url ?? ""; }

export function detectionHandlers(http: OpenApiHttp) {
  return [
    http.get("/projects/{project_id}/detection", ({ params, response }) => {
      const done = saved.get(params.project_id);
      if (done) return response(200).json({ project_id: params.project_id, status: "done", confidence: 1, services: done, log: [], questions: [], scanned_at: "2026-11-30T10:30:00Z" });
      return response(200).json({
        project_id: params.project_id, status: "needs_input", confidence: 0.5,
        services: [unknown("php", "php"), unknown("web-terminal", "web-terminal")],
        log: [{ at: "2026-11-30T10:00:00Z", path: "docker-compose.yml", level: "warn", message: "Compose service 'php' builds php but no stack was recognised" }],
        questions: [
          { service: "php", text: "Which stack does 'php' use?", options: stackOptions },
          { service: "web-terminal", text: "Which stack does 'web-terminal' use?", options: stackOptions },
        ],
        actions: [{ label: "Let AI set it up", method: "POST", href: `/projects/${params.project_id}/detection/ai-setup` }],
        scanned_at: "2026-11-30T10:00:00Z",
      });
    }),
    http.put("/projects/{project_id}/detection/services", async ({ params, request, response }) => {
      const body = await request.json();
      saved.set(params.project_id, body.services ?? []);
      const project = db.projects.find(({ id }) => id === params.project_id);
      if (project) project.profile_status = "confirmed";
      return response(200).json({ project_id: params.project_id, status: "done", confidence: 1, services: body.services ?? [], log: [], questions: [], scanned_at: "2026-11-30T10:30:00Z" });
    }),
    http.post("/projects/{project_id}/detection/ai-setup", ({ params, response }) => {
      if (repoOf(params.project_id).includes("noagent")) {
        return problem(409, "No AI account is connected", "ai_setup_agent_missing", "Add an AI account.", [{ label: "Add account", method: "GET", href: "/settings/models" }]);
      }
      const id = nextId("tsk");
      runs.set(id, { project: params.project_id, polls: 0 });
      db.tasks.unshift({ id, agent_id: "agt_mock", agent_version: 1, project_id: params.project_id, status: "running", mode: "ask", cost: "0",
        created_at: new Date().toISOString() } as unknown as (typeof db.tasks)[number]);
      return response(202).json({ task_id: id, status: "running", cost: "0" });
    }),
    http.get("/projects/{project_id}/detection/ai-setup/{task_id}", ({ params, response }) => {
      const run = runs.get(params.task_id);
      const task = db.tasks.find(({ id }) => id === params.task_id);
      if (!run || run.project !== params.project_id || !task) return notFound("AI setup");
      if (task.status === "cancelled") return response(200).json({ task_id: params.task_id, status: "cancelled", cost: "0.0042" });
      run.polls += 1;
      if (run.polls < 2) return response(200).json({ task_id: params.task_id, status: "running", cost: "0.0021" });
      task.status = "succeeded";
      return response(200).json({
        task_id: params.task_id, status: "proposed", cost: "0.0310", notes: "php: PHP built-in server on public/. Check the database settings.",
        services: [
          { name: "php", kind: "app", role: "backend", path: "php", stack_id: "php", port: 8000, preview: true, enabled: true, confidence: 0.8, needs_input: false, source: "ai",
            commands: { install: "composer install", run: "php -S 0.0.0.0:8000 -t public" }, command_sources: { install: "ai", run: "ai" } },
          { name: "db", kind: "service", role: "database", stack_id: "mysql", image: "mysql:8", preview: true, enabled: true, confidence: 0.8, needs_input: false, source: "ai" },
        ],
      });
    }),
  ];
}
