"use client";

import { useLocale, useTranslations } from "next-intl";
import { useState, type ReactNode } from "react";
import { ManagedVpsCard } from "@/components/catalog/ManagedVps";
import { projectAllocation } from "@/components/catalog/use-servers";
import { $api, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { formatBytes, formatNumber } from "@/lib/format";
import { workspaceGaps } from "@/lib/pending/workspace";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { ServerContainers } from "./ServerContainers";
import { ProjectContainers } from "./ProjectContainers";
import { ServerFiles } from "./ServerFiles";
import { MetricChart } from "./MetricChart";
import { BytesFlow } from "@/components/catalog/Flow";
import NumberFlow from "@number-flow/react";
import { formatUptime, usageTone } from "@/components/catalog/UsageBar";
import { Empty, Meter, NavTabs, PendingBadge, QueryNotice, Table } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";

const tabs = ["project", "containers", "files", "images", "volumes", "networks", "compose", "cron"] as const;
type Resource = Extract<(typeof tabs)[number], "images" | "volumes" | "networks" | "compose">;

export function ServerMode({ runner, vpsId, projects, projectId }: { runner?: string; vpsId?: string; projects: Schemas["Project"][]; projectId?: string }) {
  return vpsId ? <VpsMode vpsId={vpsId} projects={projects} projectId={projectId} /> : <StationMode runner={runner} projects={projects} projectId={projectId} />;
}

function VpsMode({ vpsId, projects, projectId }: { vpsId: string; projects: Schemas["Project"][]; projectId?: string }) {
  const t = useTranslations();
  const { can } = usePermissions();
  const query = $api.useQuery("get", "/vps", {}, { enabled: can(P.runnersRead), refetchInterval: 5000 });
  const vps = query.data?.instances.find(({ id }) => id === vpsId);
  return <section className="min-h-0 flex-1 space-y-3 overflow-auto p-3 sm:p-4">
    <QueryNotice query={query} />
    {vps ? <ManagedVpsCard vps={vps} manage={can(P.runnersEnroll)} refresh={query.refetch}
      projects={projects.filter((project) => projectAllocation(project)?.runnerId === vpsId)} />
      : query.isSuccess && <Empty>{t("projectWorkspace.noRunner")}</Empty>}
    {projectId && <ProjectContainers projectId={projectId} />}
  </section>;
}

function StationMode({ runner, projects, projectId }: { runner?: string; projects: Schemas["Project"][]; projectId?: string }) {
  const t = useTranslations();
  const [selected, setTab] = useState<(typeof tabs)[number]>(projectId ? "project" : "containers");
  const projectAccess = usePermissions(projectId && `project:${projectId}`);
  const access = usePermissions(runner && `runner:${runner}`);
  const runners = $api.useQuery("get", "/runners", {}, { enabled: !!runner && access.can(P.runnersRead) });
  const server = runners.data?.find((entry) => entry.id === runner);
  const shared = runner ? projects.filter((project) => (project.runtime?.server_id ?? projectAllocation(project)?.runnerId) === runner) : [];
  const dockerRead = access.can(P.runnerDockerRead);
  const mock = publicConfig().mockApi;
  const visibleTabs = tabs.filter((value) => {
    if (value === "project") return !!projectId && projectAccess.can(P.projectsContainersRead);
    if (value === "files") return access.can(P.runnerFilesRead);
    if (value === "cron") return access.can(P.runnersMetrics);
    return dockerRead;
  });
  const tab = visibleTabs.includes(selected) ? selected : visibleTabs[0];
  return <section className="min-h-0 min-w-0 flex-1 space-y-3 overflow-auto p-3 sm:p-4">
    <div className="flex flex-wrap items-start justify-between gap-2">
      <div className="min-w-0">
        <h1 className="text-headline-md">{t("shell.server")}{runner && <> · {server?.name ?? runner}</>}</h1>
        <p className="break-words text-muted">{[server?.host?.hostname, server?.host?.os, server?.host?.arch, server?.version].filter(Boolean).join(" · ")}</p>
      </div>
      {server?.status && <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[server.status === "online" ? "success" : "warning"]}>{t(`server.status.${server.status}`)}</Badge>}
    </div>
    <QueryNotice query={runners} />
    {!runner ? <Empty>{t("projectWorkspace.noRunner")}</Empty> : <>
      {!!shared.length && <div className="flex flex-wrap items-center gap-2 text-body-sm"><span className="text-muted">{t("serverMode.shared")}</span>{shared.map(({ id, name }) => <Badge variant="secondary" key={id}>{name ?? id}</Badge>)}</div>}
      {access.can(P.runnersMetrics) && <Metrics runner={runner} />}
      {visibleTabs.length > 0 && <NavTabs items={visibleTabs.map((value) => ({ value, label: value === "project" ? t("containers.tab") : value === "files" || value === "cron" ? t(`serverMode.${value}`) : t(`docker.${value}`) }))} value={tab} onChange={setTab} label={t("shell.server")} />}
      {tab === "project" && projectId && <ProjectContainers projectId={projectId} />}
      {tab === "cron" && <PendingBadge showLabel label={t(workspaceGaps.cron)} />}
      {tab === "files" && <ServerFiles runner={runner} canUpload={access.can(P.runnerFilesWrite) && access.can(P.blobsUpload)} />}
      {tab === "containers" && <ServerContainers runner={runner} canShell={access.can(P.runnerDockerExec) && access.can(P.runnersTerminal)} canManage={access.can(P.runnerDockerManage)} />}
      {tab && tab !== "project" && tab !== "cron" && tab !== "files" && tab !== "containers" && (mock
        ? <DockerResource key={tab} runner={runner} resource={tab} />
        : <PendingBadge showLabel label={t("serverMode.managementComing")} />)}
    </>}
  </section>;
}

function Metrics({ runner }: { runner: string }) {
  const t = useTranslations();
  const locale = useLocale();
  const query = $api.useQuery("get", "/runners/{runner_id}/metrics", { params: { path: { runner_id: runner } } }, { refetchInterval: 30_000 });
  const metric = query.data?.current;
  const bytes = (value: number | undefined) => formatBytes(value, locale);
  const series = (query.data?.series ?? []).flatMap((point) => point.at ? [{
    ...point, at: Date.parse(point.at), mem_used_bytes: point.mem_used_bytes ?? undefined, disk_used_bytes: point.disk_used_bytes ?? undefined,
  }] : []);
  const time = (at: number) => new Date(at).toLocaleTimeString(locale, { hour: "2-digit", minute: "2-digit" });
  const percent = metric?.cpu_percent;
  const cards = [
    { label: t("serverMode.cpu"), value: percent == null ? "—" : <><NumberFlow value={percent} locales={locale} format={{ maximumFractionDigits: 1 }} suffix="%" /></>, used: percent, total: 100,
      capacity: metric?.cpu_count ? t("launch.code.cores", { count: metric.cpu_count }) : undefined,
      lines: [{ key: "cpu_percent", color: "var(--color-accent)", label: t("serverMode.cpu") }], domain: [0, 100] as [number, number], format: (value: number) => `${formatNumber(value, locale, 1)}%` },
    { label: t("serverMode.memory"), value: metric?.mem_used_bytes == null ? "—" : <BytesFlow bytes={metric.mem_used_bytes} />, used: metric?.mem_used_bytes, total: metric?.mem_total_bytes, capacity: metric?.mem_total_bytes ? `/ ${bytes(metric.mem_total_bytes)}` : undefined,
      lines: [{ key: "mem_used_bytes", color: "var(--color-violet)", label: t("serverMode.memory") }], domain: metric?.mem_total_bytes ? [0, metric.mem_total_bytes] as [number, number] : undefined, format: bytes },
    { label: t("server.disk"), value: metric?.disk_used_bytes == null ? "—" : <BytesFlow bytes={metric.disk_used_bytes} />, used: metric?.disk_used_bytes, total: metric?.disk_total_bytes, capacity: metric?.disk_total_bytes ? `/ ${bytes(metric.disk_total_bytes)}` : undefined,
      lines: [{ key: "disk_used_bytes", color: "var(--color-warning)", label: t("server.disk") }], domain: metric?.disk_total_bytes ? [0, metric.disk_total_bytes] as [number, number] : undefined, format: bytes },
    { label: t("server.network"), value: metric?.net_in_bps == null ? "—" : <>↓ <BytesFlow bytes={metric.net_in_bps} />/s</>,
      capacity: metric?.net_out_bps == null ? undefined : <>↑ <BytesFlow bytes={metric.net_out_bps} />/s</>,
      lines: [{ key: "net_in_bps", color: "var(--color-success)", label: "↓" }, { key: "net_out_bps", color: "var(--color-accent-link)", label: "↑" }], format: (value: number) => `${bytes(value)}/s` },
  ];
  return <><QueryNotice query={query} />{query.isLoading && !metric && <div aria-hidden="true" className="grid grid-cols-2 gap-2 xl:grid-cols-4">{[0, 1, 2, 3].map((index) => <Skeleton key={index} className="h-24 w-full" />)}</div>}
  {metric?.uptime_seconds != null && <p className="text-body-sm text-muted" data-testid="server-uptime">{t("launch.code.uptime")}: <span className="font-mono">{formatUptime(metric.uptime_seconds, locale)}</span></p>}
  {metric && <div className="grid grid-cols-2 gap-2 xl:grid-cols-4">
    {cards.map(({ label, value, used, total, capacity, lines, domain, format }) => <Card key={label} className="gap-0 py-0 min-w-0 space-y-2 p-3">
      <h2 className="text-label-md text-muted">{label}</h2>
      <p className="break-words font-mono text-headline-sm">{value}</p>
      {capacity && <p className="font-mono text-label-md text-muted">{capacity}</p>}
      {used != null && !!total && <Meter total={total} segments={[{ label, value: used }]} label={label} tone={usageTone(100 * used / total)} />}
      {used != null && !!total && <p className={`font-mono text-label-md ${used / total > 0.9 ? "text-danger" : used / total > 0.75 ? "text-warning" : "text-muted"}`}>{formatNumber(100 * used / total, locale, 0)}%</p>}
      {series.length > 1 && <MetricChart data={series} lines={lines} domain={domain} format={format} timeFormat={time} />}
    </Card>)}
  </div>}</>;
}

function DockerResource({ runner, resource }: { runner: string; resource: Resource }) {
  const t = useTranslations();
  const locale = useLocale();
  const params = { path: { runner_id: runner } };
  const images = $api.useQuery("get", "/runners/{runner_id}/docker/images", { params }, { enabled: resource === "images" });
  const volumes = $api.useQuery("get", "/runners/{runner_id}/docker/volumes", { params }, { enabled: resource === "volumes" });
  const networks = $api.useQuery("get", "/runners/{runner_id}/docker/networks", { params }, { enabled: resource === "networks" });
  const compose = $api.useQuery("get", "/runners/{runner_id}/docker/compose", { params }, { enabled: resource === "compose" });
  const name = t("server.name");
  if (resource === "images") return <ResourceTable query={images} headings={[t("docker.image"), t("server.size"), t("docker.used")]}
    rows={images.data?.map((row) => ({ id: row.id, cells: [row.tags?.join(", ") || row.id, formatBytes(row.size, locale), row.in_use ? t("ui.yes") : "—"] }))} />;
  if (resource === "volumes") return <ResourceTable query={volumes} headings={[name, t("docker.driver"), t("server.path"), t("server.size"), t("docker.used")]}
    rows={volumes.data?.map((row) => ({ id: row.name, cells: [row.name, row.driver, row.mountpoint, formatBytes(row.size, locale), row.in_use_by?.join(", ")] }))} />;
  if (resource === "networks") return <ResourceTable query={networks} headings={[name, t("docker.driver"), t("serverMode.subnet"), t("docker.containers")]}
    rows={networks.data?.map((row) => ({ id: row.id ?? row.name, cells: [row.name, row.driver, row.subnet, row.containers?.join(", ")] }))} />;
  return <ResourceTable query={compose} headings={[name, t("server.path"), t("docker.state"), t("serverMode.services")]}
    rows={compose.data?.map((row) => ({ id: row.name, cells: [row.name, row.working_dir, row.status && t(`serverMode.composeStatus.${row.status}`), row.services?.map((service) => service.name).join(", ")] }))} />;
}

function ResourceTable({ query, headings, rows }: { query: Parameters<typeof QueryNotice>[0]["query"]; headings: string[]; rows?: { id?: string; cells: ReactNode[] }[] }) {
  return <><QueryNotice query={query} />{rows && (rows.length ? <Table headings={headings} className="rounded-panel border border-line bg-panel">
    {rows.map((row, index) => <tr key={row.id ?? index}>{row.cells.map((cell, at) => <td key={at} className="font-mono">{cell || "—"}</td>)}</tr>)}
  </Table> : <Empty />)}</>;
}
