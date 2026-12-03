"use client";

import { useEffect, useRef, useState } from "react";
import { apiSession } from "@/lib/api/session";
import { readSse } from "@/lib/api/sse";
import { publicConfig } from "@/lib/config/public";
import type { Diagnostic } from "./workspace-data";

const MAX_LINES = 1000;

/** Streams a deployment's log (SSE `GET …/deployments/{id}/logs`); resumes after the last log id when the connection drops. */
export function useDeployLogs(projectId: string, deploymentId: string, enabled: boolean, attempt = 0) {
  const [lines, setLines] = useState<Diagnostic[]>([]);
  const [state, setState] = useState<"idle" | "live" | "ended" | "error">("idle");
  const lastId = useRef(0);

  useEffect(() => {
    if (!enabled) return;
    const abort = new AbortController();
    let retry: ReturnType<typeof setTimeout> | undefined;
    lastId.current = 0;
    // eslint-disable-next-line react-hooks/set-state-in-effect -- a new deployment starts from an empty log
    setLines([]);
    setState("live");

    function connect() {
      const url = `${publicConfig().apiBaseUrl}/projects/${encodeURIComponent(projectId)}/deployments/${encodeURIComponent(deploymentId)}/logs?after=${lastId.current}`;
      let ended = false;
      readSse(url, apiSession.headers(), ({ event, data }) => {
        if (event === "end") { ended = true; setState("ended"); return; }
        if (event !== "log") return;
        try {
          const row = JSON.parse(data) as { id?: number; step?: string; stream?: string; line?: string };
          if (typeof row.id === "number") lastId.current = row.id;
          const entry = { id: `dpl-log-${row.id ?? lastId.current}`, text: `[${row.step ?? ""}] ${row.line ?? ""}`, source: row.step, error: row.stream === "stderr" };
          setLines((current) => [...current, entry].slice(-MAX_LINES));
        } catch { /* ignore a malformed line */ }
      }, abort.signal).catch(() => setState("error")).finally(() => {
        if (!abort.signal.aborted && !ended) retry = setTimeout(connect, 2000);
      });
    }
    connect();
    return () => { abort.abort(); clearTimeout(retry); };
  }, [projectId, deploymentId, enabled, attempt]);

  return { lines, state };
}
