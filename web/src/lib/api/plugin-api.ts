import { useQueries, useQuery, useQueryClient } from "@tanstack/react-query";
import { agentApi } from "./agent-accounts";
import type { components } from "./plugins";

/** Plugin endpoints live in contracts/plugins/plugins.openapi.yaml (types: `npm run api:types` → plugins.d.ts). */
export type Plugin = components["schemas"]["Plugin"];
export type PluginInstalled = components["schemas"]["PluginInstalled"];
export type PluginSettings = components["schemas"]["PluginSettings"];
export type ProjectPlugin = components["schemas"]["ProjectPlugin"];
export type PluginAction = components["schemas"]["PluginActionView"];
export type AuditEntry = components["schemas"]["AuditEntry"];

export const pluginsKey = ["plugins"] as const;

export const usePlugins = () => useQuery({ queryKey: [...pluginsKey, "list"], queryFn: async () => (await agentApi<{ items: Plugin[] }>("GET", "/plugins")).items });
export const usePluginSettings = (installId: string, projectId?: string) => useQuery({
  queryKey: [...pluginsKey, "settings", installId, projectId ?? null],
  queryFn: () => agentApi<PluginSettings>("GET", projectId ? `/projects/${encodeURIComponent(projectId)}/plugins/${installId}/settings` : `/plugins/${installId}/settings`),
});
export const usePluginAudit = (installId: string) => useQuery({
  queryKey: [...pluginsKey, "audit", installId],
  queryFn: async () => (await agentApi<{ items: AuditEntry[] }>("GET", `/plugins/${installId}/audit?limit=20`)).items,
});
export const useProjectPluginActions = (projectId: string, scope: "project" | "task") => useQuery({
  queryKey: [...pluginsKey, "actions", projectId, scope],
  queryFn: async () => (await agentApi<{ items: PluginAction[] }>("GET", `/projects/${encodeURIComponent(projectId)}/plugin-actions?scope=${scope}`)).items,
});
export const useRefreshPlugins = () => { const client = useQueryClient(); return () => client.invalidateQueries({ queryKey: pluginsKey }); };

export const invokePluginAction = (projectId: string, action: PluginAction, taskId?: string, input?: Record<string, unknown>) =>
  agentApi<Record<string, unknown>>("POST", `/projects/${encodeURIComponent(projectId)}/plugin-actions/${action.install_id}/${encodeURIComponent(action.key)}/invoke`, { task_id: taskId, input });

/** One property of a plugin's settings JSON Schema, as far as the generated form understands it. */
export type SchemaProperty = {
  type?: "string" | "number" | "integer" | "boolean" | "array" | "object";
  title?: string; description?: string; enum?: unknown[]; default?: unknown; secret?: boolean;
  minimum?: number; maximum?: number; minLength?: number; maxLength?: number;
};
export const schemaProperties = (schema: Record<string, unknown> | undefined): [string, SchemaProperty][] =>
  Object.entries(((schema?.properties ?? {}) as Record<string, SchemaProperty>));
export const schemaRequired = (schema: Record<string, unknown> | undefined): string[] => ((schema?.required ?? []) as string[]);

export const useProjectPlugins = (projectId: string) => useQuery({
  queryKey: [...pluginsKey, "project", projectId],
  queryFn: async () => (await agentApi<{ items: ProjectPlugin[] }>("GET", `/projects/${encodeURIComponent(projectId)}/plugins`)).items,
});
/** Per-project activation for the workspace page: one list call per project. */
export const useProjectsPlugins = (projectIds: string[]) => useQueries({
  queries: projectIds.map((projectId) => ({
    queryKey: [...pluginsKey, "project", projectId],
    queryFn: async () => (await agentApi<{ items: ProjectPlugin[] }>("GET", `/projects/${encodeURIComponent(projectId)}/plugins`)).items,
  })),
});
export const setProjectPluginEnabled = (projectId: string, installId: string, enabled: boolean) =>
  agentApi<ProjectPlugin>("PUT", `/projects/${encodeURIComponent(projectId)}/plugins/${installId}`, { enabled });
