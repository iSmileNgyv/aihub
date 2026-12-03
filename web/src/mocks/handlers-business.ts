import type { Schemas } from "@/lib/api/client";
import { db, FAILED_TASK_ID, ME_ID, nextId, pushEvent, REZERV_PROJECT_ID } from "./db";
import { MENU_PROJECT_ID } from "./code-demo";
import type { OpenApiHttp } from "./handlers-ext";
import { notFound, now, page, problem } from "./http-utils";
import { startScenario } from "./scenario";
import { spreadsheetBlob, spreadsheetType } from "./spreadsheet";

const statuses: Schemas["WorkItemStatusDef"][] = [
  { id: "backlog", name: "Backlog", category: "backlog", system: true },
  { id: "todo", name: "Todo", category: "unstarted", system: true },
  { id: "in_progress", name: "In progress", category: "started", system: true },
  { id: "qa", name: "QA check", category: "started" },
  { id: "review", name: "Review", category: "started", system: true },
  { id: "done", name: "Done", category: "done", system: true },
  { id: "canceled", name: "Canceled", category: "canceled", system: true },
];
const spaces: Schemas["Space"][] = [
  { id: "spc_pilot", name: "Pilot buraxılışı", owner_id: ME_ID },
  { id: "spc_personal", name: "Şəxsi", owner_id: ME_ID },
];
const suggestions: Schemas["InboxSuggestion"][] = [
  { id: "sug_ui", source: "ui_test", title: "Bloklanmış təchizatçı filtri", description: "Filtr bir sətir əvəzinə boş nəticə qaytarır.", project_id: REZERV_PROJECT_ID, state: "open" },
  { id: "sug_preview", source: "preview_error", title: "Ödəniş önizləməsində xəta", description: "3DS yönləndirməsindən sonra sessiya bərpa olunmur.", project_id: REZERV_PROJECT_ID, state: "open" },
  { id: "sug_agent", source: "agent", title: "Boş status üçün API yoxlaması", description: "Kod Agenti sifariş statusu boş olduqda API-nin 500 xətası qaytardığını müəyyən etdi.", project_id: REZERV_PROJECT_ID, state: "open" },
];

function applyWorkStatus(item: Schemas["WorkItem"], statusId?: string | null) {
  const status = statuses.find((entry) => entry.id === (statusId ?? item.status));
  if (!status) return;
  item.status_id = status.id;
  item.status_category = status.category;
  const legacy = { backlog: "backlog", unstarted: "todo", started: "in_progress", done: "done", canceled: "done" } as const;
  item.status = status.id === "review" ? "review" : legacy[status.category];
}

function workAssignee(assignee: Schemas["WorkItem"]["assignee"]) {
  if (!assignee) return assignee;
  const name = assignee.type === "agent" ? db.agents.find(({ id }) => id === assignee.id)?.name
    : db.members.find(({ user_id }) => user_id === assignee.id)?.name;
  return { ...assignee, name: name ?? assignee.name };
}

function createWork(body: Schemas["WorkItemInput"]) {
  const item: Schemas["WorkItem"] = { ...body, assignee: workAssignee(body.assignee), status: body.status ?? "backlog", id: nextId("wi"), key: `AI-${150 + work.length}`, created_at: now(), updated_at: now(), reporter_id: ME_ID };
  applyWorkStatus(item, body.status_id);
  work.unshift(item);
  return item;
}

const sprintId = "spr_01JNOV14";
const nextSprintId = "spr_01JDEC15";
const extractionId = "ext_01JQAIME2048";
const invoiceBlob = "blb_01JQAIME2048";
const sheetId = "doc_01JQAIME2048";
const day = (date: number) => `2026-11-${String(date).padStart(2, "0")}`;
const boardSeed = [
  [139, "Webhook imza yoxlaması", "backlog", 30], [144, "Ödəniş audit hesabatı", "backlog", 30],
  [141, "Asılılıqların yenilənməsi və auditi", "todo", 27], [143, "Ödəniş cəhdlərinin limiti", "todo", 28], [145, "Qəbz ünvanının yoxlanması", "todo", 29],
  [142, "OAuth2 token yeniləməsi", "in_progress", 26], [140, "Qaytarılan ödəniş üçün xəbərdarlıq", "in_progress", 28],
  [136, "Qəbz PDF şablonu", "review", 25],
  [132, "Kapital API v2", "done", 26], [130, "Önizləmə domeninin SSL sertifikatını yenilə", "todo", 28], [134, "Menyu önizləməsinin mobil görünüşü", "todo", 26],
] as const;

const work: Schemas["WorkItem"][] = boardSeed.map(([number, title, status, date]) => ({
  id: `wi_01J${number}`, key: `AI-${number}`, title, status, due_on: day(date), project_id: REZERV_PROJECT_ID,
  sprint_id: [140, 142, 132].includes(number) ? sprintId : number === 143 ? nextSprintId : null, priority: number === 142 ? "urgent" : "high", estimate_points: status === "done" ? 4 : 2,
  reporter_id: ME_ID, created_at: `${day(18)}T08:00:00Z`, updated_at: `${day(25)}T06:00:00Z`,
  ...(number === 142 ? {
    task_id: FAILED_TASK_ID, labels: ["PR #84"], assignee: { type: "agent", id: "agt_01JKOD", name: "Kod Agenti" },
    description: "Sessiya tokeni bitdikdə paralel sorğular üçün tək yeniləmə növbəsi qurulmalı və 401 xətası arxa planda bərpa olunmalıdır.",
    checklist: [
      { id: "ck_1", text: "Refresh token növbəsi yarat", done: true },
      { id: "ck_2", text: "Unit testləri əlavə et", done: true },
      { id: "ck_3", text: "Paralel sorğuları yoxla", done: true },
      { id: "ck_4", text: "Köhnə auth.ts faylını sil", done: false },
    ],
  } : {}),
}));
const thisWeek = new Date();
thisWeek.setDate(thisWeek.getDate() - ((thisWeek.getDay() + 6) % 7));
const seedTime = (day: number, hour: number) => {
  const value = new Date(thisWeek);
  value.setDate(value.getDate() + day);
  value.setHours(hour, 0, 0, 0);
  return value.toISOString();
};
const me = workAssignee({ type: "user", id: ME_ID });
const teammate = workAssignee({ type: "user", id: "usr_01JELNUR" });
const codeAgent = workAssignee({ type: "agent", id: "agt_01JKOD" });
const taskDetails: Record<string, Partial<Schemas["WorkItem"]>> = {
  "AI-139": { assignee: me, labels: ["webhook"] },
  "AI-142": { space_id: "spc_pilot", schedule: { starts_at: seedTime(3, 10), duration_minutes: 120, auto_start: true } },
  "AI-141": { assignee: codeAgent, labels: ["audit"], description: "Asılılıqları yoxla, uyğun yeniləmələri et və testləri işə sal.",
    schedule: { starts_at: seedTime(0, 8), duration_minutes: 45, recurrence: "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", auto_start: true } },
  "AI-143": { assignee: me, space_id: "spc_pilot" },
  "AI-140": { assignee: teammate, status_id: "qa", labels: ["QA"], description: "Ödəniş qaytarıldıqda bildirişin göndərildiyini yoxla." },
  "AI-136": { assignee: teammate, space_id: "spc_pilot", labels: ["PDF"],
    schedule: { starts_at: seedTime(4, 15), duration_minutes: 60, auto_start: false } },
  "AI-132": { assignee: me, schedule: { starts_at: seedTime(2, 9), duration_minutes: 60, auto_start: false } },
  "AI-130": { assignee: me, project_id: null, space_id: "spc_personal",
    schedule: { starts_at: seedTime(5, 11), duration_minutes: 30, auto_start: false } },
  "AI-134": { assignee: teammate, project_id: MENU_PROJECT_ID,
    schedule: { starts_at: seedTime(3, 14), duration_minutes: 60, auto_start: false } },
};
for (const item of work) {
  Object.assign(item, taskDetails[item.key ?? ""]);
  applyWorkStatus(item, item.status_id);
}

const notes: Schemas["WorkItemComment"][] = [{
  id: "wic_01J142", work_item_id: "wi_01J142", author: { type: "user", id: ME_ID, name: "Leyla Abbasova" },
  body: "PR #84 hazırdırsa birləşdirə bilərik.", created_at: `${day(25)}T06:15:00Z`,
}];
const sprints: Schemas["Sprint"][] = [
  { id: sprintId, project_id: REZERV_PROJECT_ID, name: "Sprint 14", state: "active", starts_on: day(18), ends_on: "2026-12-01", goal: "Ödəniş axınının dayanıqlığını yoxlamaq" },
  { id: nextSprintId, project_id: REZERV_PROJECT_ID, name: "Sprint 15", state: "planned", starts_on: "2026-12-02", ends_on: "2026-12-15", goal: "Qaytarma və audit axınlarını tamamlamaq" },
];

const columns = [
  { key: "product", label: "Məhsul", type: "text" },
  { key: "quantity", label: "Miqdar", type: "number" },
  { key: "unit", label: "Vahid", type: "text" },
  { key: "price", label: "Qiymət", type: "money" },
  { key: "total", label: "Cəmi", type: "money" },
] as const;

const invoice = [
  ["Zeytun yağı Extra Virgin 5L", 4, "əd", 78], ["Mozzarella Pendiri Blok", 12, "kq", 19.40],
  ["Un Tip 00 İtaliya", 25, "kq", 2.80], ["Tomat Püresi Mutti 2.5kq", 8, "banka", 11.50],
  ["Qaymaq 33% Mətbəx 1L", 18, "l", 6.50], ["Kərə yağı 82%", 6, "kq", 19.90],
  ["Basmati düyüsü", 15, "kq", 5.10], ["Qırmızı mərcimək", 7, "kq", 3.20],
  ["Tərəvəz bulyonu", 12, "əd", 2.50], ["Limon suyu", 6, "l", 3.80],
  ["Süfrə duzu", 5, "kq", 1.40], ["Mərdəkandan pomidor", 35, "kq", 4.70],
  ["Quru reyhan", 2, "kq", 18.00], ["Təzə şüyüd", 10, "dəstə", 0.75],
  ["Keçi pendiri", 8, "kq", 25.00], ["Fındıq ləpəsi", 12, "kq", 16.50],
  ["Balqabaq tumu", 7, "kq", 9.10], ["Quru soğan", 30, "kq", 1.25],
  ["Təzə sarımsaq", 8, "kq", 9.80], ["Qara istiot", 3, "kq", 24.00],
] as const;

const rows: Schemas["ExtractionRow"][] = invoice.map(([product, quantity, unit, price], index) => ({
  id: `exr_01J2048${index}`, index: index + 1, reviewed: false,
  fields: Object.fromEntries([product, quantity, unit, price, Number((quantity * price).toFixed(2))].map((value, column) => {
    const low = (index === 1 && column === 3) || (index === 3 && column === 1);
    const x = [0.074, 0.502, 0.622, 0.725, 0.839][column];
    return [columns[column].key, {
      value, raw: String(value), confidence: low ? 0.62 : 0.99, low_confidence: low, source: "model",
      bbox: { page: 1, blob_id: invoiceBlob, x, y: 0.269 + index * 0.025, w: [0.421, 0.107, 0.096, 0.106, 0.093][column], h: 0.025 },
    } satisfies Schemas["ExtractionField"]];
  })),
}));

const extractions: Schemas["Extraction"][] = [{
  id: extractionId, status: "review", blob_ids: [invoiceBlob], columns: [...columns], rows,
  compare_with_document_id: sheetId, created_by: ME_ID, created_at: `${day(25)}T07:15:00Z`,
}];

function toSheet(rows: Schemas["ExtractionRow"][]): Schemas["SpreadsheetContent"] {
  return { sheets: [{ name: "Qaimə", columns: [...columns], rows: rows.map((row) => ({
    id: row.id,
    cells: Object.fromEntries(Object.entries(row.fields ?? {}).map(([key, field]) => [key, { v: field.value, low_confidence: field.low_confidence, changed: field.changed }])),
  })) }] };
}

const documents: Schemas["Document"][] = [
  { id: sheetId, kind: "spreadsheet", title: "Qaimə #2048.xlsx", current_version: 3, blob_id: "blb_01JQAIMEXLSX", source_extraction_id: extractionId },
  { id: "doc_01JAKT2048", kind: "document", title: "Akt_2048.docx", current_version: 1, blob_id: "blb_01JAKT2048" },
  { id: "doc_01JCONTRACT2026", kind: "pdf", title: "Müqavilə.pdf", current_version: 1, blob_id: "blb_01JCONTRACT2026" },
];
const spreadsheet: Record<string, Schemas["SpreadsheetContent"]> = { [sheetId]: toSheet(rows) };

function registerAsset(id: string, asset: string, filename: string, content_type: string) {
  db.blobs[id] = { blob_id: id, filename, content_type, created_at: `${day(25)}T07:15:00Z` };
  db.blobAssets[id] = `/mock/${asset}`;
}
registerAsset(invoiceBlob, "invoice.svg", "qaime_2048.svg", "image/svg+xml");
registerAsset("blb_01JQAIMEXLSX", "invoice.xlsx", "Qaimə #2048.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
registerAsset("blb_01JAKT2048", "act.docx", "Akt_2048.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document");
registerAsset("blb_01JCONTRACT2026", "contract.pdf", "Müqavilə.pdf", "application/pdf");
db.blobContents.blb_01JUILOG = new Blob(["[08:48:14] vitest: 38 keçdi, 3 uğursuz, 1 atlandı.\n"], { type: "text/plain" });

function summarize(extraction: Schemas["Extraction"]): Schemas["Extraction"] {
  const items = extraction.rows ?? [];
  const fields = items.flatMap((row) => Object.values(row.fields ?? {}));
  return { ...extraction, summary: { rows: items.length, low_confidence: fields.filter((field) => field.low_confidence).length, changed: fields.filter((field) => field.changed).length, unreviewed: items.filter((row) => !row.reviewed).length } };
}

export function businessHandlers(http: OpenApiHttp) {
  return [
    http.get("/spaces", ({ query, response }) => response(200).json(page(spaces, query.get("cursor"), query.get("limit")))),
    http.post("/spaces", async ({ request, response }) => {
      const space = { ...await request.json(), id: nextId("spc"), owner_id: ME_ID };
      spaces.push(space);
      return response(201).json(space);
    }),
    http.get("/work-item-statuses", ({ query, response }) => response(200).json(statuses.filter((status) =>
      (!query.get("project_id") || !status.project_id || status.project_id === query.get("project_id")) &&
      (!query.get("space_id") || !status.space_id || status.space_id === query.get("space_id"))))),
    http.post("/work-item-statuses", async ({ request, response }) => {
      const status = { ...await request.json(), id: nextId("sts"), position: statuses.length };
      statuses.push(status);
      return response(201).json(status);
    }),
    http.get("/inbox/suggestions", ({ query, response }) => response(200).json(page(suggestions.filter((item) =>
      item.state === (query.get("state") ?? "open") && (!query.get("project_id") || item.project_id === query.get("project_id")) &&
      (!query.get("source") || item.source === query.get("source"))), query.get("cursor"), query.get("limit")))),
    http.post("/inbox/suggestions/{suggestion_id}/accept", async ({ params, request, response }) => {
      const item = suggestions.find((entry) => entry.id === params.suggestion_id);
      if (!item || item.state !== "open") return notFound("Təklif");
      const { overrides } = await request.json();
      const created = createWork({ title: item.title ?? "", description: item.description, project_id: item.project_id ?? undefined, status: "todo", ...item.proposed, ...overrides });
      Object.assign(item, { state: "accepted", work_item_id: created.id });
      return response(201).json(created);
    }),
    http.post("/inbox/suggestions/{suggestion_id}/dismiss", ({ params, response }) => {
      const item = suggestions.find((entry) => entry.id === params.suggestion_id);
      if (!item || item.state !== "open") return notFound("Təklif");
      item.state = "dismissed";
      return response(204).empty();
    }),
    http.get("/work-items/{work_item_id}", ({ params, response }) => {
      const item = work.find((entry) => entry.id === params.work_item_id);
      return item ? response(200).json(item) : notFound("Tapşırıq");
    }),
    http.get("/work-items", ({ query, response }) => {
      const q = query.get("q")?.toLowerCase();
      const result = work.filter((item) =>
        (!query.get("project_id") || item.project_id === query.get("project_id")) &&
        (!query.get("space_id") || item.space_id === query.get("space_id")) &&
        (!query.get("parent_id") || item.parent_id === query.get("parent_id")) &&
        (!query.get("status_id") || item.status_id === query.get("status_id")) &&
        (!query.get("status_category") || item.status_category === query.get("status_category")) &&
        (!query.get("assignee") || item.assignee?.id === (query.get("assignee") === "me" ? ME_ID : query.get("assignee"))) &&
        (!query.get("status") || item.status === query.get("status")) &&
        (!query.get("sprint_id") || item.sprint_id === query.get("sprint_id")) &&
        (!q || [item.title, item.key, item.description].some((text) => text?.toLowerCase().includes(q))));
      return response(200).json(page(result, query.get("cursor"), query.get("limit")));
    }),
    http.post("/work-items", async ({ request, response }) => {
      return response(201).json(createWork(await request.json()));
    }),
    http.patch("/work-items/{work_item_id}", async ({ params, request, response }) => {
      const item = work.find((entry) => entry.id === params.work_item_id);
      if (!item) return notFound("Tapşırıq");
      const { position, ...body } = await request.json();
      Object.assign(item, body, { updated_at: now() });
      if (body.status_id !== undefined || body.status) applyWorkStatus(item, body.status_id);
      if (Object.hasOwn(body, "assignee")) item.assignee = workAssignee(body.assignee);
      if (position) {
        work.splice(work.indexOf(item), 1);
        work.splice(position.after_id ? work.findIndex((entry) => entry.id === position.after_id) + 1 : 0, 0, item);
      }
      return response(200).json(item);
    }),
    http.get("/work-items/{work_item_id}/comments", ({ params, query, response }) =>
      response(200).json(page(notes.filter((comment) => comment.work_item_id === params.work_item_id), query.get("cursor"), query.get("limit")))),
    http.post("/work-items/{work_item_id}/comments", async ({ params, request, response }) => {
      if (!work.some((entry) => entry.id === params.work_item_id)) return notFound("Tapşırıq");
      const { body, attachments } = await request.json();
      const note: Schemas["WorkItemComment"] = { id: nextId("wic"), work_item_id: params.work_item_id, author: { type: "user", id: ME_ID, name: db.me.name }, body, attachments: attachments?.flatMap((id) => db.blobs[id] ? [db.blobs[id]] : []), created_at: now() };
      notes.push(note);
      return response(201).json(note);
    }),
    http.post("/work-items/{work_item_id}/assign-agent", async ({ params, request, response }) => {
      const item = work.find((entry) => entry.id === params.work_item_id);
      if (!item) return notFound("Tapşırıq");
      if (item.task_id) return problem(409, "Tapşırıq artıq agentə verilib", "task_already_assigned");
      const { agent_id, input, engine, budget } = await request.json();
      const agent = db.agents.find((candidate) => candidate.id === agent_id);
      if (!agent) return notFound("Agent");
      const text = input ?? item.description ?? item.title ?? "";
      const task: Schemas["Task"] = { id: nextId("task"), agent_id, project_id: item.project_id, summary: text, status: "queued", engine: engine ?? agent.engine, created_at: now() };
      db.tasks.unshift(task);
      Object.assign(item, { assignee: { type: "agent", id: agent_id, name: agent.name }, task_id: task.id, status: "in_progress" });
      applyWorkStatus(item, "in_progress");
      if (budget?.max_turns !== 0) startScenario(task, text);
      return response(202).json({ work_item: item, task });
    }),
    http.get("/sprints", ({ query, response }) => {
      const items = sprints.filter((entry) => (!query.get("project_id") || entry.project_id === query.get("project_id")) && (!query.get("state") || entry.state === query.get("state"))).map((sprint) => {
        const members = work.filter((item) => item.sprint_id === sprint.id);
        return { ...sprint, counts: Object.fromEntries(["backlog", "todo", "in_progress", "review", "done"].map((status) => [status, members.filter((item) => item.status === status).length])), points_done: members.filter((item) => item.status === "done").reduce((sum, item) => sum + (item.estimate_points ?? 0), 0), points_total: members.reduce((sum, item) => sum + (item.estimate_points ?? 0), 0) };
      });
      return response(200).json(page(items, query.get("cursor"), query.get("limit")));
    }),
    http.get("/documents", ({ query, response }) => {
      const items = documents.filter((doc) => (!query.get("kind") || doc.kind === query.get("kind")) &&
        (!query.get("project_id") || doc.project_id === query.get("project_id")) && (!query.get("q") || doc.title?.toLowerCase().includes(query.get("q")!.toLowerCase())));
      return response(200).json(page(items, query.get("cursor"), query.get("limit")));
    }),
    http.get("/documents/{document_id}/content", ({ params, query, response }) => {
      const content = spreadsheet[params.document_id];
      if (!content) return notFound("Cədvəl");
      const version = Number(query.get("version"));
      // The previous version predates the confidence review.
      return response(200).json(version === 2 ? { sheets: content.sheets.map((sheet) => ({ ...sheet, rows: sheet.rows.map((row) => ({
        ...row, cells: Object.fromEntries(Object.entries(row.cells).map(([key, cell]) => [key, { v: cell.v }])),
      })) })) } : content);
    }),
    http.get("/documents/{document_id}/versions", ({ params, query, response }) => {
      const doc = documents.find((entry) => entry.id === params.document_id);
      if (!doc) return notFound("Sənəd");
      const entries: Schemas["DocumentVersion"][] = Array.from({ length: doc.current_version ?? 1 }, (_, index) => ({
        document_id: doc.id, version: (doc.current_version ?? 1) - index, blob_id: doc.blob_id, created_by: ME_ID, created_at: `${day(25 - index)}T07:15:00Z`,
      }));
      return response(200).json(page(entries, query.get("cursor"), query.get("limit")));
    }),
    http.get("/documents/{document_id}/export", async ({ params, query, response }) => {
      const doc = documents.find((entry) => entry.id === params.document_id);
      if (!doc) return notFound("Sənəd");
      const format = query.get("format");
      if (doc.kind === "spreadsheet" && format === "xlsx") {
        const data = spreadsheet[params.document_id];
        if (!data) return notFound("Cədvəl");
        const content = await spreadsheetBlob(data);
        const blob_id = nextId("blb");
        const title = doc.title?.replace(/\.xlsx$/i, "") ?? "Cədvəl";
        const blob: Schemas["Blob"] = { blob_id, filename: `${title}.xlsx`, content_type: spreadsheetType, size: content.size, created_at: now() };
        db.blobs[blob_id] = blob;
        db.blobContents[blob_id] = content;
        return response(200).json(blob);
      }
      const blob = db.blobs[doc.blob_id ?? ""];
      const extension = doc.kind === "pdf" ? "pdf" : "docx";
      return blob && format === extension ? response(200).json(blob) : notFound("İxrac faylı");
    }),
    http.get("/extractions", ({ query, response }) => {
      const items = extractions.filter((entry) => !query.get("status") || entry.status === query.get("status")).map(summarize);
      return response(200).json(page(items, query.get("cursor"), query.get("limit")));
    }),
    http.post("/extractions", async ({ request, response }) => {
      const input = await request.json();
      if (!input.blob_ids.length || input.blob_ids.some((id) => !db.blobs[id])) return notFound("Mənbə faylı");
      const extraction: Schemas["Extraction"] = { id: nextId("ext"), status: "processing", blob_ids: input.blob_ids, columns: [...columns], rows: [], created_by: ME_ID, created_at: now() };
      extractions.unshift(extraction);
      window.setTimeout(() => {
        extraction.status = "failed";
        extraction.error = "Nümunə rejimində yeni fayllar üçün OCR işləmir. Hazır qaiməni tutuşdurmada aça bilərsiniz.";
      }, 1000);
      return response(202).json(extraction);
    }),
    http.get("/extractions/{extraction_id}", ({ params, response }) => {
      const entry = extractions.find((item) => item.id === params.extraction_id);
      return entry ? response(200).json(summarize(entry)) : notFound("Çıxarış");
    }),
    http.patch("/extractions/{extraction_id}/rows/{row_id}", async ({ params, request, response }) => {
      const extraction = extractions.find((item) => item.id === params.extraction_id);
      const row = extraction?.rows?.find((entry) => entry.id === params.row_id);
      if (!extraction || !row) return notFound("Sətir");
      if (extraction.status !== "review") return problem(409, "Çıxarış redaktəyə açıq deyil", "invalid_state");
      const body = await request.json();
      for (const [key, value] of Object.entries(body.values ?? {})) {
        if (!extraction.columns?.some((column) => column.key === key)) continue;
        (row.fields ??= {})[key] = { ...row.fields?.[key], value, source: "user", low_confidence: false, changed: false };
      }
      if (body.excluded !== undefined) row.excluded = body.excluded;
      row.reviewed = !Object.values(row.fields ?? {}).some((field) => field.low_confidence || field.changed);
      return response(200).json(row);
    }),
    http.post("/extractions/{extraction_id}/confirm", async ({ params, request, response }) => {
      const extraction = extractions.find((item) => item.id === params.extraction_id);
      if (!extraction) return notFound("Çıxarış");
      if (extraction.status !== "review") return problem(409, "Çıxarış yoxlama mərhələsində deyil", "invalid_state");
      const { force } = await request.json() ?? {};
      if (!force && (summarize(extraction).summary?.low_confidence ?? 0) > 0) return problem(409, "Yoxlanmalı sətirlər var", "unreviewed_rows");
      extraction.status = "confirmed";
      for (const row of extraction.rows ?? []) row.reviewed = true;
      return response(200).json(summarize(extraction));
    }),
    http.post("/extractions/{extraction_id}/commit", async ({ params, request, response }) => {
      const extraction = extractions.find((item) => item.id === params.extraction_id);
      if (!extraction) return notFound("Çıxarış");
      if (extraction.status === "committed") return response(200).json(summarize(extraction));
      if (extraction.status !== "confirmed") return problem(409, "Çıxarışı əvvəlcə təsdiqləyin", "invalid_state");
      const input = await request.json();
      const documentId = input.document_id ?? nextId("doc");
      const sheet = toSheet((extraction.rows ?? []).filter((row) => !row.excluded));
      const existing = documents.find((doc) => doc.id === documentId && doc.kind === "spreadsheet");
      if (input.document_id && !existing) return notFound("Cədvəl");
      if (existing) {
        existing.current_version = (existing.current_version ?? 0) + 1;
        const target = spreadsheet[documentId]?.sheets[0];
        if (target) target.rows.push(...sheet.sheets[0].rows);
      } else {
        documents.push({ id: documentId, kind: "spreadsheet", title: input.title ?? "Təsdiqlənmiş qaimə", current_version: 1, source_extraction_id: extraction.id, created_by: ME_ID, created_at: now() });
        spreadsheet[documentId] = sheet;
      }
      extraction.status = "committed";
      extraction.committed = { target: input.target, document_id: documentId, at: now() };
      return response(200).json(summarize(extraction));
    }),
  ];
}

const codeTask = db.tasks.find((task) => task.id === FAILED_TASK_ID);
if (codeTask) {
  codeTask.summary = "Sessiya tokeni bitdikdə 401 xətası vermədən arxa planda yeniləmə əlavə et və testləri işə sal.";
  codeTask.status = "waiting_approval";
  codeTask.finished_at = null;
  db.events[FAILED_TASK_ID] = [];
  pushEvent(FAILED_TASK_ID, { kind: "message", actor: "user", data: { content: codeTask.summary, format: "text" } });
  pushEvent(FAILED_TASK_ID, { kind: "message", actor: "agent", data: { content: "`useAuthInterceptor` yeniləndi, növbə mexanizmi əlavə edildi və köhnə faylın silinməsi tələb olunur.", format: "markdown" } });
  pushEvent(FAILED_TASK_ID, { kind: "thinking", actor: "agent", data: { text: "- [x] Sessiya axınını oxu\n- [x] Avtomatik yeniləməni əlavə et\n- [ ] Mobil görünüşü yoxla" } });
  for (const [id, tool, input] of [
    ["read", "fs.read", { path: "src/app.tsx" }],
    ["edit", "fs.edit", { path: "src/auth/refresh.ts" }],
    ["run", "tests.run", { command: "vitest run" }],
    ["pr", "vcs.pr.list", { branch: "feat/oauth-refresh" }],
  ] as const) {
    pushEvent(FAILED_TASK_ID, { kind: "tool_call", actor: "agent", data: { call_id: id, tool, input } });
    pushEvent(FAILED_TASK_ID, { kind: "tool_result", actor: "agent", data: { call_id: id, ok: id !== "run" } });
  }
  for (const [path, change, additions, deletions] of [["src/app.tsx", "modified", 4, 4], ["src/auth/refresh.ts", "added", 14, 0], ["src/legacy/auth.ts", "deleted", 0, 4]] as const) {
    pushEvent(FAILED_TASK_ID, { kind: "file_change", actor: "agent", data: { path, change, additions, deletions } });
  }
  pushEvent(FAILED_TASK_ID, { kind: "log", actor: "system", data: { stream: "stdout", line: "[08:48:11] HMR updated /src/app.tsx" } });
  pushEvent(FAILED_TASK_ID, { kind: "log", actor: "system", data: { stream: "stdout", line: "[08:48:14] vitest: 12 passed (1 failed)" } });
  pushEvent(FAILED_TASK_ID, { kind: "log", actor: "agent", data: { stream: "stderr", line: "FAIL checkout.mobile.spec.ts" } });
  pushEvent(FAILED_TASK_ID, { kind: "error", actor: "agent", data: { code: "test_failed", message: "3DS düyməsi mobil görünüşdə vaxtında aktiv olmur." } });
  db.approvals.unshift({ id: "apr_01JOAUTH", task_id: FAILED_TASK_ID, tool: "fs.delete", input: { path: "src/legacy/auth.ts" }, risk: "destroy", status: "pending", requires_otp: true, created_at: now() });
  pushEvent(FAILED_TASK_ID, { kind: "approval", actor: "system", data: { approval_id: "apr_01JOAUTH", state: "requested", tool: "fs.delete", risk: "destroy" } });
  pushEvent(FAILED_TASK_ID, { kind: "status", actor: "system", data: { status: "waiting_approval" } });
  db.testRuns[FAILED_TASK_ID] = [{
    id: "tst_01J3DSPAY", task_id: FAILED_TASK_ID, command: "vitest run", status: "failed", totals: { passed: 38, failed: 3, skipped: 1 },
    duration_ms: 74000, coverage: 78, started_at: now(), finished_at: now(), log_blob_id: "blb_01JUILOG",
    cases: [
      { suite: "Giriş", name: "OTP ilə daxilolma uğurlu olur", status: "passed", duration_ms: 1800 },
      { suite: "Giriş", name: "Yanlış şifrədə 401 qaytarılır", status: "passed", duration_ms: 200 },
      { suite: "Səbət", name: "Məhsul sayı artırıldıqda cəm yenilənir", status: "passed", duration_ms: 900 },
      { suite: "Səbət", name: "Promokod endirimi tətbiq olunur", status: "skipped" },
      { suite: "Ödəniş", name: "3DS təsdiqindən sonra «Ödə» düyməsi aktiv olur", status: "failed", duration_ms: 5200,
        message: "Düymə 2 saniyə gec yüklənir. useSessionClient cavabı gözlənilir.", stack: "TimeoutError: locator.click: Timeout 3000ms exceeded.\n    at tests/checkout.e2e.ts:44:18 (waitForEnabled)" },
      { suite: "Ödəniş", name: "Qəbz PDF generasiyası yoxlanılır", status: "passed", duration_ms: 3400 },
    ],
  }];
}
const businessTaskId = "task_01JQAIME2048";
db.tasks.unshift({ id: businessTaskId, agent_id: "agt_01JBIZNES", project_id: null, status: "succeeded", created_at: now(), finished_at: now() });
pushEvent(businessTaskId, { kind: "message", actor: "user", data: { content: "AzərFood MMC-nin bugünkü kağız qaiməsini oxu, iiko anbar kodları ilə uyğunlaşdır.", format: "text" } });
pushEvent(businessTaskId, { kind: "artifact", actor: "user", data: { blob_id: invoiceBlob, name: "qaime_2048.svg", content_type: "image/svg+xml" } });
pushEvent(businessTaskId, { kind: "message", actor: "agent", data: { content: "20 sətir oxundu və sağdakı cədvələ köçürüldü. İki sətirdə fərq var. Həmin xanalar sarı rənglə işarələnib.", format: "text" } });
pushEvent(businessTaskId, { kind: "status", actor: "system", data: { status: "succeeded" } });
