import type { PublicConfig } from "./public";

/**
 * Server-only runtime configuration (process.env is read at request time, not inlined).
 * See README "Environment" for the full list.
 */
const flag = (value: string | undefined) => value === "true" || value === "1" || value === "enabled";

export function readPublicConfig(): PublicConfig {
  const mockApi = flag(process.env.AIHUB_MOCK_API);
  const authMode = process.env.AIHUB_AUTH_MODE === "mock" || process.env.AIHUB_AUTH_MODE === "oidc" ? process.env.AIHUB_AUTH_MODE : mockApi ? "mock" : "oidc";
  return {
    apiBaseUrl: process.env.AIHUB_API_URL ?? "http://localhost:5080/api/v1",
    mockApi,
    authMode,
    accountSecurityUrl: authMode === "oidc"
      ? `${(process.env.AUTH_KEYCLOAK_ISSUER ?? "http://localhost:8180/realms/iso").replace(/\/$/, "")}/account/#/security/signingin`
      : undefined,
    taskEventsTransport: process.env.AIHUB_TASK_EVENTS_TRANSPORT === "signalr" ? "signalr" : "sse",
  };
}

/** API base URL for server-side calls (container network), falling back to the browser URL. */
export function serverApiBaseUrl(): string {
  return process.env.AIHUB_API_INTERNAL_URL ?? process.env.AIHUB_API_URL ?? "http://aihub-api:8080/api/v1";
}
