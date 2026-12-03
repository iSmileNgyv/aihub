"use client";

import { useTranslations } from "next-intl";
import { useState } from "react";
import type { AccountStatus } from "@/lib/api/agent-accounts";
import { Badge } from "@/components/ui/badge";

const tones = { active: "success", rate_limited: "warning", expired: "error", disabled: "neutral" } as const;

export function StatusPill({ status, until }: { status: AccountStatus; until?: string | null }) {
  const t = useTranslations("agentAccounts");
  // The API already reports an elapsed rate limit as active.
  const limited = status === "rate_limited" && until;
  const shown = status;
  return <span className="inline-flex flex-wrap items-center gap-1.5">
    <Badge variant={({ neutral: "secondary", success: "success", warning: "warning", error: "destructive", primary: "default" } as const)[tones[shown]]}>{t(`statuses.${shown}`)}</Badge>
    {limited && <span className="text-label-md text-muted">{t("until", { time: new Date(until).toLocaleString() })}</span>}
  </span>;
}

export function whenText(value: string | null | undefined, never: string) {
  return value ? new Date(value).toLocaleString() : never;
}

/** A provider limit window: used percent as a bar plus when it resets. */
export function LimitBar({ label, percent, resetsAt }: { label: string; percent?: number | null; resetsAt?: string | null }) {
  const t = useTranslations("agentAccounts");
  const [now] = useState(() => Date.now());
  if (percent == null) return <div className="text-sm text-muted">{label}: {t("limitUnknown")}</div>;
  // A window that already reset is back to zero until the next run reports it.
  const open = resetsAt ? new Date(resetsAt).getTime() > now : true;
  const value = open ? Math.min(100, Math.max(0, percent)) : 0;
  const text = `${Math.round(value * 10) / 10}%`;
  return <div className="min-w-32">
    <div className="flex justify-between gap-2 text-sm"><span>{label}</span><span>{text}</span></div>
    <progress value={value} max={100} aria-label={label} aria-valuetext={text} className="h-2 w-full accent-primary" />
    {resetsAt && <div className="text-label-md text-muted">{t("resetsAt", { time: new Date(resetsAt).toLocaleString() })}</div>}
  </div>;
}
