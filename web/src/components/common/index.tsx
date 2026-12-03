"use client";

import { useTranslations } from "next-intl";
import { useState, type ReactNode } from "react";
import { isProblem, runProblemAction, type Problem } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";
import { Badge } from "@/components/ui/badge";
import { Button } from "@/components/ui/button";
import { IconButton } from "@/components/ui/icon-button";
import { Label } from "@/components/ui/label";
import { Tooltip, TooltipContent, TooltipTrigger } from "@/components/ui/tooltip";
import { toast } from "sonner";

export function Icon({ name, className = "" }: { name: string; className?: string }) {
  return <span aria-hidden="true" className={`icon-symbol shrink-0 ${className}`}>{name}</span>;
}

export const panelClass = "rounded-panel border border-panel-border bg-panel";

const meterColors = ["bg-dim", "bg-accent", "bg-success", "bg-warning", "bg-violet"] as const;

export function Meter({ total, segments, label, tone }: {
  total: number; segments: { value: number; label: string }[]; label: string; tone?: "success" | "warning" | "danger";
}) {
  return <div role="img" aria-label={label} className="flex h-2 overflow-hidden rounded-full bg-control">
    {segments.map((segment, index) => <span key={segment.label} title={segment.label} className={tone === "danger" ? "bg-danger" : tone === "warning" ? "bg-warning" : tone === "success" ? "bg-success" : meterColors[index % meterColors.length]} style={{ width: `${total > 0 ? 100 * segment.value / total : 0}%` }} />)}
  </div>;
}

export function MeterLegend({ segments }: { segments: { label: string }[] }) {
  return <ul className="flex flex-wrap gap-x-3 gap-y-1 text-body-sm text-muted">
    {segments.map((segment, index) => <li key={segment.label} className="flex items-center gap-1.5"><span aria-hidden="true" className={`size-2 rounded-sm ${meterColors[index % meterColors.length]}`} />{segment.label}</li>)}
  </ul>;
}

const tones = {
  neutral: ["bg-outline", "bg-surface-container-high text-on-surface-variant"],
  success: ["bg-success", "bg-success-container text-on-success-container"],
  warning: ["bg-warning", "bg-warning-container text-on-warning-container"],
  error: ["bg-error", "bg-error-container text-on-error-container"],
  primary: ["bg-primary", "bg-primary-tint text-on-primary-tint"],
};

export function StatusDot({ tone = "neutral" }: { tone?: keyof typeof tones }) {
  return <span aria-hidden="true" className={`inline-block size-1.75 shrink-0 rounded-full ${tones[tone][0]}`} />;
}

type Option<T extends string> = { value: T; label: ReactNode };

export function SegmentedControl<T extends string>({ items, value, onChange, label }: {
  items: Option<T>[]; value: T; onChange: (value: T) => void; label: string;
}) {
  return <div aria-label={label} role="group" className="inline-flex shrink-0 items-center rounded-md border border-control-border bg-raised p-0.5">
    {items.map((item) => <button type="button" key={item.value} aria-pressed={value === item.value} onClick={() => onChange(item.value)} className={`inline-flex items-center gap-1.5 rounded-sm px-2.5 py-1 text-label-md whitespace-nowrap ${value === item.value ? "bg-primary-tint text-on-primary-tint" : "text-on-surface-variant hover:bg-surface-container-high"}`}>{item.label}</button>)}
  </div>;
}

const tabStyles = {
  line: {
    group: "flex min-h-11 shrink-0 items-stretch gap-4 overflow-x-auto",
    item: "border-b-2 px-1 aria-pressed:border-accent aria-pressed:text-text",
  },
  chip: {
    group: "flex flex-wrap gap-1.5",
    item: "min-h-8 rounded-md border px-3 aria-pressed:border-accent-border aria-pressed:bg-accent-tint aria-pressed:text-accent-soft",
  },
  sidebar: {
    group: "flex min-h-11 shrink-0 items-stretch gap-2 overflow-auto border-b border-line bg-panel px-3 md:w-51 md:flex-col md:gap-1 md:border-r md:border-b-0 md:p-2",
    item: "min-h-8 border-b-2 px-2 text-left aria-pressed:border-accent aria-pressed:text-text md:rounded-md md:border-0 md:px-3 md:aria-pressed:bg-accent-tint md:aria-pressed:text-accent-soft",
  },
};

export function NavTabs<T extends string>({ items, value, onChange, label, style = "line" }: {
  items: Option<T>[]; value: T; onChange: (value: T) => void; label: string; style?: keyof typeof tabStyles;
}) {
  const classes = tabStyles[style];
  return <div aria-label={label} role="group" className={classes.group}>
    {items.map((item) => <button type="button" key={item.value} aria-pressed={value === item.value} onClick={() => onChange(item.value)} className={`inline-flex shrink-0 items-center gap-1.5 border-transparent text-label-lg text-muted hover:text-text ${classes.item}`}>{item.label}</button>)}
  </div>;
}

export function Table({ headings, children, className = "", columns }: {
  headings: ReactNode[]; children: ReactNode; className?: string; columns?: string[];
}) {
  return <div className={`overflow-auto ${className}`}><table className={`w-full border-separate border-spacing-0 text-left tabular-nums ${columns ? "min-w-240 table-fixed" : ""}`}>
    {columns && <colgroup>{columns.map((width, index) => <col key={index} style={{ width }} />)}</colgroup>}
    <thead className="sticky top-0 z-10 bg-surface-container-low text-label-md text-on-surface-variant"><tr>{headings.map((heading, index) => <th key={index} scope="col" className="border-b border-outline-variant px-3 py-2 font-medium whitespace-nowrap">{heading}</th>)}</tr></thead>
    <tbody className="[&_td]:border-b [&_td]:border-outline-variant [&_td]:px-3 [&_td]:py-2.5">{children}</tbody>
  </table></div>;
}

function IconClose({ label, className, onClick }: { label: string; className?: string; onClick: () => void }) {
  return <IconButton label={label} className={className} onClick={onClick}><Icon name="close" /></IconButton>;
}

/** Icon button with Tooltip that copies `value` to the clipboard and confirms with a Sonner toast. */
export function CopyButton({ value, label }: { value: string; label?: string }) {
  const t = useTranslations("ui");
  return <IconButton label={label ?? t("copy")} size="icon-sm" onClick={() => {
    void navigator.clipboard.writeText(value).then(() => toast.success(t("copied")), () => toast.error(t("error")));
  }}><Icon name="content_copy" /></IconButton>;
}

export function Field({ label, children }: { label: string; children: ReactNode }) {
  return <Label className="grid min-w-0 gap-1"><span className="text-muted-foreground">{label}</span>{children}</Label>;
}

export function ProblemNotice({ error, onRetry, className = "", display }: {
  error: unknown; onRetry?: () => void; className?: string;
  display?: { title: string; summary: string; actionLabel?: (action: NonNullable<Problem["actions"]>[number]) => string | undefined;
    onAction?: (action: NonNullable<Problem["actions"]>[number]) => boolean; dismiss?: () => void };
}) {
  const t = useTranslations("ui");
  const [failed, setFailed] = useState(false);
  const problem = isProblem(error) ? error : undefined;
  return <div role="alert" className={`space-y-2 rounded-md border border-error/40 bg-error-container p-3 text-on-error-container ${className}`}>
    <p className="flex items-center gap-2 font-semibold"><Icon name="error" />{display?.title ?? problem?.title ?? t("error")}
      {display?.dismiss && <IconClose label={t("close")} className="ml-auto" onClick={display.dismiss} />}
    </p>
    {display?.summary && <p>{display.summary}</p>}
    {display && problem && <p className="wrap-anywhere font-mono text-label-md opacity-80">{problem.detail ?? problem.title}</p>}
    {!display && problem?.detail && <p>{problem.detail}</p>}
    {problem?.errors && Object.keys(problem.errors).length > 0 && <ul className="list-disc space-y-0.5 pl-5">
      {Object.entries(problem.errors).map(([field, messages]) => <li key={field} className="wrap-anywhere"><code>{field}</code>: {[messages].flat().join(" ")}</li>)}
    </ul>}
    {problem?.trace_id && <code>{problem.trace_id}</code>}
    <div className="flex flex-wrap gap-2 text-on-surface">
      {problem?.actions?.map((action) => <Button key={action.href ?? action.label} variant="secondary" size="sm" onClick={async () => {
        if (display?.onAction?.(action)) return;
        if (action.method === "GET" && action.href?.startsWith("/") && !action.href.startsWith("//")) {
          window.location.assign(action.href);
          return;
        }
        const base = new URL(publicConfig().apiBaseUrl, window.location.origin);
        const target = URL.canParse(action.href ?? "", base) ? new URL(action.href ?? "", base) : undefined;
        if (target?.origin !== base.origin) {
          setFailed(true);
          return;
        }
        const result = await runProblemAction(action).catch(() => undefined);
        setFailed(!result?.ok);
        if (result?.ok) onRetry?.();
      }}>{display?.actionLabel?.(action) ?? action.label ?? t("retry")}</Button>)}
      {onRetry && <Button variant="secondary" size="sm" onClick={onRetry}>{t("retry")}</Button>}
    </div>
    {failed && <p>{t("error")}</p>}
  </div>;
}

export function QueryNotice({ query }: { query: { error: unknown; isLoading: boolean; refetch: () => unknown } }) {
  const t = useTranslations("ui");
  if (query.error) return <ProblemNotice error={query.error} onRetry={() => void query.refetch()} className="m-3" />;
  if (query.isLoading) return <p role="status" className="p-4 text-on-surface-variant">{t("loading")}</p>;
  return null;
}

/** Consistent empty state: icon, one line, optional primary action. `compact` for small panels/cards. */
export function Empty({ children, icon = "inbox", action, compact = false }: { children?: ReactNode; icon?: string; action?: ReactNode; compact?: boolean }) {
  const t = useTranslations("ui");
  return <div className={`flex min-w-0 flex-col items-center justify-center gap-2 text-center text-on-surface-variant ${compact ? "rounded-md border border-dashed border-border px-3 py-5 text-body-sm" : "p-6 text-body-md"}`}>
    <Icon name={icon} className="text-dim" />
    <p role="status" className="max-w-prose wrap-anywhere">{children ?? t("empty")}</p>
    {action}
  </div>;
}

export function PendingBadge({ label, showLabel = false }: { label: string; showLabel?: boolean }) {
  const t = useTranslations("ui");
  const badge = <Badge variant="warning" className={showLabel ? "max-w-full wrap-anywhere whitespace-normal" : undefined}>{showLabel ? label : t("pending")}</Badge>;
  if (showLabel) return badge;
  return <Tooltip><TooltipTrigger render={<span />}>{badge}</TooltipTrigger><TooltipContent>{label}</TooltipContent></Tooltip>;
}
