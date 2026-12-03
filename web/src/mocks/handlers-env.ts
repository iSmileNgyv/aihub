import { HttpResponse, http as rawHttp, type HttpHandler } from "msw";
import type { EnvKind, EnvName, EnvVar } from "@/lib/api/extensions";
import { db } from "./db";
import { latency, notFound, problem } from "./http-utils";

type Stored = EnvVar & { secret_value: string };

const store = new Map<string, Stored[]>();
const environments: EnvName[] = ["development", "staging", "production"];

function key(projectId: string, environment: string) {
  return `${projectId}:${environment}`;
}

function seed(projectId: string, environment: string): Stored[] {
  const existing = store.get(key(projectId, environment));
  if (existing) return existing;
  const now = new Date().toISOString();
  const created: Stored[] = environment === "development"
    ? [
      { name: "DEMO_GREETING", kind: "plain", value: "salam", masked: false, agent_access: false, updated_at: now, updated_by: null, secret_value: "salam" },
      { name: "DEMO_API_KEY", kind: "secret", value: null, masked: true, agent_access: false, updated_at: now, updated_by: null, secret_value: "demo-key-123" },
    ]
    : [];
  store.set(key(projectId, environment), created);
  return created;
}

function view(stored: Stored): EnvVar {
  const { name, kind, value, masked, agent_access, updated_at, updated_by } = stored;
  return { name, kind, value, masked, agent_access, updated_at, updated_by };
}

function parseText(text: string) {
  const entries: { name: string; value: string; line: number }[] = [];
  const errors: string[] = [];
  text.split(/\r?\n/).forEach((raw, index) => {
    const line = raw.trim();
    if (!line || line.startsWith("#")) return;
    const match = /^(?:export\s+)?([A-Za-z_][A-Za-z0-9_]*)\s*=\s*(.*)$/.exec(line);
    if (!match) { errors.push(`Line ${index + 1}: expected NAME=value.`); return; }
    entries.push({ name: match[1], value: match[2].replace(/^(["'])(.*)\1$/, "$2"), line: index + 1 });
  });
  return { entries, errors };
}

const suggest = (name: string): EnvKind => /SECRET|PASSWORD|TOKEN|KEY|PRIVATE/i.test(name) && !/^(NEXT_PUBLIC|VITE)_/.test(name) ? "secret" : "plain";

/** Mock of the additive environment endpoints; the real ones live in the Projects module. */
export function envHandlers(baseUrl: string): HttpHandler[] {
  const base = `${baseUrl}/projects/:project_id/env`;
  const env = (url: string): EnvName => {
    const value = new URL(url).searchParams.get("environment");
    return environments.find((item) => item === value) ?? "development";
  };
  const known = (id: unknown) => db.projects.some((project) => project.id === id);
  return [
    rawHttp.get(base, async ({ params, request }) => {
      await latency();
      if (!known(params.project_id)) return notFound("Layihə");
      return HttpResponse.json(seed(String(params.project_id), env(request.url)).map(view));
    }),
    rawHttp.put(`${base}/:name`, async ({ params, request }) => {
      if (!known(params.project_id)) return notFound("Layihə");
      const list = seed(String(params.project_id), env(request.url));
      const body = await request.json() as { kind?: EnvKind; value?: string; agent_access?: boolean };
      const name = String(params.name);
      const index = list.findIndex((item) => item.name === name);
      const current = list[index];
      if (!current && body.value === undefined) return problem(422, "A value is required.", "validation_failed");
      const kind = body.kind ?? current?.kind ?? "secret";
      const value = body.value ?? current?.secret_value ?? "";
      const next: Stored = { name, kind, value: kind === "plain" ? value : null, masked: kind === "secret", agent_access: body.agent_access ?? current?.agent_access ?? false, updated_at: new Date().toISOString(), updated_by: null, secret_value: value };
      if (index < 0) list.push(next); else list[index] = next;
      return HttpResponse.json(view(next));
    }),
    rawHttp.delete(`${base}/:name`, ({ params, request }) => {
      const list = seed(String(params.project_id), env(request.url));
      const index = list.findIndex((item) => item.name === params.name);
      if (index < 0) return notFound("Dəyişən");
      list.splice(index, 1);
      return new HttpResponse(null, { status: 204 });
    }),
    rawHttp.post(`${base}/:name/reveal`, ({ params, request }) => {
      const found = seed(String(params.project_id), env(request.url)).find((item) => item.name === params.name);
      if (!found) return notFound("Dəyişən");
      return HttpResponse.json({ name: found.name, environment: env(request.url), value: found.secret_value });
    }),
    rawHttp.post(`${base}/import/preview`, async ({ params, request }) => {
      const body = await request.json() as { environment?: EnvName; text: string };
      const existing = new Set(seed(String(params.project_id), body.environment ?? "development").map((item) => item.name));
      const parsed = parseText(body.text);
      return HttpResponse.json({ entries: parsed.entries.map((entry) => ({ name: entry.name, suggested_kind: suggest(entry.name), exists: existing.has(entry.name), line: entry.line })), errors: parsed.errors });
    }),
    rawHttp.post(`${base}/import`, async ({ params, request }) => {
      const body = await request.json() as { environment: EnvName; text: string; kinds?: Record<string, EnvKind>; overwrite?: boolean };
      const list = seed(String(params.project_id), body.environment);
      const parsed = parseText(body.text);
      let created = 0, updated = 0, skipped = 0;
      for (const entry of parsed.entries) {
        const kind = body.kinds?.[entry.name] ?? suggest(entry.name);
        const next: Stored = { name: entry.name, kind, value: kind === "plain" ? entry.value : null, masked: kind === "secret", agent_access: false, updated_at: new Date().toISOString(), updated_by: null, secret_value: entry.value };
        const index = list.findIndex((item) => item.name === entry.name);
        if (index < 0) { list.push(next); created++; }
        else if (body.overwrite) { list[index] = next; updated++; }
        else skipped++;
      }
      return HttpResponse.json({ created, updated, skipped, errors: parsed.errors });
    }),
    rawHttp.get(`${base}/export`, ({ params, request }) => new HttpResponse(
      seed(String(params.project_id), env(request.url)).filter((item) => item.kind === "plain").map((item) => `${item.name}='${item.secret_value}'\n`).join(""),
      { headers: { "content-type": "text/plain" } })),
  ];
}
