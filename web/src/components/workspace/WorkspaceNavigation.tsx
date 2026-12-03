"use client";

import { useTranslations } from "next-intl";
import { workspaceModes, type WorkspaceMode } from "./workspace-data";
import { Icon } from "@/components/common";
import { Drawer } from "@/components/ui/drawer";
import { useMediaQuery } from "@/lib/use-media";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

const modes = Object.entries(workspaceModes) as [WorkspaceMode, string][];

export function ModeRail({ mode, choose, open, close }: { mode: WorkspaceMode; choose: (mode: WorkspaceMode) => void; open: boolean; close: () => void }) {
  const t = useTranslations("projectWorkspace");
  const narrow = useMediaQuery("(width < 769px)");
  const items = modes.map(([value, icon]) => narrow
    ? <button key={value} type="button" onClick={() => choose(value)} aria-current={value === mode ? "page" : undefined}
      className="flex min-h-11 shrink-0 items-center gap-3 rounded-lg border border-transparent px-3 text-label-lg text-muted transition-colors hover:bg-control hover:text-foreground aria-[current=page]:border-accent-border aria-[current=page]:bg-accent-tint aria-[current=page]:text-accent-soft">
      <Icon name={icon} />{t(`modes.${value}`)}
    </button>
    : <Tooltip key={value}>
      <TooltipTrigger render={<button type="button" onClick={() => choose(value)} aria-label={t(`modes.${value}`)} aria-current={value === mode ? "page" : undefined}
        className="flex min-h-13 shrink-0 flex-col items-center justify-center gap-1 rounded-lg border border-transparent text-label-md text-muted transition-colors hover:bg-control hover:text-foreground aria-[current=page]:border-accent-border aria-[current=page]:bg-accent-tint aria-[current=page]:text-accent-soft" />}>
        <Icon name={icon} />
      </TooltipTrigger>
      <TooltipContent side="right">{t(`modes.${value}`)}</TooltipContent>
    </Tooltip>);
  if (narrow) return <Drawer open={open} onOpenChange={(next) => { if (!next) close(); }} direction="left" title={t("navigation")}>
    <nav aria-label={t("navigation")} className="flex min-h-0 flex-1 flex-col gap-1 overflow-auto p-2">{items}</nav>
  </Drawer>;
  return <nav aria-label={t("navigation")} className="flex w-18 flex-col gap-1 overflow-auto border-r border-line bg-raised p-1.5">{items}</nav>;
}
