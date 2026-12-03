const callbackPath = "/api/auth/callback/keycloak";

export const callbackRetryCookie = "aihub.callback-retry";
export const callbackRetryMaxAge = 60 * 60;

export function callbackRetryTarget(
  requestUrl: URL,
  location: string | null,
  callbackUrl: string | undefined,
  alreadyRetried: boolean,
  configuredOrigin = requestUrl.origin,
): string | undefined {
  if (requestUrl.pathname !== callbackPath || !location || alreadyRetried) return;
  const destination = new URL(location, requestUrl);
  const authOrigins = [requestUrl.origin, configuredOrigin];
  if (!authOrigins.includes(destination.origin)) return;
  const error = destination.searchParams.get("error");
  const retryable = destination.pathname === "/api/auth/error"
    ? error === "Configuration" || error === "InvalidCheck" || error === "CallbackRouteError"
    : destination.pathname === "/api/auth/signin" && error === "OAuthCallbackError";
  if (!retryable) return;

  try {
    const target = new URL(callbackUrl ?? "/", requestUrl);
    if (authOrigins.includes(target.origin) && !target.pathname.startsWith("//")
      && !target.pathname.startsWith("/api/auth/") && target.pathname !== "/auth/popup/start") {
      return target.pathname + target.search + target.hash;
    }
  } catch {
    // The callback cookie may be malformed.
  }
  return "/";
}
