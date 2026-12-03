const vcsNames = { chronovcs: "ChronoVCS", github: "GitHub", gitlab: "GitLab" } as const;

export const azWeekdays = ["B", "B.e", "Ç.a", "Ç", "C.a", "C", "Ş"];
export const azMonths = ["yanvar", "fevral", "mart", "aprel", "may", "iyun", "iyul", "avqust", "sentyabr", "oktyabr", "noyabr", "dekabr"];

const isAz = (locale: string) => /^az(?:-|$)/i.test(locale);

export function needsAzDateFallback(locale: string) {
  return isAz(locale) && new Intl.DateTimeFormat(locale, { month: "long" }).format(new Date(2026, 10, 1)) !== azMonths[10];
}

export function formatCalendarDay(date: Date, locale: string, style: "weekday" | "month") {
  if (needsAzDateFallback(locale)) {
    return style === "weekday" ? azWeekdays[date.getDay()] : `${date.getDate()} ${azMonths[date.getMonth()]}`;
  }
  return new Intl.DateTimeFormat(locale, style === "weekday" ? { weekday: "short" } : { month: "short", day: "numeric" }).format(date);
}

export function vcsLabel(vcs?: string | null): string {
  return vcs && vcs in vcsNames ? vcsNames[vcs as keyof typeof vcsNames] : (vcs ?? "");
}

/** "Web · ChronoVCS" chip for a project (profile kind + where the code lives). */
export function projectChip(project?: { profile?: unknown; repo?: { vcs?: string } }): string | undefined {
  if (!project?.repo) return undefined;
  const kind = (project.profile as { kind?: string } | null | undefined)?.kind;
  return [kind ? kind[0].toUpperCase() + kind.slice(1) : null, vcsLabel(project.repo.vcs)].filter(Boolean).join(" · ");
}

export function minutesSince(iso?: string | null): number | undefined {
  if (!iso) return undefined;
  return Math.max(0, Math.round((Date.now() - Date.parse(iso)) / 60_000));
}

/** Locale-aware relative time ("4 dəq əvvəl", "dünən"). */
export function relativeTime(iso: string | null | undefined, locale: string): string {
  if (!iso) return "—";
  const diff = (Date.parse(iso) - Date.now()) / 1000;
  if (!Number.isFinite(diff)) return "—";
  const rtf = new Intl.RelativeTimeFormat(locale, { numeric: "auto" });
  const abs = Math.abs(diff);
  const [unit, divisor, azUnit] = abs < 60 ? ["second", 1, "saniyə"] as const
    : abs < 3600 ? ["minute", 60, "dəqiqə"] as const
    : abs < 86400 ? ["hour", 3600, "saat"] as const : ["day", 86400, "gün"] as const;
  const value = Math.round(diff / divisor);
  if (isAz(locale) && rtf.format(-2, "day") === "-2 d") {
    return value === 0 ? "indi" : `${Math.abs(value)} ${azUnit} ${value < 0 ? "əvvəl" : "sonra"}`;
  }
  return rtf.format(value, unit);
}

export function formatNumber(value: number | string | undefined, locale: string, digits = 0): string {
  const n = typeof value === "string" ? Number(value) : (value ?? 0);
  return new Intl.NumberFormat(locale, { maximumFractionDigits: digits, minimumFractionDigits: digits }).format(n);
}

/** First and last day of the current month as YYYY-MM-DD (GET /usage requires from/to). */
export function currentMonthRange(): { from: string; to: string } {
  const now = new Date();
  const pad = (n: number) => String(n).padStart(2, "0");
  const last = new Date(now.getFullYear(), now.getMonth() + 1, 0).getDate();
  const ym = `${now.getFullYear()}-${pad(now.getMonth() + 1)}`;
  return { from: `${ym}-01`, to: `${ym}-${pad(last)}` };
}

/** "41 s", "2 dəq 05 s" style duration from milliseconds (locale-neutral units). */
export function formatDuration(ms: number | null | undefined, locale: string): string {
  if (ms == null) return "—";
  const seconds = ms / 1000;
  if (seconds < 60) return `${formatNumber(seconds, locale, seconds < 10 ? 1 : 0)} s`;
  const minutes = Math.floor(seconds / 60);
  return `${minutes}m ${String(Math.round(seconds % 60)).padStart(2, "0")}s`;
}

/** Bytes → "1.2 GB" (binary units). */
export function formatBytes(bytes: number | null | undefined, locale: string): string {
  if (bytes == null) return "—";
  const units = ["B", "KB", "MB", "GB", "TB"];
  let value = bytes;
  let unit = 0;
  while (value >= 1024 && unit < units.length - 1) {
    value /= 1024;
    unit += 1;
  }
  return `${formatNumber(value, locale, unit === 0 || value >= 10 ? 0 : 1)} ${units[unit]}`;
}

export function formatDateTime(value: string | null | undefined, locale: string) {
  if (!value) return "—";
  const timestamp = new Date(value);
  if (Number.isNaN(timestamp.valueOf())) return "—";
  if (needsAzDateFallback(locale)) {
    const time = new Intl.DateTimeFormat(locale, { hour: "2-digit", minute: "2-digit", hourCycle: "h23" }).format(timestamp);
    return `${timestamp.getDate()} ${azMonths[timestamp.getMonth()]} ${timestamp.getFullYear()}, ${time}`;
  }
  return new Intl.DateTimeFormat(locale, { dateStyle: "medium", timeStyle: "short" }).format(timestamp);
}
