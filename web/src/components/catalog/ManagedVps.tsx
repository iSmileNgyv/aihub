"use client";

import Link from "next/link";
import { useState } from "react";
import { Clock, Cpu, Server } from "lucide-react";
import { useLocale, useTranslations } from "next-intl";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";
import { formatBytes } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";
import { useAction } from "@/lib/use-action";
import { Field, ProblemNotice, StatusDot } from "@/components/common";
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { Card } from "@/components/ui/card";
import { Skeleton } from "@/components/ui/skeleton";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
import { Input } from "@/components/ui/input";
import { OptionSelect } from "@/components/ui/option-select";
import { measuredSize } from "./vps-size";
import { UsageBar, formatUptime } from "./UsageBar";

export function CreateVps({ sizes, close, refresh }: {
  sizes: Schemas["VpsSize"][];
  close: () => void;
  refresh: () => Promise<unknown>;
}) {
  const t = useTranslations("launch.code.vps");
  const [name, setName] = useState("");
  const [size, setSize] = useState(sizes[0]?.id ?? "");
  const action = useAction();

  function create() {
    void action.run(async () => {
      const { data, error } = await fetchClient.POST("/vps", { headers: { "Idempotency-Key": idempotencyKey() }, body: { name: name.trim(), size } });
      if (!data) throw error ?? new Error();
      await refresh();
      close();
    });
  }

  return <Dialog open onOpenChange={(open) => { if (!open && !action.pending) close(); }}>
    <DialogContent>
      <DialogHeader><DialogTitle>{t("create")}</DialogTitle></DialogHeader>
      <DialogBody>
        <Field label={t("name")}>
          <Input value={name} maxLength={80} onChange={(event) => setName(event.target.value)} />
        </Field>
        <Field label={t("size")}>
          <OptionSelect label={t("size")} value={size} onValueChange={setSize} options={sizes.map((item) => ({
            value: item.id, label: `${item.id} · ${t("resources", item)}`,
          }))} />
        </Field>
        {action.error != null && <ProblemNotice error={action.error} />}
      </DialogBody>
      <DialogFooter>
        <Button variant="outline" disabled={action.pending} onClick={close}>{t("cancel")}</Button>
        <Button disabled={!name.trim() || !size || action.pending} onClick={create}>{t("create")}</Button>
      </DialogFooter>
    </DialogContent>
  </Dialog>;
}

export function ManagedVpsCard({ vps, projects, manage, refresh }: {
  vps: Schemas["ManagedVps"];
  projects: Schemas["Project"][];
  manage: boolean;
  refresh: () => Promise<unknown>;
}) {
  const t = useTranslations("launch.code.vps");
  const action = useAction();
  const locale = useLocale();
  const code = useTranslations("launch.code");
  const projectRuntime = useTranslations("projectWorkspace.runtime");
  const containers = useTranslations("containers");
  const [confirm, setConfirm] = useState(false);
  const disabled = vps.busy || action.pending;
  const { can } = usePermissions(vps.runner_id ? `runner:${vps.runner_id}` : undefined);
  const metrics = $api.useQuery("get", "/runners/{runner_id}/metrics", { params: { path: { runner_id: vps.runner_id ?? "" } } },
    { enabled: !!vps.runner_id && vps.online && can(P.runnersMetrics), refetchInterval: 30_000 });
  const live = vps.online ? metrics.data?.current : undefined;
  const cpuCount = vps.cpu_count ?? live?.cpu_count;
  const memUsed = vps.mem_used_bytes ?? live?.mem_used_bytes;
  const memTotal = vps.mem_total_bytes ?? live?.mem_total_bytes;
  const diskUsed = vps.disk_used_bytes ?? live?.disk_used_bytes;
  const diskTotal = vps.disk_total_bytes ?? live?.disk_total_bytes;
  const tone = vps.online ? "success" : vps.status === "failed" ? "error" : "neutral";

  function act(operation: "start" | "stop" | "delete" | "status") {
    void action.run(async () => {
      const { data, error } = await fetchClient.POST("/vps/{vps_id}/actions", {
        params: { path: { vps_id: vps.id } }, headers: { "Idempotency-Key": idempotencyKey() }, body: { action: operation },
      });
      if (!data) throw error ?? new Error();
      await refresh();
    });
  }

  return <Card className="grid content-start gap-4 p-4">
    <div className="flex flex-wrap items-center gap-2.5">
      <span className="grid size-9 shrink-0 place-items-center rounded-md border border-control-border bg-control text-accent-soft"><Server size={16} /></span>
      <div className="min-w-0 flex-1">
        <h2 className="truncate text-headline-md">{vps.name}</h2>
        <p className="text-body-sm text-dim">{vps.size.id} · {t("resources", measuredSize(vps))}</p>
      </div>
      <Badge variant={tone === "success" ? "success" : tone === "error" ? "destructive" : "secondary"}>
        <StatusDot tone={tone} />{vps.busy ? t("busy") : t(vps.status)}
      </Badge>
    </div>
    {vps.status === "running" && vps.online && metrics.isLoading && memUsed == null && <div aria-hidden="true" className="grid gap-2"><Skeleton className="h-4 w-2/3" /><Skeleton className="h-2 w-full" /></div>}
    {vps.online && <div className="grid gap-3">
      <UsageBar label="CPU" testId="usage-cpu" percent={live?.cpu_percent} detail={cpuCount ? code("cores", { count: cpuCount }) : undefined} />
      <UsageBar label={code("vps.memory")} testId="usage-ram" percent={memUsed != null && memTotal ? 100 * memUsed / memTotal : null}
        detail={memUsed != null && memTotal ? `${formatBytes(memUsed, locale)} / ${formatBytes(memTotal, locale)}` : undefined} />
      <UsageBar label={code("vps.disk")} testId="usage-disk" percent={diskUsed != null && diskTotal ? 100 * diskUsed / diskTotal : null}
        detail={diskUsed != null && diskTotal ? `${formatBytes(diskUsed, locale)} / ${formatBytes(diskTotal, locale)}` : undefined} />
    </div>}
    {vps.online && <dl className="grid grid-cols-2 gap-2 text-body-sm">
      <div className="grid min-w-0 gap-1 rounded-md border border-line bg-raised-alt px-3 py-2"><dt className="flex items-center gap-1.5 text-dim [&_svg]:size-3.5"><Cpu />{code("cpuCount")}</dt><dd className="font-mono text-body-md">{cpuCount ?? "—"}</dd></div>
      <div className="grid min-w-0 gap-1 rounded-md border border-line bg-raised-alt px-3 py-2"><dt className="flex items-center gap-1.5 text-dim [&_svg]:size-3.5"><Clock />{code("uptime")}</dt><dd className="font-mono text-body-md">{formatUptime(live?.uptime_seconds, locale)}</dd></div>
    </dl>}
    <div>
      <p className="text-body-sm text-dim">{code("projectCount", { count: projects.length })}</p>
      <ul className="mt-1 grid gap-1">
        {projects.map((project) => <li key={project.id} className="flex items-center justify-between gap-2">
          <Link className="truncate text-accent hover:underline" href={`/code/${project.id}`}>{project.name}</Link>
          <span className="flex shrink-0 items-center gap-2">
            <Link className="text-body-sm text-muted hover:underline" href={`/code/${project.id}?mode=server`}>{containers("title")}</Link>
            {project.runtime?.state && <Badge variant="outline">{projectRuntime(project.runtime.state)}</Badge>}
          </span>
        </li>)}
      </ul>
    </div>
    {vps.status === "running" && !vps.online && <p className="text-body-sm text-muted">{t("stationOffline")}</p>}
    {vps.error && <p role="status" className="text-body-sm text-muted">{t("operationFailed", { code: vps.error })}</p>}
    {action.error != null && <ProblemNotice error={action.error} />}
    {manage && <div className="flex flex-wrap gap-2">
      {vps.status === "running" ? <Button size="sm" variant="outline" disabled={disabled} onClick={() => act("stop")}>{t("stop")}</Button>
        : <Button size="sm" variant="outline" disabled={disabled} onClick={() => act("start")}>{t("start")}</Button>}
      <Button size="sm" variant="outline" disabled={disabled} onClick={() => act("status")}>{t("refresh")}</Button>
      <Button size="sm" variant="destructive" disabled={disabled} onClick={() => setConfirm(true)}>{t("delete")}</Button>
    </div>}
    <AlertDialog open={confirm} onOpenChange={setConfirm}>
      <AlertDialogContent>
        <AlertDialogHeader>
          <AlertDialogTitle>{t("delete")}</AlertDialogTitle>
          <AlertDialogDescription>{t("confirmDelete", { name: vps.name })}</AlertDialogDescription>
        </AlertDialogHeader>
        <AlertDialogFooter>
          <AlertDialogCancel>{t("cancel")}</AlertDialogCancel>
          <AlertDialogAction variant="destructive" onClick={() => act("delete")}>{t("delete")}</AlertDialogAction>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>
  </Card>;
}

/** The plan can drift from the machine (manual resize); show what the guest actually reports once it has reported. */
