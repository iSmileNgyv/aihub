import type { Schemas } from "@/lib/api/client";
import { db, nextId, REZERV_PROJECT_ID, TENANT_ID } from "./db";
import type { OpenApiHttp } from "./handlers-ext";
import { notFound, page } from "./http-utils";

const templateScopes = new Map<string, Schemas["PromptTemplate"][]>();

export function homeScenario() {
  try {
    return localStorage.getItem("aihub_mock_home");
  } catch {
    return null;
  }
}

function templates(request: Request) {
  const tenant = request.headers.get("AIHub-Tenant") ?? TENANT_ID;
  const items = templateScopes.get(tenant) ?? [];
  templateScopes.set(tenant, items);
  return items;
}

export function homeHandlers(http: OpenApiHttp) {
  return [
    http.get("/prompt-templates", ({ request, query, response }) =>
      response(200).json(page(templates(request), query.get("cursor"), query.get("limit")))),
    http.post("/prompt-templates", async ({ request, response }) => {
      const template = { ...await request.json(), id: nextId("ptpl") };
      templates(request).unshift(template);
      return response(201).json(template);
    }),
    http.get("/prompt-templates/{template_id}", ({ request, params, response }) => {
      const template = templates(request).find(({ id }) => id === params.template_id);
      return template ? response(200).json(template) : notFound("Şablon");
    }),
    http.put("/prompt-templates/{template_id}", async ({ request, params, response }) => {
      const items = templates(request);
      const index = items.findIndex(({ id }) => id === params.template_id);
      if (index < 0) return notFound("Şablon");
      const template = { ...await request.json(), id: params.template_id };
      items[index] = template;
      return response(200).json(template);
    }),
    http.delete("/prompt-templates/{template_id}", ({ request, params, response }) => {
      const items = templates(request);
      const index = items.findIndex(({ id }) => id === params.template_id);
      if (index < 0) return notFound("Şablon");
      items.splice(index, 1);
      return response(204).empty();
    }),
    http.get("/projects/{project_id}/ui-tests/failure-summary", ({ params, response }) =>
      db.projects.some(({ id }) => id === params.project_id)
        ? response(200).json({ failed_count: params.project_id === REZERV_PROJECT_ID ? 2 : 0 })
        : notFound("Layihə")),
  ];
}
