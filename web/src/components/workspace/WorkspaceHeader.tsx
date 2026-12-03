"use client";

import { PluginActions } from "@/components/plugins/PluginActions";
import Link from "next/link";
import { useLocale, useTranslations } from "next-intl";
import { AccountMenu } from "@/components/shell/AccountMenu";
import { useCommandPalette } from "@/components/shell/CommandPalette";
import { ThemeSwitch } from "@/components/shell/ThemeSwitch";
import { $api, type Schemas } from "@/lib/api/client";
import { formatBytes } from "@/lib/format";
import { P } from "@/lib/permissions/codes";
import { usePermissions } from "@/lib/permissions/use-permissions";

import type { RuntimeControl } from "./BuildView";
import { PreviewBranch } from "./PreviewBranch";
import { Icon, StatusDot } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { IconButton } from "@/components/ui/icon-button";
import { Select, SelectContent, SelectItem, SelectTrigger, SelectValue } from "@/components/ui/select";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

export function WorkspaceHeader({ projectId, project, projects, runner, fallback, branch, runtime, aiOpen, bottomOpen, toggleAi, toggleBottom, openRail, switchProject }: {
  projectId: string; project?: Schemas["Project"]; projects: Schemas["Project"][]; runner?: string; fallback: boolean; branch?: string; runtime?: RuntimeControl;
  aiOpen: boolean; bottomOpen: boolean; toggleAi: () => void; toggleBottom: () => void;
  openRail: () => void; switchProject: (id: string) => void;
}) {
  const t = useTranslations("projectWorkspace");
  const palette = useCommandPalette();
  const locale = useLocale();
  const engine = project?.engine ?? (project?.repo?.vcs === "chronovcs" ? "chronovcs" : project?.repo?.vcs ? "git" : undefined);
  const { can } = usePermissions(runner && `runner:${runner}`);
  const metrics = $api.useQuery("get", "/runners/{runner_id}/metrics", { params: { path: { runner_id: runner ?? "" } } }, { enabled: !!runner && can(P.runnersMetrics), refetchInterval: 30_000 });
  const current = metrics.data?.current;
  const ready = project?.runtime?.state ? project.runtime.state === "running" : project?.readiness?.some((step) => step.step === "preview" && step.status === "ready");
  const projectItems = [
    ...(projects.some(({ id }) => id === projectId) ? [] : [{ value: projectId, label: project?.name ?? projectId }]),
    ...projects.flatMap(({ id, name }) => id ? [{ value: id, label: name ?? id }] : []),
  ];
  const preview = fallback ? t("fixture") : project?.runtime?.state ? t(`runtime.${project.runtime.state}`) : ready ? t("previewLive") : project?.preview_url ? t("previewConfigured") : undefined;

  return <header className="z-30 flex min-h-12 shrink-0 flex-wrap items-center gap-1 border-b border-line bg-raised px-2 py-1.5 sm:gap-2 sm:px-3">
    <Tooltip>
      <TooltipTrigger render={<Link className="grid size-8 shrink-0 place-items-center rounded-md bg-accent text-paper transition-colors hover:bg-accent-hover" href="/code" aria-label={t("back")} />}><Icon name="code" /></TooltipTrigger>
      <TooltipContent>{t("back")}</TooltipContent>
    </Tooltip>
    <IconButton label={t("navigation")} className="min-[769px]:hidden" aria-haspopup="dialog" onClick={openRail}><Icon name="menu" /></IconButton>
    <Select value={projectId} items={projectItems} onValueChange={(value) => switchProject(String(value))}>
      <SelectTrigger aria-label={t("projectSwitcher")} className="min-w-0 flex-1 min-[769px]:max-w-52 min-[769px]:flex-none"><Icon name="folder" className="text-muted" /><SelectValue className="truncate" /></SelectTrigger>
      <SelectContent>{projectItems.map(({ value, label }) => <SelectItem key={value} value={value}>{label}</SelectItem>)}</SelectContent>
    </Select>
    <div className="order-last flex min-w-0 basis-full flex-wrap items-center gap-1 min-[769px]:order-none min-[769px]:basis-auto min-[769px]:flex-1 min-[769px]:gap-2">
      {(branch || engine) && <Badge variant="secondary"><Icon name="alt_route" /><span className="max-w-32 truncate font-mono" title={branch}>{branch ?? "—"}</span>{engine && <span className="text-dim">{engine === "chronovcs" ? "ChronoVCS" : "Git"}</span>}</Badge>}
      {runtime && <PreviewBranch runtime={runtime} />}
      {!fallback && <PluginActions projectId={projectId} />}
      {preview && <div className="min-[769px]:ml-auto"><Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[ready && !fallback ? "success" : "neutral"]}><StatusDot tone={ready && !fallback ? "success" : "neutral"} />{preview}{ready && !fallback && project?.runtime?.port ? ` · :${project.runtime.port}` : ""}</Badge></div>}
      <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[current && current.mem_total_bytes && (current.mem_used_bytes ?? 0) / current.mem_total_bytes >= 0.8 ? "warning" : "neutral"]}>
        <Icon name="dns" />
        {current ? t("ram", { used: formatBytes(current.mem_used_bytes, locale), total: formatBytes(current.mem_total_bytes, locale) }) : t("ramMissing")}
      </Badge>
    </div>
    <div className="flex shrink-0 items-center gap-0.5 min-[769px]:gap-2">
      <Button variant="secondary" type="button" className="hidden xl:inline-flex" onClick={palette.open}><Icon name="search" />{t("commandSearch")}<kbd className="ml-3 font-mono text-dim">⌘K</kbd></Button>
      <IconButton label={t("commandSearch")} className="xl:hidden" onClick={palette.open}><Icon name="search" /></IconButton>
      <IconButton label={t("toggleBottom")} aria-pressed={bottomOpen} className="aria-pressed:border-accent-border aria-pressed:bg-accent-tint" onClick={toggleBottom}><Icon name="bottom_panel_open" /></IconButton>
      <IconButton label={t("toggleAi")} aria-pressed={aiOpen} className="aria-pressed:border-accent-border aria-pressed:bg-accent-tint" onClick={toggleAi}><Icon name="right_panel_open" /></IconButton>
      <ThemeSwitch />
      <AccountMenu />
    </div>
  </header>;
}
