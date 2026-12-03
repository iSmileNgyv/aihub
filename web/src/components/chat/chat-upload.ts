import { fetchClient } from "@/lib/api/client";
import { fetchRecovering } from "@/lib/api/recover-fetch";
import { apiSession } from "@/lib/api/session";
import { fetchWithStepUp } from "@/lib/api/step-up";
import { publicConfig } from "@/lib/config/public";

export type ChatFile = { key: string; name: string; id?: string; error?: boolean };

const marker = /^\[resource:([^\]|]+)\|([^\]]*)\]$/;

export function resourceMarker(file: { id: string; name: string }) {
  return `[resource:${file.id}|${file.name.replace(/[[\]|\r\n]/g, "_")}]`;
}

/** Splits user message text into prose and attached-resource chips. */
export function splitResourceMarkers(content: string) {
  const files: { id: string; name: string }[] = [];
  const text = content.split("\n").filter((line) => {
    const match = marker.exec(line.trim());
    if (match) files.push({ id: match[1], name: match[2] });
    return !match;
  }).join("\n").trim();
  return { text, files };
}

/** Uploads a personal (uploader-only) resource and returns its id. */
export async function uploadPersonalResource(file: File, projectId: string) {
  const form = new FormData();
  form.set("file", file);
  form.set("scope", "personal");
  form.set("project_id", projectId);
  const url = publicConfig().apiBaseUrl + "/resources";
  const request = new Request(url, { method: "POST", headers: apiSession.headers(), body: form });
  const response = await fetchRecovering(url, {
    method: request.method, headers: request.headers, body: await request.arrayBuffer(),
  }, fetchWithStepUp);
  if (!response.ok) throw await response.json().catch(() => new Error("upload"));
  return ((await response.json()) as { id: string }).id;
}

export async function attachToTask(taskId: string, resourceId: string) {
  const { error } = await fetchClient.POST("/tasks/{task_id}/resources", {
    params: { path: { task_id: taskId } }, body: { resource_id: resourceId },
  });
  return !error;
}
