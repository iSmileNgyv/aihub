import type { AgentTask } from "@/lib/api/extensions";
import type { TaskEvent, TaskEventOf } from "@/lib/realtime";

export interface ChatMessageMetadata {
  request_id?: string;
  stream_id?: string;
  stream_mode?: "delta" | "snapshot" | "final";
}

type ChatMessageData = TaskEventOf<"message">["data"] & ChatMessageMetadata;

export function messageData(event: TaskEventOf<"message">): ChatMessageData {
  return event.data;
}

/** Keep an outgoing message until the matching server event arrives, even across retries. */
export function awaitingMessage(events: TaskEvent[], requestId: string): boolean {
  return !events.some((event) => event.kind === "message" && event.actor === "user" && messageData(event).request_id === requestId);
}

type ChatTask = Pick<AgentTask, "agent_id" | "project_id" | "engine" | "status" | "finished_at">;

export function latestSuccessfulRun(task: ChatTask | undefined, history: ChatTask[] = []): number {
  if (!task?.agent_id) return 0;
  return history.reduce((latest, candidate) =>
    candidate.status === "succeeded" && candidate.agent_id === task.agent_id &&
    candidate.project_id === task.project_id && candidate.engine?.provider === task.engine?.provider && candidate.finished_at
      ? Math.max(latest, Date.parse(candidate.finished_at)) : latest, 0);
}

export function isMissingCliMessage(message: string | null | undefined): boolean {
  return /^The (claude|codex|agy) CLI is not installed on this station$/.test(message ?? "");
}

export function withoutRecoveredCliErrors(events: TaskEvent[], successfulAt: number): TaskEvent[] {
  return events.filter((event) => event.kind !== "error" || Date.parse(event.at) >= successfulAt ||
    (event.data.code !== "engine_unavailable" &&
      (event.data.code !== "task_execution_failed" || !isMissingCliMessage(event.data.message))));
}

/** Render one bubble per streamed text block. A completed snapshot replaces its accumulated deltas. */
export function mergeChatMessages(events: TaskEvent[]): TaskEvent[] {
  const messages: TaskEvent[] = [];
  const active = new Map<string, number>();
  const seen = new Set<string>();
  for (const event of events) {
    if (seen.has(event.id)) continue;
    seen.add(event.id);
    const data = event.kind === "message" && event.actor === "agent" ? messageData(event) : undefined;
    const streamId = data?.stream_id;
    if (!data || !streamId || event.kind !== "message") {
      messages.push(event);
      continue;
    }
    const index = active.get(streamId);
    if (index === undefined) {
      messages.push(event);
      if (data.stream_mode !== "final") active.set(streamId, messages.length - 1);
      continue;
    }
    const previous = messages[index] as TaskEventOf<"message">;
    const content = data.stream_mode === "delta" ? previous.data.content + data.content : data.content;
    messages[index] = { ...previous, data: { ...data, content } };
    if (data.stream_mode === "final") active.delete(streamId);
  }
  return messages;
}
