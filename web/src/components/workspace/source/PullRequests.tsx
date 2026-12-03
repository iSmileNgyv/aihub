"use client";
import { useState } from "react";
import { toast } from "sonner";
import { useLocale, useTranslations } from "next-intl";
import { formatDateTime } from "@/lib/format";
import { $api, fetchClient, type Schemas } from "@/lib/api/client";
import { useAction } from "@/lib/use-action";
import { ConfirmVersionAction, VersionDiff, VersionHeading } from "../VersionPanels";
import { Empty, ProblemNotice, QueryNotice, Table } from "@/components/common";
import { Button } from "@/components/ui/button";
import { Badge } from "@/components/ui/badge";
import { Card } from "@/components/ui/card";
import { OptionSelect } from "@/components/ui/option-select";
import { Textarea } from "@/components/ui/textarea";
import { Dialog, DialogBody, DialogContent, DialogFooter, DialogHeader, DialogTitle } from "@/components/ui/dialog";
type PR = Schemas["PullRequest"];
function PullRequestDiff({ taskId }: { taskId: string }) {
  const t = useTranslations("versionWorkspace");
  const [path, setPath] = useState("");
  const files = $api.useQuery("get", "/tasks/{task_id}/files", { params: { path: { task_id: taskId } } });
  const entries = files.data?.files?.flatMap((file) => file.path ? [file.path] : []) ?? [];
  const current = entries.includes(path) ? path : entries[0];
  const diff = $api.useQuery("get", "/tasks/{task_id}/files/diff", { params: { path: { task_id: taskId }, query: { path: current ?? "" } } }, { enabled: !!current });
  return <Card className="gap-0 py-0 overflow-hidden">
    <div className="flex flex-wrap items-center gap-2 border-b border-line p-3">
      <h3 className="flex-1 font-semibold">{t("changes")}</h3>
      {!!entries.length && <OptionSelect className="max-w-full" value={current ?? ""} label={t("fileList")} onValueChange={setPath}
        options={entries.map((item) => ({ value: item, label: item.split("/").at(-1) ?? item }))} />}
    </div>
    <QueryNotice query={files} /><QueryNotice query={diff} />
    {!files.isLoading && !diff.isLoading && <VersionDiff diff={typeof diff.data === "string" ? undefined : diff.data} />}
  </Card>;
}
export function PullRequests({ prs, selected, pick, chrono, writable, canDiff, canResolve, create, resolve, refresh }: {
  prs: PR[]; selected?: string; pick: (id?: string) => void; chrono: boolean; writable: boolean; canDiff: boolean;
  canResolve: boolean; create?: () => void; resolve: (pr: PR) => void; refresh: () => Promise<void>;
}) {
  const t = useTranslations("versionWorkspace");
  const locale = useLocale();
  const query = $api.useQuery("get", "/pull-requests/{pr_id}", { params: { path: { pr_id: selected ?? "" } } }, { enabled: !!selected });
  const pr = query.data ?? prs.find(({ id }) => id === selected);
  return <section className="flex min-h-0 min-w-0 flex-1 flex-col">
    <VersionHeading title={t("prs")}>
      {selected && <Button variant="secondary" type="button" onClick={() => pick()}>{t("backToPrs")}</Button>}
      {!selected && create && <Button variant="default" type="button" onClick={create}>{t("openPr")}</Button>}
    </VersionHeading>
    <div className="min-h-0 flex-1 overflow-auto p-3">
      {selected ? <>
        <QueryNotice query={query} />
        {pr && <PullRequestDetail key={pr.id} pr={pr} chrono={chrono} writable={writable} canDiff={canDiff} canResolve={canResolve} resolve={() => resolve(pr)} refresh={refresh} />}
      </> : prs.length ? <Card className="gap-0 py-0 overflow-hidden"><Table headings={[t("title"), t("branch"), t("by"), t("when"), t("status")]}>
        {prs.map((item) => <tr key={item.id}>
          <td><button type="button" className="text-left text-accent-soft hover:underline" onClick={() => pick(item.id)}>#{item.number} {item.title}</button></td>
          <td className="font-mono">{item.source_branch}</td><td>{item.opened_by?.name ?? "—"}</td><td>{formatDateTime(item.created_at, locale)}</td>
          <td><Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[item.state === "merged" || item.mergeable ? "success" : item.conflicts?.length ? "warning" : "neutral"]}>
            {t(item.state === "merged" ? "merged" : item.state === "closed" ? "closed" : item.conflicts?.length ? "hasConflicts" : item.mergeable ? "readyToMerge" : "open")}
          </Badge></td>
        </tr>)}
      </Table></Card> : <Empty>{t("nothingHere")}</Empty>}
    </div>
  </section>;
}
function PullRequestDetail({ pr, chrono, writable, canDiff, canResolve, resolve, refresh }: {
  pr: PR; chrono: boolean; writable: boolean; canDiff: boolean; canResolve: boolean; resolve: () => void; refresh: () => Promise<void>;
}) {
  const t = useTranslations("versionWorkspace");
  const [method, setMethod] = useState<"merge" | "squash" | "rebase">("merge");
  const [draft, setDraft] = useState<"merge" | "requestChanges" | "closePr">();
  const [comment, setComment] = useState("");
  const action = useAction();
  const supported = chrono ? ["merge"] as const : ["merge", "squash", "rebase"] as const;
  const methods = supported.filter((item) => pr.allowed_merge_methods?.includes(item) ?? true);
  const mergeMethod = methods.includes(method) ? method : methods[0];
  const conflicts = pr.conflicts?.length ?? 0;
  const blocked = pr.state !== "open" || !pr.mergeable || conflicts > 0 || pr.checks?.some(({ status }) => status === "failed" || status === "running" || status === "pending");
  function submit(kind: NonNullable<typeof draft>) {
    if (!pr.id) return;
    const params = { path: { pr_id: pr.id } };
    const message = comment.trim();
    setDraft(undefined);
    void action.run(async () => {
      const result = kind === "merge" ? await fetchClient.POST("/pull-requests/{pr_id}/merge", { params, body: { method: mergeMethod } }) :
        kind === "requestChanges" ? await fetchClient.POST("/pull-requests/{pr_id}/request-changes", { params, body: { comment: message } }) :
          await fetchClient.POST("/pull-requests/{pr_id}/close", { params });
      if (!result.response.ok) throw result.error;
      setComment("");
      await refresh();
      if (kind !== "requestChanges") toast.success(t(kind === "merge" ? "merged" : "closed"));
    });
  }
  return <div className="space-y-3">
    {action.error != null && <ProblemNotice error={action.error} onRetry={action.retry} />}
    <Card className="gap-0 py-0 space-y-2 p-3">
      <div className="flex flex-wrap items-center gap-2"><h3 className="min-w-0 flex-1 text-headline-md wrap-anywhere">#{pr.number} {pr.title}</h3>
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[pr.state === "merged" ? "success" : "neutral"]}>{t(pr.state ?? "open")}</Badge></div>
      <p className="font-mono text-muted wrap-anywhere">{pr.source_branch} → {pr.target_branch} · {pr.opened_by?.name ?? "—"}</p>
      {pr.changes_requested && <Badge variant="warning">{t("requested")}</Badge>}
    </Card>
    {pr.description && <Card className="gap-0 py-0 space-y-2 p-3"><h3 className="font-semibold">{t("agentSummary")}</h3><p className="whitespace-pre-wrap wrap-anywhere">{pr.description}</p></Card>}
    <Card className="gap-0 py-0 space-y-2 p-3">
      <h3 className="font-semibold">{t("checks")}</h3>
      {pr.checks?.map((check, index) => <div key={index} className="flex flex-wrap items-center gap-2">
        <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[check.status === "passed" ? "success" : check.status === "failed" ? "error" : "neutral"]}>{t(check.status ?? "pending")}</Badge>
        <span>{check.name === "build" || check.name === "tests" ? t(check.name) : check.name}</span><span className="text-muted">{check.summary}</span>
      </div>)}
      {!!conflicts && <div className="flex flex-wrap items-center gap-2">
        <Badge variant="destructive">{t("conflictCount", { count: conflicts })}</Badge>
        {canResolve && <Button variant="secondary" type="button" size="sm" onClick={resolve}>{t("resolve")}</Button>}
      </div>}
    </Card>
    {canDiff && pr.task_id && <PullRequestDiff taskId={pr.task_id} />}
    {writable && pr.state === "open" && <Card className="gap-0 py-0 space-y-2 p-3">
      <h3 className="font-semibold">{t("mergeMethod")}</h3>
      <div className="flex flex-wrap gap-2">
        {methods.length > 1 ? <OptionSelect label={t("mergeMethod")} value={mergeMethod ?? "merge"} onValueChange={(value) => setMethod(methods.find((item) => item === value) ?? "merge")}
          options={methods.map((item) => ({ value: item, label: t(item) }))} /> : mergeMethod && <Badge variant="secondary">{t(mergeMethod)}</Badge>}
        <Button variant="default" type="button" disabled={blocked || action.pending || !mergeMethod} onClick={() => setDraft("merge")}>{t("mergePr")}</Button>
        {pr.task_id && <Button variant="secondary" type="button" disabled={action.pending} onClick={() => setDraft("requestChanges")}>{t("requestChanges")}</Button>}
        <Button variant="destructive" type="button" disabled={action.pending} onClick={() => setDraft("closePr")}>{t("closePr")}</Button>
      </div>
    </Card>}
    {draft === "requestChanges" && <Dialog open onOpenChange={(open) => { if (!open) setDraft(undefined); }}>
      <DialogContent scroll>
        <DialogHeader><DialogTitle>{t(draft)}</DialogTitle></DialogHeader>
        <DialogBody>
          <Textarea autoFocus rows={4} aria-label={t("reviewComment")} value={comment} onChange={(event) => setComment(event.target.value)} />
        </DialogBody>
        <DialogFooter>
          <Button variant="default" type="button" disabled={!comment.trim()} onClick={() => submit("requestChanges")}>{t("sendToAgent")}</Button>
        </DialogFooter>
      </DialogContent>
    </Dialog>}
    {(draft === "merge" || draft === "closePr") && <ConfirmVersionAction title={t(draft === "merge" ? "mergePr" : "closePr")} detail={pr.title} destructive={draft === "closePr"} pending={action.pending}
      onClose={() => setDraft(undefined)} onConfirm={() => submit(draft)} />}
  </div>;
}
