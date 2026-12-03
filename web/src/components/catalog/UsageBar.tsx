"use client";

import { useLocale, useTranslations } from "next-intl";
import { Meter } from "@/components/common";
import { formatNumber } from "@/lib/format";

/** Hosting-panel thresholds: ok up to 75 %, warn above 75 %, critical above 90 %. */
export function usageTone(percent: number): "success" | "warning" | "danger" {
  return percent > 90 ? "danger" : percent > 75 ? "warning" : "success";
}

const toneText = { success: "text-muted", warning: "text-warning", danger: "text-danger" } as const;

/** Compact uptime such as "3 d 4 h" in the viewer's locale. */
export function formatUptime(seconds: number | null | undefined, locale: string): string {
  if (seconds == null || !Number.isFinite(seconds)) return "—";
  const unit = (value: number, name: "day" | "hour" | "minute") =>
    new Intl.NumberFormat(locale, { style: "unit", unit: name, unitDisplay: "narrow", maximumFractionDigits: 0 }).format(value);
  const minutes = Math.max(0, Math.floor(seconds / 60));
  const days = Math.floor(minutes / 1440);
  const hours = Math.floor((minutes % 1440) / 60);
  if (days) return `${unit(days, "day")} ${unit(hours, "hour")}`;
  if (hours) return `${unit(hours, "hour")} ${unit(minutes % 60, "minute")}`;
  return unit(minutes, "minute");
}

/** One resource row: label, "used / total" text, percentage and a threshold-coloured bar. */
export function UsageBar({ label, percent, detail, testId }: { label: string; percent: number | null | undefined; detail?: string; testId?: string }) {
  const t = useTranslations("usage");
  const locale = useLocale();
  if (percent == null || !Number.isFinite(percent)) return <div className="grid gap-1" data-testid={testId}>
    <div className="flex items-baseline justify-between gap-2 text-body-sm"><span className="text-dim">{label}</span><span className="font-mono text-muted">—</span></div>
  </div>;
  const clamped = Math.min(100, Math.max(0, percent));
  const tone = usageTone(clamped);
  const text = `${formatNumber(percent, locale, percent < 10 ? 1 : 0)}%`;
  const name = `${label} ${detail ? `${detail} ` : ""}${text}`;
  return <div className="grid gap-1" data-testid={testId} data-tone={tone}>
    <div className="flex flex-wrap items-baseline justify-between gap-x-2 text-body-sm">
      <span className="text-dim">{label}</span>
      <span className="font-mono text-muted">
        {detail && <>{detail} · </>}<span className={`font-semibold ${toneText[tone]}`}>{text}</span>
        {tone !== "success" && <span className="sr-only"> ({t(tone)})</span>}
      </span>
    </div>
    <Meter total={100} segments={[{ value: clamped, label: name }]} label={name} tone={tone} />
  </div>;
}
