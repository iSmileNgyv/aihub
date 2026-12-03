import type { Schemas } from "@/lib/api/client";

/**
 * A timeline event, typed by `kind` (contract `TaskEventTyped`: oneOf + discriminator).
 * Unknown future kinds may still arrive over the wire — consumers must ignore them (default branch).
 */
export type TaskEvent = Schemas["TaskEventTyped"];
export type TaskEventKind = TaskEvent["kind"];
export type TaskEventOf<K extends TaskEventKind> = Extract<TaskEvent, { kind: K }>;
/** An event before the server stamps `id` and `at` (distributive, so `data` stays tied to `kind`). */
export type TaskEventDraft = TaskEvent extends infer E ? (E extends TaskEvent ? Omit<E, "id" | "at"> : never) : never;

export interface TaskEventHandlers {
  onEvent: (event: TaskEvent) => void;
  onOpen?: () => void;
  onReconnect?: () => void;
  onError?: (error: unknown) => void;
  /** Stream ended normally (task reached a terminal status). */
  onClose?: () => void;
}

/**
 * Live task timeline transport. The UI depends only on this interface, so the SSE
 * implementation (GET /tasks/{id}/events) can be replaced by SignalR (/hubs/tasks) without
 * touching components. Returns an unsubscribe function.
 */
export interface TaskEventsTransport {
  subscribe(taskId: string, handlers: TaskEventHandlers, afterId?: string): () => void;
}

export class TaskStreamError extends Error {
  readonly status: number;

  constructor(status: number) {
    super(`Task event stream returned HTTP ${status}`);
    this.status = status;
  }
}

// Mirrors TaskWire.IsTerminal. Waiting states keep the stream open for follow-ups.
export const TERMINAL_STATUSES = ["succeeded", "failed", "cancelled", "paused"] as const;

export function isTerminalEvent(event: TaskEvent): boolean {
  return event.kind === "status" && (TERMINAL_STATUSES as readonly string[]).includes(event.data?.status ?? "");
}
