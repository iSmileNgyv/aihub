"use client";

import { useEffect, useRef, useState } from "react";
import { fetchClient } from "@/lib/api/client";
import { useAction } from "@/lib/use-action";

const reconnectWindowMs = 60_000;

function isConnectionFailure(error: unknown) {
  return error instanceof TypeError || (error instanceof Response &&
    [408, 429, 500, 502, 503, 504].includes(error.status));
}

/** Probe the API directly. Realtime can reconnect while the API is still starting. */
async function waitForApi(signal: AbortSignal) {
  const deadline = Date.now() + reconnectWindowMs;
  while (!signal.aborted && Date.now() < deadline) {
    try {
      const probe = AbortSignal.any([signal, AbortSignal.timeout(3_000)]);
      const { response } = await fetchClient.GET("/me", { signal: probe, cache: "no-store" });
      if (response.ok) return true;
      if (response.status < 500 && response.status !== 429 && response.status !== 408) return false;
    } catch {
      if (signal.aborted) return false;
    }
    await new Promise((resolve) => setTimeout(resolve, 1_000));
  }
  return false;
}

export function useChatSend() {
  const action = useAction();
  const [recovering, setRecovering] = useState(false);
  const controller = useRef<AbortController>(null);

  useEffect(() => () => controller.current?.abort(), []);

  function run(send: (signal: AbortSignal) => Promise<void>) {
    let automaticRetryUsed = false;
    return action.run(async () => {
      const attempt = new AbortController();
      controller.current = attempt;
      try {
        try {
          await send(attempt.signal);
          return;
        } catch (error) {
          if (attempt.signal.aborted || automaticRetryUsed || !isConnectionFailure(error)) throw error;
          automaticRetryUsed = true;
          setRecovering(true);
          if (!(await waitForApi(attempt.signal)) || attempt.signal.aborted) throw error;
          setRecovering(false);
        }
        // The closure retains the original idempotency key and payload.
        await send(attempt.signal);
      } finally {
        controller.current = null;
        if (!attempt.signal.aborted) setRecovering(false);
      }
    });
  }

  return { ...action, recovering, run };
}
