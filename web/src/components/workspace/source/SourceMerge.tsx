"use client";

import { Empty } from "@/components/common";

import { useState } from "react";
import { useTranslations } from "next-intl";
import type { Schemas } from "@/lib/api/client";
import type { paths } from "@/lib/api/schema";
import { workspaceConflicts } from "@/mocks/workspace-vcs";
import { CodeLines, SideList, VersionHeading } from "../VersionPanels";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

export type Resolution = paths["/projects/{project_id}/sync/resolve"]["post"]["requestBody"]["content"]["application/json"]["resolutions"][number];

export function SourceMerge({ files, branch, target, mock, writable, busy, onContinue, onAbort }: {
  files: Schemas["SyncConflict"][]; branch?: string; target: string; mock: boolean; writable: boolean; busy: boolean;
  onContinue: (resolutions: Resolution[]) => void; onAbort: () => void;
}) {
  const t = useTranslations("versionWorkspace");
  const [selected, setSelected] = useState("");
  const [drawer, setDrawer] = useState(false);
  const [choices, setChoices] = useState<Record<string, Resolution>>({});
  const items = files.flatMap((file) => file.path ? [{ ...file, path: file.path }] : []);
  const file = items.find(({ path }) => path === selected) ?? items[0];
  const resolved = items.flatMap(({ path }) => choices[path] ? [choices[path]] : []);
  const allResolved = items.length > 0 && resolved.length === items.length;
  const choice = file && choices[file.path]?.strategy;

  if (!file) return <Empty compact>{t("noConflicts")}</Empty>;
  const binary = file.kind === "binary";
  const deletion = file.kind === "modify_delete" || file.kind === "delete_modify";
  const demoText = mock && file.path === workspaceConflicts[0].path;
  const demoResult = demoText ? file.ours?.replace("status: string", "status = 'active'") : undefined;
  const result = choice === "ours" ? file.ours : choice === "theirs" ? file.theirs :
    choice === "manual" ? choices[file.path].content : choice === "agent" ? t("agentResolution") :
      ["<<<< MAIN", file.theirs, "====", file.ours, ">>>> HEAD"].filter((line) => line != null).join("\n");

  function choose(strategy: Resolution["strategy"], content?: string) {
    if (!file) return;
    setChoices((current) => ({ ...current, [file.path]: { path: file.path, strategy, content } }));
  }
  const candidates = [
    { label: t("mainSide"), value: file.theirs, strategy: "theirs" },
    { label: t("mySide"), value: file.ours, strategy: "ours" },
  ] as const;

  return <div className="relative flex min-h-0 min-w-0 flex-1">
    <SideList label={t("conflictFiles")} open={drawer} close={() => setDrawer(false)}>
      <h3 className="text-label-md text-muted">{t("conflictFiles")}</h3>
      {items.map((entry) => <Tooltip key={entry.path}>
        <TooltipTrigger render={<button type="button" aria-pressed={entry.path === file.path}
          className="rounded-sm px-2 py-1.5 text-left hover:bg-control aria-pressed:bg-accent-tint"
          onClick={() => { setSelected(entry.path); setDrawer(false); }} />}>
          <span className="block font-mono text-label-md wrap-anywhere">{entry.path.split("/").at(-1)}</span>
          <span className={choices[entry.path] ? "text-success" : "text-muted"}>{t(choices[entry.path] ? "resolved" : entry.kind === "binary" ? "binary" : entry.kind?.includes("delete") ? "modifyDelete" : "textConflict")}</span>
        </TooltipTrigger>
        <TooltipContent side="right">{entry.path}</TooltipContent>
      </Tooltip>)}
    </SideList>
    <section className="flex min-w-0 flex-1 flex-col">
      <VersionHeading title={t("mergeInProgress")}>
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[allResolved ? "success" : "warning"]}>{t("resolutionCount", { resolved: resolved.length, total: items.length })}</Badge>
        <Button variant="secondary" type="button" size="sm" className="xl:hidden" onClick={() => setDrawer(true)}>{t("conflictFiles")}</Button>
      </VersionHeading>
      <div className="min-h-0 flex-1 space-y-3 overflow-auto p-3">
        {branch && <p className="font-mono text-muted wrap-anywhere">{target} → {branch}</p>}
        {writable && <div className="flex flex-wrap items-center gap-2">
          <Button variant="destructive" type="button" disabled={busy} onClick={onAbort}>{t("abortMerge")}</Button>
          <Button variant="default" type="button" disabled={busy || !allResolved} onClick={() => onContinue(resolved)}>{t("continueMerge")}</Button>
        </div>}
        <Card className="gap-0 py-0 space-y-3 p-3">
          <h3 className="font-mono wrap-anywhere">{file.path}</h3>
          {binary || deletion ? <>
            <p className="text-muted">{t(binary ? "binary" : "modifyDelete")}</p>
            <div className="grid gap-2 sm:grid-cols-2">
              {candidates.map(({ label, strategy, value }) => <button type="button" key={strategy} aria-pressed={choice === strategy} disabled={!writable || busy}
                className="space-y-2 overflow-hidden rounded-panel border border-line bg-raised p-3 text-left hover:bg-control aria-pressed:border-accent-border aria-pressed:bg-accent-tint"
                onClick={() => choose(strategy)}>
                <span className="block font-semibold">{deletion ? t(value == null ? "deleteFile" : "keepFile") : t(strategy === "ours" ? "keepMine" : "takeMain")}</span>
                <span className="block text-muted">{label}</span><span className="block font-mono wrap-anywhere">{value ?? t("deleted")}</span>
              </button>)}
            </div>
            {deletion && writable && <Button variant="secondary" type="button" aria-pressed={choice === "agent"} disabled={busy} onClick={() => choose("agent")}>{t("aiMoveChange")}</Button>}
          </> : <>
            <div className="rounded-md border border-accent-border bg-accent-tint p-3">
              <h4 className="font-semibold">{t("aiExplanation")}</h4><p className="text-muted">{t(demoText ? "demoExplanation" : "mergeExplanation")}</p>
            </div>
            {writable && <div className="flex flex-wrap gap-2">
              {([{ label: "takeMain", strategy: "theirs" }, { label: "keepMine", strategy: "ours" },
                { label: "aiMerge", strategy: demoResult ? "manual" : "agent" }] as const).map(({ label, strategy }) =>
                <Button variant={choice === strategy ? "success" : "secondary"} type="button" key={label} aria-pressed={choice === strategy} disabled={busy} onClick={() => choose(strategy, strategy === "manual" ? demoResult : undefined)}>{t(label)}</Button>)}
            </div>}
            <div className="grid min-w-0 gap-2 @min-[640px]:grid-cols-3">
              {[...candidates, { label: t("result"), value: result }].map(({ label, value }, index) => <div className="min-w-0 overflow-hidden rounded-md border border-line bg-raised" key={label}>
                <h4 className="border-b border-line px-2 py-1.5 text-label-md text-muted">{label}</h4>
                <CodeLines lines={(value ?? "").split("\n").map((text) => ({ op: index === 2 && choice ? "add" : "context", text }))} />
              </div>)}
            </div>
          </>}
        </Card>
      </div>
    </section>
  </div>;
}
