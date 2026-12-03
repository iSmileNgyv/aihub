import { connectHub } from "./hub";

export function subscribeTerminal(id: string, sink: {
  output: (data: Uint8Array) => void;
  ready: (ready: boolean) => void;
  closed: (reason: string) => void;
  error: (error: unknown) => void;
}) {
  const hub = connectHub("/hubs/terminal");
  let active = true;
  let attached = false;
  function failure(error: unknown) {
    if (active) sink.error(error);
  }
  async function attach() {
    if (!active) return;
    await hub.invoke("Attach", id);
    if (!active) return;
    attached = true;
    sink.ready(true);
  }
  hub.on("Output", (sessionId: string, data: string) => {
    if (!active || sessionId !== id) return;
    try { sink.output(Uint8Array.from(atob(data), (char) => char.charCodeAt(0))); }
    catch (error) { failure(error); }
  });
  hub.on("SessionClosed", (sessionId: string, reason: string) => {
    if (!active || sessionId !== id) return;
    attached = false;
    sink.closed(reason);
    void hub.stop();
  });
  hub.onreconnecting(() => { attached = false; if (active) sink.ready(false); });
  hub.onreconnected(() => void attach().catch(failure));
  hub.onclose((error) => {
    if (attached || error) failure(error ?? new Error());
    attached = false;
  });
  void hub.start().then(attach).catch(failure);

  return {
    input: (input: string) => {
      if (!attached) return;
      const bytes = new TextEncoder().encode(input);
      let binary = "";
      for (const byte of bytes) binary += String.fromCharCode(byte);
      void hub.invoke("Input", id, btoa(binary)).catch(failure);
    },
    resize: (cols: number, rows: number) => {
      if (attached) void hub.invoke("Resize", id, cols, rows).catch(failure);
    },
    dispose: () => {
      active = false;
      if (attached) void hub.invoke("Detach", id).catch(() => undefined).finally(() => hub.stop());
      else void hub.stop();
    },
  };
}
