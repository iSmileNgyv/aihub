"use client";

import { useTranslations } from "next-intl";
import type { Attachment, Diagnostic } from "./workspace-data";
import { Icon } from "@/components/common";
import { Virtuoso } from "react-virtuoso";
import { Button } from "@/components/ui/button";

export function Diagnostics({ lines, send, fix, fixPending }: {
  lines: Diagnostic[]; send?: (attachment: Attachment) => void; fix?: (line: Diagnostic) => void; fixPending?: boolean;
}) {
  const t = useTranslations("projectWorkspace");
  return <div className="min-h-0 flex-1" role="list">
    <Virtuoso style={{ height: "100%" }} data={lines} computeItemKey={(_, line) => line.id} followOutput="auto" initialTopMostItemIndex={{ index: "LAST" }}
      itemContent={(_, line) => <div role="listitem" className={`flex items-center gap-2 px-3 py-1.5 ${line.error ? "bg-danger-tint text-danger-soft" : "text-muted"}`}>
        <Icon name={line.error ? "warning" : "chevron_right"} />
        <code className="min-w-0 flex-1 break-all text-mono-sm">{line.text}</code>
        {line.error && line.source && fix ? <Button variant="default" type="button" size="sm" className="shrink-0" disabled={fixPending} onClick={() => fix(line)}>{t("fixWithAi")}</Button>
          : line.error && send && <Button variant="ghost" type="button" size="sm" className="shrink-0" onClick={() => send({ label: t("diagnostic"), text: line.text })}>{t("sendToAi")}</Button>}
      </div>} />
  </div>;
}
