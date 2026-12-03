/** Simulated session expiry for mock mode (e2e and manual checks): `window.__aihubMock.expireSession()`. */
let expired = false;
let silentRefresh = false;

export const mockSession = {
  expire(options: { silent?: boolean } = {}) {
    expired = true;
    silentRefresh = options.silent ?? false;
  },
  /** "silent" succeeds only when the simulated refresh token is still valid; "login" (popup) always renews. */
  refresh(kind: "silent" | "login") {
    if (!expired) return true;
    if (kind === "silent" && !silentRefresh) return false;
    expired = false;
    return true;
  },
  isExpired: () => expired,
};

