"use client";

import { useQueries } from "@tanstack/react-query";
import { $api, type Schemas } from "@/lib/api/client";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { publicConfig } from "@/lib/config/public";

import { mockProjectAllocations } from "@/mocks/code-demo";

export const MiB = 1024 ** 2;

export function projectAllocation(project: Schemas["Project"]) {
  if (project.runtime?.vps_id) return { runnerId: project.runtime.vps_id, port: undefined };
  if (project.runtime?.server_id) return { runnerId: project.runtime.server_id, port: project.runtime.port };
  const runnerId = project.profile?.runner_id;
  if (typeof runnerId === "string") {
    const port = project.profile?.preview_port;
    return { runnerId, port: typeof port === "number" ? port : undefined };
  }
  return publicConfig().mockApi ? mockProjectAllocations[project.id ?? ""] : undefined;
}

export function useServers() {
  const { platformAdmin, can } = usePermissions();
  const runners = $api.useQuery("get", "/runners", {}, { enabled: can(P.runnersRead), refetchInterval: 10_000 });
  const vps = $api.useQuery("get", "/vps", {}, { enabled: can(P.runnersRead), refetchInterval: 5_000 });
  const entries = (runners.data ?? []).filter((runner) => !!runner.id && runner.kind === "station" &&
    (!runner.platform_managed || platformAdmin) && runner.status !== "revoked");
  const metrics = useRunnerMetrics(entries, 30_000);

  const cards = entries.map((runner, index) => ({ runner, metrics: metrics[index], managed: false as const }));
  const managed = (vps.data?.instances ?? []).map((server) => ({
    runner: { id: server.id, name: server.name, status: server.online && !server.busy ? "online" : "offline" } satisfies Schemas["Runner"],
    metrics: undefined,
    managed: true as const,
  }));
  const stations = cards.filter(({ runner }) => !runner.platform_managed);
  const platformStations = cards.filter(({ runner }) => runner.platform_managed);
  return { runners, vps, stations, platformStations, servers: [...stations, ...managed] };
}

export function useRunnerMetrics(runners: Schemas["Runner"][], refetchInterval: number) {
  const { can } = usePermissions();
  const canReadAll = can(P.runnersMetrics);
  const runnerPermissions = useQueries({
    queries: runners.map(({ id }) => $api.queryOptions("get", "/me/permissions", {
      params: { query: { resource: `runner:${id}` } },
    }, { enabled: Boolean(id) && !canReadAll, staleTime: 60_000 })),
  });
  return useQueries({
    queries: runners.map(({ id }, index) => $api.queryOptions("get", "/runners/{runner_id}/metrics", {
      params: { path: { runner_id: id ?? "" } },
    }, { enabled: Boolean(id) && (canReadAll || runnerPermissions[index]?.data?.resource?.permissions?.includes(P.runnersMetrics) === true), refetchInterval })),
  });
}

export type CatalogServer = ReturnType<typeof useServers>["servers"][number];

export function currentMetrics(server: CatalogServer) {
  return server.runner.status === "online" ? server.metrics?.data?.current : undefined;
}

export function serverMemory(server: CatalogServer) {
  const current = currentMetrics(server);
  const fraction = current?.mem_percent ?? null;
  const reportedTotal = current?.mem_total_bytes ?? 0;
  const measured = current?.mem_used_bytes ?? (fraction !== null && reportedTotal > 0 ? Math.round(fraction * reportedTotal / 100) : null);
  const total = measured === null ? 0 : reportedTotal;
  const used = measured ?? 0;
  const percent = total > 0 ? (used / total) * 100 : fraction;
  return { total, used, free: Math.max(0, total - used), percent, tight: percent !== null && percent >= 80 };
}
