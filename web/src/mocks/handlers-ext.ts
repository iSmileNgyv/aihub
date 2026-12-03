import { HttpResponse, http as rawHttp, type HttpHandler } from "msw";
import type { createOpenApiHttp } from "openapi-msw";
import type { paths } from "@/lib/api/schema";
import type { Schemas } from "@/lib/api/client";
import { db, ME_ID, nextId, permissionCatalog } from "./db";

const stepUpPolicy = new Map<string, boolean>();
import { later, latency, notFound, now, page, problem } from "./http-utils";

import { isSourceDemoTask } from "./handlers-source";
import { workspaceChanges, workspaceDiffs } from "./workspace-vcs";

const mockPluginEnabled = new Map<string, boolean>();
export type OpenApiHttp = ReturnType<typeof createOpenApiHttp<paths>>;

/* ---------- Helpers ---------- */

function memberIsOwner(member: Schemas["Member"]) {
  return member.roles?.includes("owner") ?? false;
}

/** Changed files of a task, folded from its `file_change` events (contract `TaskFiles`). */
function taskFiles(taskId: string): Schemas["TaskFiles"] {
  if (isSourceDemoTask(taskId) && db.rejectedFileEvents[taskId] === undefined) return { files: workspaceChanges, base_ref: "5d10", head_ref: "c9e1" };
  const byPath = new Map<string, Schemas["ChangedFile"]>();
  for (const event of (db.events[taskId] ?? []).slice(db.rejectedFileEvents[taskId] ?? 0)) {
    if (event.kind !== "file_change") continue;
    const current = byPath.get(event.data.path);
    byPath.set(event.data.path, {
      path: event.data.path,
      old_path: event.data.old_path ?? null,
      change: current?.change === "added" ? "added" : event.data.change,
      additions: (current?.additions ?? 0) + (event.data.additions ?? 0),
      deletions: (current?.deletions ?? 0) + (event.data.deletions ?? 0),
      binary: false,
    });
  }
  const files = [...byPath.values()];
  const checkpoint = [...(db.events[taskId] ?? [])].reverse().find((e) => e.kind === "checkpoint");
  return {
    base_ref: "4f0c2a1",
    head_ref: checkpoint?.kind === "checkpoint" ? (checkpoint.data.commit ?? null) : null,
    files,
    totals: {
      files: files.length,
      additions: files.reduce((sum, f) => sum + (f.additions ?? 0), 0),
      deletions: files.reduce((sum, f) => sum + (f.deletions ?? 0), 0),
    },
  };
}

const knownDiffs: Record<string, NonNullable<Schemas["FileDiff"]["hunks"]>> = {
  "src/app.tsx": [{ old_start: 12, old_lines: 8, new_start: 12, new_lines: 10, lines: [
    { op: "context", text: "import { createSessionClient } from './auth/refresh';" },
    { op: "context", text: "" },
    { op: "del", text: "const token = localStorage.getItem('access_token');" },
    { op: "del", text: "if (!token) throw new Error('Unauthorized');" },
    { op: "add", text: "const client = createSessionClient({" },
    { op: "add", text: "  autoRefresh: true," },
    { op: "add", text: "  retryOn401: 1," },
    { op: "add", text: "});" },
    { op: "context", text: "" },
    { op: "context", text: "export function CheckoutShell() {" },
    { op: "context", text: "  return <SessionProvider client={client} />;" },
    { op: "context", text: "}" },
  ] }],
  "app/Http/Requests/BookingRequest.php": [
    {
      old_start: 11,
      old_lines: 4,
      new_start: 11,
      new_lines: 4,
      lines: [
        { op: "context", text: "        return [" },
        { op: "context", text: "            'name' => 'required|string'," },
        { op: "del", text: "            'phone' => 'nullable|string'," },
        { op: "add", text: "            'phone' => 'required|phone:AZ'," },
        { op: "context", text: "            'guests' => 'required|int|max:12'," },
      ],
    },
  ],
  "resources/views/booking/form.blade.php": [
    {
      old_start: 5,
      old_lines: 3,
      new_start: 5,
      new_lines: 7,
      lines: [
        { op: "context", text: '  <x-slot-picker name="slot" step="30" />' },
        { op: "context", text: '  <input name="phone" type="tel" placeholder="+994 50 555 12 34">' },
        { op: "del", text: '  <button type="submit" class="booking__submit">SMS ilə təsdiqlə</button>' },
        { op: "add", text: '  <div class="booking__bar">' },
        { op: "add", text: '    <button type="submit" class="booking__submit">SMS ilə təsdiqlə</button>' },
        { op: "add", text: "  </div>" },
        { op: "context", text: "</form>" },
      ],
    },
  ],
};

function fileDiff(path: string, file: Schemas["ChangedFile"] | undefined): Schemas["FileDiff"] {
  const hunks = knownDiffs[path] ?? [
    {
      old_start: 1,
      old_lines: file?.deletions ?? 0,
      new_start: 1,
      new_lines: file?.additions ?? 0,
      lines: [
        ...Array.from({ length: Math.min(file?.deletions ?? 0, 6) }, (_, i) => ({ op: "del" as const, text: `// köhnə sətir ${i + 1}` })),
        ...Array.from({ length: Math.min(file?.additions ?? 0, 12) }, (_, i) => ({ op: "add" as const, text: `// yeni sətir ${i + 1}` })),
      ],
    },
  ];
  return { path, hunks, truncated: (file?.additions ?? 0) > 12 };
}

function unifiedDiff(diff: Schemas["FileDiff"]): string {
  const lines = [`--- a/${diff.path}`, `+++ b/${diff.path}`];
  for (const hunk of diff.hunks ?? []) {
    lines.push(`@@ -${hunk.old_start},${hunk.old_lines} +${hunk.new_start},${hunk.new_lines} @@`);
    for (const line of hunk.lines ?? []) lines.push(`${line.op === "add" ? "+" : line.op === "del" ? "-" : " "}${line.text}`);
  }
  return `${lines.join("\n")}\n`;
}

function seeded(text: string, salt: number) {
  let hash = salt;
  for (const char of text) hash = (hash * 31 + char.charCodeAt(0)) >>> 0;
  return (hash % 1000) / 1000;
}

const GB = 1024 ** 3;

function runnerMetrics(runner: Schemas["Runner"], range: string): Schemas["RunnerMetrics"] {
  const id = runner.id ?? "";
  const memTotal = (id === "run_01JBISTROPROD" ? 2 : id === "run_01JBISTROSTG" ? 4 : 8) * GB;
  const diskTotal = 80 * GB;
  const points = { "15m": 15, "1h": 30, "6h": 36, "24h": 48 }[range] ?? 30;
  const stepMs = ({ "15m": 1, "1h": 2, "6h": 10, "24h": 30 }[range] ?? 2) * 60_000;
  const base = { cpu: 10 + seeded(id, 1) * 40, mem: id === "run_01JBISTROPROD" ? 0.88 : 0.35 + seeded(id, 2) * 0.4, disk: 0.4 + seeded(id, 3) * 0.4 };
  const series: Schemas["MetricPoint"][] = Array.from({ length: points }, (_, i) => {
    const wave = Math.sin((i + seeded(id, 4) * 10) / 3);
    return {
      at: new Date(Date.now() - (points - 1 - i) * stepMs).toISOString(),
      cpu_percent: Math.max(1, Math.round(base.cpu + wave * 12)),
      mem_used_bytes: Math.round(memTotal * (base.mem + wave * 0.03)),
      disk_used_bytes: Math.round(diskTotal * base.disk),
      net_in_bps: Math.round(200_000 + wave * 80_000),
      net_out_bps: Math.round(120_000 + wave * 50_000),
    };
  });
  const last = series[series.length - 1];
  return {
    runner_id: id,
    current: {
      ...last,
      mem_total_bytes: memTotal,
      disk_total_bytes: diskTotal,
      load_avg: [0.42, 0.51, 0.47].map((v) => Number((v + seeded(id, 5)).toFixed(2))),
      uptime_seconds: Math.round(86_400 * (3 + seeded(id, 6) * 20)),
      active_jobs: runner.status === "online" ? Math.round(seeded(id, 7) * 2) : 0,
      max_jobs: 4,
    },
    series,
  };
}

export function extensionHandlers(http: OpenApiHttp, baseUrl: string): HttpHandler[] {
  return [
    /* ---------- Üzvlər və dəvətlər ---------- */
    http.delete("/members/{user_id}", ({ params, response }) => {
      const member = db.members.find((m) => m.user_id === params.user_id);
      if (!member) return notFound("Üzv");
      if (member.user_id === ME_ID) return problem(409, "Özünüzü çıxara bilməzsiniz", "cannot_remove_self", "Sahibliyi başqasına verin, sonra çıxın.");
      if (memberIsOwner(member) && db.members.filter(memberIsOwner).length === 1) return problem(409, "Son sahib çıxarıla bilməz", "last_owner");
      db.members = db.members.filter((m) => m !== member);
      return response(204).empty();
    }),
    http.get("/invitations", async ({ query, response }) => {
      await latency();
      return response(200).json(page(db.invitations.filter((i) => i.status === "pending"), query.get("cursor"), query.get("limit")));
    }),
    http.put("/invitations/{invitation_id}", async ({ params, request, response }) => {
      const invitation = db.invitations.find((i) => i.id === params.invitation_id);
      if (!invitation) return notFound("Dəvət");
      const body = await request.json();
      invitation.roles = body.roles;
      const member = db.members.find((m) => m.invitation_id === invitation.id);
      if (member) member.roles = body.roles;
      return response(200).json(invitation);
    }),
    http.delete("/invitations/{invitation_id}", ({ params, response }) => {
      const invitation = db.invitations.find((i) => i.id === params.invitation_id);
      if (!invitation) return notFound("Dəvət");
      invitation.status = "revoked";
      db.members = db.members.filter((m) => m.invitation_id !== invitation.id);
      return response(204).empty();
    }),
    http.post("/invitations/{invitation_id}/resend", ({ params, response }) => {
      const invitation = db.invitations.find((i) => i.id === params.invitation_id);
      if (!invitation) return notFound("Dəvət");
      invitation.expires_at = new Date(Date.now() + 7 * 24 * 3600_000).toISOString();
      return response(202).empty();
    }),

    http.get("/tasks/{task_id}/tests", async ({ params, query, response }) => {
      await latency();
      if (!db.tasks.some((t) => t.id === params.task_id)) return notFound("Tapşırıq");
      return response(200).json(page(db.testRuns[params.task_id] ?? [], query.get("cursor"), query.get("limit")));
    }),
    http.get("/tasks/{task_id}/files", async ({ params, response }) => {
      await latency();
      if (!db.tasks.some((t) => t.id === params.task_id)) return notFound("Tapşırıq");
      return response(200).json(taskFiles(params.task_id));
    }),
    http.get("/tasks/{task_id}/files/diff", async ({ params, query, request, response }) => {
      await latency();
      const path = query.get("path") ?? "";
      const file = taskFiles(params.task_id).files?.find((f) => f.path === path);
      if (!file) return notFound("Fayl");
      const diff = (isSourceDemoTask(params.task_id) && workspaceDiffs.find((entry) => entry.path === path)) || fileDiff(path, file);
      if (request.headers.get("Accept")?.includes("text/x-diff")) {
        return response.untyped(new Response(unifiedDiff(diff), { headers: { "Content-Type": "text/x-diff" } }));
      }
      return response(200).json(diff);
    }),

    http.get("/runners/{runner_id}/metrics", async ({ params, query, response }) => {
      await latency();
      const runner = db.runners.find((r) => r.id === params.runner_id);
      if (!runner) return notFound("Runner");
      return response(200).json(runnerMetrics(runner, query.get("range") ?? "1h"));
    }),
    http.get("/runners/{runner_id}/terminals", async ({ params, response }) => {
      await latency();
      return response(200).json(db.terminals.filter((s) => s.runner_id === params.runner_id && s.status !== "closed"));
    }),
    http.post("/runners/{runner_id}/terminals", async ({ params, request, response }) => {
      const runner = db.runners.find((r) => r.id === params.runner_id);
      if (!runner) return notFound("Runner");
      if (runner.status !== "online") return problem(409, "Server onlayn deyil", "runner_offline", undefined, [{ label: "Yenidən yoxla", method: "GET", href: "/code?tab=servers" }]);
      const body = await request.json();
      const session: Schemas["TerminalSession"] = {
        id: nextId("trm"),
        runner_id: params.runner_id,
        project_id: body.project_id ?? null,
        status: "opening",
        cols: body.cols ?? 120,
        rows: body.rows ?? 30,
        opened_by: ME_ID,
        hub: "/hubs/terminal",
        created_at: now(),
        closed_at: null,
      };
      db.terminals.push(session);
      later(500, () => (session.status = "open"));
      return response(201).json(session);
    }),
    http.get("/terminals/{session_id}", async ({ params, response }) => {
      await latency();
      const session = db.terminals.find((s) => s.id === params.session_id);
      return session ? response(200).json(session) : notFound("Terminal");
    }),
    http.delete("/terminals/{session_id}", ({ params, response }) => {
      const session = db.terminals.find((s) => s.id === params.session_id);
      if (session) Object.assign(session, { status: "closed", closed_at: now() });
      return response(204).empty();
    }),
    http.post("/blob-uploads", async ({ request, response }) => {
      const body = await request.json();
      if (body.size > 5 * 1024 ** 3) return problem(413, "Fayl 5 GB-dan böyükdür", "payload_too_large");
      const uploadId = nextId("upl");
      const partSize = 8 * 1024 * 1024;
      const parts = Math.max(1, Math.ceil(body.size / partSize));
      const expires = new Date(Date.now() + 24 * 3600_000).toISOString();
      db.uploads[uploadId] = { filename: body.filename, size: body.size, content_type: body.content_type, parts };
      db.uploadParts[uploadId] = {};
      return response(201).json({
        upload_id: uploadId,
        part_size: partSize,
        parts: Array.from({ length: parts }, (_, i) => ({ number: i + 1, url: `${baseUrl}/__mock-uploads/${uploadId}/${i + 1}`, expires_at: expires })),
        expires_at: expires,
      });
    }),
    http.post("/blob-uploads/{upload_id}/complete", async ({ params, request, response }) => {
      const upload = db.uploads[params.upload_id];
      if (!upload) return notFound("Yükləmə");
      const body = await request.json();
      if (body.parts.length !== upload.parts) return problem(422, "Hissələr tam deyil", "upload_incomplete", `${body.parts.length}/${upload.parts} hissə göndərilib.`);
      const chunks = body.parts.sort((a, b) => a.number - b.number).map((part) => db.uploadParts[params.upload_id]?.[part.number]);
      if (chunks.some((chunk) => !chunk) || new Set(body.parts.map((part) => part.number)).size !== upload.parts) return problem(422, "Hissələr tam deyil", "upload_incomplete");
      delete db.uploads[params.upload_id];
      delete db.uploadParts[params.upload_id];
      const blob: Schemas["Blob"] = { blob_id: nextId("blb"), filename: upload.filename, size: upload.size, sha256: "0".repeat(64), content_type: upload.content_type, created_at: now() };
      db.blobs[blob.blob_id ?? ""] = blob;
      db.blobContents[blob.blob_id ?? ""] = new Blob(chunks.filter((chunk): chunk is Blob => !!chunk), { type: upload.content_type });
      return response(201).json(blob);
    }),
    http.delete("/blob-uploads/{upload_id}", ({ params, response }) => {
      delete db.uploads[params.upload_id];
      delete db.uploadParts[params.upload_id];
      return response(204).empty();
    }),
    http.get("/blobs/{blob_id}", async ({ params, response }) => {
      await latency();
      const blob = db.blobs[params.blob_id];
      return blob ? response(200).json(blob) : notFound("Fayl");
    }),
    http.delete("/blobs/{blob_id}", ({ params, response }) => {
      if (!db.blobs[params.blob_id]) return notFound("Fayl");
      delete db.blobs[params.blob_id];
      delete db.blobContents[params.blob_id];
      delete db.blobAssets[params.blob_id];
      return response(204).empty();
    }),
    http.get("/blobs/{blob_id}/content", async ({ params, response }) => {
      const id = params.blob_id;
      const body = db.blobContents[id];
      if (body) return response.untyped(new Response(body));
      const asset = db.blobAssets[id];
      if (asset) {
        const fetched = await fetch(asset);
        return response.untyped(new Response(await fetched.blob(), { headers: { "Content-Type": db.blobs[id]?.content_type ?? "application/octet-stream" } }));
      }
      return notFound("Fayl");
    }),
    /* Plugin actions (contracts/plugins, not in the AI Hub schema): the mock workspace has no plugins installed. */
    rawHttp.get(`${baseUrl}/projects/:project_id/plugin-actions`, () => HttpResponse.json({ items: [] })),
    /* Plugins: one installed plugin; tenant-level list plus per-project activation (in memory). */
    rawHttp.get(`${baseUrl}/plugins`, () => HttpResponse.json({ items: [{ id: "plg_mock1", plugin_id: "example.notes", name: "Qeydlər", version: "1.0.0", enabled: true, has_settings: false, installed_at: "2026-01-01T00:00:00Z" }] })),
    rawHttp.get(`${baseUrl}/projects/:project_id/plugins`, ({ params }) => HttpResponse.json({ items: [{ install_id: "plg_mock1", plugin_id: "example.notes", name: "Qeydlər", tenant_enabled: true, enabled: mockPluginEnabled.get(String(params.project_id)) ?? false }] })),
    rawHttp.put(`${baseUrl}/projects/:project_id/plugins/:install_id`, async ({ params, request }) => {
      const { enabled } = await request.json() as { enabled: boolean };
      mockPluginEnabled.set(String(params.project_id), enabled);
      return HttpResponse.json({ install_id: String(params.install_id), plugin_id: "example.notes", name: "Qeydlər", tenant_enabled: true, enabled });
    }),
    /* Access operations and their step-up policy (shared access contract, not in the AI Hub schema). */
    rawHttp.get(`${baseUrl}/access/operations`, async () => {
      await latency();
      return HttpResponse.json((permissionCatalog.permissions ?? []).map((permission, index) => ({
        code: permission.code ?? "", module: permission.module ?? "", description: permission.description ?? "",
        requires_step_up: stepUpPolicy.get(permission.code ?? "") ?? index % 9 === 0, can_edit_step_up: true, platform_scoped: false,
      })));
    }),
    rawHttp.put(`${baseUrl}/access/operations/:code/step-up`, async ({ params, request }) => {
      const body = await request.json() as { requires_step_up: boolean };
      const code = decodeURIComponent(String(params.code));
      stepUpPolicy.set(code, body.requires_step_up);
      return HttpResponse.json({ code, requires_step_up: body.requires_step_up });
    }),
    /* Pre-signed part URLs from POST /blob-uploads (storage, not the API — hence not in the contract). */
    rawHttp.put(`${baseUrl}/__mock-uploads/:upload_id/:part`, async ({ params, request }) => {
      const parts = db.uploadParts[String(params.upload_id)];
      if (!parts) return notFound("Yükləmə");
      parts[Number(params.part)] = await request.blob();
      return new HttpResponse(null, { status: 200, headers: { ETag: `"etag-${String(params.part)}"` } });
    }),
  ];
}
