import type { Schemas } from "@/lib/api/client";

export type Item = Schemas["WorkItem"];
export type Status = Schemas["WorkItemStatusDef"];
export type Category = Schemas["StatusCategory"];

export const categories = ["backlog", "unstarted", "started", "done", "canceled"] as const;
export const legacyCategories = { backlog: "backlog", todo: "unstarted", in_progress: "started", review: "started", done: "done", canceled: "canceled" } as const;
export const categoryTone = { backlog: "neutral", unstarted: "neutral", started: "primary", done: "success", canceled: "error" } as const;
export const priorities = ["none", "low", "medium", "high", "urgent"] as const;
export const dateKey = (date: Date) => [date.getFullYear(), String(date.getMonth() + 1).padStart(2, "0"), String(date.getDate()).padStart(2, "0")].join("-");
export const timeKey = (date: Date) => [date.getHours(), date.getMinutes()].map((part) => String(part).padStart(2, "0")).join(":");

export function statusFor(item: Item, statuses: Status[]) {
  return statuses.find(({ id }) => id === (item.status_id ?? item.status))
    ?? statuses.find((status) => status.system && status.category === (item.status_category ?? legacyCategories[item.status ?? "backlog"]));
}

export function addDays(date: Date, days: number) {
  const result = new Date(date);
  result.setDate(result.getDate() + days);
  return result;
}

export function monday(date: Date) {
  const start = addDays(date, -((date.getDay() + 6) % 7));
  start.setHours(0, 0, 0, 0);
  return start;
}

const dayNames = ["SU", "MO", "TU", "WE", "TH", "FR", "SA"];
const dayNumber = (date: Date) => Date.UTC(date.getFullYear(), date.getMonth(), date.getDate()) / 86400000;

export function occursOn(schedule: Schemas["WorkItemSchedule"], day: Date) {
  if (!schedule.starts_at) return false;
  const start = new Date(schedule.starts_at);
  if (dateKey(start) === dateKey(day)) return true;
  const distance = dayNumber(day) - dayNumber(start);
  if (!(distance > 0) || !schedule.recurrence) return false;

  const rule = Object.fromEntries(schedule.recurrence.replace(/^RRULE:/i, "").split(";").map((part) => part.split("=")));
  // The editor emits daily and weekly rules. Preserve other rules and show the server's next run.
  if (Object.keys(rule).some((key) => !["FREQ", "INTERVAL", "BYDAY"].includes(key))) {
    return !!schedule.next_run_at && dateKey(new Date(schedule.next_run_at)) === dateKey(day);
  }
  const interval = Number(rule.INTERVAL) || 1;
  if (rule.FREQ === "DAILY") return distance % interval === 0 && (!rule.BYDAY || rule.BYDAY.split(",").includes(dayNames[day.getDay()]));
  if (rule.FREQ === "WEEKLY") {
    const week = (dayNumber(monday(day)) - dayNumber(monday(start))) / 7;
    return week % interval === 0 && (rule.BYDAY?.split(",") ?? [dayNames[start.getDay()]]).includes(dayNames[day.getDay()]);
  }
  return !!schedule.next_run_at && dateKey(new Date(schedule.next_run_at)) === dateKey(day);
}
