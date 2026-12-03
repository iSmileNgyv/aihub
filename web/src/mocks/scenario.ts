import type { ChatMessageMetadata } from "@/components/chat/chat-timeline";
import type { Schemas } from "@/lib/api/client";
import type { TaskEventDraft } from "@/lib/realtime/types";
import { db, nextId, pushEvent } from "./db";

type Task = (typeof db.tasks)[number];
type Step = TaskEventDraft | (Omit<Extract<TaskEventDraft, { kind: "message" }>, "data"> & {
  data: Extract<TaskEventDraft, { kind: "message" }>["data"] & ChatMessageMetadata;
});
const STEP_MS = 650;

function setStatus(taskId: string, status: Schemas["TaskStatus"]) {
  const task = db.tasks.find((t) => t.id === taskId);
  if (!task) return;
  task.status = status;
  if (status === "running" && !task.started_at) task.started_at = new Date().toISOString();
  if (status === "succeeded" || status === "failed" || status === "cancelled") {
    task.finished_at = new Date().toISOString();
    task.stop_reason = status === "succeeded" ? "done" : status === "cancelled" ? "cancelled" : "error";
  }
}

/** Emits steps one by one (this is what makes the chat "stream" in mock mode). */
function play(taskId: string, steps: (Step | (() => Step))[]) {
  const callIds = new Map<string, string>();
  steps.forEach((step, index) => {
    setTimeout(() => {
      if (db.tasks.find((task) => task.id === taskId)?.status === "cancelled") return;
      const value = typeof step === "function" ? step() : structuredClone(step);
      if (value.kind === "tool_call" || value.kind === "tool_result") {
        const originalId = value.data.call_id;
        const callId = callIds.get(originalId) ?? nextId("call");
        callIds.set(originalId, callId);
        value.data.call_id = callId;
      }
      pushEvent(taskId, value);
      const task = db.tasks.find((t) => t.id === taskId);
      if (value.kind === "status") setStatus(taskId, value.data.status);
      if (value.kind === "usage" && task) {
        task.cost = value.data.cost;
        task.usage = value.data;
      }
      if (value.kind === "file_change" && task) task.review = "pending";
      if (value.kind === "message" && value.actor === "agent" && task) {
        task.summary = value.data.content;
        if (task.conversation_id) {
          (db.messages[task.conversation_id] ??= []).push({
            id: nextId("msg"),
            role: "agent",
            content: value.data.content,
            task_id: taskId,
            author_id: null,
            created_at: new Date().toISOString(),
          });
        }
      }
    }, STEP_MS * (index + 1));
  });
}

/** A passing test run for the task (GET /tasks/{id}/tests). */
function recordGreenTests(taskId: string) {
  const at = new Date().toISOString();
  (db.testRuns[taskId] ??= []).unshift({
    id: nextId("tst"),
    task_id: taskId,
    command: "argus run .argus/ui",
    status: "passed",
    totals: { passed: 8, failed: 0, skipped: 1 },
    duration_ms: 41_200,
    coverage: 78.4,
    cases: [{ name: "Ödəniş (söndürülüb)", suite: "ui/dev", status: "skipped", duration_ms: 0, message: "spec-də yoxdur", stack: null }],
    log_blob_id: null,
    started_at: at,
    finished_at: at,
  });
}

const fixSteps: Step[] = [
  { kind: "status", actor: "system", data: { status: "running" } },
  { kind: "thinking", actor: "agent", data: { text: "Tapşırığı təhlil edirəm…" } },
  { kind: "tool_call", actor: "agent", data: { call_id: "call_read", tool: "fs.read", input: { path: "resources/views/booking/form.blade.php" }, risk: "read" } },
  { kind: "file_change", actor: "agent", data: { path: "resources/views/booking/form.blade.php", change: "modified", additions: 7, deletions: 2 } },
  { kind: "tool_call", actor: "agent", data: { call_id: "call_tests", tool: "exec.run", input: { command: "argus run .argus/ui" }, risk: "read" } },
  { kind: "tool_result", actor: "agent", data: { call_id: "call_tests", ok: true, output: { content: "UI testləri 8/8", exit_code: 0 }, duration_ms: 41_200 } },
  { kind: "usage", actor: "system", data: { input_tokens: 48_000, output_tokens: 6_100, runner_seconds: 95, cost: "0.18", model: "claude-opus-5-5" } },
  { kind: "message", actor: "agent", data: { content: "Hazırdır: düymə telefonda görünür, bütün testlər keçdi.", format: "markdown" } },
  { kind: "status", actor: "system", data: { status: "succeeded" } },
];

function markTestsReady(projectId: string | null | undefined) {
  const project = db.projects.find((p) => p.id === projectId);
  const test = project?.readiness?.find((r) => r.step === "test");
  if (test) {
    test.status = "ready";
    test.message = "UI testləri 8/8";
    delete test.action;
  }
}

function finishGreen(task: Task): Step {
  markTestsReady(task.project_id);
  recordGreenTests(task.id ?? "");
  return { kind: "status", actor: "system", data: { status: "succeeded" } };
}

const MOCK_PLAN = "- [ ] Xətanı təkrarla\n- [ ] Əlaqəli faylları müəyyən et\n- [ ] Dəyişiklik və test addımlarını təklif et";

function mockPlan(state: "proposed" | "approved" | "rejected", content: string) {
  const steps = [...content.matchAll(/^\s*(?:[-*+]\s+(?:\[[ xX]\]\s+)?|\d+[.)]\s+)(\S.*)$/gm)].map(([, text]) => ({ text: text.trim() }));
  return { state, content, steps };
}

/** Approve (optionally edited) lets the same agent continue in agent mode; reject cancels. */
export function planDecisionScenario(task: Task, decision: "approve" | "reject", plan?: string) {
  const taskId = task.id ?? "";
  const current = [...(db.events[taskId] ?? [])].reverse().find((event) => event.kind === "plan");
  const content = plan?.trim() || (current?.kind === "plan" ? current.data.content : MOCK_PLAN);
  if (decision === "reject") {
    task.status = "cancelled";
    task.stop_reason = "cancelled";
    task.finished_at = new Date().toISOString();
    pushEvent(taskId, { kind: "plan", actor: "user", data: mockPlan("rejected", content) });
    pushEvent(taskId, { kind: "status", actor: "system", data: { status: "cancelled", reason: "cancelled" } });
    return;
  }
  task.mode = "agent";
  task.status = "queued";
  pushEvent(taskId, { kind: "plan", actor: "user", data: mockPlan("approved", content) });
  pushEvent(taskId, { kind: "status", actor: "system", data: { status: "queued" } });
  play(taskId, [...fixSteps.slice(0, -1), () => finishGreen(task)]);
}

/** Starts the scripted agent run for a new task based on what the user asked. */
export function startScenario(task: Task, input: string, requestId?: string) {
  const taskId = task.id ?? "";
  const data = { content: input, format: "text", request_id: requestId } as const;
  pushEvent(taskId, { kind: "message", actor: "user", data });
  if (input === "CLI setup failed fixture") {
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "error", actor: "system", data: { code: "task_execution_failed", message: "The claude CLI is not installed on this station", retryable: false } },
      { kind: "status", actor: "system", data: { status: "failed" } },
    ]);
    return;
  }
  if (input === "Stream the chat fixture" || input === "CLI setup recovered fixture") {
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "tool_call", actor: "agent", data: { call_id: "live_read", tool: "fs.read", input: { path: "fixture.txt" }, risk: "read" } },
      { kind: "message", actor: "agent", data: { content: "First chunk", format: "text", stream_id: "live", stream_mode: "delta" } },
      { kind: "message", actor: "agent", data: { content: " arrives", format: "text", stream_id: "live", stream_mode: "delta" } },
      { kind: "message", actor: "agent", data: { content: "First chunk arrives.", format: "text", stream_id: "live", stream_mode: "final" } },
      { kind: "status", actor: "system", data: { status: "succeeded" } },
    ]);
    return;
  }
  const agent = db.agents.find((candidate) => candidate.id === task.agent_id);
  if (!task.project_id && agent?.tools?.some((tool) => tool.startsWith("iiko."))) {
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "message", actor: "agent", data: { content: "Qaimə və anbar sənədlərini sağdakı vərəqlərdən aça bilərsiniz. Qiymət fərqləri Tutuşdurma bölməsində görünür.", format: "text" } },
      { kind: "status", actor: "system", data: { status: "succeeded" } },
    ]);
    return;
  }
  const mode = task.mode;
  if (mode === "plan") {
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "thinking", actor: "agent", data: { text: "Kodu oxuyuram…" } },
      { kind: "plan", actor: "agent", data: mockPlan("proposed", MOCK_PLAN) },
      { kind: "status", actor: "system", data: { status: "waiting_plan_approval" } },
    ]);
    return;
  }
  if (mode === "ask") {
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "message", actor: "agent", data: { format: "markdown", content: "Önizləmə xətası dəyər mövcud olmadan statusun oxunduğunu göstərir." } },
      { kind: "status", actor: "system", data: { status: "succeeded" } },
    ]);
    return;
  }
  if (/yayım|yayimla|deploy|publish|опубликуй/i.test(input)) {
    const approvalId = nextId("apr");
    play(taskId, [
      { kind: "status", actor: "system", data: { status: "running" } },
      { kind: "tool_call", actor: "agent", data: { call_id: "call_build", tool: "exec.run", input: { command: "composer build && php artisan test" }, risk: "read" } },
      { kind: "tool_result", actor: "agent", data: { call_id: "call_build", ok: true, output: { summary: "Build ✓ · testlər 20/20" } } },
      () => {
        db.approvals.unshift({
          id: approvalId,
          task_id: taskId,
          tool: "project.deploy",
          risk: "deploy",
          status: "pending",
          requires_otp: true,
          decided_by: null,
          created_at: new Date().toISOString(),
          input: { project: "Rezervasiya saytı", target: "bistro-prod", branch: "main", downtime: "yoxdur" },
        });
        return { kind: "approval", actor: "agent", data: { approval_id: approvalId, state: "requested", tool: "project.deploy", risk: "deploy" } };
      },
      { kind: "status", actor: "system", data: { status: "waiting_approval" } },
    ]);
    return;
  }
  play(taskId, [...fixSteps.slice(0, -1), () => finishGreen(task)]);
}

export function resumeScenario(task: Task, fromCheckpoint?: string) {
  play(task.id ?? "", [
    { kind: "status", actor: "system", data: { status: "running" } },
    { kind: "progress", actor: "system", data: { text: `${fromCheckpoint ?? "Son checkpoint"}-dən davam edilir` } },
    ...fixSteps.slice(2, -2),
    () => finishGreen(task),
  ]);
}

export function inputScenario(task: Task, content: string, requestId?: string) {
  if (task.mode === "plan" || task.mode === "ask") {
    startScenario(task, content, requestId);
    return;
  }
  const data = { content, format: "text", request_id: requestId } as const;
  pushEvent(task.id ?? "", { kind: "message", actor: "user", data });
  play(task.id ?? "", [
    { kind: "status", actor: "system", data: { status: "running" } },
    { kind: "progress", actor: "agent", data: { text: "Seçiminiz tətbiq edildi, testlər yenidən işləyir" } },
    { kind: "tool_call", actor: "agent", data: { call_id: "call_retest", tool: "exec.run", input: { command: "argus run .argus/ui" }, risk: "read" } },
    { kind: "tool_result", actor: "agent", data: { call_id: "call_retest", ok: true, output: { content: "Testlər yaşıl", exit_code: 0 } } },
    () => finishGreen(task),
  ]);
}

export function decisionScenario(approval: Schemas["Approval"]) {
  const taskId = approval.task_id ?? "";
  const approved = approval.status === "approved";
  play(taskId, [
    { kind: "approval", actor: "user", data: { approval_id: approval.id ?? "", state: approved ? "approved" : "rejected", tool: approval.tool, risk: approval.risk, decided_by: approval.decided_by ?? null } },
    ...(approved
      ? ([
          { kind: "status", actor: "system", data: { status: "running" } },
          { kind: "tool_call", actor: "agent", data: { call_id: "call_approved", tool: approval.tool ?? "tool", input: approval.input, risk: approval.risk } },
          { kind: "tool_result", actor: "agent", data: { call_id: "call_approved", ok: true, output: { content: `${approval.tool} icra olundu`, exit_code: 0 } } },
          { kind: "usage", actor: "system", data: { cost: "0.05" } },
          { kind: "status", actor: "system", data: { status: "succeeded" } },
        ] satisfies Step[])
      : ([
          { kind: "message", actor: "agent", data: { content: "Rədd edildi — heç nə dəyişmədi.", format: "text" } },
          { kind: "status", actor: "system", data: { status: "cancelled" } },
        ] satisfies Step[])),
  ]);
}
