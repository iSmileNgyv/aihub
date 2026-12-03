import { setupWorker } from "msw/browser";
import type { PublicConfig } from "@/lib/config/public";
import { createHandlers } from "./handlers";
import { sessionGuard } from "./session";
import { mockSession } from "./session-state";

let started: Promise<void> | undefined;

/**
 * Starts Mock Service Worker once per tab (idempotent: React StrictMode runs effects twice and
 * MSW refuses a second start).
 */
export function startMocks(config: PublicConfig): Promise<void> {
  started ??= (async () => {
    const handlers = createHandlers(config.apiBaseUrl, []);
    const worker = setupWorker(sessionGuard(config.apiBaseUrl), ...handlers);
    if (config.authMode === "mock") (window as unknown as { __aihubMock?: unknown }).__aihubMock = { expireSession: mockSession.expire };
    await worker.start({ onUnhandledFrame: "bypass", quiet: true, serviceWorker: { url: "/mockServiceWorker.js" } });
  })();
  return started;
}
