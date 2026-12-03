"use server";

import { getToken } from "next-auth/jwt";
import { headers } from "next/headers";
import { redirect } from "next/navigation";
import { keycloakClientId, keycloakIssuer, signOut } from "@/auth";

export async function logout() {
  const requestHeaders = await headers();
  const origin = process.env.AUTH_URL ?? process.env.NEXTAUTH_URL ?? requestHeaders.get("origin");
  if (!origin) {
    await signOut({ redirectTo: "/" });
    return;
  }

  const returnTo = new URL("/", origin);
  const token = await getToken({
    req: { headers: new Headers(requestHeaders) },
    secret: process.env.AUTH_SECRET ?? process.env.NEXTAUTH_SECRET,
    secureCookie: returnTo.protocol === "https:",
  });
  const endSession = new URL(`${keycloakIssuer}/protocol/openid-connect/logout`);
  endSession.searchParams.set("client_id", keycloakClientId);
  endSession.searchParams.set("post_logout_redirect_uri", returnTo.href);
  if (token?.idToken) endSession.searchParams.set("id_token_hint", token.idToken);
  await signOut({ redirect: false });
  redirect(endSession.href);
}
