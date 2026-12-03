"use client";

import { useQuery, useQueryClient } from "@tanstack/react-query";
import { $api, fetchClient, idempotencyKey, type Schemas } from "@/lib/api/client";

type ExtraPost = (url: string, init?: object) => Promise<{ response: Response; error?: unknown; data?: unknown }>;

/** Endpoints the backend adds beyond the contract (stash, unlock, discard, abort, rebase); see Repos/QUESTIONS.md. */
const extraPost = fetchClient.POST as unknown as ExtraPost;

export type RepoPath = { runner_id: string; repo_id: string };

export function useSourceBranches(path: RepoPath | undefined, enabled: boolean) {
  const params = { path: path ?? { runner_id: "", repo_id: "" } };
  return $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/branches", { params }, { enabled: enabled && !!path });
}

/** Tags of the repository (`GET …/tags` is an additive endpoint, see Repos/QUESTIONS.md); used for the deploy source picker. */
export function useSourceTags(path: RepoPath | undefined, enabled: boolean) {
  return useQuery({
    queryKey: ["repo-tags", path?.runner_id, path?.repo_id], enabled: enabled && !!path,
    queryFn: async () => {
      const get = fetchClient.GET as unknown as (url: string, init: object) => Promise<{ response: Response; data?: unknown; error?: unknown }>;
      const result = await get("/runners/{runner_id}/vcs/repos/{repo_id}/tags", { params: { path } });
      if (!result.response.ok) throw result.error;
      return Array.isArray(result.data) ? result.data.filter((name): name is string => typeof name === "string") : [];
    },
  });
}

export function useSourceRepo(path: RepoPath | undefined, enabled: boolean) {
  const params = { path: path ?? { runner_id: "", repo_id: "" } };
  const options = { enabled: enabled && !!path };
  const branches = useSourceBranches(path, enabled);
  const commits = $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/commits", { params }, options);
  const status = $api.useQuery("get", "/runners/{runner_id}/vcs/repos/{repo_id}/status", { params }, options);
  return { branches, commits, status };
}

export function useSourceWrites(projectId: string, path: RepoPath | undefined) {
  const query = useQueryClient();
  async function refreshRepo() {
    if (!path) return;
    const params = { path };
    await Promise.all([
      query.invalidateQueries({ queryKey: $api.queryOptions("get", "/runners/{runner_id}/vcs/repos/{repo_id}/status", { params }).queryKey }),
      query.invalidateQueries({ queryKey: $api.queryOptions("get", "/runners/{runner_id}/vcs/repos/{repo_id}/branches", { params }).queryKey }),
      query.invalidateQueries({ queryKey: ["get", "/runners/{runner_id}/vcs/repos/{repo_id}/commits"] }),
      query.invalidateQueries({ queryKey: ["get", "/runners/{runner_id}/vcs/repos/{repo_id}/reflog"] }),
    ]);
  }
  async function refreshPrs() {
    await Promise.all([
      query.invalidateQueries({ queryKey: ["get", "/projects/{project_id}/pull-requests", { params: { path: { project_id: projectId } } }] }),
      query.invalidateQueries({ queryKey: ["get", "/pull-requests/{pr_id}"] }),
    ]);
  }
  async function checkout(ref: string, create?: boolean) {
    if (!path) return;
    const result = await fetchClient.POST("/runners/{runner_id}/vcs/repos/{repo_id}/checkout", { params: { path }, body: { ref, create } });
    if (!result.response.ok) throw result.error;
    await refreshRepo();
  }
  async function commit(message: string, paths: string[], key: string) {
    if (!path) return;
    const result = await fetchClient.POST("/runners/{runner_id}/vcs/repos/{repo_id}/commits", {
      params: { path, header: { "Idempotency-Key": key } }, body: { message, paths },
    });
    if (!result.response.ok) throw result.error;
    await refreshRepo();
    return result.data;
  }
  async function sync(action: "pull" | "push", branch?: string, key = idempotencyKey()) {
    const params = { path: { project_id: projectId } };
    const result = await fetchClient.POST("/projects/{project_id}/sync", {
      params: { ...params, header: { "Idempotency-Key": key } }, body: { action, branch },
    });
    if (!result.response.ok) throw result.error;
    if (branch && result.data?.conflicts?.length)
      query.setQueryData($api.queryOptions("get", "/projects/{project_id}/sync", { params: { ...params, query: { branch } } }).queryKey, result.data);
    else
      void query.invalidateQueries({ queryKey: ["get", "/projects/{project_id}/sync"] });
    return result.data;
  }
  async function extra(url: string, init: object) {
    const result = await extraPost.call(fetchClient, url, init);
    if (!result.response.ok) throw result.error;
    await Promise.all([refreshRepo(), refreshPrs(), query.invalidateQueries({ queryKey: ["get", "/projects/{project_id}/sync"] })]);
  }
  const stash = () => path && extra("/runners/{runner_id}/vcs/repos/{repo_id}/stash", { params: { path }, body: { action: "push" } });
  const unlock = () => path && extra("/runners/{runner_id}/vcs/repos/{repo_id}/unlock", { params: { path } });
  const discard = (paths: string[]) => path && extra("/runners/{runner_id}/vcs/repos/{repo_id}/discard", { params: { path }, body: { paths } });
  const rebase = () => path && extra("/runners/{runner_id}/vcs/repos/{repo_id}/pull", { params: { path, query: { rebase: true } }, body: {} });
  const abortMerge = async (branch?: string) => {
    const result = await fetchClient.POST("/projects/{project_id}/sync/abort", {
      params: { path: { project_id: projectId }, query: { branch } },
    });
    if (result.error) throw result.error;
    await query.invalidateQueries({ queryKey: ["get", "/projects/{project_id}/sync"] });
  };
  return { refreshRepo, refreshPrs, checkout, commit, sync, stash, unlock, discard, rebase, abortMerge };
}

export function projectEngine(project?: Schemas["Project"]) {
  return project?.engine ?? (project?.repo?.vcs === "chronovcs" ? "chronovcs" : project?.repo?.vcs ? "git" : undefined);
}
