import { fetchRecovering } from "@/lib/api/recover-fetch";
import { apiSession } from "@/lib/api/session";
import { isTerminalEvent, TaskStreamError, type TaskEvent, type TaskEventsTransport } from "./types";

interface SseMessage {
  id?: string;
  event?: string;
  data: string;
}

/** Minimal text/event-stream parser (fetch-based so the Bearer header can be sent). */
export async function* readSse(body: ReadableStream<Uint8Array>): AsyncGenerator<SseMessage> {
  const reader = body.pipeThrough(new TextDecoderStream() as unknown as ReadableWritablePair<string, Uint8Array>).getReader();
  let buffer = "";
  try {
    while (true) {
      const { value, done } = await reader.read();
      if (done) break;
      buffer += value;
      let boundary = buffer.search(/\r?\n\r?\n/);
      while (boundary !== -1) {
        const raw = buffer.slice(0, boundary);
        buffer = buffer.slice(boundary).replace(/^\r?\n\r?\n/, "");
        const message: SseMessage = { data: "" };
        const data: string[] = [];
        for (const line of raw.split(/\r?\n/)) {
          if (!line || line.startsWith(":")) continue;
          const colon = line.indexOf(":");
          const field = colon === -1 ? line : line.slice(0, colon);
          const val = colon === -1 ? "" : line.slice(colon + 1).replace(/^ /, "");
          if (field === "id") message.id = val;
          else if (field === "event") message.event = val;
          else if (field === "data") data.push(val);
        }
        message.data = data.join("\n");
        if (message.data) yield message;
        boundary = buffer.search(/\r?\n\r?\n/);
      }
    }
  } finally {
    await reader.cancel().catch(() => {});
    reader.releaseLock();
  }
}

export function createSseTransport(baseUrl: () => string): TaskEventsTransport {
  return {
    subscribe(taskId, handlers, afterId) {
      const controller = new AbortController();
      let lastEventId = afterId;
      let attempts = 0;
      let finished = false;
      let retry: ReturnType<typeof setTimeout> | undefined;

      const connect = async (): Promise<void> => {
        try {
          const headers: Record<string, string> = { Accept: "text/event-stream", ...apiSession.headers() };
          if (lastEventId) headers["Last-Event-ID"] = lastEventId;
          const response = await fetchRecovering(`${baseUrl()}/tasks/${encodeURIComponent(taskId)}/events`, {
            headers,
            signal: controller.signal,
          });
          if (!response.ok || !response.body) {
            if (response.status >= 400 && response.status < 500 && response.status !== 408 && response.status !== 429) {
              handlers.onError?.(new TaskStreamError(response.status));
              return;
            }
            throw new TaskStreamError(response.status);
          }
          handlers.onOpen?.();
          for await (const message of readSse(response.body)) {
            if (controller.signal.aborted) return;
            if (message.event === "stream_error") {
              const { status } = JSON.parse(message.data) as { status: number };
              handlers.onError?.(new TaskStreamError(status));
              return;
            }
            const event = JSON.parse(message.data) as TaskEvent;
            attempts = 0;
            lastEventId = message.id || event.id || lastEventId;
            handlers.onEvent(event);
            if (event.kind === "status") finished = isTerminalEvent(event);
          }
          if (finished) {
            handlers.onClose?.();
            return;
          }
        } catch (error) {
          if (controller.signal.aborted) return;
          if (attempts >= 5) {
            handlers.onError?.(error);
            return;
          }
        }
        // Stream dropped before the task finished: resume from Last-Event-ID with backoff.
        if (!controller.signal.aborted && !finished) {
          if (attempts >= 5) {
            handlers.onError?.(new Error("The event stream closed unexpectedly."));
            return;
          }
          handlers.onReconnect?.();
          retry = setTimeout(() => void connect(), Math.min(1000 * 2 ** attempts++, 15000));
        }
      };

      void connect();
      return () => {
        clearTimeout(retry);
        controller.abort();
      };
    },
  };
}
