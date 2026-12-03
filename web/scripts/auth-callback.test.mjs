import assert from "node:assert/strict";
import test from "node:test";
import { Auth, customFetch, skipCSRFCheck } from "@auth/core";
import { decode } from "@auth/core/jwt";
import Keycloak from "next-auth/providers/keycloak";
import { callbackRetryTarget } from "../src/lib/auth/callback-retry.ts";

const origin = "https://hub.example.test";
const issuer = "https://identity.example.test/realms/test";
const callback = new URL("/api/auth/callback/keycloak", origin);
const originalPage = "/code/example?mode=chat&task=tsk_example";
const secret = "fake-secret-used-only-by-this-test";

function config() {
  return {
    basePath: "/api/auth",
    secret,
    trustHost: true,
    skipCSRFCheck,
    logger: { error() {}, warn() {}, debug() {} },
    providers: [Keycloak({
      issuer, clientId: "test-client", clientSecret: "fake-test-client-secret",
      checks: ["pkce", "state", "nonce"],
      [customFetch]: async (url) => {
        assert.equal(String(url), issuer + "/.well-known/openid-configuration");
        return Response.json({
          issuer, authorization_endpoint: issuer + "/auth", token_endpoint: issuer + "/token",
        });
      },
    })],
  };
}

test("Auth.js keeps all Keycloak check cookies valid through first-time setup", async (t) => {
  t.mock.timers.enable({ apis: ["Date"], now: new Date("2026-12-01T10:00:00Z") });
  const started = await Auth(new Request(origin + "/api/auth/signin/keycloak", {
    method: "POST", body: new URLSearchParams({ callbackUrl: originalPage }),
  }), config());
  assert.equal(started.status, 302);
  const cookies = started.headers.getSetCookie();
  const location = new URL(started.headers.get("location"));
  for (const name of ["state", "pkce.code_verifier", "nonce"]) {
    const salt = "__Secure-authjs." + name;
    const cookie = cookies.find((value) => value.startsWith(salt + "="));
    assert.ok(cookie, name);
    assert.match(cookie, /Expires=Tue, 01 Dec 2026 11:00:00 GMT/);
    const token = cookie.slice(salt.length + 1).split(";")[0];
    t.mock.timers.setTime(Date.parse("2026-12-01T10:25:00Z"));
    assert.equal((await decode({ token, salt, secret })).provider, "keycloak");
    t.mock.timers.setTime(Date.parse("2026-12-01T11:01:00Z"));
    await assert.rejects(decode({ token, salt, secret }), { code: "ERR_JWT_EXPIRED" });
  }
  t.mock.timers.setTime(Date.parse("2026-12-01T10:25:00Z"));
  assert.ok(await decode({ token: location.searchParams.get("state"), salt: "encodedState", secret }));
});

test("Auth.js redirects a missing check to one retry of the original page", async () => {
  const failed = await Auth(new Request(callback + "?code=mock-code&state=missing-check"), config());
  const location = failed.headers.get("location");
  assert.equal(new URL(location).searchParams.get("error"), "Configuration");
  assert.equal(callbackRetryTarget(callback, location, origin + originalPage, false), originalPage);
  assert.equal(callbackRetryTarget(callback, location, origin + originalPage, true), undefined);
  assert.equal(callbackRetryTarget(callback, location, "https://outside.example.test", false), "/");
  assert.equal(callbackRetryTarget(callback, location, origin + "//outside.example.test", false), "/");
  assert.equal(callbackRetryTarget(callback, location, origin + "/auth/popup/done", false), "/auth/popup/done");
  assert.equal(callbackRetryTarget(callback, origin + originalPage, undefined, false), undefined);
});
