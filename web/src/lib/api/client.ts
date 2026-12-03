import createFetchClient, { type Middleware } from "openapi-fetch";
import createQueryClient from "openapi-react-query";
import { publicConfig } from "@/lib/config/public";
import type { components } from "./schema";
import type { AgentTaskInput, ApiPaths } from "./extensions";
import { apiSession } from "./session";
import { fetchRecovering } from "./recover-fetch";
import { fetchWithStepUp } from "./step-up";

/** Generated from contracts/api/openapi-v1.yaml — run `npm run api:types` after the contract changes. */
export type Schemas = components["schemas"];
export type Problem = Schemas["Problem"];

const PLACEHOLDER = "http://aihub-api.invalid";

/** Adds Bearer + AIHub-Tenant. */
const sessionMiddleware: Middleware = {
  onRequest({ request }) {
    for (const [name, value] of Object.entries(apiSession.headers())) {
      request.headers.set(name, value);
    }
    return request;
  },
};

/** The API URL is only known at runtime (Docker env): swap the placeholder origin per request. */
async function runtimeFetch(request: Request): Promise<Response> {
  const url = request.url.replace(PLACEHOLDER, publicConfig().apiBaseUrl);
  const hasBody = request.method !== "GET" && request.method !== "HEAD";
  return fetchRecovering(url, {
    method: request.method,
    headers: request.headers,
    body: hasBody ? await request.arrayBuffer() : undefined,
    signal: request.signal,
    cache: request.cache,
  }, fetchWithStepUp);
}

export const fetchClient = createFetchClient<ApiPaths>({ baseUrl: PLACEHOLDER, fetch: runtimeFetch });
fetchClient.use(sessionMiddleware);

/** React Query bindings: `$api.useQuery("get", "/projects/{project_id}", { params })`. */
export const $api = createQueryClient(fetchClient);

let keyCounter = 0;
/** Idempotency-Key for resource-creating POSTs (contract: 24 h dedupe). */
export function idempotencyKey(): string {
  keyCounter += 1;
  const random =
    typeof crypto !== "undefined" && "randomUUID" in crypto ? crypto.randomUUID() : `${Date.now()}-${keyCounter}`;
  return `web-${random}`;
}

export async function createAgentTask(body: AgentTaskInput, requestKey: string) {
  const { data, error } = await fetchClient.POST("/tasks", {
    params: { header: { "Idempotency-Key": requestKey } }, body,
  });
  if (error || !data?.id) throw error;
  return data.id;
}

export function isProblem(value: unknown): value is Problem {
  return (
    typeof value === "object" &&
    value !== null &&
    "title" in value &&
    "status" in value &&
    typeof (value as { status: unknown }).status === "number"
  );
}

/**
 * Executes a ProblemDetails `actions[]` entry (no dead ends: every error offers a button).
 * `href` is relative to the API base unless absolute.
 */
export async function runProblemAction(action: NonNullable<Problem["actions"]>[number]): Promise<Response> {
  const href = action.href ?? "";
  const url = /^https?:\/\//.test(href) ? href : `${publicConfig().apiBaseUrl}${href.startsWith("/") ? "" : "/"}${href}`;
  return fetch(url, { method: (action.method ?? "POST").toUpperCase(), headers: apiSession.headers() });
}
