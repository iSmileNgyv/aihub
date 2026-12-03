import { fetchRecovering } from "./recover-fetch";
/** One server-sent event: `event:` name and the raw `data:` text. */
export type SseEvent = { event: string; data: string };

/**
 * Reads a server-sent-events response with `fetch`, because `EventSource` cannot send the Authorization header.
 * Resolves when the stream ends; rejects on a network error or a non-2xx status. Abort through `signal`.
 */
export async function readSse(url: string, headers: Record<string, string>, onEvent: (event: SseEvent) => void, signal: AbortSignal) {
  const response = await fetchRecovering(url, { headers: { ...headers, Accept: "text/event-stream" }, signal });
  if (!response.ok || !response.body) throw new Error(`SSE ${response.status}`);
  const reader = response.body.pipeThrough(new TextDecoderStream()).getReader();
  let buffer = "";
  for (;;) {
    const { value, done } = await reader.read();
    if (done) return;
    buffer += value;
    let cut = buffer.indexOf("\n\n");
    while (cut >= 0) {
      const block = buffer.slice(0, cut);
      buffer = buffer.slice(cut + 2);
      const event = parseBlock(block);
      if (event) onEvent(event);
      cut = buffer.indexOf("\n\n");
    }
  }
}

export function parseBlock(block: string): SseEvent | undefined {
  let event = "message";
  const data: string[] = [];
  for (const line of block.split("\n")) {
    if (line.startsWith(":")) continue;
    if (line.startsWith("event:")) event = line.slice(6).trim();
    else if (line.startsWith("data:")) data.push(line.slice(5).replace(/^ /, ""));
  }
  return data.length ? { event, data: data.join("\n") } : undefined;
}
