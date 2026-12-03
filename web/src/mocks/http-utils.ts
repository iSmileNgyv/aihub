import { delay } from "msw";
import type { Schemas } from "@/lib/api/client";
import { nextId } from "./db";

export const latency = () => delay(120);

export function problem(status: number, title: string, code: string, detail?: string, actions?: Schemas["Problem"]["actions"]) {
  const body: Schemas["Problem"] = {
    type: `https://ai.iso.com.az/errors/${code}`,
    title,
    status,
    code,
    detail,
    trace_id: nextId("trace"),
    actions,
  };
  // Plain Response: the Problem schema is served as application/problem+json for every error status.
  return new Response(JSON.stringify(body), { status, headers: { "Content-Type": "application/problem+json" } });
}

export function page<T>(items: T[], cursor: string | null, limit: string | null) {
  const start = cursor ? Number(cursor) || 0 : 0;
  const size = Math.min(Number(limit) || 30, 100);
  const slice = items.slice(start, start + size);
  return { items: slice, next_cursor: start + size < items.length ? String(start + size) : null };
}

/** Optional manual check of permission-driven UI: localStorage.aihub_mock_role = "viewer" | "member". */
export function mockRole(): string {
  try {
    return window.localStorage.getItem("aihub_mock_role") ?? "owner";
  } catch {
    return "owner";
  }
}

export const notFound = (what: string) =>
  problem(404, `${what} tapılmadı`, "not_found", undefined, [{ label: "Siyahıya qayıt", method: "GET", href: "/" }]);

export const now = () => new Date().toISOString();
export const later = (ms: number, fn: () => void) => void setTimeout(fn, ms);
