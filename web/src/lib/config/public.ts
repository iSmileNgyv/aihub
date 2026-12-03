/**
 * Browser-visible runtime configuration. It is read from the server's environment on every
 * request (see ./server.ts) and handed to the client by the root layout, so one Docker image
 * works in every environment — nothing here is baked in at build time.
 */
export interface PublicConfig {
  /** API base URL as the browser reaches it (AIHUB_API_URL). */
  apiBaseUrl: string;
  /** AIHUB_MOCK_API=true: MSW answers requests. false: all requests use the real API. */
  mockApi: boolean;
  authMode: "mock" | "oidc";
  accountSecurityUrl?: string;
  taskEventsTransport: "sse" | "signalr";
}

let current: PublicConfig = {
  apiBaseUrl: "http://localhost:5080/api/v1",
  mockApi: false,
  authMode: "oidc",
  taskEventsTransport: "sse",
};

/** Called once per page by <Providers/> before anything talks to the API. */
export function setPublicConfig(config: PublicConfig) {
  current = config;
}

export function publicConfig(): PublicConfig {
  return current;
}
