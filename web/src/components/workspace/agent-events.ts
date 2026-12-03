import type { TaskEvent, TaskEventOf } from "@/lib/realtime";
import type { Diagnostic } from "./workspace-data";

export function toolTarget(input?: Record<string, unknown>) {
  const value = input?.command ?? input?.path ?? input?.url ?? input?.query;
  return typeof value === "string" ? value : undefined;
}

export function toolOutput(result: TaskEventOf<"tool_result">["data"], exitLabel: (code: number) => string) {
  const { output, error } = result;
  const content = output?.content ?? output?.summary;
  const exit = typeof output?.exit_code === "number" ? exitLabel(output.exit_code) : undefined;
  const text = typeof content === "string" ? content : content == null ? undefined : JSON.stringify(content, null, 2);
  return [text, error?.message ?? error?.code, exit].filter(Boolean).join("\n");
}

export function agentShellLines(events: TaskEvent[], exitLabel: (code: number) => string) {
  const commands = new Set<string>();
  const lines: Diagnostic[] = [];
  for (const event of events) {
    if (event.kind === "tool_call" && event.data.tool === "exec.run") {
      commands.add(event.data.call_id);
      lines.push({ id: event.id, text: `$ ${toolTarget(event.data.input) ?? event.data.tool}` });
    }
    if (event.kind === "tool_result" && commands.has(event.data.call_id)) {
      const text = toolOutput(event.data, exitLabel);
      if (text) lines.push({ id: event.id, text });
    }
    if (event.kind === "log") lines.push({ id: event.id, text: event.data.line });
  }
  return lines;
}
