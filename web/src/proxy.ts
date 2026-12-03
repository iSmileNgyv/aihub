import { NextResponse, type NextFetchEvent, type NextRequest } from "next/server";
import { auth } from "@/auth";
import { readPublicConfig } from "@/lib/config/server";

// In OIDC mode every page requires a session; unauthenticated users go to the Keycloak login.
const oidcProxy = auth((request) => {
  if (request.auth) return NextResponse.next();
  const signIn = new URL("/api/auth/signin", request.nextUrl);
  signIn.searchParams.set("callbackUrl", request.nextUrl.pathname + request.nextUrl.search);
  return NextResponse.redirect(signIn);
});

export default function proxy(request: NextRequest, event: NextFetchEvent) {
  const settings = readPublicConfig();
  const path = request.nextUrl.pathname;
  if (path === "/mockServiceWorker.js" || path.startsWith("/mock/")) {
    return settings.mockApi || path.startsWith("/mock/monaco/")
      ? NextResponse.next()
      : new NextResponse(null, { status: 404 });
  }
  if (settings.authMode !== "oidc") return NextResponse.next();
  return oidcProxy(request, event as never);
}

export const config = {
  matcher: ["/((?!api/auth|auth/popup|_next/static|_next/image|favicon.ico|downloads/).*)"],
};
