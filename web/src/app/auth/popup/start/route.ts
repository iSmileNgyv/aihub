import { signIn } from "@/auth";
import { readPublicConfig } from "@/lib/config/server";

/** Opens in the session-expired login popup: straight to Keycloak (OIDC) and back to /auth/popup/done. */
export async function GET() {
  if (readPublicConfig().authMode === "oidc") return signIn("keycloak", { redirectTo: "/auth/popup/done" });
  // Mock mode: stand-in for the Keycloak login page (a single confirm button, never a password form).
  return new Response(`<!doctype html><html lang="en"><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1"><title>Keycloak (mock)</title>
<body style="margin:0;display:grid;place-items:center;min-height:100vh;background:#0B0C0E;color:#E6E7EA;font:14px Inter,system-ui,sans-serif">
<main style="text-align:center"><h1 style="font-size:16px">Keycloak (mock)</h1><p>Simulated sign-in</p>
<a href="/auth/popup/done" style="display:inline-block;padding:8px 16px;border-radius:8px;background:#5B6CFF;color:#fff;text-decoration:none">Continue</a></main></body></html>`,
  { headers: { "Content-Type": "text/html; charset=utf-8", "Cache-Control": "no-store" } });
}
