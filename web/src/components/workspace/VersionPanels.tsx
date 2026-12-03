"use client";

import { Empty } from "@/components/common";

import type { ReactNode } from "react";
import { useTranslations } from "next-intl";
import type { Schemas } from "@/lib/api/client";
import { Drawer } from "@/components/ui/drawer";
import { useMediaQuery } from "@/lib/use-media";
import { AlertDialog, AlertDialogAction, AlertDialogCancel, AlertDialogContent, AlertDialogDescription, AlertDialogFooter, AlertDialogHeader, AlertDialogTitle } from "@/components/ui/alert-dialog";

export function SideList({ label, open, close, children, wide = false }: {
  label: string; open: boolean; close: () => void; children: ReactNode; wide?: boolean;
}) {
  const narrow = useMediaQuery("(max-width: 1279px)");
  if (narrow) return <Drawer open={open} onOpenChange={(next) => { if (!next) close(); }} direction="left" title={label}>
    <aside aria-label={label} className="flex min-h-0 flex-1 flex-col gap-2 overflow-auto p-3">{children}</aside>
  </Drawer>;
  return <aside aria-label={label} className={`flex min-h-0 shrink-0 flex-col gap-2 overflow-auto border-r border-line bg-raised p-3 ${wide ? "w-60 2xl:w-72" : "w-44 2xl:w-52"}`}>{children}</aside>;
}

export function VersionHeading({ title, children }: { title: string; children?: ReactNode }) {
  return <header className="flex shrink-0 flex-wrap items-center gap-2 border-b border-line px-3 py-2.5 sm:px-4">
    <h2 className="min-w-0 flex-1 text-headline-md wrap-anywhere">{title}</h2>{children}
  </header>;
}

/** Confirmation (AlertDialog); `destructive` colours the confirm button for rollback/discard/close style actions. */
export function ConfirmVersionAction({ title, detail, pending, destructive = false, onClose, onConfirm }: {
  title: string; detail?: string; pending: boolean; destructive?: boolean; onClose: () => void; onConfirm: () => void;
}) {
  const t = useTranslations("versionWorkspace");
  return <AlertDialog open onOpenChange={(open) => { if (!open) onClose(); }}>
    <AlertDialogContent>
      <AlertDialogHeader><AlertDialogTitle>{title}</AlertDialogTitle>{detail && <AlertDialogDescription className="wrap-anywhere">{detail}</AlertDialogDescription>}</AlertDialogHeader>
      <AlertDialogFooter>
        <AlertDialogCancel>{t("cancel")}</AlertDialogCancel>
        <AlertDialogAction variant={destructive ? "destructive" : "default"} disabled={pending} onClick={onConfirm}>{t("confirm")}</AlertDialogAction>
      </AlertDialogFooter>
    </AlertDialogContent>
  </AlertDialog>;
}

type DiffLine = NonNullable<NonNullable<NonNullable<Schemas["FileDiff"]["hunks"]>[number]["lines"]>[number]>;

export function CodeLines({ lines, start = 1 }: { lines: DiffLine[]; start?: number }) {
  let number = start;
  return <pre className="overflow-x-auto py-2 font-mono text-label-md leading-6"><code className="block min-w-max">{lines.map(({ op, text }, index) => <span key={index}
    className={`grid grid-cols-[3ch_2ch_1fr] px-2 ${op === "add" ? "bg-success/12 text-success" : op === "del" ? "bg-error/12 text-error" : "text-text"}`}>
    <span className="select-none text-right text-muted">{op === "del" ? "" : number++}</span>
    <span aria-hidden className="select-none text-center">{op === "add" ? "+" : op === "del" ? "−" : " "}</span>
    <span className="pr-3">{text || " "}</span>
  </span>)}</code></pre>;
}

export function VersionDiff({ diff }: { diff?: Schemas["FileDiff"] }) {
  const t = useTranslations("versionWorkspace");
  if (!diff?.hunks?.length) return <Empty compact>{t("noDiff")}</Empty>;
  return <div className="min-w-0 divide-y divide-line">
    {diff.hunks.map((hunk, index) => <div key={index}>
      <p className="bg-raised px-3 py-1 font-mono text-label-md text-muted">@@ −{hunk.old_start},{hunk.old_lines} +{hunk.new_start},{hunk.new_lines} @@</p>
      <CodeLines lines={hunk.lines ?? []} start={hunk.new_start} />
    </div>)}
    {diff.truncated && <p className="p-3 text-muted">{t("diffTruncated")}</p>}
  </div>;
}
