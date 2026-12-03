import type { Schemas } from "@/lib/api/client";
import type { TaskEvent } from "@/lib/realtime";

export const workspaceModes = {
  build: "web", code: "code", source: "account_tree", tests: "science",
  server: "dns", deploy: "rocket_launch", tasks: "task_alt", resources: "folder_open", settings: "settings",
} as const;

export type WorkspaceMode = keyof typeof workspaceModes;
export type Attachment = { label: string; text: string };
export type Diagnostic = { id: string; text: string; error?: boolean; source?: string };

export function workspaceMode(value: string | null): WorkspaceMode {
  return value && Object.hasOwn(workspaceModes, value) ? value as WorkspaceMode : "tasks";
}

export function taskActive(status?: Schemas["TaskStatus"]) {
  return status === "queued" || status === "running" || status === "waiting_input" || status === "waiting_approval" || status === "waiting_plan_approval";
}

export function taskDiagnostics(events: TaskEvent[]) {
  const logs: Diagnostic[] = [];
  const problems: Diagnostic[] = [];
  for (const event of events) {
    if (event.kind === "log") logs.push({ id: event.id, text: event.data.line, error: event.data.stream === "stderr" });
    if (event.kind === "error") problems.push({ id: event.id, text: [event.data.message, event.data.detail].filter(Boolean).join(" — "), error: true });
  }
  return { logs, problems };
}

export function previewUrl(value?: string | null) {
  if (value?.startsWith("/mock/") && !value.includes("\\")) return value;
  if (!value) return;
  try {
    const url = new URL(value);
    if (["http:", "https:"].includes(url.protocol) && !url.username && !url.password) return url.href;
  } catch { return; }
}
