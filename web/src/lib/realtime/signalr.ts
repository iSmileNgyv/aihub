import { connectHub } from "./hub";
import { isTerminalEvent, type TaskEvent, type TaskEventsTransport } from "./types";

export function createSignalRTransport(fallback: TaskEventsTransport): TaskEventsTransport {
  return {
    subscribe(taskId, handlers, afterId) {
      const hub = connectHub("/hubs/tasks");
      let active = true;
      let lastId = afterId;
      let unsubscribeFallback: (() => void) | undefined;

      function startFallback() {
        if (!active || unsubscribeFallback) return;
        unsubscribeFallback = fallback.subscribe(taskId, handlers, lastId);
        void hub.stop();
      }

      async function subscribe() {
        await hub.invoke("SubscribeTask", taskId, lastId ?? null);
        if (active) handlers.onOpen?.();
      }

      hub.on("TaskEvent", (id: string, event: TaskEvent) => {
        if (!active || id !== taskId) return;
        lastId = event.id ?? lastId;
        handlers.onEvent(event);
        if (isTerminalEvent(event)) handlers.onClose?.();
      });
      hub.onreconnecting(() => { if (active) handlers.onReconnect?.(); });
      hub.onreconnected(() => { if (active) void subscribe().catch(startFallback); });
      hub.onclose(startFallback);
      void hub.start().then(() => active ? subscribe() : hub.stop()).catch(startFallback);

      return () => {
        active = false;
        unsubscribeFallback?.();
        void hub.stop();
      };
    },
  };
}
