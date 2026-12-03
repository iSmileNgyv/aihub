"use client";

import NumberFlow from "@number-flow/react";
import { Clock, Cpu, Server, Workflow } from "lucide-react";
import { useLocale, useTranslations } from "next-intl";
import type { ReactNode } from "react";
import type { Schemas } from "@/lib/api/client";
import { formatBytes } from "@/lib/format";
import { UsageBar, formatUptime } from "./UsageBar";
import { BytesFlow, CountFlow, Flowed } from "./Flow";
import { currentMetrics, projectAllocation, serverMemory, type CatalogServer } from "./use-servers";
import { Meter, QueryNotice, StatusDot } from "@/components/common";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";

export function RamMeter({ server, compact = false }: { server: CatalogServer; compact?: boolean }) {
  const t = useTranslations("launch.code");
  const locale = useLocale();
  const { total, used, percent, tight } = serverMemory(server);
  if (!total && percent !== null) {
    const rounded = Math.round(percent);
    const label = t("ramPercent", { percent: rounded });
    return <div className={compact ? "flex flex-wrap items-center gap-3" : "grid gap-1.5"}>
      <span className="font-mono text-body-sm text-muted"><Flowed text={label} parts={[{ token: String(rounded), node: <NumberFlow value={rounded} /> }]} /></span>
      <div className={compact ? "w-26" : "w-full"}><Meter total={100} segments={[{ value: percent, label }]} label={label} tone={tight ? "warning" : "success"} /></div>
    </div>;
  }
  if (!total) return null;
  const usedText = formatBytes(used, locale);
  const totalText = formatBytes(total, locale);
  const label = t("ram", { used: usedText, total: totalText });
  return <div className={compact ? "flex flex-wrap items-center gap-3" : "grid gap-1.5"}>
    <span className="font-mono text-body-sm text-muted"><Flowed text={label} parts={[{ token: usedText, node: <BytesFlow bytes={used} /> }, { token: totalText, node: <BytesFlow bytes={total} /> }]} /></span>
    <div className={compact ? "w-26" : "w-full"}><Meter total={total} segments={[{ value: used, label }]} label={label} tone={tight ? "warning" : "success"} /></div>
  </div>;
}

function Stat({ icon, label, children }: { icon: ReactNode; label: string; children: ReactNode }) {
  return <div className="grid min-w-0 gap-1 rounded-md border border-line bg-raised-alt px-3 py-2">
    <dt className="flex items-center gap-1.5 text-body-sm text-dim [&_svg]:size-3.5">{icon}{label}</dt>
    <dd className="truncate font-mono text-body-md">{children}</dd>
  </div>;
}

export function ServerCard({ server, projects }: { server: Extract<CatalogServer, { managed: false }>; projects: Schemas["Project"][] }) {
  const t = useTranslations();
  const code = useTranslations("launch.code");
  const locale = useLocale();
  const { runner, metrics } = server;
  const memory = serverMemory(server);
  const { tight } = memory;
  const current = currentMetrics(server);
  const assigned = projects.filter((project) => projectAllocation(project)?.runnerId === runner.id);
  const diskUsed = current?.disk_used_bytes;
  const diskTotal = current?.disk_total_bytes;
  const diskFree = current?.disk_free_bytes;
  const count = code("projectCount", { count: assigned.length });

  return <Card className="grid content-start gap-4 p-4">
    <div className="flex flex-wrap items-center gap-2.5">
      <span className="grid size-9 shrink-0 place-items-center rounded-md border border-control-border bg-control text-accent-soft"><Server size={16} /></span>
      <div className="min-w-0 flex-1"><h2 className="truncate text-headline-md">{runner.name ?? runner.id}</h2><p className="text-body-sm text-dim">{[runner.host?.os, runner.host?.arch].filter(Boolean).join(" · ")}</p></div>
      {runner.status && <Badge variant={runner.status === "online" ? "success" : runner.status === "offline" ? "destructive" : "warning"}><StatusDot tone={runner.status === "online" ? "success" : runner.status === "offline" ? "error" : "warning"} />{t(`server.status.${runner.status}`)}</Badge>}
    </div>
    <QueryNotice query={metrics} />
    {metrics.isLoading && !metrics.data && <div aria-hidden="true" className="grid gap-2"><Skeleton className="h-4 w-2/3" /><Skeleton className="h-2 w-full" /></div>}
    {metrics.isSuccess && !current && <p className="text-body-sm text-muted">{code("noLiveMetrics")}</p>}
    {current && <div className="grid gap-3">
      <UsageBar label="CPU" testId="usage-cpu" percent={current.cpu_percent} detail={current.cpu_count ? code("cores", { count: current.cpu_count }) : undefined} />
      <UsageBar label={code("vps.memory")} testId="usage-ram" percent={memory.percent}
        detail={memory.total ? `${formatBytes(memory.used, locale)} / ${formatBytes(memory.total, locale)}` : undefined} />
      <UsageBar label={t("server.disk")} testId="usage-disk" percent={diskUsed != null && diskTotal ? 100 * diskUsed / diskTotal : null}
        detail={diskUsed != null && diskTotal ? `${formatBytes(diskUsed, locale)} / ${formatBytes(diskTotal, locale)}` : diskFree == null ? undefined : code("diskFree", { free: formatBytes(diskFree, locale) })} />
    </div>}
    {current && <dl className="grid grid-cols-3 gap-2 text-body-sm">
      <Stat icon={<Cpu />} label={code("cpuCount")}>{current.cpu_count ?? "—"}</Stat>
      <Stat icon={<Clock />} label={code("uptime")}>{formatUptime(current.uptime_seconds, locale)}</Stat>
      <Stat icon={<Workflow />} label={code("activeJobs")}>{current.active_jobs == null ? "—" : <NumberFlow value={current.active_jobs} />}</Stat>
    </dl>}
    {tight && <p className="rounded-md border border-warning/35 bg-warning-container p-2.5 text-on-warning-container">{code("memoryWarning")}</p>}
    <div className="text-body-sm text-dim"><CountFlow text={count} count={assigned.length} /></div>
  </Card>;
}
