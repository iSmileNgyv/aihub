import { fetchRecovering } from "@/lib/api/recover-fetch";
import { useQuery, useQueryClient } from "@tanstack/react-query";
import { publicConfig } from "@/lib/config/public";
import { readSse } from "@/lib/realtime/sse";
import { $api, type Schemas } from "./client";
import { apiSession } from "./session";
import { fetchWithStepUp } from "./step-up";

/**
 * Agent-account endpoints that are not in contracts/api/openapi-v1.yaml yet (see src/Modules/Models/QUESTIONS.md).
 * Types are written by hand until the contract gains them; then switch to `$api` and delete this file.
 */
export type AccountEngine = Schemas["ModelPoolEngine"];
export type AccountAuthKind = "oauth_token" | "api_key" | "auth_file";
export type AccountStatus = "active" | "rate_limited" | "expired" | "disabled";

export type AgentAccount = {
  id: string; provider: AccountEngine; label: string; owner: "system" | "tenant"; own: boolean; status: AccountStatus;
  auth_kind: AccountAuthKind; credential_set: boolean; rate_limited_until?: string | null; last_used_at?: string | null;
  use_count: number; minutes_used: number; created_at: string;
  five_hour_used_percent?: number | null; five_hour_resets_at?: string | null;
  weekly_used_percent?: number | null; weekly_resets_at?: string | null; observed_at?: string | null;
};

export type AccountLogin = {
  id: string; provider: AccountEngine; status: "starting" | "waiting_for_user" | "completed" | "failed" | "cancelled";
  url?: string | null; code?: string | null; needs_code: boolean; account_id?: string | null; error?: string | null;
};

export type PoolRule = { id: string; tenant_id: string; project_id: string | null; blocked: boolean };
export type TenantUsage = { tenant_id: string; tasks_today: number; tasks_month: number; minutes_today: number; minutes_month: number };
export type PoolSettings = { rules: PoolRule[]; usage: TenantUsage[]; fair_share_threshold_percent: number };

export const engines: AccountEngine[] = ["claude-code", "codex", "gemini", "anthropic", "openai", "google"];
export const loginEngines: AccountEngine[] = ["claude-code", "codex"];

/** Which credential types an engine accepts (mirrors the backend). */
export const authKindsFor = (engine: AccountEngine): AccountAuthKind[] =>
  engine === "claude-code" ? ["oauth_token", "api_key"] : engine === "codex" ? ["auth_file", "api_key"] : ["api_key"];

export async function agentApi<T>(method: string, path: string, body?: unknown): Promise<T> {
  const response = await fetchWithStepUp(`${publicConfig().apiBaseUrl}${path}`, {
    method,
    headers: { ...(body === undefined ? {} : { "Content-Type": "application/json" }), ...apiSession.headers() },
    body: body === undefined ? undefined : JSON.stringify(body),
  });
  if (!response.ok) throw await response.json().catch(() => ({ title: response.statusText, status: response.status }));
  return (response.status === 204 ? undefined : await response.json()) as T;
}

export async function* accountLoginEvents(id: string, signal: AbortSignal): AsyncGenerator<AccountLogin> {
  const response = await fetchRecovering(`${publicConfig().apiBaseUrl}/model-account-logins/${encodeURIComponent(id)}/events`, {
    headers: { Accept: "text/event-stream", ...apiSession.headers() },
    signal,
    cache: "no-store",
  });
  if (!response.ok || !response.body) throw new Error("Login stream unavailable");
  for await (const { data } of readSse(response.body)) yield JSON.parse(data) as AccountLogin;
}

export const poolWaitMessages = {
  subscription_required: "waitSubscription",
  engine_not_included: "waitEngine",
  pool_blocked: "waitBlocked",
  pool_exhausted: "waitExhausted",
  pool_share_exceeded: "waitShare",
} as const;

export function poolWaitMessage(code?: string | null) {
  return code && Object.hasOwn(poolWaitMessages, code) ? poolWaitMessages[code as keyof typeof poolWaitMessages] : undefined;
}

export const accountsKey = ["agent-accounts"] as const;
export const adminKey = ["admin-agent-accounts"] as const;

export const useMyAccounts = () => useQuery({ queryKey: [...accountsKey, "mine"], queryFn: () => agentApi<AgentAccount[]>("GET", "/model-accounts") });
export const usePoolStatus = (projectId?: string) =>
  $api.useQuery("get", "/model-accounts/pool-status", { params: { query: { project_id: projectId } } });
export const usePoolAccounts = () => useQuery({ queryKey: [...adminKey, "accounts"], retry: false, queryFn: () => agentApi<AgentAccount[]>("GET", "/admin/agent-accounts") });
export const usePoolSettings = (enabled: boolean) => useQuery({ queryKey: [...adminKey, "settings"], enabled, queryFn: () => agentApi<PoolSettings>("GET", "/admin/agent-accounts/settings") });
export const useRefreshAccounts = () => { const client = useQueryClient(); return () => Promise.all([client.invalidateQueries({ queryKey: accountsKey }), client.invalidateQueries({ queryKey: ["get", "/model-accounts/pool-status"] }), client.invalidateQueries({ queryKey: adminKey }), client.invalidateQueries({ queryKey: ["get", "/model-accounts"] })]); };
