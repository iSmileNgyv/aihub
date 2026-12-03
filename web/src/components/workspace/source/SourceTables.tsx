"use client";

import { useLocale, useTranslations } from "next-intl";
import { formatDateTime } from "@/lib/format";
import type { Schemas } from "@/lib/api/client";
import { workspaceRefs } from "@/mocks/workspace-vcs";
import { Empty, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";

export type MockStash = { id: string; label: string; branch?: string; date: string; files: Schemas["ChangedFile"][] };
export type StashAction = "applyStash" | "popStash" | "dropStash";

export function SourceBranches({ branches, commits, prs, chrono, writable, mock, canCreatePr, canMerge, checkout, createPr, merge }: {
  branches: Schemas["VcsBranch"][]; commits: Schemas["VcsCommit"][]; prs: Schemas["PullRequest"][]; chrono: boolean;
  writable: boolean; mock: boolean; canCreatePr: boolean; canMerge: boolean; checkout: (branch: string) => void;
  createPr: (branch: string) => void; merge: (branch: string) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  return <Card className="gap-0 py-0 overflow-hidden"><Table headings={[t("branch"), "↓ ↑", t("lastCommit"), t("by"), t("prs"), ""]}>
    {branches.map((branch, index) => {
      const commit = commits.find(({ id }) => id === branch.head);
      const pr = prs.find((item) => item.source_branch === branch.name && item.state === "open");
      const name = branch.name;
      return <tr key={name ?? index}>
        <td><div className="flex items-center gap-2 font-mono">{name}
          {branch.current && <Badge variant="default">{t("current")}</Badge>}
          {mock && name === "main" && <Badge variant="success">{t(chrono ? "releaseMode" : "protectedBranch")}</Badge>}
          {branch.remote && <Badge variant="secondary">{t("remote")}</Badge>}
        </div></td>
        <td className="whitespace-nowrap font-mono">↓{branch.behind ?? 0} ↑{branch.ahead ?? 0}</td>
        <td>{commit?.message ?? branch.head ?? "—"}<span className="block text-muted">{formatDateTime(commit?.committed_at, locale)}</span></td>
        <td>{commit?.author ?? "—"}</td>
        <td>{pr ? <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[pr.mergeable ? "success" : "warning"]}>#{pr.number} · {t(pr.conflicts?.length ? "hasConflicts" : pr.mergeable ? "readyToMerge" : "open")}</Badge> : "—"}</td>
        <td><div className="flex gap-1">
          {!branch.current && writable && name && <Button variant="secondary" type="button" size="sm" onClick={() => checkout(name)}>{t(branch.remote ? "checkout" : "switchBranch")}</Button>}
          {!branch.current && !branch.remote && name && canMerge && <Button variant="secondary" type="button" size="sm" onClick={() => merge(name)}>{t("mergeIntoCurrent")}</Button>}
          {!branch.remote && name && name !== "main" && canCreatePr && <Button variant="secondary" type="button" size="sm" onClick={() => createPr(name)}>{t("openPr")}</Button>}
        </div></td>
      </tr>;
    })}
  </Table></Card>;
}

export function SourceRefs({ refs, chrono, canCheckout, canReset, checkout, reset, deploy }: {
  refs: typeof workspaceRefs; chrono: boolean; canCheckout: boolean; canReset: boolean;
  checkout: (ref: string) => void; reset: (ref: string) => void; deploy?: (name: string) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  return <Card className="gap-0 py-0 overflow-hidden"><Table headings={[t(chrono ? "release" : "tag"), t("commit"), t("when"), t("description"), ""]}>
    {refs.map((entry) => <tr key={entry.name}>
      <td><Badge variant="success">{entry.name}</Badge></td><td className="font-mono">{entry.commit}</td>
      <td>{formatDateTime(entry.date, locale)}</td><td>{entry.notes}</td><td><div className="flex gap-2">
        {deploy && <Button variant="secondary" type="button" size="sm" onClick={() => deploy(entry.name)}>{t("deploy")}</Button>}
        {chrono ? canReset && <Button variant="secondary" type="button" size="sm" onClick={() => reset(entry.commit)}>{t("revertToRelease")}</Button> :
          canCheckout && <Button variant="secondary" type="button" size="sm" onClick={() => checkout(entry.commit)}>{t("checkout")}</Button>}
      </div></td>
    </tr>)}
  </Table></Card>;
}

export function SourceStash({ entries, chrono, writable, save, onAction }: {
  entries: MockStash[]; chrono: boolean; writable: boolean; save?: () => void; onAction: (action: StashAction, entry: MockStash) => void;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  return <div className="space-y-2">
    {save && <Button variant="secondary" type="button" onClick={save}>{t("stashChanges")}</Button>}
    {entries.length ? <Card className="gap-0 py-0 overflow-hidden"><Table headings={[t("description"), t("branch"), t("when"), ""]}>
      {entries.map((entry) => <tr key={entry.id}><td>{entry.label}</td><td className="font-mono">{entry.branch}</td><td>{formatDateTime(entry.date, locale)}</td>
        <td><div className="flex flex-wrap gap-2">
          {writable && (chrono ? ["popStash"] as const : ["applyStash", "popStash", "dropStash"] as const).map((kind) => <Button variant="secondary" type="button" size="sm" key={kind} onClick={() => onAction(kind, entry)}>{t(kind)}</Button>)}
        </div></td>
      </tr>)}
    </Table></Card> : <Empty>{t("nothingHere")}</Empty>}
  </div>;
}
