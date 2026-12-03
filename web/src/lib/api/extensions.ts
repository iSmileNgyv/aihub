import type { components, operations, paths } from "./schema";

import type { paths as AccessPaths } from "./access";
import type { paths as RepositoryAccessPaths } from "./repository-access";

export type AgentMode = "agent" | "plan" | "ask";
export type AgentTaskInput = operations["postTasks"]["requestBody"]["content"]["application/json"] & { mode?: AgentMode };
export type ReviewDecision = "accept" | "reject";
export type AgentTask = Omit<components["schemas"]["Task"], "cost" | "usage"> & {
  review?: "pending" | "accepted" | "rejected" | null;
  cost?: string | number;
  usage?: Omit<components["schemas"]["UsageLine"], "cost"> & { cost?: string | number };
};

export type AgentApproval = components["schemas"]["Approval"] & {
  input?: {
    category?: components["schemas"]["PermissionCategory"];
    command?: string;
    path?: string;
    suggested_rule?: components["schemas"]["CommandRule"];
  };
};

export type EnvName = "development" | "staging" | "production";
export type EnvKind = "plain" | "secret";
export type EnvVar = { name: string; kind: EnvKind; value: string | null; masked: boolean; agent_access: boolean; updated_at: string; updated_by: string | null };
export type EnvPreview = { entries: { name: string; suggested_kind: EnvKind; exists: boolean; line: number }[]; errors: string[] };
export type EnvImportResult = { created: number; updated: number; skipped: number; errors: string[] };
type ProblemResponse = { default: components["responses"]["Problem"] };
type EnvPath = { project_id: string };

export type ApiPaths = paths & RepositoryAccessPaths & Pick<AccessPaths, "/access/operations" | "/access/operations/{code}/step-up" | "/me/access"> & {
  "/approvals": {
    get: operations["getApprovals"] & { parameters: { query?: { task_id?: string } } };
  };
  "/projects/{project_id}/env": {
    get: { parameters: { path: EnvPath; query?: { environment?: EnvName } }; responses: { 200: { content: { "application/json": EnvVar[] } } } & ProblemResponse };
  };
  "/projects/{project_id}/env/{name}": {
    put: {
      parameters: { path: EnvPath & { name: string }; query?: { environment?: EnvName } };
      requestBody: { content: { "application/json": { kind?: EnvKind; value?: string; agent_access?: boolean } } };
      responses: { 200: { content: { "application/json": EnvVar } } } & ProblemResponse;
    };
    delete: { parameters: { path: EnvPath & { name: string }; query?: { environment?: EnvName } }; responses: { 204: { content?: never } } & ProblemResponse };
  };
  "/projects/{project_id}/env/{name}/reveal": {
    post: { parameters: { path: EnvPath & { name: string }; query?: { environment?: EnvName } }; responses: { 200: { content: { "application/json": { name: string; environment: EnvName; value: string } } } } & ProblemResponse };
  };
  "/projects/{project_id}/env/import/preview": {
    post: {
      parameters: { path: EnvPath };
      requestBody: { content: { "application/json": { environment?: EnvName; text: string } } };
      responses: { 200: { content: { "application/json": EnvPreview } } } & ProblemResponse;
    };
  };
  "/projects/{project_id}/env/import": {
    post: {
      parameters: { path: EnvPath };
      requestBody: { content: { "application/json": { environment: EnvName; text: string; kinds?: Record<string, EnvKind>; overwrite?: boolean } } };
      responses: { 200: { content: { "application/json": EnvImportResult } } } & ProblemResponse;
    };
  };
  "/projects/{project_id}/env/export": {
    get: { parameters: { path: EnvPath; query?: { environment?: EnvName } }; responses: { 200: { content: { "text/plain": string } } } & ProblemResponse };
  };
  "/tasks/{task_id}/review": {
    post: {
      parameters: { path: { task_id: string } };
      requestBody: { content: { "application/json": { decision: ReviewDecision } } };
      responses: { 204: { content?: never }; default: components["responses"]["Problem"] };
    };
  };
};
