"use client";

import { useQuery } from "@tanstack/react-query";
import { fetchClient } from "@/lib/api/client";

export type PreviewAccessState = "ready" | "stopped" | "unreachable" | "error" | "unavailable";
export type PreviewAccess = {
  state: PreviewAccessState; url?: string | null; entry_url?: string | null; upstream_status?: number | null;
};
/** The workspace's view of a gateway preview: a verdict instead of a blank frame, and a way to ask again (new entry token). */
export type PreviewAccessControl = Omit<PreviewAccess, "state"> & { state: PreviewAccessState | "loading"; pending: boolean; refresh: () => Promise<PreviewAccess | undefined> };

async function load(projectId: string): Promise<PreviewAccess> {
  const { data, error } = await fetchClient.POST("/projects/{project_id}/preview/access", { params: { path: { project_id: projectId } } });
  if (error || !data) return { state: "unreachable" };
  return data as PreviewAccess;
}

/** Projects on a VPS are previewed through the hub's gateway; the hub says whether it answers and hands out the signed entry URL. */
export function usePreviewAccess(projectId: string, enabled: boolean, runtimeState?: string): PreviewAccessControl | undefined {
  const query = useQuery({
    queryKey: ["preview-access", projectId, runtimeState],
    queryFn: () => load(projectId),
    enabled,
    staleTime: Infinity,
    gcTime: 0,
    // A preview that cannot be reached is asked again, so the pane recovers once the tunnel or the service is back.
    refetchInterval: (current) => current.state.data && current.state.data.state !== "ready" ? 5000 : false,
  });
  if (!enabled) return undefined;
  const { refetch } = query;
  return {
    state: query.data?.state ?? "loading", url: query.data?.url, entry_url: query.data?.entry_url, upstream_status: query.data?.upstream_status,
    pending: query.isPending || query.isFetching,
    refresh: async () => (await refetch()).data,
  };
}
