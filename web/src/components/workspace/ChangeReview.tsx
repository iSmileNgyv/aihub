"use client";
import { useTranslations } from "next-intl";
import { useState } from "react";
import type { Schemas } from "@/lib/api/client";
import type { AgentTask, ReviewDecision } from "@/lib/api/extensions";
import { Icon } from "@/components/common";
import { Button } from "@/components/ui/button";
import { AlertDialog, AlertDialogContent, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";
export type ReviewControls = {
  review?: AgentTask["review"];
  onReview?: (decision: ReviewDecision) => void;
  busy: boolean;
};
export function ChangeReview({ files, review, onReview, busy, view, compact = false }: ReviewControls & {
  files: Schemas["ChangedFile"][]; view?: () => void; compact?: boolean;
}) {
  const t = useTranslations("projectWorkspace");
  const ui = useTranslations("ui");
  const [confirm, setConfirm] = useState(false);
  if (!files.length && !review) return null;
  const totals = files.reduce((sum, file) => ({
    add: sum.add + (file.additions ?? 0), del: sum.del + (file.deletions ?? 0),
  }), { add: 0, del: 0 });
  return <section className={compact ? "flex flex-wrap items-center gap-2 border-b border-accent-border bg-accent-tint px-3 py-2" : "space-y-2 rounded-md border border-panel-border bg-panel p-3"}>
    {files.length > 0 && <div className="flex min-w-0 flex-1 items-center gap-2 text-label-md">
      <Icon name="difference" className="text-accent-link" />
      <span className="flex-1">{t("filesChanged", { count: files.length })}</span>
      <code className="text-success">+{totals.add}</code><code className="text-danger-soft">−{totals.del}</code>
    </div>}
    <div className="flex flex-wrap items-center gap-1.5">
      {review && <span role="status" className="text-body-sm text-muted">{t(review === "pending" ? "reviewPending" : review)}</span>}
      {review === "pending" && onReview && <>
        <Button variant="success" type="button" size="sm" disabled={busy} onClick={() => onReview("accept")}>{t("acceptAll")}</Button>
        <Button variant="destructive" type="button" size="sm" disabled={busy} onClick={() => setConfirm(true)}>{t("reject")}</Button>
      </>}
      {view && files.length > 0 && <Button variant="secondary" type="button" size="sm" onClick={view}>{t("viewDiff")}</Button>}
    </div>
    {confirm && onReview && <AlertDialog open onOpenChange={(open) => { if (!open) setConfirm(false); }}>
      <AlertDialogContent>
        <AlertDialogHeader><AlertDialogTitle>{t("reject")}</AlertDialogTitle></AlertDialogHeader>
        <div className="space-y-3">
          <p>{t("confirmReject")}</p>
        </div>
        <AlertDialogFooter>
          <Button variant="secondary" type="button" onClick={() => setConfirm(false)}>{ui("close")}</Button>
          <Button variant="destructive" type="button" disabled={busy || review !== "pending"} onClick={() => { setConfirm(false); onReview("reject"); }}>{t("reject")}</Button>
        </AlertDialogFooter>
      </AlertDialogContent>
    </AlertDialog>}
  </section>;
}
