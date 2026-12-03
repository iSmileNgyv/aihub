import { publicConfig } from "@/lib/config/public";
import { createSignalRTransport } from "./signalr";
import { createSseTransport } from "./sse";
import type { TaskEventsTransport } from "./types";

export * from "./types";
export { invalidatePaths, useLiveConnected, useLivePolling, useProjectRealtime, useRealtimeSync } from "./live";

let transport: TaskEventsTransport | undefined;

export function getTaskEventsTransport(): TaskEventsTransport {
  if (!transport) {
    const config = publicConfig();
    const sse = createSseTransport(() => publicConfig().apiBaseUrl);
    transport = !config.mockApi && config.taskEventsTransport === "signalr" ? createSignalRTransport(sse) : sse;
  }
  return transport;
}
