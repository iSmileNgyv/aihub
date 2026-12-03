"use client";

import { useQueryClient, type QueryClient } from "@tanstack/react-query";
import type { HubConnection } from "@microsoft/signalr";
import { useEffect, useSyncExternalStore } from "react";
import { publicConfig } from "@/lib/config/public";
import { connectHub } from "./hub";

/**
 * Realtime is notification only: every push just invalidates the React Query caches that show the changed thing, and REST
 * stays the source of truth. While no hub is connected, screens keep their polling (`useLivePolling`).
 */
type Path = string;

const listeners = new Set<() => void>();
let connectedHubs = 0;
let reconnectingHubs = 0;

function subscribe(listener: () => void) {
  listeners.add(listener);
  return () => { listeners.delete(listener); };
}

function notify() {
  listeners.forEach((listener) => listener());
}

/** True while at least one realtime connection is up. */
export function useLiveConnected() {
  return useSyncExternalStore(subscribe, () => connectedHubs > 0 && reconnectingHubs === 0, () => false);
}

export function useLiveReconnecting() {
  return useSyncExternalStore(subscribe, () => reconnectingHubs > 0, () => false);
}

/** `interval` while realtime is down, `false` (no polling) while it is up. */
export function useLivePolling(interval: number | false) {
  return useLiveConnected() ? false : interval;
}

/** Invalidates every query whose path starts with one of `paths` (query keys are `[method, path, init]`). */
export function invalidatePaths(client: QueryClient, ...paths: Path[]) {
  return client.invalidateQueries({
    predicate: (query) => typeof query.queryKey[1] === "string" && paths.some((path) => (query.queryKey[1] as string).startsWith(path)),
  });
}

/** Wires a hub: counts it as connected, runs `onReady` on every (re)connect and reports when it drops. */
export function runLiveHub(hub: HubConnection, onReady: (hub: HubConnection) => Promise<void> | void, onSync: () => void) {
  type Status = "offline" | "connected" | "reconnecting";
  let status: Status = "offline";
  let stopped = false;
  function mark(next: Status) {
    connectedHubs += Number(next === "connected") - Number(status === "connected");
    reconnectingHubs += Number(next === "reconnecting") - Number(status === "reconnecting");
    status = next;
    notify();
  }
  const ready = async () => {
    if (stopped) return;
    await onReady(hub);
    if (stopped || hub.state !== "Connected") return;
    mark("connected");
    onSync();
  };
  hub.onreconnecting(() => { if (!stopped) mark("reconnecting"); });
  hub.onreconnected(() => { void ready().catch(() => mark("offline")); });
  hub.onclose(() => mark("offline"));
  void hub.start().then(ready).catch(() => mark("offline"));
  return () => {
    stopped = true;
    mark("offline");
    void hub.stop().catch(() => {});
  };
}

/** App-wide: work item, inbox, notification and approval pushes refresh their lists. Mount once in the shell. */
export function useRealtimeSync() {
  const client = useQueryClient();
  useEffect(() => {
    if (publicConfig().mockApi) return;
    const stops: Array<() => void> = [];
    const tasks = connectHub("/hubs/tasks");
    const refreshTasks = () => { void invalidatePaths(client, "/tasks", "/approvals"); };
    const refreshInbox = () => { void invalidatePaths(client, "/inbox/suggestions", "/work-items"); };
    tasks.on("TaskUpdated", refreshTasks);
    tasks.on("ApprovalRequested", refreshTasks);
    tasks.on("ApprovalDecided", refreshTasks);
    tasks.on("InboxSuggestionAdded", refreshInbox);
    stops.push(runLiveHub(tasks, () => undefined, () => { refreshTasks(); refreshInbox(); }));

    const items = connectHub("/hubs/work-items");
    items.on("WorkItemChanged", () => { void invalidatePaths(client, "/work-items", "/sprints"); });
    stops.push(runLiveHub(items, () => undefined, () => { void invalidatePaths(client, "/work-items"); }));

    const notifications = connectHub("/hubs/notifications");
    notifications.on("Notification", refreshInbox);
    notifications.on("PermissionsChanged", () => { void invalidatePaths(client, "/me/permissions"); });
    stops.push(runLiveHub(notifications, () => undefined, () => undefined));
    return () => stops.forEach((stop) => stop());
  }, [client]);
}

/** Per project: runtime status and task changes of the project push into the caches. */
export function useProjectRealtime(projectId: string, enabled = true) {
  const client = useQueryClient();
  useEffect(() => {
    if (!enabled || publicConfig().mockApi) return;
    const hub = connectHub("/hubs/tasks");
    const refresh = () => { void invalidatePaths(client, `/projects/${projectId}`, "/tasks"); };
    hub.on("ProjectRuntimeChanged", (runtime: { project_id?: string }) => {
      if (runtime?.project_id && runtime.project_id !== projectId) return;
      client.setQueryData(["get", "/projects/{project_id}/runtime", { params: { path: { project_id: projectId } } }], runtime);
      void invalidatePaths(client, "/projects/{project_id}/runtime");
    });
    hub.on("TaskUpdated", refresh);
    hub.on("DeploymentUpdated", refresh);
    hub.on("PullRequestUpdated", refresh);
    hub.on("SyncStateChanged", refresh);
    return runLiveHub(hub, (connection) => connection.invoke("SubscribeProject", projectId), refresh);
  }, [client, projectId, enabled]);
}
