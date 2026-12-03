import { type NextRequest, NextResponse } from "next/server";
import { handlers, signIn } from "@/auth";
import { callbackRetryCookie, callbackRetryMaxAge, callbackRetryTarget } from "@/lib/auth/callback-retry";

function withCallbackRetry(handler: typeof handlers.GET) {
  return async (request: NextRequest) => {
    const response = await handler(request);
    if (request.nextUrl.pathname !== "/api/auth/callback/keycloak") return response;

    const origin = new URL(process.env.AUTH_URL ?? process.env.NEXTAUTH_URL ?? request.nextUrl.origin);
    const secure = origin.protocol === "https:";
    const callback = request.cookies.get(`${secure ? "__Secure-" : ""}authjs.callback-url`)?.value;
    const retried = request.cookies.has(callbackRetryCookie);
    const target = callbackRetryTarget(request.nextUrl, response.headers.get("location"), callback, retried, origin.origin);
    const cookieOptions = { httpOnly: true, sameSite: "lax" as const, secure, path: "/api/auth/callback/keycloak" };
    if (target !== undefined && callback) {
      const location = await signIn("keycloak", { redirect: false, redirectTo: target });
      const retry = NextResponse.redirect(location, 303);
      retry.cookies.set(callbackRetryCookie, "1", { ...cookieOptions, maxAge: callbackRetryMaxAge });
      return retry;
    }

    if (target !== undefined) {
      return NextResponse.redirect(new URL("/api/auth/signin", origin), 303);
    }

    if (retried) {
      const next = new NextResponse(response.body, { status: response.status, headers: response.headers });
      next.cookies.set(callbackRetryCookie, "", { ...cookieOptions, maxAge: 0 });
      return next;
    }
    return response;
  };
}

export const GET = withCallbackRetry(handlers.GET);
export const POST = withCallbackRetry(handlers.POST);
