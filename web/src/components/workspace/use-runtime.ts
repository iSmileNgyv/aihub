"use client";

import { useEffect, useRef, useState } from "react";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { apiSession } from "@/lib/api/session";
import { readSse } from "@/lib/api/sse";
import { publicConfig } from "@/lib/config/public";
import { useLivePolling, useProjectRealtime } from "@/lib/realtime";
import { implementedByBackend } from "@/mocks/coverage";
import type { Diagnostic } from "./workspace-data";

const realPaths: readonly string[] = implementedByBackend;
const MAX_LINES = 300;

export type RuntimeService = { name: string; kind: string; state: "starting" | "running" | "crashed" | "stopped"; exit_code?: number | null; last_lines?: string[] | null };
/** `ProjectRuntime` from the contract plus the additive fields the backend sends (see Projects QUESTIONS.md). */
export type RuntimeInfo = Omit<Schemas["ProjectRuntime"], "state"> & {
  state?: Schemas["ProjectRuntime"]["state"] | "crashed";
  preview_ref?: string | null; following_task_id?: string | null; preview_task_id?: string | null;
  preview_base_ref?: string | null; preview_can_switch?: boolean;
  preview_url?: string | null; services?: RuntimeService[]; message?: string | null; error_code?: string | null; mem_estimate_mb?: number | null;
};
export type RuntimeAction = "start" | "stop" | "restart" | "wake" | "sleep" | "show_base" | "follow_task";

/** True when the real backend runs the project (not the demo fixture). */
export function runtimeIsReal() {
  return !publicConfig().mockApi && realPaths.includes("/projects/{project_id}/runtime/actions");
}

/** Polls the runtime while it is changing; `act` posts an action and returns the problem (if any) so the UI can show it. */
export function useRuntime(projectId: string, enabled: boolean) {
  useProjectRealtime(projectId, enabled);
  const polling = useLivePolling(0) === 0;
  const query = $api.useQuery("get", "/projects/{project_id}/runtime", { params: { path: { project_id: projectId } } }, {
    enabled,
    // Pushes (ProjectRuntimeChanged) keep it fresh; poll only while the realtime connection is down.
    refetchInterval: (state) => {
      if (!polling) return false;
      const current = (state.state.data as RuntimeInfo | undefined)?.state;
      return current === "starting" ? 1500 : current === "running" ? 5000 : 10_000;
    },
  });
  const [pending, setPending] = useState(false);
  const [problem, setProblem] = useState<unknown>(null);
  const refetch = query.refetch;

  async function act(action: RuntimeAction) {
    setPending(true);
    setProblem(null);
    try {
      // Branch actions and start/stop extend the runtime action enum.
      const body = { action } as unknown as { action: "wake" };
      const { error } = await fetchClient.POST("/projects/{project_id}/runtime/actions", { params: { path: { project_id: projectId } }, body });
      if (error) setProblem(error);
      await refetch();
    } catch (failure) {
      setProblem(failure ?? new Error());
    } finally {
      setPending(false);
    }
  }

  return { runtime: query.data as RuntimeInfo | undefined, query, pending, problem, act };
}

/** Streams the service logs (SSE) while the project is up; lines are replaced on every (re)connect because the server replays the tail. */
export function useRuntimeLogs(projectId: string, live: boolean) {
  const [lines, setLines] = useState<Diagnostic[]>([]);
  const counter = useRef(0);

  useEffect(() => {
    if (!live) return;
    const abort = new AbortController();
    let retry: ReturnType<typeof setTimeout> | undefined;
    const url = `${publicConfig().apiBaseUrl}/projects/${encodeURIComponent(projectId)}/runtime/logs?tail=100`;

    function connect() {
      let first = true;
      readSse(url, apiSession.headers(), ({ event, data }) => {
        if (event !== "log") return;
        try {
          const row = JSON.parse(data) as { service?: string; stream?: string; line?: string };
          const text = row.service ? `[${row.service}] ${row.line ?? ""}` : (row.line ?? "");
          const entry = { id: `log-${counter.current++}`, text, source: row.service, error: row.stream === "stderr" };
          const reset = first;
          first = false;
          setLines((current) => [...(reset ? [] : current), entry].slice(-MAX_LINES));
        } catch { /* ignore a malformed line */ }
      }, abort.signal).catch(() => undefined).finally(() => {
        if (!abort.signal.aborted) retry = setTimeout(connect, 3000);
      });
    }
    connect();
    return () => { abort.abort(); clearTimeout(retry); };
  }, [projectId, live]);

  return live ? lines : [];
}
