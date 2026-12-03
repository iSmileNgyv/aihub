"use client";

import { useState } from "react";
import { toast } from "sonner";
import { useTranslations } from "next-intl";
import { idempotencyKey, type Schemas } from "@/lib/api/client";
import { workspaceChanges, workspaceDiffs } from "@/mocks/workspace-vcs";
import type { Attachment } from "../workspace-data";
import { SideList, VersionDiff, VersionHeading } from "../VersionPanels";
import { Empty, Icon, PendingBadge } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { Textarea } from "@/components/ui/textarea";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

export function SourceChanges({ changes, writable, busy, mock, commit, send, discard }: {
  changes: Schemas["ChangedFile"][]; writable: boolean; busy: boolean; mock: boolean;
  commit: (message: string, paths: string[], key: string, done: () => void) => void;
  send?: (attachment: Attachment) => void; discard: (path: string) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const [filePath, setFilePath] = useState("");
  const [drawer, setDrawer] = useState(false);
  const [message, setMessage] = useState("");
  const [stage, setStage] = useState<Record<string, boolean>>({});
  const files = changes.flatMap((file) => file.path ? [{ ...file, path: file.path }] : []);
  const selected = files.find(({ path }) => path === filePath) ?? files[0];
  const staged = files.filter(({ path }) => stage[path] ?? (mock && workspaceChanges.slice(0, 2).some((file) => file.path === path)));
  const stagedPaths = staged.map(({ path }) => path);
  const rest = files.filter(({ path }) => !stagedPaths.includes(path));
  const groups = [
    { name: "staged", files: staged, checked: true },
    { name: "changed", files: rest.filter(({ change }) => change !== "added"), checked: false },
    { name: "newFiles", files: rest.filter(({ change }) => change === "added"), checked: false },
  ] as const;
  const diff = mock && selected && workspaceDiffs.find(({ path }) => path === selected.path);

  function setStaged(paths: string[], value: boolean) {
    setStage((current) => ({ ...current, ...Object.fromEntries(paths.map((path) => [path, value])) }));
  }
  function writeWithAi() {
    if (mock) setMessage(t("mockCommitMessage"));
    else send?.({ label: t("writeAi"), text: t("commitPrompt", { paths: stagedPaths.join(", ") || files.map(({ path }) => path).join(", ") }) });
  }

  return <div className="relative flex min-h-0 min-w-0 flex-1">
    <SideList label={t("fileList")} open={drawer} close={() => setDrawer(false)} wide>
      {writable && <form className="space-y-2" onSubmit={(event) => {
        event.preventDefault();
        if (!message.trim() || !staged.length) return;
        commit(message.trim(), stagedPaths, idempotencyKey(), () => { setMessage(""); toast.success(t("committed")); setStage({}); });
      }}>
        <Textarea rows={3} className="resize-y" aria-label={t("commitMessage")} placeholder={t("commitMessage")} value={message} onChange={(event) => { setMessage(event.target.value); }} />
        <div className="flex flex-wrap gap-1">
          {send && <Button variant="secondary" type="button" size="sm" disabled={!files.length} onClick={writeWithAi}><Icon name="auto_awesome" />{t("writeAi")}</Button>}
          <Button variant="default" size="sm" type="submit" disabled={busy || !message.trim() || !staged.length}>{t("commitFiles", { count: staged.length })}</Button>
        </div>
      </form>}
      {groups.map((group) => <section key={group.name} className="space-y-1">
        <div className="flex items-center justify-between gap-1">
          <h3 className="text-label-md text-muted">{t(group.name)} · {group.files.length}</h3>
          {writable && group.files.length > 0 && <Button variant="ghost" type="button" size="sm" onClick={() => setStaged(group.files.map(({ path }) => path), !group.checked)}>{t(group.checked ? "unstageAll" : "stageAll")}</Button>}
        </div>
        {group.files.map(({ path, change }) => <Tooltip key={path}>
          <TooltipTrigger render={<button type="button" aria-pressed={selected?.path === path}
            className="flex w-full items-center gap-2 rounded-sm px-2 py-1 text-left hover:bg-control aria-pressed:bg-accent-tint"
            onClick={() => { setFilePath(path); setDrawer(false); }} />}>
            <span className={`font-mono ${change === "added" ? "text-success" : change === "deleted" ? "text-error" : "text-warning"}`}>{change?.[0].toUpperCase()}</span>
            <span className="min-w-0 truncate">{path.split("/").at(-1)}</span>
          </TooltipTrigger>
          <TooltipContent side="right">{path}</TooltipContent>
        </Tooltip>)}
      </section>)}
    </SideList>
    <section className="flex min-w-0 flex-1 flex-col">
      <VersionHeading title={t("changes")}><Button variant="secondary" type="button" size="sm" className="xl:hidden" onClick={() => setDrawer(true)}><Icon name="folder" />{t("fileList")}</Button></VersionHeading>
      {selected ? <div className="min-h-0 overflow-auto p-3">
        <Card className="gap-0 py-0 min-w-0 overflow-hidden">
          <div className="flex flex-wrap items-center gap-2 border-b border-line p-2">
            <span className="min-w-0 flex-1 basis-40 font-mono text-label-md wrap-anywhere">{selected.path}</span>
            <Badge variant="success">+{selected.additions ?? 0}</Badge><Badge variant="destructive">−{selected.deletions ?? 0}</Badge>
            {writable && <>
              {mock && <Button variant="ghost" type="button" size="sm" disabled={busy} onClick={() => discard(selected.path)}>{t("discard")}</Button>}
              <Button variant="secondary" type="button" size="sm" onClick={() => setStaged([selected.path], !stagedPaths.includes(selected.path))}>{t(stagedPaths.includes(selected.path) ? "unstage" : "stage")}</Button>
            </>}
          </div>
          {diff ? <VersionDiff diff={diff} /> : <div className="p-3"><PendingBadge showLabel label={t("noDiff")} /></div>}
        </Card>
      </div> : <Empty>{t("noChanges")}</Empty>}
    </section>
  </div>;
}
