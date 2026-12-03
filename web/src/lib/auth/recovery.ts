/**
 * Session-expiry recovery shared by every API call.
 * 401 -> silent refresh (refresh token) -> if that fails, the "Session expired" modal opens a Keycloak login
 * popup (never a custom password form). Once the popup reports success the session is refreshed and every
 * request that waited here is retried; nothing navigates, so page state is preserved.
 */
export type RefreshKind = "silent" | "login";
type Refresher = (kind: RefreshKind) => Promise<boolean>;
export type RecoveryStatus = "idle" | "expired";
export type LoginProblem = "blocked" | "closed" | "failed";

export const AUTH_MESSAGE = "aihub:auth-complete";
export const POPUP_START = "/auth/popup/start";

let refresher: Refresher | undefined;
let status: RecoveryStatus = "idle";
let problem: LoginProblem | undefined;
let waiting = false;
let flight: Promise<boolean> | undefined;
let finish: ((ok: boolean) => void) | undefined;
let popup: Window | null = null;
let watcher: ReturnType<typeof setInterval> | undefined;
type Snapshot = { status: RecoveryStatus; problem: LoginProblem | undefined; waiting: boolean };
let snapshot: Snapshot = { status, problem, waiting };
const listeners = new Set<() => void>();

function publish() {
  snapshot = { status, problem, waiting };
  listeners.forEach((listener) => listener());
}

function stopWatching() {
  window.removeEventListener("message", onMessage);
  if (watcher) clearInterval(watcher);
  watcher = undefined;
}

async function onMessage(event: MessageEvent) {
  if (event.origin !== window.location.origin || event.source !== popup || event.data?.type !== AUTH_MESSAGE) return;
  stopWatching();
  popup = null;
  const ok = await refresher?.("login").catch(() => false);
  if (ok) finish?.(true);
  else { waiting = false; problem = "failed"; publish(); }
}

export const sessionRecovery = {
  subscribe(listener: () => void) {
    listeners.add(listener);
    return () => { listeners.delete(listener); };
  },
  snapshot: () => snapshot,
  setRefresher(next: Refresher | undefined) { refresher = next; },

  /** Resolves true when the session works again. Concurrent callers share one recovery. */
  recover(): Promise<boolean> {
    flight ??= (async () => {
      if (refresher && await refresher("silent").catch(() => false)) return true;
      status = "expired"; problem = undefined; waiting = false; publish();
      return new Promise<boolean>((resolve) => { finish = resolve; });
    })().finally(() => {
      stopWatching();
      popup?.close();
      popup = null; finish = undefined; flight = undefined;
      status = "idle"; problem = undefined; waiting = false; publish();
    });
    return flight;
  },

  /** Opens the Keycloak login in a popup (called from the modal button). */
  openLogin() {
    if (status !== "expired" || waiting) return;
    const width = 480, height = 700;
    const left = Math.round(window.screenX + (window.outerWidth - width) / 2);
    const top = Math.round(window.screenY + (window.outerHeight - height) / 2);
    popup = window.open(POPUP_START, "aihub-login", `popup=yes,width=${width},height=${height},left=${left},top=${top}`);
    if (!popup) { problem = "blocked"; publish(); return; }
    problem = undefined; waiting = true; publish();
    window.addEventListener("message", onMessage);
    watcher = setInterval(() => {
      if (popup && !popup.closed) return;
      stopWatching(); popup = null; waiting = false; problem = "closed"; publish();
    }, 400);
  },
};
