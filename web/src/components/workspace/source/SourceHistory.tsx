"use client";

import { useState } from "react";
import { useLocale, useTranslations } from "next-intl";
import { formatDateTime } from "@/lib/format";
import { $api, type Schemas } from "@/lib/api/client";
import type { workspaceRefs } from "@/mocks/workspace-vcs";
import { SideList, VersionDiff, VersionHeading } from "../VersionPanels";
import type { RepoPath } from "./use-source";
import { Empty, Icon, QueryNotice, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";

type Commit = Schemas["VcsCommit"];
export type HistoryAction = "checkout" | "newBranch" | "reset" | "revert" | "cherryPick";

function graph(commits: Commit[]) {
  const pending: (string | undefined)[] = [];
  return commits.map(({ id, parents = [] }) => {
    let lane = pending.indexOf(id);
    if (lane < 0) {
      lane = pending.indexOf(undefined);
      if (lane < 0) lane = pending.length;
      pending[lane] = id;
    }
    const top = pending.map(Boolean);
    pending[lane] = undefined;
    for (const parent of parents) {
      if (pending.includes(parent)) continue;
      const empty = pending.indexOf(undefined);
      if (empty < 0) pending.push(parent);
      else pending[empty] = parent;
    }
    const parentsAt = parents.map((parent) => pending.indexOf(parent)).filter((column) => column >= 0 && column !== lane);
    return { lane, top, bottom: pending.map(Boolean), parentsAt };
  });
}

export function SourceHistory({ path, commits, branches, head, refs, mock, chrono, writable, destructive, action }: {
  path?: RepoPath; commits: Commit[]; branches: Schemas["VcsBranch"][]; head?: string; refs: typeof workspaceRefs; mock: boolean; chrono: boolean;
  writable: boolean; destructive: boolean; action: (kind: HistoryAction, id: string) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  const [drawer, setDrawer] = useState(false);
  const [selected, setSelected] = useState("");
  const id = commits.some((commit) => commit.id === selected) ? selected : commits[0]?.id;
  const query = $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/commits/{commit}", {
    params: { path: { ...(path ?? { runner_id: "", repo_id: "" }), commit: id ?? "" } },
  }, { enabled: !!path && !!id });
  const commit = query.data?.commit ?? commits.find((item) => item.id === id);
  const lanes = graph(commits);
  const width = Math.max(1, ...lanes.map(({ bottom, top }) => Math.max(bottom.length, top.length))) * 11;
  const refsFor = (ref?: string) => [
    ...(head === ref && ref ? ["HEAD"] : []),
    ...branches.filter(({ head }) => head === ref).flatMap(({ name }) => name ? [name] : []),
    ...(mock ? refs.filter(({ commit }) => commit === ref).map(({ name }) => name) : []),
  ];
  return <div className="relative flex min-h-0 min-w-0 flex-1">
    <SideList label={t("commitList")} open={drawer} close={() => setDrawer(false)} wide>
      {commits.map((item, index) => {
        const { lane, top, bottom, parentsAt } = lanes[index];
        return <button type="button" key={item.id ?? index} aria-pressed={item.id === id} onClick={() => { setSelected(item.id ?? ""); setDrawer(false); }}
          className="flex w-full items-stretch gap-2 rounded-sm text-left hover:bg-control aria-pressed:bg-accent-tint">
          <span aria-hidden className="relative shrink-0" style={{ width }}>
            {parentsAt.map((parent) => <span key={parent} className="absolute top-1/2 h-px bg-line" style={{ left: Math.min(lane, parent) * 11 + 5, width: Math.abs(lane - parent) * 11 }} />)}
            {Array.from({ length: width / 11 }, (_, column) => <span key={column} className="absolute inset-y-0 w-px" style={{ left: column * 11 + 5 }}>
              {top[column] && index > 0 && <span className="absolute inset-x-0 top-0 h-1/2 bg-line" />}
              {bottom[column] && index < commits.length - 1 && <span className="absolute inset-x-0 bottom-0 h-1/2 bg-line" />}
              {column === lane && <span className={`absolute top-1/2 -left-1 size-2 -translate-y-1/2 rounded-full ${column ? "bg-warning" : "bg-accent"}`} />}
            </span>)}
          </span>
          <span className="min-w-0 flex-1 py-1.5 pr-1"><span className="block wrap-anywhere">{item.message}</span>
            <span className="font-mono text-label-md text-muted">{item.short_id ?? item.id?.slice(0, 7)} · {item.author}</span>
            <span className="flex flex-wrap gap-1">{refsFor(item.id).map((ref) => <Badge variant="default" key={ref}><span className="wrap-anywhere">{ref}</span></Badge>)}</span>
          </span>
        </button>;
      })}
    </SideList>
    <section className="flex min-w-0 flex-1 flex-col">
      <VersionHeading title={t("history")}><Button variant="secondary" type="button" size="sm" className="xl:hidden" onClick={() => setDrawer(true)}><Icon name="history" />{t("commitList")}</Button></VersionHeading>
      {(query.isError || query.isLoading) && <QueryNotice query={query} />}
      {commit?.id ? <div className="min-h-0 space-y-3 overflow-auto p-3">
        <Card className="gap-0 py-0 space-y-2 p-3">
          <h3 className="text-headline-md">{commit.message}</h3>
          <p className="font-mono text-muted wrap-anywhere">{commit.id}</p>
          <p className="text-muted">{commit.author} · {formatDateTime(commit.committed_at, locale)}</p>
          <p className="text-muted">{t("parents")} · {commit.parents?.join(" + ") || "—"}</p>
          <div className="flex flex-wrap gap-2">{([
            ...(writable ? ["checkout", "newBranch"] : []), ...(destructive ? ["reset", ...(!chrono ? ["revert"] : [])] : []),
            ...(!chrono && writable && mock ? ["cherryPick"] : []),
          ] as HistoryAction[]).map((kind) => <Button variant="secondary" type="button" size="sm" key={kind} onClick={() => action(kind, commit.id!)}>{t(kind)}</Button>)}</div>
        </Card>
        {query.data?.files?.map((file) => <Card key={file.path} className="gap-0 py-0 overflow-hidden"><h3 className="border-b border-line p-2 font-mono wrap-anywhere">{file.path}</h3><VersionDiff diff={file} /></Card>)}
      </div> : <Empty>{t("nothingHere")}</Empty>}
    </section>
  </div>;
}

export function SourceReflog({ path, onRestore, canRestore }: {
  path?: RepoPath; onRestore: (entry: string, detail?: string) => void; canRestore: boolean;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  const [cursor, setCursor] = useState<string>();
  const query = $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/reflog", { params: {
    path: path ?? { runner_id: "", repo_id: "" }, query: { cursor },
  } }, { enabled: !!path });
  return <>
    {(query.isError || query.isLoading) && <QueryNotice query={query} />}
    <Table headings={[t("when"), t("action"), t("description"), t("commit"), ""]}>
      {query.data?.items?.map((entry) => <tr key={entry.id}><td>{formatDateTime(entry.at, locale)}</td>
        <td className="font-mono">{entry.action}</td><td>{entry.message}<span className="block text-muted">{entry.actor}</span></td>
        <td className="font-mono">{entry.from ?? "—"} → {entry.to ?? "—"}</td>
        <td>{canRestore && entry.undoable && entry.id && <Button variant="secondary" type="button" size="sm" onClick={() => onRestore(entry.id!, entry.message)}>{t("restore")}</Button>}</td>
      </tr>)}
    </Table>
    {query.data?.next_cursor && <Button variant="secondary" type="button" className="m-3" onClick={() => setCursor(query.data?.next_cursor ?? undefined)}>{t("nextPage")}</Button>}
    {cursor && <Button variant="secondary" type="button" className="m-3" onClick={() => setCursor(undefined)}>{t("firstPage")}</Button>}
  </>;
}
