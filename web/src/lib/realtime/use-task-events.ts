"use client";

import { useEffect, useRef, useState } from "react";
import { getTaskEventsTransport, isTerminalEvent, TaskStreamError, type TaskEvent } from "./index";

export type StreamFailure = "error" | "forbidden" | "not-found";
export type StreamState = "idle" | "live" | "done" | "reconnecting" | StreamFailure;

/** Subscribes to a task's live timeline. Events are de-duplicated by id (resume-safe). */
export function useTaskEvents(taskId: string | null | undefined, attempt = 0) {
  const seen = useRef(new Set<string>());
  const cursor = useRef<{ taskId: string; id: string } | null>(null);
  const [events, setEvents] = useState<TaskEvent[]>([]);
  const [state, setState] = useState<StreamState>("idle");
  const [subscribedTo, setSubscribedTo] = useState<string | null | undefined>(undefined);

  // Reset when the task changes (render-time state adjustment, no effect needed).
  if (subscribedTo !== taskId) {
    setSubscribedTo(taskId);
    setEvents([]);
    setState(taskId ? "live" : "idle");
  }

  useEffect(() => {
    if (cursor.current?.taskId !== taskId) {
      cursor.current = null;
      seen.current.clear();
    }
    if (!taskId) return;
    return getTaskEventsTransport().subscribe(taskId, {
      onEvent: (event) => {
        if (event.id) {
          if (seen.current.has(event.id)) return;
          seen.current.add(event.id);
          cursor.current = { taskId, id: event.id };
        }
        setEvents((current) => [...current, event]);
        setState(isTerminalEvent(event) ? "done" : "live");
      },
      onOpen: () => setState((current) => current === "done" ? current : "live"),
      onReconnect: () => setState((current) => current === "done" ? current : "reconnecting"),
      onError: (error) => {
        const status = error instanceof TaskStreamError ? error.status : undefined;
        setState(status === 403 ? "forbidden" : status === 404 ? "not-found" : "error");
      },
      onClose: () => setState("done"),
    }, cursor.current?.id);
  }, [taskId, attempt]);

  return { events, state };
}
