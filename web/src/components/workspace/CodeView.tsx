"use client";

import dynamic from "next/dynamic";
import { useTranslations } from "next-intl";
import { useState } from "react";
import { $api, type Schemas } from "@/lib/api/client";
import { ChangeReview, type ReviewControls } from "./ChangeReview";
import { Empty, Icon, NavTabs, PendingBadge, QueryNotice } from "@/components/common";
import { Button } from "@/components/ui/button";
import { IconButton } from "@/components/ui/icon-button";
import { Drawer } from "@/components/ui/drawer";
import { useMediaQuery } from "@/lib/use-media";
import { ScrollArea } from "@/components/ui/scroll-area";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";

const Editor = dynamic(() => import("@/components/code/Editor").then((module) => module.CodeEditor), { ssr: false });
const basename = (path: string) => path.split("/").at(-1) ?? path;
const join = (left: string, right: string) => `${left.replace(/\/$/, "")}/${right}`;

type ExplorerProps = {
  selected?: string; onSelect: (path: string) => void; changes: Map<string, Schemas["ChangedFile"]>;
  conflicts: Set<string>;
};

function FileRow({ path, selected, onSelect, changes, conflicts }: ExplorerProps & { path: string }) {
  const t = useTranslations("projectWorkspace");
  const flag = conflicts.has(path) ? { text: "!", name: "conflict" as const, color: "text-danger-soft" } :
    changes.has(path) ? { text: changes.get(path)?.change?.charAt(0).toUpperCase(), name: "modified" as const, color: "text-warning" } : undefined;
  return <Tooltip>
    <TooltipTrigger render={<button type="button" aria-pressed={selected === path} onClick={() => onSelect(path)}
      className="flex w-full items-center gap-1.5 rounded-md px-2 py-1 text-left text-body-sm text-muted transition-colors hover:bg-control hover:text-foreground aria-pressed:bg-accent-tint aria-pressed:text-accent-soft" />}>
      <Icon name="description" /><span className="min-w-0 flex-1 truncate">{basename(path)}</span>
      {flag && <span title={t(flag.name)} className={`font-mono ${flag.color}`}>{flag.text}</span>}
    </TooltipTrigger>
    <TooltipContent side="right" className="font-mono text-mono-sm">{path}</TooltipContent>
  </Tooltip>;
}

function Folder({ name, children, initial = false }: { name: string; children: React.ReactNode; initial?: boolean }) {
  return <details open={initial} className="group">
    <summary className="flex cursor-pointer list-none items-center gap-1.5 rounded-md px-2 py-1 text-body-sm text-muted transition-colors hover:bg-control hover:text-foreground"><Icon name="folder" /><span className="truncate">{name}</span></summary>
    <div className="pl-3">{children}</div>
  </details>;
}

function FileTree({ paths, prefix = "", ...props }: ExplorerProps & { paths: string[]; prefix?: string }) {
  const groups = new Map<string, string[]>();
  const files: string[] = [];
  for (const path of paths) {
    const [name, ...rest] = path.split("/");
    if (rest.length) groups.set(name, [...(groups.get(name) ?? []), rest.join("/")]);
    else files.push(prefix + path);
  }
  return <>
    {[...groups].map(([folder, children]) => <Folder key={folder} name={folder} initial><FileTree {...props} prefix={`${prefix}${folder}/`} paths={children} /></Folder>)}
    {files.map((path) => <FileRow key={path} path={path} {...props} />)}
  </>;
}

function RunnerTree({ runner, root, parent = "", ...props }: ExplorerProps & { runner: string; root: string; parent?: string }) {
  const path = parent ? join(root, parent) : root;
  const directory = $api.useQuery("get", "/runners/{runner_id}/files", { params: { path: { runner_id: runner }, query: { path, limit: 100 } } });
  return <>
    <QueryNotice query={directory} />
    {directory.data?.entries?.map((entry) => {
      const name = entry.name ?? (entry.path ? basename(entry.path) : "");
      if (!name || name === "." || name === ".." || name.includes("/")) return null;
      const relative = parent ? join(parent, name) : name;
      if (entry.kind === "dir") return <RunnerFolder key={relative} name={name} tree={<RunnerTree runner={runner} root={root} parent={relative} {...props} />} />;
      return entry.kind === "file" ? <FileRow key={relative} path={relative} {...props} /> : null;
    })}
  </>;
}

function RunnerFolder({ name, tree }: { name: string; tree: React.ReactNode }) {
  const [opened, setOpened] = useState(false);
  return <details onToggle={(event) => { if (event.currentTarget.open) setOpened(true); }}>
    <summary className="cursor-pointer truncate px-2 py-1 text-body-sm text-muted">{name}</summary>
    <div className="pl-3">{opened && tree}</div>
  </details>;
}

export function CodeView({ taskId, files, fixtures, runner, root, status, showDiff, onToggleDiff, review }: {
  taskId?: string; files: Schemas["ChangedFile"][]; fixtures?: Record<string, string>; runner?: string; root?: string;
  status?: Schemas["VcsStatus"]; showDiff: boolean; onToggleDiff: (show: boolean) => void;
  review: ReviewControls;
}) {
  const t = useTranslations("projectWorkspace");
  const [selection, setSelection] = useState<{ taskId?: string; selected?: string; tabs: string[] }>({ taskId, tabs: [] });
  if (selection.taskId !== taskId) setSelection({ taskId, tabs: [] });
  const { selected, tabs } = selection;
  const narrow = useMediaQuery("(width < 769px)");
  const [explorer, setExplorer] = useState(false);
  const changes = new Map<string, Schemas["ChangedFile"]>();
  for (const file of [...(status?.changed ?? []), ...files]) if (file.path) changes.set(file.path, file);
  const paths = [...new Set([...Object.keys(fixtures ?? {}), ...changes.keys()])].sort();
  const firstChange = files.find((file) => file.path)?.path;
  const path = (showDiff && !files.some((file) => file.path === selected) ? firstChange : selected) ?? paths[0];
  const change = files.find((file) => file.path === path);
  const useDiff = Boolean(taskId && path && change && showDiff && !change.binary);
  const diff = $api.useQuery("get", "/tasks/{task_id}/files/diff", {
    params: { path: { task_id: taskId ?? "" }, query: { path: path ?? "" } },
  }, { enabled: useDiff });
  const fixture = path ? fixtures?.[path] : undefined;
  const relativePath = path?.split("/").every((segment) => segment && segment !== "." && segment !== ".." && !segment.includes("\\"));
  const canRead = !!runner && !!root && !!relativePath && fixture === undefined && !useDiff && !change?.binary && change?.change !== "deleted";
  const source = $api.useQuery("get", "/runners/{runner_id}/files/content", {
    params: { path: { runner_id: runner ?? "" }, query: { path: root && path ? join(root, path) : "" } },
    parseAs: "text",
  }, { enabled: canRead });
  const content = fixture ?? source.data;
  const conflicts = new Set(Object.entries(fixtures ?? {}).filter(([, value]) => /^<{7} /m.test(value)).map(([name]) => name));
  if (path && content && /^<{7} /m.test(content)) conflicts.add(path);
  const hunks = typeof diff.data === "object" ? diff.data.hunks ?? [] : [];
  const shownTabs = path && !tabs.includes(path) ? [...tabs, path] : tabs;

  function openFile(value: string) {
    setSelection({ taskId, selected: value, tabs: shownTabs.includes(value) ? shownTabs : [...shownTabs, value] });
    setExplorer(false);
    onToggleDiff(files.some((file) => file.path === value));
  }

  const tree = { selected: path, changes, conflicts, onSelect: openFile };
  const fileTree = <div className="p-1.5">
    <h2 className="px-2 py-2 text-label-sm text-muted">{t("explorer")}</h2>
    {!fixtures && !(runner && root) && <PendingBadge showLabel label={t("repoMappingPending")} />}
    {runner && root && !fixtures && <RunnerTree runner={runner} root={root} {...tree} />}
    <FileTree paths={paths} {...tree} />
  </div>;
  return <section className="relative flex min-h-0 min-w-0 flex-1" aria-label={t("modes.code")}>
    {narrow
      ? <Drawer open={explorer} onOpenChange={setExplorer} direction="left" title={t("explorer")}>
        <ScrollArea className="min-h-0 flex-1">{fileTree}</ScrollArea>
      </Drawer>
      : <ScrollArea render={<aside />} className="w-48 shrink-0 border-r border-line bg-raised max-[768px]:hidden xl:w-58">{fileTree}</ScrollArea>}
    <div className="flex min-w-0 flex-1 flex-col">
      <div className="flex shrink-0 items-center gap-2 border-b border-line bg-raised px-2">
        <IconButton label={t("explorer")} className="min-[769px]:hidden" aria-haspopup="dialog" aria-expanded={explorer} onClick={() => setExplorer(!explorer)}><Icon name="folder_open" /></IconButton>
        <NavTabs label={t("openFiles")} items={shownTabs.map((value) => ({ value, label: basename(value) }))} value={path ?? ""} onChange={openFile} />
        {change && !change.binary && <Button variant="secondary" type="button" size="sm" className="ml-auto shrink-0" aria-pressed={showDiff} onClick={() => onToggleDiff(!showDiff)}>{t("diff")}</Button>}
      </div>
      {(change || (review.review === "rejected" && files.length === 0)) && <ChangeReview key={taskId} compact files={files} {...review} />}
      {path && <div className="truncate border-b border-line px-3 py-1 font-mono text-mono-sm text-dim" title={path}>{path}</div>}
      {useDiff ? <>
        <QueryNotice query={diff} />
        {diff.data && <Editor path={path!} diff
          original={hunks.flatMap((hunk) => (hunk.lines ?? []).filter((line) => line.op !== "add").map((line) => line.text ?? "")).join("\n")}
          modified={hunks.flatMap((hunk) => (hunk.lines ?? []).filter((line) => line.op !== "del").map((line) => line.text ?? "")).join("\n")} />}
      </> : <>
        {canRead && <QueryNotice query={source} />}
        {path && typeof content === "string" ? <Editor path={path} modified={content} /> : !source.isFetching && <Empty>{t(change?.binary ? "binaryFile" : "chooseFile")}</Empty>}
      </>}
    </div>
  </section>;
}
