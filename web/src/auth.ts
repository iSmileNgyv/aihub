import NextAuth from "next-auth";
import type { JWT } from "next-auth/jwt";
import Keycloak from "next-auth/providers/keycloak";

/**
 * OIDC against Keycloak (Identity). Client `aihub-web` is confidential and uses PKCE S256.
 * The Keycloak access token (audience `aihub-api`) is kept in the encrypted session cookie and
 * exposed to the browser as `session.accessToken`, which the API client sends as Bearer.
 * Only used when AIHUB_AUTH_MODE=oidc (the default when AIHUB_MOCK_API is off).
 * Issuer must be reachable by both the browser and the server (e.g. http://auth.lvh.me:8180/realms/iso).
 */
export const keycloakIssuer = process.env.AUTH_KEYCLOAK_ISSUER ?? "http://localhost:8180/realms/iso";
export const keycloakClientId = process.env.AUTH_KEYCLOAK_ID ?? "aihub-web";

async function refreshAccessToken(token: JWT): Promise<JWT> {
  try {
    const response = await fetch(`${keycloakIssuer}/protocol/openid-connect/token`, {
      method: "POST",
      headers: { "Content-Type": "application/x-www-form-urlencoded" },
      body: new URLSearchParams({
        grant_type: "refresh_token",
        client_id: keycloakClientId,
        client_secret: process.env.AUTH_KEYCLOAK_SECRET ?? "",
        refresh_token: token.refreshToken ?? "",
      }),
    });
    const body = (await response.json()) as {
      access_token?: string;
      expires_in?: number;
      refresh_token?: string;
    id_token?: string;
    };
    if (!response.ok || !body.access_token) throw new Error("refresh_failed");
    return {
      ...token,
      accessToken: body.access_token,
      expiresAt: Math.floor(Date.now() / 1000) + (body.expires_in ?? 300),
      refreshToken: body.refresh_token ?? token.refreshToken,
      idToken: body.id_token ?? token.idToken,
      error: undefined,
    };
  } catch {
    return { ...token, error: "RefreshTokenError" };
  }
}

export const { handlers, auth, signIn, signOut } = NextAuth({
  providers: [
    Keycloak({
      issuer: keycloakIssuer,
      clientId: keycloakClientId,
      clientSecret: process.env.AUTH_KEYCLOAK_SECRET,
      checks: ["pkce", "state", "nonce"],
    }),
  ],
  session: { strategy: "jwt" },
  callbacks: {
    async jwt({ token, account, trigger, session }) {
      if (account) {
        return {
          ...token,
          accessToken: account.access_token,
          refreshToken: account.refresh_token,
          idToken: account.id_token,
          expiresAt: account.expires_at,
        };
      }
      if (trigger === "update" && (session as { refresh?: boolean } | undefined)?.refresh && token.refreshToken) return refreshAccessToken(token);
      if (token.expiresAt && Date.now() / 1000 < token.expiresAt - 30) return token;
      if (!token.refreshToken) return token;
      return refreshAccessToken(token);
    },
    async session({ session, token }) {
      session.accessToken = token.accessToken;
      session.error = token.error;
      return session;
    },
  },
});
