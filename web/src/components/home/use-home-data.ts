"use client";

import { useQueries } from "@tanstack/react-query";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { useRunnerMetrics } from "@/components/catalog/use-servers";
import { $api, type Schemas } from "@/lib/api/client";

const NEAR_LIMIT = 0.85;
const MIB = 1024 * 1024;

export type Attention =
  | { kind: "approval"; id: string; approval: Schemas["Approval"]; project?: string }
  | { kind: "pr"; id: string; pr: Schemas["PullRequest"]; project?: string }
  | { kind: "deploy"; id: string; projectId: string; project?: string }
  | { kind: "runtime"; id: string; projectId: string; project?: string }
  | { kind: "memory"; id: string; name: string; percent: number; projectId?: string };

export type TodayItem = { id: string; at: Date; title: string; auto: boolean };

const sameDay = (a: Date, b: Date) => a.toDateString() === b.toDateString();

/** Real data behind "Needs you" and "Today". Per-project lookups are capped to keep the page light. */
export function useHomeData(projects: Schemas["Project"][], tasks: Schemas["Task"][], approvals: Schemas["Approval"][]) {
  const { can } = usePermissions();
  const ids = projects.flatMap(({ id }) => id ? [id] : []);
  const name = (id?: string | null) => projects.find((project) => project.id === id)?.name ?? undefined;
  const work = $api.useQuery("get", "/work-items", { params: { query: { limit: 100 } } }, { enabled: can(P.workItemsRead), refetchInterval: 60_000 });
  const runners = $api.useQuery("get", "/runners", {}, { enabled: can(P.runnersRead), staleTime: 60_000 });
  const prs = useQueries({ queries: ids.map((id) => $api.queryOptions("get", "/projects/{project_id}/pull-requests", { params: { path: { project_id: id }, query: { state: "open", limit: 20 } } }, { refetchInterval: 60_000 })) });
  const deployments = useQueries({ queries: ids.slice(0, 12).map((id) => $api.queryOptions("get", "/projects/{project_id}/deployments", { params: { path: { project_id: id }, query: { limit: 1 } } }, { refetchInterval: 60_000 })) });
  const online = (runners.data ?? []).filter(({ status, id }) => status === "online" && id).slice(0, 6);
  const metrics = useRunnerMetrics(online, 60_000);

  const attention: Attention[] = [];
  for (const approval of approvals) {
    if (approval.id && approval.status === "pending") {
      attention.push({ kind: "approval", id: approval.id, approval, project: name(tasks.find(({ id }) => id === approval.task_id)?.project_id) });
    }
  }
  prs.forEach(({ data }) => data?.items?.forEach((pr) => {
    if (pr.id && pr.state === "open") attention.push({ kind: "pr", id: pr.id, pr, project: name(pr.project_id) });
  }));
  deployments.forEach(({ data }) => {
    const last = data?.items?.[0];
    if (last?.id && last.project_id && last.status === "failed") attention.push({ kind: "deploy", id: last.id, projectId: last.project_id, project: name(last.project_id) });
  });
  for (const project of projects) {
    const runtime = project.runtime;
    if (!project.id || !runtime) continue;
    const ratio = runtime.mem_used_bytes && runtime.ram_limit_mb ? runtime.mem_used_bytes / (runtime.ram_limit_mb * MIB) : 0;
    if (runtime.state === "stopped") attention.push({ kind: "runtime", id: `rt_${project.id}`, projectId: project.id, project: project.name });
    else if (ratio >= NEAR_LIMIT) attention.push({ kind: "memory", id: `mem_${project.id}`, name: project.name ?? project.id, percent: Math.round(ratio * 100), projectId: project.id });
  }
  metrics.forEach(({ data }, index) => {
    const current = (data as Schemas["RunnerMetrics"] | undefined)?.current;
    const total = current?.mem_total_bytes;
    const used = current?.mem_used_bytes;
    const runner = online[index];
    if (total && used && runner?.id && used / total >= NEAR_LIMIT) attention.push({ kind: "memory", id: `srv_${runner.id}`, name: runner.name ?? runner.id, percent: Math.round(used / total * 100) });
  });

  const now = new Date();
  const today: TodayItem[] = [];
  for (const item of work.data?.items ?? []) {
    const schedule = item.schedule;
    const when = [schedule?.starts_at, schedule?.next_run_at].map((value) => value ? new Date(value) : undefined).find((date) => date && sameDay(date, now));
    if (item.id && when && item.status_category !== "done") today.push({ id: item.id, at: when, title: item.title ?? item.key ?? "", auto: schedule?.auto_start ?? false });
  }
  today.sort((a, b) => a.at.getTime() - b.at.getTime());

  return { attention, today, work, runners };
}
