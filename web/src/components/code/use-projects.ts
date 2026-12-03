"use client";

import { $api, type Schemas } from "@/lib/api/client";
import { publicConfig } from "@/lib/config/public";

function useProjectList(refetchInterval?: number) {
  return $api.useQuery("get", "/projects", { params: { query: { limit: 100 } } }, { refetchInterval });
}

export function useCodeProject(projectId: string) {
  const projects = useProjectList();
  return { projects, project: projects.data?.items?.find(({ id }) => id === projectId) };
}

export function useCodeProjects(refetchInterval?: number) {
  const projects = useProjectList(refetchInterval);
  const tasks = $api.useQuery("get", "/tasks", { params: { query: { limit: 100 } } }, { enabled: !publicConfig().mockApi });
  const entries = new Map<string, Schemas["Project"]>();
  for (const project of projects.data?.items ?? []) {
    if (project.id) entries.set(project.id, project);
  }
  // Tasks of deleted projects must not resurrect them as raw-id entries: the catalog is the source of truth.
  return { projects, tasks, entries: [...entries.values()] };
}
