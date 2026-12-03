import { HttpResponse, http, type RequestHandler } from "msw";
import { mockSession } from "./session-state";

/** Answers 401 ProblemDetails for every API call while the simulated session is expired. */
export function sessionGuard(baseUrl: string): RequestHandler {
  return http.all(`${baseUrl}/*`, () => mockSession.isExpired()
    ? HttpResponse.json({ type: "about:blank", title: "Unauthorized", status: 401 }, { status: 401, headers: { "Content-Type": "application/problem+json" } })
    : undefined);
}
